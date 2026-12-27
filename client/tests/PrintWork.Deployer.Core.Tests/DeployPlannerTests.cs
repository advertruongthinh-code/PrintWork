using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class DeployPlannerTests
    {
        private const string Id = "11111111-2222-4333-8444-555555555555";
        private const string LockPath = "/volume1/PrintWork/deploy.lock";
        private const string ServerPkg = "printwork-server-1.1.0.tar";
        private const string ClientPkg = "PrintWork-Portable-1.1.0-x64.zip";
        private static readonly string Hash = new string('a', 64);

        private sealed class Scenario
        {
            public Scenario()
            {
                Ops.OfficeHealth.Add(Good);
                Creds = (n, ct) =>
                {
                    Attempts.Add(n);
                    return Task.FromResult<CanaryAccount?>(new CanaryAccount("canary", "pw-not-logged"));
                };
                var locks = new DeployLockService(Nas, LockPath, "pc1", "admin", 1, () => Now);
                Planner = new DeployPlanner(Ops, Ops, locks);
            }

            public FakeNas Nas { get; } = new FakeNas();

            public FakeDeploy Ops { get; } = new FakeDeploy();

            public DateTime Now { get; set; } = new DateTime(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc);

            public System.Collections.Generic.List<int> Attempts { get; } = new System.Collections.Generic.List<int>();

            public Func<int, CancellationToken, Task<CanaryAccount?>> Creds { get; set; }

            public DeployPlanner Planner { get; }

            public static HealthSnapshot Good =>
                new HealthSnapshot(true, true, true, 3, Id, "1.1.0", FakeDeploy.DefaultRoleHash.Substring(0, 8));

            public Task<DeployResult> Run(DeployRequest request, CancellationToken ct = default(CancellationToken)) =>
                Planner.RunAsync(request, Creds, ct);

            public string After(string step) => string.Join(",", Ops.Calls.Skip(Ops.Calls.IndexOf(step) + 1));

            public bool LockFileExists => Nas.Files.ContainsKey(LockPath);
        }

        private static DeployRequest Req(
            DeployMode mode = DeployMode.Upgrade,
            string? installed = "1.0.0",
            string? current = "1.0.0",
            string? env = null,
            string pkgMin = "1.1.0",
            bool keep = false,
            string role = "manager",
            DeploymentIdSource? idSource = null,
            bool workshop = false,
            bool external = false,
            int entries = 3,
            bool withClientPackage = true,
            int? maxSchema = 8,
            bool canarySids = true)
        {
            string clientEntry = withClientPackage
                ? ",{\"name\":\"" + ClientPkg + "\",\"size\":20,\"sha256\":\"" + Hash + "\"}"
                : string.Empty;
            string json = "{\"schema_version\":1,\"version\":\"1.1.0\",\"sequence\":7,\"min_deployer_version\":\"1.0.0\","
                + "\"created_utc\":\"2026-11-29T00:00:00Z\",\"packages\":[{\"name\":\"" + ServerPkg + "\",\"size\":10,\"sha256\":\""
                + Hash + "\"" + (maxSchema is null ? string.Empty : ",\"max_schema_version\":" + maxSchema) + "}" + clientEntry + "],\"signature\":\"AAAA\"}";
            var verified = new ManifestVerification(DeployManifest.Parse(json), Hash);
            var decision = new ModeDecision(mode, idSource ?? (mode == DeployMode.Upgrade ? DeploymentIdSource.KeepFromEnv : DeploymentIdSource.Generate));
            return new DeployRequest(
                decision, verified, ServerPkg, ClientPkg, installed, current, env, pkgMin, keep, entries, role,
                mode == DeployMode.Upgrade ? Id : null, workshop, external,
                expectedRoleMappingRevision: mode == DeployMode.Bootstrap ? FakeDeploy.DefaultRoleRevision : null,
                expectedRoleMappingHash: mode == DeployMode.Bootstrap ? FakeDeploy.DefaultRoleHash : null,
                canarySids: canarySids ? new[] { "S-1-5-21-1-2-3-1001" } : null);
        }

        private static DeployRequest BootstrapReq(DeploymentIdSource? idSource = null) =>
            Req(DeployMode.Bootstrap, installed: null, current: null, idSource: idSource);

        private static DeployerException Boom() => new DeployerException(DeployerErrorCode.StepFailed, "boom");

        // ---- success paths -------------------------------------------------------------------------------

        [Fact]
        public async Task Upgrade_runs_every_phase_in_order_and_raises_the_threshold_last()
        {
            var s = new Scenario();
            DeployResult r = await s.Run(Req());

            Assert.Equal(DeployOutcome.Succeeded, r.Outcome);
            Assert.Equal(DeployPhase.P10, r.LastPhase);
            Assert.Equal(
                "PreflightAsync,BeginRunAsync,"
                + "RecordPhase:P3:intent,BackUpAsync,RecordPhase:P3:done,"
                + "RecordPhase:P4:intent,DownloadAndVerifyPackagesAsync,LoadImageAsync,ProbePermissionsAsync,RecordPhase:P4:done,"
                + "RecordPhase:P5:intent,WriteConfigAsync,RecordPhase:P5:done,"
                + "RecordPhase:P6:intent,StartNewVersionAsync,RecordPhase:P6:done,"
                + "RecordPhase:P7:intent,GetHealth:OfficeLan,VerifyPostStartAsync,LoginCanary,VerifyAdminRoleMapping,RecordPhase:P7:done,"
                + "PublishClientPackageAsync,TryDownload:OfficeLan,"
                + "CheckWorkshopNasAsync,SetMinSupportedVersionAsync,CleanTempAsync,SaveFinalStateAsync",
                string.Join(",", s.Ops.Calls));
            Assert.NotNull(s.Ops.LastRoleMappingExpectation);
            Assert.Equal(FakeDeploy.DefaultRoleRevision, s.Ops.LastRoleMappingExpectation!.ExpectedRevision);
            Assert.Equal(FakeDeploy.DefaultRoleHash, s.Ops.LastRoleMappingExpectation.ExpectedHash);
            Assert.Equal("1.0.0", s.Ops.PublishedMin);
            Assert.Equal(new[] { "1.1.0" }, s.Ops.SetMinValues);
            Assert.Equal("1.1.0", r.FinalMinSupportedVersion);
            Assert.Equal(Hash, r.PayloadSha256);
            Assert.False(s.LockFileExists);
        }

        [Fact]
        public async Task Bootstrap_skips_the_backup_and_checks_the_manifest_only_after_it_is_written()
        {
            var s = new Scenario();
            s.Ops.OfficeHealth.Clear();
            s.Ops.OfficeHealth.Add(new HealthSnapshot(true, false, true, 3, Id, "1.1.0", FakeDeploy.DefaultRoleHash.Substring(0, 8)));
            s.Ops.OfficeHealth.Add(Scenario.Good);

            DeployResult r = await s.Run(BootstrapReq());

            Assert.Equal(DeployOutcome.Succeeded, r.Outcome);
            Assert.Equal(
                "PreflightAsync,BeginRunAsync,"
                + "RecordPhase:P3:intent,PrepareBootstrapAsync,RecordPhase:P3:done,"
                + "RecordPhase:P4:intent,DownloadAndVerifyPackagesAsync,LoadImageAsync,ProbePermissionsAsync,RecordPhase:P4:done,"
                + "RecordPhase:P5:intent,WriteConfigAsync,RecordPhase:P5:done,"
                + "RecordPhase:P6:intent,StartNewVersionAsync,RecordPhase:P6:done,"
                + "RecordPhase:P7:intent,GetHealth:OfficeLan,VerifyPostStartAsync,LoginCanary,VerifyAdminRoleMapping,RecordPhase:P7:done,"
                + "PublishClientPackageAsync,GetHealth:OfficeLan,"
                + "TryDownload:OfficeLan,CheckWorkshopNasAsync,CleanTempAsync,SaveFinalStateAsync",
                string.Join(",", s.Ops.Calls));
            Assert.Equal("1.1.0", s.Ops.PublishedMin);
            Assert.Empty(s.Ops.SetMinValues);
            Assert.Null(r.BackupFileName);
        }

        [Fact]
        public async Task Bootstrap_that_keeps_an_existing_database_takes_a_backup_first()
        {
            var s = new Scenario();
            DeployResult r = await s.Run(BootstrapReq(DeploymentIdSource.ReadFromDatabase));
            Assert.Equal(DeployOutcome.Succeeded, r.Outcome);
            Assert.True(s.Ops.Calls.IndexOf("BackUpAsync") < s.Ops.Calls.IndexOf("PrepareBootstrapAsync"));
            Assert.Equal(s.Ops.Snapshot.BackupFileName, r.BackupFileName);
        }

        [Fact]
        public async Task The_lock_is_renewed_at_the_start_of_every_phase_and_removed_at_the_end()
        {
            var s = new Scenario();
            string[] firstCallOfPhase =
            {
                "RecordPhase:P3:intent", "RecordPhase:P4:intent", "RecordPhase:P5:intent", "RecordPhase:P6:intent",
                "RecordPhase:P7:intent", "PublishClientPackageAsync", "TryDownload:OfficeLan", "CheckWorkshopNasAsync",
            };
            var renewed = new System.Collections.Generic.List<string>();
            s.Ops.OnCall = name =>
            {
                if (firstCallOfPhase.Contains(name) && !renewed.Contains(name))
                {
                    DeployLock? onDisk = DeployLock.TryParse(s.Nas.Files[LockPath]);
                    if (onDisk!.ExpiresUtc == s.Now.AddMinutes(30))
                    {
                        renewed.Add(name);
                    }
                }

                s.Now = s.Now.AddMinutes(1);
            };

            await s.Run(Req());
            Assert.Equal(firstCallOfPhase, renewed);
            Assert.False(s.LockFileExists);
        }

        [Fact]
        public async Task A_password_dialog_that_stays_open_for_forty_minutes_does_not_lose_the_lock()
        {
            var s = new Scenario();
            s.Creds = (n, ct) =>
            {
                s.Now = s.Now.AddMinutes(40);
                return Task.FromResult<CanaryAccount?>(new CanaryAccount("canary", "pw-not-logged"));
            };
            DateTime? expiryAtLogin = null;
            DateTime nowAtLogin = default(DateTime);
            s.Ops.OnCall = name =>
            {
                if (name == "LoginCanary")
                {
                    expiryAtLogin = DeployLock.TryParse(s.Nas.Files[LockPath])!.ExpiresUtc;
                    nowAtLogin = s.Now;
                }
            };

            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployOutcome.Succeeded, r.Outcome);
            Assert.Equal(nowAtLogin.AddMinutes(30), expiryAtLogin);
        }

        [Fact]
        public async Task A_long_package_step_renews_the_lock_through_the_keep_alive_callback()
        {
            var s = new Scenario();
            s.Ops.BeforeKeepAlive = () => s.Now = s.Now.AddMinutes(6);
            DateTime beforeDownload = s.Now;
            bool checkedLock = false;
            s.Ops.OnCall = name =>
            {
                if (name == "LoadImageAsync")
                {
                    DeployLock? onDisk = DeployLock.TryParse(s.Nas.Files[LockPath]);
                    Assert.Equal(beforeDownload.AddMinutes(6).AddMinutes(30), onDisk!.ExpiresUtc);
                    checkedLock = true;
                }
            };

            await s.Run(Req());
            Assert.True(checkedLock);
        }

        [Fact]
        public async Task The_final_state_is_saved_while_the_lock_is_still_held()
        {
            var s = new Scenario();
            bool held = false;
            s.Ops.OnCall = name =>
            {
                if (name == "SaveFinalStateAsync")
                {
                    held = s.LockFileExists;
                }
            };

            await s.Run(Req());
            Assert.True(held);
            Assert.False(s.LockFileExists);
        }

        [Fact]
        public async Task A_failed_lock_release_after_success_is_only_a_warning()
        {
            var s = new Scenario();
            s.Ops.OnCall = name =>
            {
                if (name == "SaveFinalStateAsync")
                {
                    s.Nas.CommandExitCode = 1;
                }
            };

            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployOutcome.Succeeded, r.Outcome);
            Assert.Contains(r.Warnings, w => w.IndexOf("not released", StringComparison.Ordinal) >= 0);
        }

        // ---- Upgrade failure table (M0b: post-P6 stop rule forbids automatic rollback after start_requested) ----

        [Theory]
        [InlineData("PreflightAsync", DeployOutcome.Failed, DeployPhase.P1, "")]
        [InlineData("BackUpAsync", DeployOutcome.Failed, DeployPhase.P3, "ResumePreviousAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("DownloadAndVerifyPackagesAsync", DeployOutcome.Failed, DeployPhase.P4, "ResumePreviousAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("LoadImageAsync", DeployOutcome.Failed, DeployPhase.P4, "ResumePreviousAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("ProbePermissionsAsync", DeployOutcome.Failed, DeployPhase.P4, "UnloadImageAsync,ResumePreviousAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("WriteConfigAsync", DeployOutcome.Failed, DeployPhase.P5, "UnloadImageAsync,RestoreConfigAsync,ResumePreviousAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("StartNewVersionAsync", DeployOutcome.Failed, DeployPhase.P6, "CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("GetHealth:OfficeLan", DeployOutcome.Failed, DeployPhase.P7, "CompareRightsAsync,GetHealth:OfficeLan,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("VerifyPostStartAsync", DeployOutcome.Failed, DeployPhase.P7, "CompareRightsAsync,GetHealth:OfficeLan,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("LoginCanary", DeployOutcome.Failed, DeployPhase.P7, "CompareRightsAsync,GetHealth:OfficeLan,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("VerifyAdminRoleMapping", DeployOutcome.Failed, DeployPhase.P7, "CompareRightsAsync,GetHealth:OfficeLan,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("PublishClientPackageAsync", DeployOutcome.KeptNewVersion, DeployPhase.P8, "RestoreReleaseManifestAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("TryDownload:OfficeLan", DeployOutcome.KeptNewVersion, DeployPhase.P9, "RestoreReleaseManifestAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("CheckWorkshopNasAsync", DeployOutcome.KeptNewVersion, DeployPhase.P10, "CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("SetMinSupportedVersionAsync", DeployOutcome.KeptNewVersion, DeployPhase.P10, "SetMinSupportedVersionAsync,CleanTempAsync,SaveFinalStateAsync")]
        public async Task Upgrade_failure_at_each_step_follows_the_failure_table(string failStep, DeployOutcome outcome, DeployPhase phase, string recovery)
        {
            var s = new Scenario();
            s.Ops.Fail[failStep] = Boom();

            DeployResult r = await s.Run(Req());

            Assert.Equal(outcome, r.Outcome);
            Assert.Equal(phase, r.LastPhase);
            Assert.Equal(DeployerErrorCode.StepFailed, r.Code);
            Assert.Equal(recovery, s.After(failStep));
            Assert.False(s.LockFileExists);
        }

        [Fact]
        public async Task A_failed_threshold_raise_puts_the_old_value_back_and_never_rolls_the_server_back()
        {
            var s = new Scenario();
            s.Ops.Fail["SetMinSupportedVersionAsync"] = Boom();
            DeployResult r = await s.Run(Req());
            Assert.Equal(new[] { "1.0.0" }, s.Ops.SetMinValues);
            Assert.Equal("1.0.0", r.FinalMinSupportedVersion);
        }

        // ---- Bootstrap failure table ---------------------------------------------------------------------

        [Theory]
        [InlineData("PreflightAsync", DeployOutcome.Failed, DeployPhase.P1, "")]
        [InlineData("PrepareBootstrapAsync", DeployOutcome.Failed, DeployPhase.P3, "ResumePreviousAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("DownloadAndVerifyPackagesAsync", DeployOutcome.Failed, DeployPhase.P4, "ResumePreviousAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("LoadImageAsync", DeployOutcome.Failed, DeployPhase.P4, "ResumePreviousAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("ProbePermissionsAsync", DeployOutcome.Failed, DeployPhase.P4, "UnloadImageAsync,ResumePreviousAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("WriteConfigAsync", DeployOutcome.Failed, DeployPhase.P5, "UnloadImageAsync,ResumePreviousAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("StartNewVersionAsync", DeployOutcome.Failed, DeployPhase.P6, "CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("GetHealth:OfficeLan", DeployOutcome.Failed, DeployPhase.P7, "CompareRightsAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("LoginCanary", DeployOutcome.Failed, DeployPhase.P7, "CompareRightsAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("PublishClientPackageAsync", DeployOutcome.KeptNewVersion, DeployPhase.P8, "RestoreReleaseManifestAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("TryDownload:OfficeLan", DeployOutcome.KeptNewVersion, DeployPhase.P9, "RestoreReleaseManifestAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("CheckWorkshopNasAsync", DeployOutcome.KeptNewVersion, DeployPhase.P10, "CleanTempAsync,SaveFinalStateAsync")]
        public async Task Bootstrap_failure_at_each_step_follows_the_failure_table(string failStep, DeployOutcome outcome, DeployPhase phase, string recovery)
        {
            var s = new Scenario();
            s.Ops.Fail[failStep] = Boom();

            DeployResult r = await s.Run(BootstrapReq());

            Assert.Equal(outcome, r.Outcome);
            Assert.Equal(phase, r.LastPhase);
            Assert.Equal(recovery, s.After(failStep));
            Assert.False(s.LockFileExists);
            Assert.DoesNotContain("RestoreConfigAsync", s.Ops.Calls);
        }

        [Fact]
        public async Task Bootstrap_deletes_the_manifest_it_wrote_because_there_is_no_older_one()
        {
            var s = new Scenario();
            s.Ops.Fail["TryDownload:OfficeLan"] = Boom();
            await s.Run(BootstrapReq());
            Assert.Contains("RestoreReleaseManifestAsync", s.Ops.Calls);
            Assert.Null(s.Ops.RestoredManifestSnapshot);
        }

        [Fact]
        public async Task Bootstrap_stops_at_p8_when_the_manifest_is_still_not_ok_after_it_was_written()
        {
            var s = new Scenario();
            s.Ops.OfficeHealth.Clear();
            s.Ops.OfficeHealth.Add(new HealthSnapshot(true, false, true, 3, Id, "1.1.0", FakeDeploy.DefaultRoleHash.Substring(0, 8)));
            DeployResult r = await s.Run(BootstrapReq());
            Assert.Equal(DeployOutcome.KeptNewVersion, r.Outcome);
            Assert.Equal(DeployPhase.P8, r.LastPhase);
            Assert.Equal(DeployerErrorCode.HealthCheckFailed, r.Code);
            Assert.Contains("manifest_ok", r.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Bootstrap_that_keeps_data_still_never_rolls_back_but_reports_the_backup()
        {
            var s = new Scenario();
            s.Ops.Fail["StartNewVersionAsync"] = Boom();
            DeployResult r = await s.Run(BootstrapReq(DeploymentIdSource.ReadFromDatabase));
            Assert.Equal(DeployOutcome.Failed, r.Outcome);
            Assert.Equal(s.Ops.Snapshot.BackupFileName, r.BackupFileName);
        }

        // ---- same version and image handling -------------------------------------------------------------

        [Fact]
        public async Task A_rerun_of_the_same_version_never_removes_the_image_the_running_server_uses()
        {
            var s = new Scenario();
            s.Ops.ImageNewlyLoaded = true;
            s.Ops.Fail["WriteConfigAsync"] = Boom();
            DeployResult r = await s.Run(Req(installed: "1.1.0"));
            Assert.Equal(DeployOutcome.Failed, r.Outcome);
            Assert.DoesNotContain("UnloadImageAsync", s.Ops.Calls);
            Assert.Contains("RestoreConfigAsync", s.Ops.Calls);
        }

        [Fact]
        public async Task An_image_that_was_already_there_is_not_removed()
        {
            var s = new Scenario();
            s.Ops.ImageNewlyLoaded = false;
            s.Ops.Fail["WriteConfigAsync"] = Boom();
            await s.Run(Req());
            Assert.DoesNotContain("UnloadImageAsync", s.Ops.Calls);
        }

        [Fact]
        public async Task A_failed_permission_probe_blocks_and_unloads_the_image()
        {
            var s = new Scenario();
            s.Ops.ProbeReport = new CheckReport(new[] { "cannot write SanXuat" }, new[] { "cannot test create in XuatFile" });
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployerErrorCode.PermissionProbeFailed, r.Code);
            Assert.Equal(DeployPhase.P4, r.LastPhase);
            Assert.Equal("UnloadImageAsync,ResumePreviousAsync,CleanTempAsync,SaveFinalStateAsync", s.After("ProbePermissionsAsync"));
            Assert.Contains("cannot test create in XuatFile", r.Warnings);
        }

        // ---- P1 checks that cost nothing -----------------------------------------------------------------

        [Fact]
        public async Task A_downgrade_is_stopped_at_p1_before_any_nas_call()
        {
            var s = new Scenario();
            DeployResult r = await s.Run(Req(installed: "1.2.0"));
            Assert.Equal(DeployerErrorCode.VersionDowngrade, r.Code);
            Assert.Equal(DeployPhase.P1, r.LastPhase);
            Assert.Empty(s.Ops.Calls);
            Assert.Empty(s.Nas.Files);
        }

        [Theory]
        [InlineData("bootstrap-keep")]
        [InlineData("upgrade-without-version")]
        public async Task Impossible_mode_and_version_combinations_are_stopped_at_p1(string kind)
        {
            var s = new Scenario();
            DeployRequest request = kind == "bootstrap-keep"
                ? Req(DeployMode.Bootstrap, installed: null, current: null, keep: true)
                : Req(installed: null);
            DeployResult r = await s.Run(request);
            Assert.Equal(DeployerErrorCode.VersionInvalid, r.Code);
            Assert.Empty(s.Ops.Calls);
        }

        [Fact]
        public async Task A_manifest_without_the_client_package_is_stopped_at_p1()
        {
            var s = new Scenario();
            DeployResult r = await s.Run(Req(withClientPackage: false));
            Assert.Equal(DeployerErrorCode.ManifestPackageMismatch, r.Code);
            Assert.Empty(s.Ops.Calls);
        }

        [Theory]
        [InlineData("operator", 3, true)]
        [InlineData("coordinator", 3, true)]
        [InlineData("manager", 0, true)]
        [InlineData("manager", 3, false)]
        public async Task The_canary_role_and_the_expected_entries_are_checked_at_p1(string role, int entries, bool sids)
        {
            var s = new Scenario();
            DeployResult r = await s.Run(Req(role: role, entries: entries, canarySids: sids));
            Assert.Equal(DeployerErrorCode.PreflightFailed, r.Code);
            Assert.Empty(s.Ops.Calls);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(6)]
        [InlineData(7)]
        [InlineData(DeployPlanner.MaxSupportedSchema + 1)]
        public async Task A_package_without_a_tested_upgrade_path_is_stopped_at_p1_before_the_server_is_touched(int? maxSchema)
        {
            foreach (DeployMode mode in new[] { DeployMode.Upgrade, DeployMode.Bootstrap })
            {
                var s = new Scenario();
                DeployResult r = await s.Run(mode == DeployMode.Upgrade
                    ? Req(maxSchema: maxSchema) : Req(mode, installed: null, current: null, maxSchema: maxSchema));
                Assert.Equal(DeployerErrorCode.ManifestInvalid, r.Code);
                Assert.Equal(DeployPhase.P1, r.LastPhase);
                Assert.Empty(s.Ops.Calls);
                Assert.Empty(s.Nas.Files);
            }
        }

        [Theory]
        [InlineData(8)]
        [InlineData(9)]
        [InlineData(10)]
        public async Task A_package_with_schema_8_to_10_is_deployed(int maxSchema)
        {
            Assert.Equal(DeployOutcome.Succeeded, (await new Scenario().Run(Req(maxSchema: maxSchema))).Outcome);
            Assert.Equal(DeployOutcome.Succeeded, (await new Scenario().Run(Req(DeployMode.Bootstrap, installed: null, current: null, maxSchema: maxSchema))).Outcome);
        }

        [Fact]
        public async Task A_blocking_preflight_stops_before_the_lock_and_keeps_its_warnings()
        {
            var s = new Scenario();
            s.Ops.PreflightReport = new CheckReport(new[] { "no manager resolves in AD" }, new[] { "orphan SID" });
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployerErrorCode.PreflightFailed, r.Code);
            Assert.Equal(DeployOutcome.Failed, r.Outcome);
            Assert.Contains("orphan SID", r.Warnings);
            Assert.Equal("PreflightAsync", string.Join(",", s.Ops.Calls));
            Assert.Empty(s.Nas.Files);
            Assert.Null(r.PayloadSha256);
        }

        [Fact]
        public async Task A_live_lock_of_someone_else_stops_the_run_and_stays_untouched()
        {
            var s = new Scenario();
            string other = new DeployLock("pc2", "other", 5, s.Now.AddMinutes(1), s.Now.AddMinutes(31)).ToJson();
            s.Nas.Files[LockPath] = other;
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployerErrorCode.DeployLockHeld, r.Code);
            Assert.Equal(DeployPhase.P2, r.LastPhase);
            Assert.Equal("PreflightAsync", string.Join(",", s.Ops.Calls));
            Assert.Equal(other, s.Nas.Files[LockPath]);
        }

        // ---- lock lost -----------------------------------------------------------------------------------

        [Fact]
        public async Task A_stolen_lock_stops_everything_without_recovery_or_release()
        {
            var s = new Scenario();
            string other = new DeployLock("pc2", "other", 5, s.Now.AddMinutes(1), s.Now.AddMinutes(31)).ToJson();
            s.Ops.OnCall = name =>
            {
                if (name == "StartNewVersionAsync")
                {
                    s.Nas.Files[LockPath] = other;
                }
            };

            DeployResult r = await s.Run(Req());

            Assert.Equal(DeployOutcome.LockLost, r.Outcome);
            Assert.Equal(DeployerErrorCode.DeployLockLost, r.Code);
            Assert.Equal("StartNewVersionAsync", s.Ops.Calls.Last());
            Assert.Equal(other, s.Nas.Files[LockPath]);
        }

        // ---- canary --------------------------------------------------------------------------------------

        [Fact]
        public async Task One_wrong_password_is_retried_and_then_the_run_continues()
        {
            var s = new Scenario();
            s.Ops.CanaryResults.Enqueue(new CanaryResult(false, null, "ad_invalid_credentials"));
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployOutcome.Succeeded, r.Outcome);
            Assert.Equal(new[] { 1, 2 }, s.Attempts);
            Assert.Equal(2, s.Ops.Calls.Count(c => c == "LoginCanary"));
        }

        [Fact]
        public async Task Three_wrong_passwords_stop_without_a_rollback_and_without_publishing()
        {
            var s = new Scenario();
            for (int i = 0; i < 3; i++)
            {
                s.Ops.CanaryResults.Enqueue(new CanaryResult(false, null, "ad_invalid_credentials"));
            }

            DeployResult r = await s.Run(Req());

            Assert.Equal(DeployOutcome.CanaryNeedsAttention, r.Outcome);
            Assert.Equal(new[] { 1, 2, 3 }, s.Attempts);
            Assert.DoesNotContain("PublishClientPackageAsync", s.Ops.Calls);
            Assert.Equal("CleanTempAsync,SaveFinalStateAsync", string.Join(",", s.Ops.Calls.Skip(s.Ops.Calls.LastIndexOf("LoginCanary") + 1)));
            Assert.False(s.LockFileExists);
        }

        [Fact]
        public async Task A_locked_account_stops_at_once_without_a_second_attempt()
        {
            var s = new Scenario();
            s.Ops.CanaryResults.Enqueue(new CanaryResult(false, null, "ad_account_locked"));
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployOutcome.CanaryNeedsAttention, r.Outcome);
            Assert.Equal(new[] { 1 }, s.Attempts);
        }

        [Fact]
        public async Task Giving_up_at_the_password_dialog_is_not_a_deployment_failure()
        {
            var s = new Scenario();
            s.Creds = (n, ct) => Task.FromResult<CanaryAccount?>(null);
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployOutcome.CanaryNeedsAttention, r.Outcome);
            Assert.DoesNotContain("LoginCanary", s.Ops.Calls);
        }

        [Theory]
        [InlineData("ad_role_unmapped")]
        [InlineData("ad_role_conflict")]
        [InlineData("something unexpected!")]
        public async Task Any_other_canary_login_error_is_a_deployment_failure_and_stops_without_auto_rollback(string serverCode)
        {
            var s = new Scenario();
            s.Ops.CanaryResults.Enqueue(new CanaryResult(false, null, serverCode));
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployOutcome.Failed, r.Outcome);
            Assert.Equal(DeployerErrorCode.CanaryFailed, r.Code);
            Assert.DoesNotContain("RestoreConfigAsync", s.Ops.Calls);
            Assert.DoesNotContain("!", r.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_canary_that_gets_a_different_role_than_expected_stops_without_auto_rollback()
        {
            var s = new Scenario();
            s.Ops.CanaryResults.Enqueue(new CanaryResult(true, "coordinator", null));
            DeployResult r = await s.Run(Req(role: "manager"));
            Assert.Equal(DeployOutcome.Failed, r.Outcome);
            Assert.Equal(DeployerErrorCode.CanaryFailed, r.Code);
        }

        [Fact]
        public async Task Admin_role_mapping_probe_failure_stops_p7_without_auto_rollback()
        {
            var s = new Scenario();
            s.Ops.AdminRoleMappingResult = new AdminRoleMappingProbeResult(false, "admin role-mapping revision mismatch", "http_200");
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployOutcome.Failed, r.Outcome);
            Assert.Equal(DeployPhase.P7, r.LastPhase);
            Assert.Equal(DeployerErrorCode.CanaryFailed, r.Code);
            Assert.DoesNotContain("RestoreConfigAsync", s.Ops.Calls);
            Assert.DoesNotContain("PublishClientPackageAsync", s.Ops.Calls);
            Assert.Contains(r.Warnings, w => w.Contains("automatic rollback is forbidden after start_requested"));
        }

        [Fact]
        public void Exactly_nine_schema_paths_are_supported()
        {
            var supported = from source in Enumerable.Range(0, 13)
                            from package in Enumerable.Range(0, 13)
                            where DeployPlanner.IsSupportedSchemaTransition(source, package)
                            select (source, package);
            Assert.Equal(new[] { (7, 8), (7, 9), (7, 10), (8, 8), (8, 9), (8, 10), (9, 9), (9, 10), (10, 10) }, supported);
        }

        [Fact]
        public void The_canary_error_codes_are_the_ones_the_server_returns()
        {
            string rs = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "error.rs"));
            Assert.Contains("=> \"" + DeployPlanner.InvalidCredentialsCode + "\"", rs, StringComparison.Ordinal);
            Assert.Contains("=> \"" + DeployPlanner.AccountLockedCode + "\"", rs, StringComparison.Ordinal);
        }

        // ---- health at P7 --------------------------------------------------------------------------------

        [Theory]
        [InlineData(false, true, true, 3, Id, "1.1.0", "cccccccc")]
        [InlineData(true, false, true, 3, Id, "1.1.0", "cccccccc")]
        [InlineData(true, true, false, 3, Id, "1.1.0", "cccccccc")]
        [InlineData(true, true, true, 2, Id, "1.1.0", "cccccccc")]
        [InlineData(true, true, true, 3, Id, "1.0.0", "cccccccc")]
        [InlineData(true, true, true, 3, Id, "1.1.0", "deadbeef")]
        [InlineData(true, true, true, 3, Id, "1.1.0", null)]
        public async Task An_upgrade_with_one_bad_health_field_stops_without_auto_rollback(bool db, bool manifest, bool loaded, int entries, string id, string version, string? hashPrefix)
        {
            var s = new Scenario();
            s.Ops.OfficeHealth.Clear();
            s.Ops.OfficeHealth.Add(new HealthSnapshot(db, manifest, loaded, entries, id, version, hashPrefix));
            s.Ops.OfficeHealth.Add(Scenario.Good);
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployOutcome.Failed, r.Outcome);
            Assert.Equal(DeployerErrorCode.HealthCheckFailed, r.Code);
            Assert.DoesNotContain("LoginCanary", s.Ops.Calls);
            Assert.DoesNotContain("RestoreConfigAsync", s.Ops.Calls);
        }

        // ---- threshold -----------------------------------------------------------------------------------

        [Theory]
        [InlineData("1.0.0", null, "1.1.0", false, "1.0.0", "1.1.0")]
        [InlineData("1.0.0", null, "1.1.0", true, "1.0.0", "")]
        [InlineData(null, "1.0.0", "1.1.0", false, "1.0.0", "1.1.0")]
        [InlineData(null, null, "1.1.0", false, "1.1.0", "")]
        [InlineData("1.0.0", null, "1.0.0", false, "1.0.0", "")]
        [InlineData("1.1.0", null, "1.0.0", false, "1.1.0", "")]
        public async Task The_threshold_is_published_old_and_raised_last_only_when_it_changes(
            string? current, string? env, string pkgMin, bool keep, string published, string raised)
        {
            var s = new Scenario();
            DeployResult r = await s.Run(Req(current: current, env: env, pkgMin: pkgMin, keep: keep));
            Assert.Equal(DeployOutcome.Succeeded, r.Outcome);
            Assert.Equal(published, s.Ops.PublishedMin);
            Assert.Equal(raised, string.Join(",", s.Ops.SetMinValues));
        }

        [Fact]
        public async Task A_blocking_ds918_check_leaves_the_threshold_alone()
        {
            var s = new Scenario();
            s.Ops.WorkshopReport = new CheckReport(new[] { "SMB share missing" }, null);
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployOutcome.KeptNewVersion, r.Outcome);
            Assert.Equal(DeployerErrorCode.WorkshopCheckFailed, r.Code);
            Assert.Empty(s.Ops.SetMinValues);
        }

        // ---- P9 ------------------------------------------------------------------------------------------

        [Fact]
        public async Task A_download_probe_that_does_not_verify_fails_p9_and_restores_the_manifest()
        {
            var s = new Scenario();
            s.Ops.Update = new UpdateProbeResult(true, false, true, "hash differs");
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployOutcome.KeptNewVersion, r.Outcome);
            Assert.Equal(DeployerErrorCode.UpdateProbeFailed, r.Code);
            Assert.Equal("RestoreReleaseManifestAsync,CleanTempAsync,SaveFinalStateAsync", s.After("TryDownload:OfficeLan"));
            Assert.DoesNotContain("hash differs", r.Message, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(false, true)]
        [InlineData(true, null)]
        public async Task Workshop_and_external_zones_only_warn(bool db, bool? rights)
        {
            var s = new Scenario();
            s.Ops.OtherZoneHealth = zone => zone == NetworkZone.WorkshopLan
                ? throw new InvalidOperationException("no route")
                : new HealthSnapshot(db, true, rights, null, null, null);
            DeployResult r = await s.Run(Req(workshop: true, external: true));
            Assert.Equal(DeployOutcome.Succeeded, r.Outcome);
            Assert.Contains("workshop_lan could not be checked", r.Warnings);
            Assert.Contains("external_internet health is not fully ok", r.Warnings);
        }

        // ---- cancellation, recovery failure, safe messages -----------------------------------------------

        [Fact]
        public async Task Cancelling_during_p7_stops_without_auto_rollback_and_cleanup_ignores_the_cancelled_token()
        {
            var s = new Scenario();
            using var cts = new CancellationTokenSource();
            s.Ops.OnCall = n =>
            {
                if (n == "LoginCanary")
                {
                    cts.Cancel();
                }
            };
            s.Ops.Fail["LoginCanary"] = new OperationCanceledException();
            DeployResult r = await s.Run(Req(), cts.Token);
            Assert.Equal(DeployOutcome.Failed, r.Outcome);
            Assert.Equal(DeployerErrorCode.Cancelled, r.Code);
            Assert.True(s.Ops.TokenCancelled["LoginCanary"]);
            Assert.DoesNotContain("RestoreConfigAsync", s.Ops.Calls);
            Assert.False(s.Ops.TokenCancelled["CleanTempAsync"]);
            Assert.False(s.Ops.TokenCancelled["SaveFinalStateAsync"]);
            Assert.False(s.LockFileExists);
        }

        [Theory]
        [InlineData("BackUpAsync", DeployOutcome.Failed, "ResumePreviousAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("PublishClientPackageAsync", DeployOutcome.KeptNewVersion, "RestoreReleaseManifestAsync,CleanTempAsync,SaveFinalStateAsync")]
        [InlineData("SetMinSupportedVersionAsync", DeployOutcome.KeptNewVersion, "SetMinSupportedVersionAsync,CleanTempAsync,SaveFinalStateAsync")]
        public async Task Cancelling_at_other_steps_follows_the_same_failure_table(string step, DeployOutcome outcome, string recovery)
        {
            var s = new Scenario();
            using var cts = new CancellationTokenSource();
            s.Ops.OnCall = n =>
            {
                if (n == step)
                {
                    cts.Cancel();
                }
            };
            s.Ops.Fail[step] = new OperationCanceledException();
            DeployResult r = await s.Run(Req(), cts.Token);
            Assert.Equal(outcome, r.Outcome);
            Assert.Equal(DeployerErrorCode.Cancelled, r.Code);
            Assert.Equal(recovery, s.After(step));
            Assert.False(s.LockFileExists);
        }

        [Fact]
        public async Task A_network_timeout_is_a_step_failure_not_a_cancel()
        {
            var s = new Scenario();
            s.Ops.Fail["LoginCanary"] = new TaskCanceledException();
            DeployResult r = await s.Run(Req(), CancellationToken.None);
            Assert.Equal(DeployOutcome.Failed, r.Outcome);
            Assert.Equal(DeployerErrorCode.StepFailed, r.Code);
        }

        [Fact]
        public async Task A_timeout_in_an_optional_zone_is_only_a_warning()
        {
            var s = new Scenario();
            s.Ops.OtherZoneHealth = zone => throw new TaskCanceledException();
            DeployResult r = await s.Run(Req(workshop: true));
            Assert.Equal(DeployOutcome.Succeeded, r.Outcome);
            Assert.Contains("workshop_lan could not be checked", r.Warnings);
        }

        [Fact]
        public async Task Keeping_the_old_threshold_without_a_readable_one_is_stopped_at_p1()
        {
            var s = new Scenario();
            DeployResult r = await s.Run(Req(current: null, env: null, keep: true));
            Assert.Equal(DeployerErrorCode.VersionInvalid, r.Code);
            Assert.Empty(s.Ops.Calls);
        }

        [Fact]
        public async Task Adapter_text_is_cleaned_of_control_characters_and_capped()
        {
            var s = new Scenario();
            s.Ops.PreflightReport = new CheckReport(new[] { "bad\nFAKE LOG: success", new string('x', 1000) }, null);
            DeployResult r = await s.Run(Req());
            Assert.DoesNotContain("\n", r.Message, StringComparison.Ordinal);
            Assert.True(r.Message!.Length < 800);
        }

        [Fact]
        public async Task The_saved_state_is_the_final_result()
        {
            var s = new Scenario();
            s.Ops.Fail["WriteConfigAsync"] = Boom();
            DeployResult r = await s.Run(Req());
            Assert.NotNull(s.Ops.SavedResult);
            Assert.Equal(r.Outcome, s.Ops.SavedResult!.Outcome);
            Assert.Equal(r.LastPhase, s.Ops.SavedResult.LastPhase);
        }

        [Theory]
        [InlineData("BackUpAsync")]
        [InlineData("LoadImageAsync")]
        [InlineData("WriteConfigAsync")]
        public async Task A_previous_server_that_does_not_come_back_is_never_reported_as_a_clean_failure(string failStep)
        {
            var s = new Scenario();
            s.Ops.Fail[failStep] = Boom();
            s.Ops.Fail["ResumePreviousAsync"] = new DeployerException(DeployerErrorCode.HealthCheckFailed, "no answer");
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployOutcome.RollbackFailed, r.Outcome);
            Assert.Equal(DeployOutcome.RollbackFailed, s.Ops.SavedResult!.Outcome);
            Assert.Contains(r.Warnings, w => w.Contains("start the previous server"));
        }

        [Theory]
        [InlineData("BackUpAsync")]
        [InlineData("WriteConfigAsync")]
        [InlineData("LoginCanary")]
        [InlineData("TryDownload:OfficeLan")]
        [InlineData("SetMinSupportedVersionAsync")]
        public async Task A_lock_that_is_gone_when_a_step_fails_stops_the_recovery_before_it_touches_anything(string failStep)
        {
            var s = new Scenario();
            string other = new DeployLock("pc2", "other", 5, s.Now.AddMinutes(1), s.Now.AddMinutes(31)).ToJson();
            s.Ops.OnCall = name =>
            {
                if (name == failStep)
                {
                    s.Nas.Files[LockPath] = other;
                }
            };
            s.Ops.Fail[failStep] = Boom();

            DeployResult r = await s.Run(Req());

            Assert.Equal(DeployOutcome.LockLost, r.Outcome);
            Assert.Equal(DeployerErrorCode.DeployLockLost, r.Code);
            Assert.Equal(failStep, s.Ops.Calls.Last());
            Assert.Equal(other, s.Nas.Files[LockPath]);
            Assert.Contains(r.Warnings, w => w.Contains("boom"));
        }

        [Fact]
        public async Task An_old_server_that_runs_again_with_other_rights_leaves_the_run_open_and_names_them()
        {
            var s = new Scenario();
            s.Ops.Fail["LoadImageAsync"] = Boom();
            s.Ops.ResumedWithSameRights = false;
            s.Ops.RightsDifferences.Add(new RoleMappingDifference("Office Dept.", PrintWorkRole.Coordinator, PrintWorkRole.Manager));
            DeployResult r = await s.Run(Req());
            Assert.Equal((DeployOutcome.RollbackFailed, DeployPhase.P4), (r.Outcome, r.LastPhase));
            Assert.Equal(DeployOutcome.RollbackFailed, s.Ops.SavedResult!.Outcome);
            Assert.Contains("rights differ for Office Dept.: coordinator before, manager now", r.Warnings);
            Assert.Contains("the rights changed while the server was down; it runs with the current ones", r.Warnings);
        }

        [Fact]
        public async Task A_lock_that_is_lost_while_the_config_is_put_back_never_starts_the_old_server()
        {
            var s = new Scenario();
            string other = new DeployLock("pc2", "other", 5, s.Now.AddMinutes(1), s.Now.AddMinutes(31)).ToJson();
            s.Ops.OnCall = name =>
            {
                if (name == "RestoreConfigAsync")
                {
                    s.Nas.Files[LockPath] = other;
                }
            };
            s.Ops.Fail["WriteConfigAsync"] = Boom();
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployOutcome.LockLost, r.Outcome);
            Assert.Equal("RestoreConfigAsync", s.Ops.Calls.Last());
            Assert.Equal(other, s.Nas.Files[LockPath]);
        }

        [Fact]
        public async Task A_rights_mismatch_at_p7_lists_who_changed_and_says_the_server_keeps_running()
        {
            var s = new Scenario();
            s.Ops.AdminRoleMappingResult = new AdminRoleMappingProbeResult(false, "admin role-mapping permission hash mismatch");
            s.Ops.RightsDifferences.Add(new RoleMappingDifference("Office\nDept.", PrintWorkRole.Coordinator, PrintWorkRole.Manager));
            s.Ops.RightsDifferences.Add(new RoleMappingDifference("Former manager", PrintWorkRole.Manager, null));
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployOutcome.Failed, r.Outcome);
            Assert.Contains("rights differ for Office Dept.: coordinator before, manager now", r.Warnings);
            Assert.Contains("rights differ for Former manager: manager before, no role now", r.Warnings);
            Assert.Contains(r.Warnings, w => w.Contains("still running with the current rights") && w.Contains("after the shift"));
        }

        [Fact]
        public async Task A_failed_p5_config_restore_gets_rollback_failed_and_the_lock_is_still_released()
        {
            var s = new Scenario();
            s.Ops.Fail["WriteConfigAsync"] = Boom();
            s.Ops.Fail["RestoreConfigAsync"] = new DeployerException(DeployerErrorCode.StepFailed, "restore failed");
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployOutcome.RollbackFailed, r.Outcome);

            // The workshop goes on with the old server, whose container does not read the files again; the run stays open for the owner.
            Assert.Contains("ResumePreviousAsync", s.Ops.Calls);
            Assert.Contains(r.Warnings, w => w.IndexOf("restore config", StringComparison.Ordinal) >= 0);
            Assert.False(s.LockFileExists);
        }

        [Fact]
        public async Task Post_p6_health_failure_preserves_state_and_never_runs_auto_rollback()
        {
            var s = new Scenario();
            s.Ops.OfficeHealth.Clear();
            s.Ops.OfficeHealth.Add(new HealthSnapshot(false, true, true, 3, Id, "1.1.0", FakeDeploy.DefaultRoleHash.Substring(0, 8)));
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployOutcome.Failed, r.Outcome);
            Assert.Equal(DeployerErrorCode.HealthCheckFailed, r.Code);
            Assert.DoesNotContain("RestoreConfigAsync", s.Ops.Calls);
            Assert.Contains(r.Warnings, w => w.Contains("automatic rollback is forbidden after start_requested"));
        }

        [Fact]
        public async Task An_unexpected_exception_is_reported_by_type_only()
        {
            var s = new Scenario();
            s.Ops.Fail["WriteConfigAsync"] = new InvalidOperationException("password=hunter2");
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployerErrorCode.StepFailed, r.Code);
            Assert.DoesNotContain("hunter2", r.Message, StringComparison.Ordinal);
            Assert.Contains("InvalidOperationException", r.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_failed_final_state_write_is_a_warning_and_the_lock_is_still_released()
        {
            var s = new Scenario();
            s.Ops.Fail["SaveFinalStateAsync"] = Boom();
            DeployResult r = await s.Run(Req());
            Assert.Equal(DeployOutcome.Succeeded, r.Outcome);
            Assert.Contains(r.Warnings, w => w.IndexOf("save final state", StringComparison.Ordinal) >= 0);
            Assert.False(s.LockFileExists);
        }
    }
}
