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
    public sealed class SnapshotServiceTests
    {
        private const string Home = "/volume1/Setup/PrintWork";
        private const string Folder = Home + "/deploy-state/20261129T130000Z";
        private static readonly DateTime Now = new DateTime(2026, 11, 29, 13, 0, 0, DateTimeKind.Utc);

        private static SnapshotService Service(FakeSshSession ssh) =>
            new SnapshotService(new NasShell(ssh, new NasLayout(Home, "/volume1"), new RemoteCapabilities()), new NasLayout(Home, "/volume1"), 1026, 100, () => Now);

        // sh -c copy: Args = -c, script, sh, mode, uid, gid, from, to
        private static string From(RemoteCommand c) => c.Args[6];

        private static string To(RemoteCommand c) => c.Args[7];

        [Fact]
        public async Task Capture_makes_a_private_folder_copies_files_and_writes_completion_marker_last()
        {
            var ssh = new FakeSshSession(c => c.Program == "sh" && From(c).EndsWith("role-mapping.json", StringComparison.Ordinal) ? FakeSshSession.Exit(3) : FakeSshSession.Ok());
            DeploySnapshot snap = await Service(ssh).CaptureAsync("printwork-db-1.0.0-s6-20261129T130000Z.sqlite", CancellationToken.None);

            Assert.Equal("20261129T130000Z", snap.FolderName);
            Assert.Equal("printwork-db-1.0.0-s6-20261129T130000Z.sqlite", snap.BackupFileName);
            Assert.False(snap.HadRoleMapping);
            Assert.True(snap.HadReleaseManifest);
            Assert.True(snap.IsComplete);

            // deploy-state is made first (owned by the PrintWork account), then the run folder, then copies, and marker last.
            Assert.Equal("install", ssh.Commands[0].Program);
            Assert.Equal(new[] { "-d", "-m", "0700", "-o", "1026", "-g", "100", Home + "/deploy-state" }, ssh.Commands[0].Args);
            Assert.Equal(new[] { "-d", "-m", "0700", "-o", "1026", "-g", "100", Folder }, ssh.Commands[1].Args);
            Assert.Equal(
                new[] { Home + "/.env>" + Folder + "/.env", Home + "/docker-compose.yml>" + Folder + "/docker-compose.yml", Home + "/docker-compose.production.yml>" + Folder + "/docker-compose.production.yml", Home + "/data/role-mapping.json>" + Folder + "/role-mapping.json", Home + "/updates/release-manifest.json>" + Folder + "/release-manifest.json" },
                ssh.Commands.Skip(2).Take(5).Select(c => From(c) + ">" + To(c)).ToArray());
            Assert.Equal("install", ssh.Commands.Last().Program);
            Assert.Equal(Folder + "/snapshot.complete", ssh.Commands.Last().Args.Last());
            Assert.Equal("0600", ssh.Commands[2].Args[3]);
            Assert.All(ssh.Commands, c => Assert.True(c.Elevate));
            Assert.All(ssh.Commands, c => Assert.Null(c.Stdin));
        }

        [Fact]
        public async Task Capture_with_role_mapping_evidence_records_revision_hash_entries_and_p3_metadata()
        {
            const string mapping = "{\"schema_version\":1,\"entries\":[{\"sid\":\"S-1-5-21-1-2-3-1001\",\"kind\":\"group\",\"role\":\"manager\"}]}";
            var ssh = new FakeSshSession(c =>
            {
                if (c.Program == "sh" && c.Args.Count > 3 && c.Args[1].Contains("head -c"))
                {
                    return FakeSshSession.Ok(mapping);
                }

                return FakeSshSession.Ok();
            });

            DeploySnapshot snap = await Service(ssh).CaptureAsync(
                "printwork-db-1.0.0-s7-20261129T130000Z.sqlite",
                requireConfig: true,
                deploymentId: "11111111-1111-4111-8111-111111111111",
                sourceSchemaVersion: 7,
                previousVersion: "1.0.0",
                initiallyRunning: true,
                captureRoleMappingEvidence: true,
                CancellationToken.None);

            Assert.True(snap.HadRoleMapping);
            Assert.True(snap.IsComplete);
            Assert.Equal(SnapshotService.ComputeRevision(mapping), snap.RoleMappingRevision);
            Assert.Equal(RoleMappingFile.Parse(mapping).CanonicalHash(), snap.RoleMappingHash);
            Assert.Equal(1, snap.RoleMappingEntries);
            Assert.Equal("11111111-1111-4111-8111-111111111111", snap.DeploymentId);
            Assert.Equal(7, snap.SourceSchemaVersion);
            Assert.Equal("1.0.0", snap.PreviousVersion);
            Assert.True(snap.InitiallyRunning);
        }

        [Fact]
        public async Task Capture_without_an_env_or_compose_file_stops()
        {
            var noEnv = new FakeSshSession(c => c.Program == "sh" && From(c).EndsWith(".env", StringComparison.Ordinal) ? FakeSshSession.Exit(3) : FakeSshSession.Ok());
            Assert.Equal(DeployerErrorCode.StepFailed, (await Assert.ThrowsAsync<DeployerException>(() => Service(noEnv).CaptureAsync(null, CancellationToken.None))).Code);

            // Two folders, the failed copy, then the half-made run folder is removed again.
            Assert.Equal(4, noEnv.Commands.Count);
            Assert.Equal("rm", noEnv.Commands.Last().Program);
            Assert.Equal(new[] { "-rf", Folder }, noEnv.Commands.Last().Args);

            var noCompose = new FakeSshSession(c => c.Program == "sh" && From(c).EndsWith("docker-compose.yml", StringComparison.Ordinal) ? FakeSshSession.Exit(3) : FakeSshSession.Ok());
            await Assert.ThrowsAsync<DeployerException>(() => Service(noCompose).CaptureAsync(null, CancellationToken.None));
        }

        [Fact]
        public async Task Restore_never_touches_role_mapping_unless_this_run_wrote_it()
        {
            // Default / roleMappingWrittenThisRun = false: role-mapping.json is neither restored nor deleted.
            var untouched = new FakeSshSession(_ => FakeSshSession.Ok());
            await Service(untouched).RestoreConfigAsync(new DeploySnapshot("20261129T130000Z", null, true, true), roleMappingWrittenThisRun: false, CancellationToken.None);
            Assert.DoesNotContain(untouched.Commands, c => c.Args.Any(a => a.Contains("role-mapping.json")));

            var untouchedNoPrior = new FakeSshSession(_ => FakeSshSession.Ok());
            await Service(untouchedNoPrior).RestoreConfigAsync(new DeploySnapshot("20261129T130000Z", null, false, true), CancellationToken.None);
            Assert.DoesNotContain(untouchedNoPrior.Commands, c => c.Args.Any(a => a.Contains("role-mapping.json")));

            // roleMappingWrittenThisRun = true with HadRoleMapping = false: deletes role-mapping.json that this run added.
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            await Service(ssh).RestoreConfigAsync(new DeploySnapshot("20261129T130000Z", null, false, true), roleMappingWrittenThisRun: true, CancellationToken.None);
            RemoteCommand envCopy = ssh.Commands.First(c => c.Program == "sh" && c.Args.Count == 8);
            Assert.Equal(Folder + "/.env>" + Home + "/.env", From(envCopy) + ">" + To(envCopy));
            Assert.Equal("0600", envCopy.Args[3]);
            RemoteCommand last = ssh.Commands.Last();
            Assert.Equal("rm", last.Program);
            Assert.Equal(new[] { "-f", Home + "/data/role-mapping.json" }, last.Args);

            // roleMappingWrittenThisRun = true with HadRoleMapping = true: puts saved role-mapping.json back.
            var keep = new FakeSshSession(_ => FakeSshSession.Ok());
            await Service(keep).RestoreConfigAsync(new DeploySnapshot("20261129T130000Z", null, true, true), roleMappingWrittenThisRun: true, CancellationToken.None);
            RemoteCommand role = keep.Commands.Last();
            Assert.Equal(Folder + "/role-mapping.json>" + Home + "/data/role-mapping.json", From(role) + ">" + To(role));
            Assert.Equal("0640", role.Args[3]);
        }

        [Fact]
        public async Task Restore_refuses_incomplete_snapshot_or_missing_completion_marker()
        {
            var incomplete = new DeploySnapshot("20261129T130000Z", null, true, true, isComplete: false);
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            await Assert.ThrowsAsync<DeployerException>(() => Service(ssh).RestoreConfigAsync(incomplete, false, CancellationToken.None));
            Assert.Empty(ssh.Commands);

            var noMarker = new FakeSshSession(c => c.Program == "sh" && c.Args.Count > 3 && c.Args[3].EndsWith("snapshot.complete", StringComparison.Ordinal)
                ? FakeSshSession.Exit(3) : FakeSshSession.Ok());
            await Assert.ThrowsAsync<DeployerException>(() => Service(noMarker).RestoreConfigAsync(new DeploySnapshot("20261129T130000Z", null, true, true), false, CancellationToken.None));
            Assert.Single(noMarker.Commands);
        }

        [Fact]
        public async Task A_production_overlay_that_the_snapshot_did_not_have_is_removed_on_restore()
        {
            var ssh = new FakeSshSession(c => c.Program == "sh" && c.Args.Count == 8 && From(c).EndsWith("docker-compose.production.yml", StringComparison.Ordinal) ? FakeSshSession.Exit(3) : FakeSshSession.Ok());
            await Service(ssh).RestoreConfigAsync(new DeploySnapshot("20261129T130000Z", null, true, true), roleMappingWrittenThisRun: false, CancellationToken.None);
            RemoteCommand rm = ssh.Commands.Single(c => c.Program == "rm");
            Assert.Equal(new[] { "-f", Home + "/docker-compose.production.yml" }, rm.Args);
        }

        [Fact]
        public async Task Restore_fails_loudly_when_the_saved_files_are_missing()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Exit(3));
            await Assert.ThrowsAsync<DeployerException>(() => Service(ssh).RestoreConfigAsync(new DeploySnapshot("20261129T130000Z", null, true, true), CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentNullException>(() => Service(ssh).RestoreConfigAsync(null!, CancellationToken.None));
        }

        [Fact]
        public async Task The_release_manifest_comes_back_from_the_snapshot_or_is_removed_and_both_can_repeat()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            SnapshotService s = Service(ssh);
            await s.RestoreReleaseManifestAsync(new DeploySnapshot("20261129T130000Z", null, true, true), CancellationToken.None);
            Assert.Equal(Folder + "/release-manifest.json>" + Home + "/updates/release-manifest.json", From(ssh.Commands[0]) + ">" + To(ssh.Commands[0]));
            Assert.Equal("0644", ssh.Commands[0].Args[3]);

            await s.RestoreReleaseManifestAsync(new DeploySnapshot("20261129T130000Z", null, true, false), CancellationToken.None);
            await s.RestoreReleaseManifestAsync(null, CancellationToken.None);
            await s.RestoreReleaseManifestAsync(null, CancellationToken.None);
            Assert.Equal(new[] { "sh", "rm", "rm", "rm" }, ssh.Commands.Select(c => c.Program).ToArray());
            Assert.Equal(new[] { "-f", Home + "/updates/release-manifest.json" }, ssh.Commands[1].Args);

            var gone = new FakeSshSession(_ => FakeSshSession.Exit(3));
            await Assert.ThrowsAsync<DeployerException>(() => Service(gone).RestoreReleaseManifestAsync(new DeploySnapshot("20261129T130000Z", null, true, true), CancellationToken.None));
        }
    }
}
