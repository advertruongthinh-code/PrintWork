using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Nas;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    public sealed class SnapshotServiceTests
    {
        private const string Folder = StatefulNas.State + "/20261129T130000Z";
        private const string Marker = Folder + "/snapshot.complete";
        private const string Manifest = StatefulNas.Home + "/updates/release-manifest.json";
        private static readonly DateTime Now = new DateTime(2026, 11, 29, 13, 0, 0, DateTimeKind.Utc);

        private static SnapshotService Service(ISshSession ssh)
        {
            var layout = new NasLayout(StatefulNas.Home, "/volume1");
            return new SnapshotService(new NasShell(ssh, layout, new RemoteCapabilities()), layout, 1026, 100, () => Now);
        }

        private static Task<DeploySnapshot> Capture(StatefulNas nas) =>
            Service(nas).CaptureAsync("backup.sqlite", true, StatefulNas.DeploymentId, 7, "1.0.0", true, true, null, CancellationToken.None);

        [Fact]
        public async Task Capture_copies_the_config_for_root_only_and_writes_a_marker_with_every_hash_last()
        {
            var nas = new StatefulNas();
            DeploySnapshot snap = await Capture(nas);

            Assert.Equal("20261129T130000Z", snap.FolderName);
            Assert.Equal("backup.sqlite", snap.BackupFileName);
            Assert.True(snap.IsComplete && snap.HadRoleMapping && snap.HadReleaseManifest && snap.InitiallyRunning);
            Assert.Equal((StatefulNas.DeploymentId, 7, "1.0.0"), (snap.DeploymentId, snap.SourceSchemaVersion, snap.PreviousVersion));
            Assert.Equal(SnapshotService.ComputeRevision(StatefulNas.DefaultMapping), snap.RoleMappingRevision);
            Assert.Equal(RoleMappingFile.Parse(StatefulNas.DefaultMapping).CanonicalHash(), snap.RoleMappingHash);
            Assert.Equal(3, snap.RoleMappingEntries);

            Assert.All(nas.Nodes.Where(n => n.Key.StartsWith(StatefulNas.State, StringComparison.Ordinal)), n => Assert.Equal((0, n.Value.IsFolder ? "0700" : "0600"), (n.Value.Uid, n.Value.Mode)));
            Assert.Equal(StatefulNas.Sha(nas.Nodes[StatefulNas.Env].Bytes) + "  .env", nas.Text(Marker)!.Split('\n')[0]);
            Assert.Equal(5, nas.Text(Marker)!.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).Length);
            Assert.Equal(Marker, nas.Commands.Last().Args[3]);
            Assert.All(nas.Commands, c => Assert.True(c.Elevate));

            // Nothing secret passes through this PC: only the marker itself is sent.
            Assert.Single(nas.Commands, c => c.Stdin is not null);
        }

        [Fact]
        public async Task Capture_without_an_env_or_compose_file_stops_and_leaves_no_folder_behind()
        {
            foreach (string missing in new[] { StatefulNas.Env, StatefulNas.Compose })
            {
                var nas = new StatefulNas();
                nas.Nodes.Remove(missing);
                Assert.Equal(DeployerErrorCode.StepFailed, (await Assert.ThrowsAsync<DeployerException>(() => Capture(nas))).Code);
                Assert.DoesNotContain(nas.Nodes.Keys, k => k.StartsWith(Folder, StringComparison.Ordinal));
            }
        }

        [Fact]
        public async Task A_run_folder_that_already_exists_is_refused()
        {
            var nas = new StatefulNas();
            nas.Nodes[Folder] = new StatefulNas.Node { IsFolder = true, Uid = 1026, Mode = "0777" };
            await Assert.ThrowsAsync<DeployerException>(() => Capture(nas));
            Assert.Equal(1026, nas.Nodes[Folder].Uid);
        }

        [Fact]
        public async Task Restore_puts_env_and_compose_back_for_the_service_account_and_leaves_the_role_mapping_alone()
        {
            var nas = new StatefulNas();
            DeploySnapshot snap = await Capture(nas);
            nas.Put(StatefulNas.Env, "new", "0644", 0);
            nas.Put(StatefulNas.Compose, "new", "0600", 0);
            nas.Put(StatefulNas.Mapping, "saved by a manager", "0640");
            await Service(nas).RestoreConfigAsync(snap, CancellationToken.None);
            await Service(nas).RestoreConfigAsync(snap, CancellationToken.None);

            Assert.StartsWith("APP_VERSION=1.0.0", nas.Text(StatefulNas.Env), StringComparison.Ordinal);
            Assert.Equal((1026, "0600"), (nas.Nodes[StatefulNas.Env].Uid, nas.Nodes[StatefulNas.Env].Mode));
            Assert.Equal(("old compose", 1026, "0644"), (nas.Text(StatefulNas.Compose), nas.Nodes[StatefulNas.Compose].Uid, nas.Nodes[StatefulNas.Compose].Mode));
            Assert.Equal("saved by a manager", nas.Text(StatefulNas.Mapping));
        }

        [Fact]
        public async Task Restore_puts_back_or_removes_a_role_mapping_only_when_this_run_wrote_it()
        {
            var had = new StatefulNas();
            DeploySnapshot snap = await Capture(had);
            had.Put(StatefulNas.Mapping, "written by this run");
            await Service(had).RestoreConfigAsync(snap, roleMappingWrittenThisRun: true, CancellationToken.None);
            Assert.Equal((StatefulNas.DefaultMapping, "0640"), (had.Text(StatefulNas.Mapping), had.Nodes[StatefulNas.Mapping].Mode));

            var none = new StatefulNas();
            none.Nodes.Remove(StatefulNas.Mapping);
            DeploySnapshot without = await Capture(none);
            Assert.False(without.HadRoleMapping);
            none.Put(StatefulNas.Mapping, "written by this run");
            await Service(none).RestoreConfigAsync(without, roleMappingWrittenThisRun: true, CancellationToken.None);
            Assert.Null(none.Text(StatefulNas.Mapping));
        }

        [Fact]
        public async Task A_production_overlay_that_the_snapshot_did_not_have_is_removed_on_restore()
        {
            var nas = new StatefulNas();
            nas.Nodes.Remove(StatefulNas.Production);
            DeploySnapshot snap = await Capture(nas);
            nas.Put(StatefulNas.Production, "added by this run");
            await Service(nas).RestoreConfigAsync(snap, CancellationToken.None);
            Assert.Null(nas.Text(StatefulNas.Production));
        }

        [Theory]
        [InlineData("/.env", "tampered")]
        [InlineData("/docker-compose.yml", "tampered")]
        [InlineData("/release-manifest.json", null)]
        [InlineData("/snapshot.complete", null)]
        [InlineData("/snapshot.complete", "")]
        [InlineData("/snapshot.complete", "garbage")]
        [InlineData("/snapshot.complete", "0000000000000000000000000000000000000000000000000000000000000000  ../../etc/shadow\n")]
        public async Task A_snapshot_that_is_not_exactly_what_p3_saved_restores_nothing(string file, string? content)
        {
            var nas = new StatefulNas();
            DeploySnapshot snap = await Capture(nas);
            nas.Put(StatefulNas.Env, "new");
            nas.Put(StatefulNas.Compose, "new");
            if (content is null)
            {
                nas.Nodes.Remove(Folder + file);
            }
            else
            {
                nas.Put(Folder + file, content, "0600", 0);
            }

            string before = nas.Fingerprint();
            await Assert.ThrowsAsync<DeployerException>(() => Service(nas).RestoreConfigAsync(snap, CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => Service(nas).RestoreReleaseManifestAsync(snap, CancellationToken.None));
            Assert.Equal(before, nas.Fingerprint());
        }

        [Fact]
        public async Task Restore_refuses_an_incomplete_snapshot_without_asking_the_nas()
        {
            var nas = new StatefulNas();
            await Assert.ThrowsAsync<DeployerException>(() => Service(nas).RestoreConfigAsync(new DeploySnapshot("20261129T130000Z", null, true, true, isComplete: false), CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentNullException>(() => Service(nas).RestoreConfigAsync(null!, CancellationToken.None));
            Assert.Empty(nas.Commands);
        }

        [Fact]
        public async Task The_release_manifest_comes_back_from_the_snapshot_or_is_removed_and_both_can_repeat()
        {
            var nas = new StatefulNas();
            string old = nas.Text(Manifest)!;
            DeploySnapshot snap = await Capture(nas);
            nas.Put(Manifest, "new");
            await Service(nas).RestoreReleaseManifestAsync(snap, CancellationToken.None);
            await Service(nas).RestoreReleaseManifestAsync(snap, CancellationToken.None);
            Assert.Equal((old, "0644"), (nas.Text(Manifest), nas.Nodes[Manifest].Mode));

            await Service(nas).RestoreReleaseManifestAsync(null, CancellationToken.None);
            await Service(nas).RestoreReleaseManifestAsync(null, CancellationToken.None);
            Assert.Null(nas.Text(Manifest));
        }

        [Fact]
        public async Task Rights_are_compared_with_the_mapping_of_p3()
        {
            var nas = new StatefulNas();
            DeploySnapshot snap = await Capture(nas);
            Assert.Empty((await Service(nas).CompareRightsAsync(snap.FolderName, CancellationToken.None)).Differences);

            nas.SaveMappingOnTheServer(StatefulNas.DefaultMapping.Replace("\"operator\"", "\"manager\""));
            RightsComparison rights = await Service(nas).CompareRightsAsync(snap.FolderName, CancellationToken.None);
            Assert.Equal(RoleMappingFile.Parse(nas.LoadedMapping!).CanonicalHash(), rights.CurrentHash);
            RoleMappingDifference d = Assert.Single(rights.Differences);
            Assert.Equal(("Production Dept.", PrintWorkRole.Operator, PrintWorkRole.Manager), (d.Name, d.Before, d.Now));

            nas.Nodes.Remove(StatefulNas.Mapping);
            await Assert.ThrowsAsync<DeployerException>(() => Service(nas).CompareRightsAsync(snap.FolderName, CancellationToken.None));
        }
    }
}
