using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Nas;
using PrintWork.Deployer.Remote.Ssh;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    internal static class WrittenFiles
    {
        /// <summary>The files SshRemoteFileSystem wrote: upload of the content to a temp name, then the elevated install to the target.</summary>
        public static List<(string Target, string Mode, string Uid, string Gid, string Content)> Of(FakeSshSession ssh)
        {
            var list = new List<(string, string, string, string, string)>();
            foreach (RemoteCommand install in ssh.Commands.Where(c => c.Elevate && c.Program == "sh" && c.Args.Count == 8 && c.Args[1].Contains("install -m") && c.Args[1].Contains("$5.pw-inst") && !c.Args[1].Contains("[ -e")))
            {
                RemoteCommand upload = ssh.Commands.First(c => c.Program == "sh" && c.Args.Count == 4 && c.Args[3] == install.Args[6]);
                list.Add((install.Args[7], install.Args[3], install.Args[4], install.Args[5], upload.Stdin ?? string.Empty));
            }

            // deploy-state is written by root in one command.
            list.AddRange(ssh.Commands.Where(c => c.Program == "sh" && c.Args[1] == NasShell.WriteStateScript)
                .Select(c => (c.Args[3], "0600", c.Args[5], c.Args[6], c.Stdin ?? string.Empty)));
            return list;
        }
    }

    public sealed class DeployStateServiceTests
    {
        private const string Home = "/volume1/Setup/PrintWork";
        private static readonly DateTime Now = new DateTime(2026, 11, 29, 13, 0, 0, DateTimeKind.Utc);

        private static FakeSshSession Nas(string? existing) => new FakeSshSession(c =>
            c.Program == "sh" && c.Args.Count > 1 && (c.Args[1].Contains("head -c") || c.Args[1].Contains("tail -c"))
                ? (existing is null ? FakeSshSession.Exit(3) : FakeSshSession.Ok(existing))
                : FakeSshSession.Ok());

        private static DeployStateService Service(FakeSshSession ssh)
        {
            var layout = new NasLayout(Home, "/volume1");
            return new DeployStateService(new NasShell(ssh, layout, new RemoteCapabilities()), new SshRemoteFileSystem(ssh), layout, 1026, 100, () => Now);
        }

        private static DeployResult Result(string? message = null, string? backup = "printwork-db-1.0.0-s6-20261129T130000Z.sqlite", string? min = "1.1.0") =>
            new DeployResult(DeployOutcome.Succeeded, DeployPhase.None, null, message, null, backup, null, min);

        [Fact]
        public async Task The_log_line_has_only_enum_names_file_names_and_versions()
        {
            FakeSshSession ssh = Nas(null);
            await Service(ssh).AppendLogAsync(Result("password=hunter2 for host nas.example"), CancellationToken.None);
            var file = WrittenFiles.Of(ssh).Single();
            Assert.Equal(Home + "/deploy-state/deploy.log", file.Target);
            Assert.Equal(("0600", "0", "0"), (file.Mode, file.Uid, file.Gid));
            Assert.Equal("2026-11-29T13:00:00Z outcome=Succeeded phase=None code=- backup=printwork-db-1.0.0-s6-20261129T130000Z.sqlite min_supported_version=1.1.0\n", file.Content);
            Assert.DoesNotContain("hunter2", file.Content, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_new_line_is_appended_and_an_unsafe_value_is_replaced()
        {
            FakeSshSession ssh = Nas("old line\n");
            var failed = new DeployResult(DeployOutcome.Failed, DeployPhase.None, DeployerErrorCode.StepFailed, "x", null, "bad name;rm", null, null);
            await Service(ssh).AppendLogAsync(failed, CancellationToken.None);
            string content = WrittenFiles.Of(ssh).Single().Content;
            Assert.StartsWith("old line\n2026-11-29T13:00:00Z outcome=Failed phase=None code=StepFailed backup=- min_supported_version=-", content, StringComparison.Ordinal);
            await Assert.ThrowsAsync<ArgumentNullException>(() => Service(ssh).AppendLogAsync(null!, CancellationToken.None));
        }

        [Fact]
        public async Task A_log_over_the_size_limit_rotates_itself_instead_of_failing()
        {
            string big = "partial first line\n" + string.Concat(Enumerable.Repeat(new string('a', 99) + "\n", 5300));
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(big) >= 512 * 1024);
            FakeSshSession ssh = Nas(big);
            await Service(ssh).AppendLogAsync(Result(), CancellationToken.None);
            string content = WrittenFiles.Of(ssh).Single().Content;
            Assert.DoesNotContain("partial first line", content);
            Assert.EndsWith("min_supported_version=1.1.0\n", content, StringComparison.Ordinal);
        }

        [Fact]
        public async Task The_tmp_folder_is_made_private_with_its_parent_owned_by_the_service_account()
        {
            FakeSshSession ssh = Nas(null);
            string folder = await Service(ssh).PrepareTmpFolderAsync("20261129T130000Z", CancellationToken.None);
            Assert.Equal(Home + "/tmp/20261129T130000Z", folder);
            Assert.Equal(new[] { Home + "/tmp", folder }, ssh.Commands.Select(c => c.Args.Last()).ToArray());

            // The parent is made with sudo for the service account; the run folder is made by the SSH account itself, and only if it is new.
            Assert.Equal(new[] { "-d", "-m", "0700", "-o", "1026", "-g", "100" }, ssh.Commands[0].Args.Take(7).ToArray());
            Assert.Equal("sh", ssh.Commands[1].Program);
            Assert.False(ssh.Commands[1].Elevate);
            Assert.Equal(new[] { "-c", "mkdir -m \"$1\" \"$2\"", "sh", "0700", folder }, ssh.Commands[1].Args);
            await Assert.ThrowsAsync<DeployerException>(() => Service(ssh).PrepareTmpFolderAsync("not-a-stamp", CancellationToken.None));
        }

        [Fact]
        public async Task Cleaning_the_tmp_folder_removes_only_that_run_and_nothing_to_clean_is_fine()
        {
            FakeSshSession none = Nas(null);
            await Service(none).CleanTempAsync(null, CancellationToken.None);
            await Service(none).CleanTempAsync(string.Empty, CancellationToken.None);
            Assert.Empty(none.Commands);

            FakeSshSession ssh = Nas(null);
            await Service(ssh).CleanTempAsync("20261129T130000Z", CancellationToken.None);
            Assert.Equal(new[] { "-rf", Home + "/tmp/20261129T130000Z" }, ssh.Commands.Single().Args);
            await Assert.ThrowsAsync<DeployerException>(() => Service(ssh).CleanTempAsync("../data", CancellationToken.None));
        }

        private const string Manifest = "{\"latest_version\":\"1.1.0\",\"min_supported_version\":\"1.0.0\",\"filename\":\"PrintWork.zip\",\"sha256\":\"ab\",\"signature\":\"sig\",\"release_notes\":\"notes\"}";

        [Fact]
        public async Task Only_min_supported_version_changes_and_the_file_is_written_atomically()
        {
            FakeSshSession ssh = Nas(Manifest);
            await Service(ssh).SetMinSupportedVersionAsync("1.1.0", CancellationToken.None);
            var file = WrittenFiles.Of(ssh).Single();
            Assert.Equal(Home + "/updates/release-manifest.json", file.Target);
            Assert.Equal("0644", file.Mode);
            using var doc = System.Text.Json.JsonDocument.Parse(file.Content);
            Assert.Equal("1.1.0", doc.RootElement.GetProperty("min_supported_version").GetString());
            Assert.Equal("1.1.0", doc.RootElement.GetProperty("latest_version").GetString());
            Assert.Equal("PrintWork.zip", doc.RootElement.GetProperty("filename").GetString());
            Assert.Equal("sig", doc.RootElement.GetProperty("signature").GetString());
            Assert.Equal("notes", doc.RootElement.GetProperty("release_notes").GetString());
            Assert.EndsWith("\n", file.Content, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_missing_field_is_added_and_the_old_value_can_be_put_back()
        {
            FakeSshSession ssh = Nas("{\"latest_version\":\"1.1.0\"}");
            await Service(ssh).SetMinSupportedVersionAsync("1.0.0", CancellationToken.None);
            using var doc = System.Text.Json.JsonDocument.Parse(WrittenFiles.Of(ssh).Single().Content);
            Assert.Equal("1.0.0", doc.RootElement.GetProperty("min_supported_version").GetString());
        }

        [Fact]
        public async Task A_threshold_above_latest_a_bad_version_or_a_bad_manifest_never_writes()
        {
            FakeSshSession above = Nas(Manifest);
            Assert.Equal(DeployerErrorCode.VersionInvalid, (await Assert.ThrowsAsync<DeployerException>(() => Service(above).SetMinSupportedVersionAsync("1.2.0", CancellationToken.None))).Code);
            Assert.Empty(WrittenFiles.Of(above));

            FakeSshSession bad = Nas(Manifest);
            Assert.Equal(DeployerErrorCode.VersionInvalid, (await Assert.ThrowsAsync<DeployerException>(() => Service(bad).SetMinSupportedVersionAsync("one point one", CancellationToken.None))).Code);
            Assert.Empty(bad.Commands);

            foreach (string text in new[] { "not json", "[1,2]", "{\"min_supported_version\":\"1.0.0\"}", "{\"latest_version\":\"x\"}", "{\"latest_version\":5}" })
            {
                FakeSshSession ssh = Nas(text);
                await Assert.ThrowsAsync<DeployerException>(() => Service(ssh).SetMinSupportedVersionAsync("1.0.0", CancellationToken.None));
                Assert.Empty(WrittenFiles.Of(ssh));
            }

            FakeSshSession missing = Nas(null);
            await Assert.ThrowsAsync<DeployerException>(() => Service(missing).SetMinSupportedVersionAsync("1.0.0", CancellationToken.None));
        }
    }
}
