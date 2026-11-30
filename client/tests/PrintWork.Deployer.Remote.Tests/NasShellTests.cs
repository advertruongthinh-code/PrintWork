using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Nas;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    public sealed class NasShellTests
    {
        private const string Home = "/volume1/Setup/PrintWork";
        private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

        private static NasShell Shell(FakeSshSession ssh, RemoteCapabilities? caps = null) => new NasShell(ssh, new NasLayout(Home, "/volume1"), caps ?? new RemoteCapabilities());

        [Fact]
        public async Task A_folder_is_made_with_install_d_and_sudo()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            await Shell(ssh).MakeDirectoryAsync(Home + "/deploy-state/20261129T130000Z", "0700", 1026, 100, CancellationToken.None);
            RemoteCommand c = ssh.Commands.Single();
            Assert.Equal("install", c.Program);
            Assert.Equal(new[] { "-d", "-m", "0700", "-o", "1026", "-g", "100", Home + "/deploy-state/20261129T130000Z" }, c.Args);
            Assert.True(c.Elevate);
        }

        [Fact]
        public async Task Sudo_can_be_switched_off_when_the_ssh_account_owns_the_folder()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            await Shell(ssh, new RemoteCapabilities { ElevateFiles = false }).RemoveFileAsync(Home + "/data/role-mapping.json", CancellationToken.None);
            Assert.False(ssh.Commands.Single().Elevate);
        }

        [Fact]
        public async Task Paths_outside_the_home_folder_and_bad_modes_never_reach_the_nas()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            NasShell s = Shell(ssh);
            await Assert.ThrowsAsync<DeployerException>(() => s.MakeDirectoryAsync("/etc/x", "0700", 1, 1, CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => s.CopyAsync("/etc/passwd", Home + "/x", "0600", 1, 1, CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => s.CopyAsync(Home + "/x", "/etc/cron.d/x", "0600", 1, 1, CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => s.RemoveFileAsync("/volume1/other", CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => s.RemoveFileAsync(Home + "/../x", CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => s.MakeDirectoryAsync(Home + "/x", "7777777", 1, 1, CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => s.ListNamesAsync("/", CancellationToken.None));
            Assert.Empty(ssh.Commands);
        }

        [Fact]
        public async Task A_copy_runs_on_the_nas_through_a_temporary_name_and_reports_a_missing_source()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            Assert.True(await Shell(ssh).CopyAsync(Home + "/.env", Home + "/deploy-state/a/.env", "0600", 1026, 100, CancellationToken.None));
            RemoteCommand c = ssh.Commands.Single();
            Assert.Equal("sh", c.Program);
            Assert.True(c.Elevate);
            Assert.Null(c.Stdin);
            Assert.Contains(".pw-inst", c.Args[1], StringComparison.Ordinal);
            Assert.Contains("mv -f", c.Args[1], StringComparison.Ordinal);
            Assert.Equal(new[] { "0600", "1026", "100", Home + "/.env", Home + "/deploy-state/a/.env" }, c.Args.Skip(3).ToArray());

            var missing = new FakeSshSession(_ => FakeSshSession.Exit(3));
            Assert.False(await Shell(missing).CopyAsync(Home + "/x", Home + "/y", "0600", 1, 1, CancellationToken.None));

            var broken = new FakeSshSession(_ => FakeSshSession.Exit(1));
            await Assert.ThrowsAsync<DeployerException>(() => Shell(broken).CopyAsync(Home + "/x", Home + "/y", "0600", 1, 1, CancellationToken.None));
        }

        [Fact]
        public async Task Restoring_replaces_the_database_by_renaming_a_staged_sibling()
        {
            const string stage = Home + "/data/.restore-aabbccddaabbccddaabbccddaabbccdd.sqlite";
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            await Shell(ssh).ReplaceDatabaseFromStageAsync(stage, CancellationToken.None);
            RemoteCommand command = Assert.Single(ssh.Commands);
            Assert.True(command.Elevate);
            Assert.Contains("mv -f --", command.Args[1], StringComparison.Ordinal);
            Assert.DoesNotContain("install", command.Args[1], StringComparison.Ordinal);
            Assert.Equal(new[] { stage, Home + "/data/printwork.db" }, command.Args.Skip(3).ToArray());

            await Assert.ThrowsAsync<DeployerException>(() => Shell(ssh).ReplaceDatabaseFromStageAsync(
                Home + "/backup/.restore-aabbccddaabbccddaabbccddaabbccdd.sqlite", CancellationToken.None));
            Assert.Single(ssh.Commands);
        }

        [Fact]
        public async Task Only_a_run_folder_directly_under_tmp_or_deploy_state_can_be_removed_as_a_tree()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            NasShell s = Shell(ssh);
            await s.RemoveRunFolderAsync(Home + "/tmp/20261129T130000Z", CancellationToken.None);
            await s.RemoveRunFolderAsync(Home + "/deploy-state/20261129T130000Z", CancellationToken.None);
            Assert.Equal(new[] { "-rf", Home + "/tmp/20261129T130000Z" }, ssh.Commands[0].Args);
            foreach (string bad in new[] { Home, Home + "/data", Home + "/tmp", Home + "/backup/x", Home + "/tmp/../data", Home + "/tmp/.", Home + "/deploy-state/deploy.log", Home + "/deploy-state/20261129T130000Z/sub", Home + "/deploy-state/." })
            {
                await Assert.ThrowsAsync<DeployerException>(() => s.RemoveRunFolderAsync(bad, CancellationToken.None));
            }

            Assert.Equal(2, ssh.Commands.Count);
        }

        [Fact]
        public async Task Reading_returns_null_for_a_missing_file_and_refuses_a_file_over_the_limit()
        {
            Assert.Null(await Shell(new FakeSshSession(_ => FakeSshSession.Exit(3))).ReadTextAsync(Home + "/.env", 100, CancellationToken.None));

            var ok = new FakeSshSession(_ => FakeSshSession.Ok("hello"));
            Assert.Equal("hello", await Shell(ok).ReadTextAsync(Home + "/.env", 100, CancellationToken.None));
            Assert.Equal("101", ok.Commands.Single().Args.Last());

            var big = new FakeSshSession(_ => FakeSshSession.Ok(new string('a', 11)));
            await Assert.ThrowsAsync<DeployerException>(() => Shell(big).ReadTextAsync(Home + "/.env", 10, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Shell(ok).ReadTextAsync(Home + "/.env", 0, CancellationToken.None));
        }

        [Fact]
        public async Task Exists_hash_and_size_read_the_plain_tool_answers()
        {
            Assert.True(await Shell(new FakeSshSession(_ => FakeSshSession.Ok())).ExistsAsync(Home + "/x", CancellationToken.None));
            Assert.False(await Shell(new FakeSshSession(_ => FakeSshSession.Exit(3))).ExistsAsync(Home + "/x", CancellationToken.None));

            // A refused sudo exits with 1: that must never read as "the file does not exist".
            await Assert.ThrowsAsync<DeployerException>(() => Shell(new FakeSshSession(_ => FakeSshSession.Exit(1))).ExistsAsync(Home + "/x", CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => Shell(new FakeSshSession(_ => FakeSshSession.Exit(2))).ExistsAsync(Home + "/x", CancellationToken.None));

            Assert.Equal(Hash, await Shell(new FakeSshSession(_ => FakeSshSession.Ok(Hash.ToUpperInvariant() + "  " + Home + "/x\n"))).Sha256Async(Home + "/x", CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => Shell(new FakeSshSession(_ => FakeSshSession.Ok("not a hash\n"))).Sha256Async(Home + "/x", CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => Shell(new FakeSshSession(_ => FakeSshSession.Exit(1))).Sha256Async(Home + "/x", CancellationToken.None));

            Assert.Equal(12345L, await Shell(new FakeSshSession(_ => FakeSshSession.Ok("12345\n"))).SizeAsync(Home + "/x", CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => Shell(new FakeSshSession(_ => FakeSshSession.Ok("-5\n"))).SizeAsync(Home + "/x", CancellationToken.None));
        }

        [Fact]
        public async Task Moving_never_replaces_an_existing_target_and_secure_sets_owner_and_mode()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            await Shell(ssh).MoveAsync(Home + "/backup/a.partial", Home + "/backup/a.sqlite", CancellationToken.None);
            Assert.Contains("[ ! -e", ssh.Commands.Single().Args[1]);
            Assert.Equal(new[] { Home + "/backup/a.partial", Home + "/backup/a.sqlite" }, ssh.Commands.Single().Args.Skip(3).ToArray());
            await Assert.ThrowsAsync<DeployerException>(() => Shell(new FakeSshSession(_ => FakeSshSession.Exit(4))).MoveAsync(Home + "/a", Home + "/b", CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => Shell(ssh).MoveAsync("/etc/passwd", Home + "/b", CancellationToken.None));

            var sec = new FakeSshSession(_ => FakeSshSession.Ok());
            await Shell(sec).SecureAsync(Home + "/backup/a.sqlite", "0640", 1026, 100, CancellationToken.None);
            Assert.Equal(new[] { Home + "/backup/a.sqlite", "1026", "100", "0640" }, sec.Commands.Single().Args.Skip(3).ToArray());
            Assert.True(sec.Commands.Single().Elevate);
            await Assert.ThrowsAsync<DeployerException>(() => Shell(sec).SecureAsync(Home + "/x", "9999", 1, 1, CancellationToken.None));
        }

        [Fact]
        public async Task A_log_tail_is_cut_at_a_line_start_and_never_fails_for_size()
        {
            string full = "xxxxx\nline two\nline three\n";
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok(full));
            Assert.Equal("line two\nline three\n", await Shell(ssh).ReadTailTextAsync(Home + "/deploy-state/deploy.log", full.Length, CancellationToken.None));
            Assert.Equal(full, await Shell(ssh).ReadTailTextAsync(Home + "/deploy-state/deploy.log", full.Length + 1, CancellationToken.None));
            Assert.Null(await Shell(new FakeSshSession(_ => FakeSshSession.Exit(3))).ReadTailTextAsync(Home + "/x", 10, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Shell(ssh).ReadTailTextAsync(Home + "/x", 0, CancellationToken.None));
        }

        [Fact]
        public async Task A_new_folder_is_made_by_the_ssh_account_without_sudo_and_inside_the_home_folder_only()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            await Shell(ssh).MakeNewFolderAsync(Home + "/tmp/20261129T130000Z", "0700", CancellationToken.None);
            RemoteCommand c = ssh.Commands.Single();
            Assert.False(c.Elevate);
            Assert.Equal(new[] { "-c", "mkdir -m \"$1\" \"$2\"", "sh", "0700", Home + "/tmp/20261129T130000Z" }, c.Args);
            await Assert.ThrowsAsync<DeployerException>(() => Shell(new FakeSshSession(_ => FakeSshSession.Exit(1))).MakeNewFolderAsync(Home + "/tmp/x", "0700", CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => Shell(ssh).MakeNewFolderAsync("/etc/x", "0700", CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => Shell(ssh).MakeNewFolderAsync(Home + "/tmp/x", "0999", CancellationToken.None));
        }

        [Fact]
        public async Task An_env_value_is_checked_on_the_nas_by_exit_code_only()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            Assert.True(await Shell(ssh).EnvHasValueAsync(Home + "/.env", "CLOUDFLARE_TUNNEL_TOKEN", CancellationToken.None));
            Assert.Equal(new[] { Home + "/.env", "CLOUDFLARE_TUNNEL_TOKEN" }, ssh.Commands.Single().Args.Skip(3).ToArray());
            Assert.True(ssh.Commands.Single().Elevate);

            Assert.False(await Shell(new FakeSshSession(_ => FakeSshSession.Exit(3))).EnvHasValueAsync(Home + "/.env", "CLOUDFLARE_TUNNEL_TOKEN", CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => Shell(new FakeSshSession(_ => FakeSshSession.Exit(1))).EnvHasValueAsync(Home + "/.env", "CLOUDFLARE_TUNNEL_TOKEN", CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => Shell(ssh).EnvHasValueAsync(Home + "/.env", "bad key; rm", CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => Shell(ssh).EnvHasValueAsync("/etc/.env", "KEY", CancellationToken.None));
        }

        [Fact]
        public async Task Listing_keeps_plain_names_only_and_a_missing_folder_is_empty()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok("a.sqlite\r\nb.json\nbad name\n.hidden\n\n--x\n"));
            Assert.Equal(new[] { "a.sqlite", "b.json", ".hidden", "--x" }, (await Shell(ssh).ListNamesAsync(Home + "/backup", CancellationToken.None)).ToArray());
            Assert.Empty(await Shell(new FakeSshSession(_ => FakeSshSession.Exit(3))).ListNamesAsync(Home + "/backup", CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => Shell(new FakeSshSession(_ => FakeSshSession.Exit(2))).ListNamesAsync(Home + "/backup", CancellationToken.None));
        }
    }
}
