using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Ssh;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    public sealed class SshRemoteFileSystemTests
    {
        [Theory]
        [InlineData(0, true)]
        [InlineData(1, false)]
        public async Task Exists_reads_the_test_exit_code(int exit, bool expected)
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Exit(exit));
            Assert.Equal(expected, await new SshRemoteFileSystem(ssh).ExistsAsync("/volume1/x", CancellationToken.None));
            Assert.Equal(new[] { "-e", "/volume1/x" }, ssh.Commands.Single().Args);
        }

        [Fact]
        public async Task Exists_treats_any_other_exit_as_an_error_not_as_missing()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Exit(2));
            await Assert.ThrowsAsync<DeployerException>(() => new SshRemoteFileSystem(ssh).ExistsAsync("/volume1/x", CancellationToken.None));
        }

        [Fact]
        public async Task A_write_sends_the_text_as_stdin_to_a_private_temp_file_then_installs_it_under_sudo()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            byte[] content = Encoding.UTF8.GetBytes("SECRET=abc\n");
            await new SshRemoteFileSystem(ssh).WriteAtomicAsync("/volume1/Setup/PrintWork/.env", content, "640", 1026, 100, CancellationToken.None);

            Assert.Equal(2, ssh.Commands.Count);
            RemoteCommand upload = ssh.Commands[0];
            Assert.Equal("SECRET=abc\n", upload.Stdin);
            Assert.False(upload.Elevate);
            Assert.DoesNotContain("SECRET", string.Join(" ", upload.Args), StringComparison.Ordinal);
            string temp = upload.Args.Last();
            Assert.StartsWith("/volume1/Setup/PrintWork/.env.pw-new-", temp, StringComparison.Ordinal);

            RemoteCommand install = ssh.Commands[1];
            Assert.True(install.Elevate);
            Assert.Null(install.Stdin);
            Assert.Equal(new[] { "640", "1026", "100", temp, "/volume1/Setup/PrintWork/.env" }, install.Args.Skip(3).ToArray());
            Assert.Contains("rm -f", install.Args[1], StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_failed_upload_stops_before_the_install_and_still_asks_for_the_temp_file_to_be_removed()
        {
            var ssh = new FakeSshSession(c => c.Program == "rm" ? FakeSshSession.Ok() : FakeSshSession.Exit(1));
            await Assert.ThrowsAsync<DeployerException>(() => new SshRemoteFileSystem(ssh).WriteAtomicAsync("/volume1/x", new byte[] { 65 }, "600", 1, 1, CancellationToken.None));
            Assert.Equal(2, ssh.Commands.Count);
            Assert.Contains("trap", ssh.Commands[0].Args[1], StringComparison.Ordinal);
            RemoteCommand rm = ssh.Commands[1];
            Assert.Equal("rm", rm.Program);
            Assert.False(rm.Elevate);
            Assert.Equal(ssh.Commands[0].Args.Last(), rm.Args.Last());
        }

        [Fact]
        public async Task A_failed_install_removes_the_temp_file_too()
        {
            var ssh = new FakeSshSession(c => c.Elevate ? FakeSshSession.Exit(1) : FakeSshSession.Ok());
            await Assert.ThrowsAsync<DeployerException>(() => new SshRemoteFileSystem(ssh).WriteAtomicAsync("/volume1/x", new byte[] { 65 }, "600", 1, 1, CancellationToken.None));
            Assert.Equal(3, ssh.Commands.Count);
            Assert.Equal("rm", ssh.Commands[2].Program);
        }

        [Fact]
        public async Task A_cancel_between_the_calls_still_cleans_up_without_using_the_cancelled_token()
        {
            using var cts = new CancellationTokenSource();
            var ssh = new FakeSshSession(c =>
            {
                if (c.Elevate)
                {
                    cts.Cancel();
                    throw new OperationCanceledException(cts.Token);
                }

                return FakeSshSession.Ok();
            });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SshRemoteFileSystem(ssh).WriteAtomicAsync("/volume1/x", new byte[] { 65 }, "600", 1, 1, cts.Token));
            Assert.Equal("rm", ssh.Commands.Last().Program);
        }

        [Theory]
        [InlineData("rw-r--r--", 1, 1)]
        [InlineData("999", 1, 1)]
        [InlineData("64", 1, 1)]
        [InlineData("640", -1, 1)]
        [InlineData("640", 1, -1)]
        public async Task A_bad_mode_or_owner_is_refused_before_anything_is_sent(string mode, int uid, int gid)
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            await Assert.ThrowsAsync<DeployerException>(() => new SshRemoteFileSystem(ssh).WriteAtomicAsync("/volume1/x", new byte[] { 65 }, mode, uid, gid, CancellationToken.None));
            Assert.Empty(ssh.Commands);
        }

        [Fact]
        public async Task Binary_content_and_unsafe_paths_are_refused()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            var fs = new SshRemoteFileSystem(ssh);
            await Assert.ThrowsAsync<DeployerException>(() => fs.WriteAtomicAsync("/volume1/x", new byte[] { 0xFF, 0xFE, 0x00 }, "600", 1, 1, CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => fs.WriteAtomicAsync("/volume1/../etc/passwd", new byte[] { 65 }, "600", 1, 1, CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => fs.ExistsAsync("relative", CancellationToken.None));
            Assert.Empty(ssh.Commands);
        }

        [Fact]
        public async Task A_listing_is_read_line_by_line_with_kind_size_and_time()
        {
            string output =
                "directory|4096|1795000000|/volume1/Setup/PrintWork/backups\n" +
                "regular file|120|1795000100|/volume1/Setup/PrintWork/.env\n" +
                "regular empty file|0|1795000200|/volume1/Setup/PrintWork/a|b.txt\n";
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok(output));
            var list = await new SshRemoteFileSystem(ssh).ListAsync("/volume1/Setup/PrintWork", CancellationToken.None);
            Assert.Equal(new[] { "backups", ".env", "a|b.txt" }, list.Select(f => f.Name).ToArray());
            Assert.True(list[0].IsDirectory);
            Assert.False(list[1].IsDirectory);
            Assert.Equal(120, list[1].Size);
            Assert.Equal(new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(1795000100), list[1].ModifiedUtc);
        }

        [Theory]
        [InlineData("garbage line\n")]
        [InlineData("regular file|10|1|/elsewhere/file\n")]
        [InlineData("regular file|10|1|/volume1/Setup/PrintWork/sub/file\n")]
        [InlineData("regular file|10|1|/volume1/Setup/PrintWork/\n")]
        [InlineData("regular file|-10|1|/volume1/Setup/PrintWork/x\n")]
        public async Task A_listing_line_that_does_not_fit_is_an_error_not_skipped(string output)
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok(output));
            await Assert.ThrowsAsync<DeployerException>(() => new SshRemoteFileSystem(ssh).ListAsync("/volume1/Setup/PrintWork", CancellationToken.None));
        }

        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        [InlineData(1)]
        public async Task A_failed_listing_command_is_an_error_not_an_empty_folder(int exit)
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Exit(exit));
            await Assert.ThrowsAsync<DeployerException>(() => new SshRemoteFileSystem(ssh).ListAsync("/volume1/x", CancellationToken.None));
        }

        [Fact]
        public async Task The_listing_script_checks_the_folder_and_stops_on_a_line_break_in_a_name()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            await new SshRemoteFileSystem(ssh).ListAsync("/volume1/x", CancellationToken.None);
            string script = ssh.Commands.Single().Args[1];
            Assert.Contains("[ -d \"$1\" ] && [ -r \"$1\" ] || exit 3", script, StringComparison.Ordinal);
            Assert.Contains("exit 4", script, StringComparison.Ordinal);
            Assert.Contains("\"$1\"/..?*", script, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Other_file_kinds_such_as_a_socket_do_not_abort_the_listing()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok("socket|0|1795000000|/volume1/x/s.sock\nfifo|0|1795000000|/volume1/x/f\n"));
            var list = await new SshRemoteFileSystem(ssh).ListAsync("/volume1/x", CancellationToken.None);
            Assert.Equal(new[] { "s.sock", "f" }, list.Select(f => f.Name).ToArray());
            Assert.All(list, f => Assert.False(f.IsDirectory));
        }
    }
}
