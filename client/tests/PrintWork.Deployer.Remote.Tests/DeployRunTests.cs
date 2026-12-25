using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Nas;
using PrintWork.Deployer.Remote.Ssh;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    /// <summary>Whole runs: the real planner, the real NAS operations and the real curl probe against one <see cref="StatefulNas"/>.</summary>
    public sealed class DeployRunTests : IDisposable
    {
        private const string ServerPkg = "printwork-server-1.1.0.tar.gz";
        private const string ThumbsPkg = "printwork-thumbs-1.1.0.tar.gz";
        private const string ClientPkg = "PrintWork-Portable-1.1.0-x64.zip";
        private const string ReleaseManifest = "release-manifest.json";

        private readonly string _spool = Path.Combine(Path.GetTempPath(), "pw-run-tests-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(_spool))
            {
                Directory.Delete(_spool, true);
            }
        }

        private sealed class NoChecks : IDeployChecks
        {
            public Task<CheckReport> PreflightAsync(DeployRequest request, CancellationToken ct) => Task.FromResult(CheckReport.Ok);

            public Task<CheckReport> ProbePermissionsAsync(DeployRequest request, CancellationToken ct) => Task.FromResult(CheckReport.Ok);

            public Task<CheckReport> CheckWorkshopNasAsync(DeployRequest request, CancellationToken ct) => Task.FromResult(CheckReport.Ok);
        }

        // The real probe, except for the client download of P9, which needs the release key.
        private sealed class NasProbe : IServerProbe
        {
            private readonly SshCurlServerProbe _real;

            public NasProbe(ISshSession ssh)
            {
                _real = new SshCurlServerProbe(ssh, _ => new Uri("http://127.0.0.1:8080/"), StatefulNas.DeploymentId, "1.1.0");
            }

            public Task<HealthSnapshot> GetHealthAsync(NetworkZone zone, CancellationToken ct) => _real.GetHealthAsync(zone, ct);

            public Task<CanaryResult> LoginCanaryAsync(CanaryAccount account, CancellationToken ct) => _real.LoginCanaryAsync(account, ct);

            public Task<AdminRoleMappingProbeResult> VerifyAdminRoleMappingAsync(CanaryAccount account, RoleMappingExpectation expectation, CancellationToken ct) =>
                _real.VerifyAdminRoleMappingAsync(account, expectation, ct);

            public Task<UpdateProbeResult> TryDownloadUpdateAsync(NetworkZone zone, CancellationToken ct) => Task.FromResult(new UpdateProbeResult(true, true, true, null));
        }

        /// <summary>One NAS and any number of Deployer processes that work on it one after the other.</summary>
        private sealed class World
        {
            private readonly string _spool;
            private readonly FakePackageSource _source = new FakePackageSource();
            private readonly ManifestVerification _manifest;

            public World(string spool, int oldSchema = 7, int packageSchema = 8)
            {
                _spool = spool;
                Nas = new StatefulNas(oldSchema);
                Nas.SchemaOf["1.1.0"] = packageSchema;
                _source.Packages[ServerPkg] = Encoding.ASCII.GetBytes("server-package");
                _source.Packages[ThumbsPkg] = Encoding.ASCII.GetBytes("thumbs-package");
                _source.Packages[ClientPkg] = Encoding.ASCII.GetBytes("client-package");
                _source.Packages[ReleaseManifest] = Encoding.UTF8.GetBytes("{\"latest_version\":\"1.1.0\",\"min_supported_version\":\"1.0.0\",\"filename\":\"" + ClientPkg
                    + "\",\"sha256\":\"" + StatefulNas.Sha(_source.Packages[ClientPkg]) + "\",\"signature\":\"s\"}");
                string Entry(string name) => "{\"name\":\"" + name + "\",\"size\":" + _source.Packages[name].Length + ",\"sha256\":\"" + StatefulNas.Sha(_source.Packages[name]) + "\"";
                _manifest = new ManifestVerification(DeployManifest.Parse(
                    "{\"schema_version\":1,\"version\":\"1.1.0\",\"sequence\":7,\"min_deployer_version\":\"0.8.0\",\"created_utc\":\"2026-12-25T00:00:00Z\",\"packages\":["
                    + Entry(ServerPkg) + ",\"max_schema_version\":" + packageSchema + "}," + Entry(ThumbsPkg) + "}," + Entry(ClientPkg) + "}," + Entry(ReleaseManifest) + "}],\"signature\":\"AAAA\"}"),
                    new string('a', 64));
            }

            public StatefulNas Nas { get; }

            public IReadOnlyList<string> CanarySids { get; set; } = new[] { StatefulNas.ManagerSid };

            /// <summary>The role-mapping.json a Bootstrap offers; the App reads the one on the NAS first and then offers none.</summary>
            public string? Candidate { get; set; }

            /// <summary>The mapping the request was checked against; by default the one the App would have read.</summary>
            public string? Expected { get; set; }

            private static NasLayout Layout => new NasLayout(StatefulNas.Home, "/volume1");

            private DeployOperationsOptions Options() => new DeployOperationsOptions
            {
                Env = new EnvSettings
                {
                    TailscaleListenAddr = "100.100.99.123:8080",
                    WorkshopProxyTailscaleIp = "100.111.97.82",
                    AdDcHost = "NAS.adver-tt.local",
                    AdBaseDn = "OU=BENTRE,DC=adver-tt,DC=local",
                },
                RoleMappingJson = Candidate,
                Secrets = new NasSecrets("smb-secret-1", null),
                LocalSpoolDir = _spool,
                UtcNow = () => Nas.Clock = Nas.Clock.AddSeconds(1),
                HealthMaxAttempts = 3,
                Delay = (_, __) => Task.CompletedTask,
            };

            public async Task<DeployResult> DeployAsync(ModeDecision? decision = null, CancellationToken ct = default(CancellationToken))
            {
                DeployOperationsOptions options = Options();
                decision ??= VersionPolicy.DecideMode(true, true, false);
                bool upgrade = decision.Mode == DeployMode.Upgrade;
                string? expected = upgrade ? null : Expected ?? Nas.Text(StatefulNas.Mapping) ?? Candidate;
                var request = new DeployRequest(decision, _manifest, ServerPkg, ClientPkg, Nas.Container, upgrade ? "1.0.0" : null, null, "1.0.0", false, 3, "manager",
                    upgrade ? StatefulNas.DeploymentId : null, false, false,
                    expected is null ? null : SnapshotService.ComputeRevision(expected), expected is null ? null : RoleMappingFile.Parse(expected).CanonicalHash(), CanarySids);
                var probe = new NasProbe(Nas);
                var ops = new DeployOperations(Nas, new SshRemoteFileSystem(Nas), _source, probe, new NoChecks(), new RemoteCapabilities(), Layout, options);
                var locks = new DeployLockService(Nas, StatefulNas.LockFile, "pc", "owner", 1, () => Nas.Clock);
                return await new DeployPlanner(ops, probe, locks).RunAsync(request, (_, __) => Task.FromResult<CanaryAccount?>(new CanaryAccount("qa", "pw")), ct);
            }

            public RunRecovery Recovery() =>
                new RunRecovery(Nas, new SshRemoteFileSystem(Nas), new NasProbe(Nas), new RemoteCapabilities(), Layout, Options());

            public DeploymentJournalRecord? Unfinished() => Nas.Journals().SingleOrDefault(j => !j.IsTerminal);

            /// <summary>The process died: nothing cuts the next one, and the lock it left behind has run out.</summary>
            public void Restart()
            {
                Nas.Intercept = null;
                Nas.Clock = Nas.Clock.AddMinutes(31);
            }
        }

        private World NewWorld(int oldSchema = 7, int packageSchema = 8) => new World(_spool, oldSchema, packageSchema);

        private static int LastCommandOfP7(StatefulNas nas) =>
            nas.Commands.FindIndex(c => c.Stdin is not null && c.Stdin.Contains("\"completed_phase\": \"P7\""));

        private static string RightsOf(StatefulNas nas) => nas.Text(StatefulNas.Mapping)!;

        // ---- whole runs ----------------------------------------------------------------------------------

        [Theory]
        [InlineData(7, 8)]
        [InlineData(8, 8)]
        [InlineData(7, 9)]
        [InlineData(8, 9)]
        [InlineData(9, 9)]
        public async Task An_upgrade_on_every_supported_schema_path_succeeds_and_keeps_rights_data_and_a_closed_root_only_journal(int oldSchema, int packageSchema)
        {
            World w = NewWorld(oldSchema, packageSchema);
            DeployResult r = await w.DeployAsync();

            Assert.Equal(DeployOutcome.Succeeded, r.Outcome);
            Assert.True(w.Nas.Running);
            Assert.Equal("1.1.0", w.Nas.Container);
            Assert.Equal((StatefulNas.DeploymentId, packageSchema, 0, "order-1"), w.Nas.Db);
            Assert.Equal((oldSchema, packageSchema), (w.Nas.Journals().Single().SourceSchemaVersion, w.Nas.Journals().Single().TargetSchemaVersion));
            Assert.Equal(StatefulNas.DefaultMapping, RightsOf(w.Nas));
            Assert.Equal("Done", Assert.Single(w.Nas.Journals()).CompletedPhase);
            Assert.All(w.Nas.Nodes.Where(n => n.Key.StartsWith(StatefulNas.State, StringComparison.Ordinal)), n => Assert.Equal(0, n.Value.Uid));
            Assert.All(w.Nas.Nodes.Where(n => n.Key.StartsWith(StatefulNas.State, StringComparison.Ordinal)), n => Assert.Equal(n.Value.IsFolder ? "0700" : "0600", n.Value.Mode));
            Assert.Equal(0, w.Nas.WritableBackupOpens);
            Assert.False(w.Nas.Nodes.ContainsKey(StatefulNas.LockFile));
        }

        [Theory]
        [InlineData(9, 8)]
        [InlineData(10, 9)]
        [InlineData(6, 8)]
        [InlineData(6, 9)]
        public async Task A_database_without_a_supported_path_to_the_package_keeps_its_old_server(int oldSchema, int packageSchema)
        {
            World w = NewWorld(oldSchema, packageSchema);
            DeployResult r = await w.DeployAsync();
            Assert.Equal((DeployOutcome.Failed, DeployPhase.P3, DeployerErrorCode.ManifestInvalid), (r.Outcome, r.LastPhase, r.Code));
            Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0");
            Assert.Equal((StatefulNas.DeploymentId, oldSchema, 0, "order-1"), w.Nas.Db);
            Assert.Null(w.Unfinished());
        }

        [Theory]
        [InlineData(7, 8, 7)]
        [InlineData(7, 9, 8)]
        [InlineData(8, 9, 8)]
        public async Task P7_does_not_pass_a_server_that_left_the_database_below_the_schema_of_its_package(int oldSchema, int packageSchema, int reached)
        {
            World w = NewWorld(oldSchema, packageSchema);
            w.Nas.SchemaOf["1.1.0"] = reached;
            DeployResult r = await w.DeployAsync();
            Assert.Equal((DeployOutcome.Failed, DeployPhase.P7, DeployerErrorCode.HealthCheckFailed), (r.Outcome, r.LastPhase, r.Code));
            Assert.Contains("schema v" + reached + " does not match expected target schema v" + packageSchema, r.Message, StringComparison.Ordinal);
            Assert.True(w.Nas.Running && w.Nas.Container == "1.1.0");
            Assert.Equal(RunResolution.RestoreNeeded, await w.Recovery().InspectAsync(w.Unfinished()!, CancellationToken.None));
        }

        [Theory]
        [InlineData(8)]
        [InlineData(9)]
        public async Task An_unfinished_role_mapping_change_in_the_database_stops_the_run_at_p3(int oldSchema)
        {
            World w = NewWorld(oldSchema, 9);
            w.Nas.Db = (StatefulNas.DeploymentId, oldSchema, 1, "order-1");
            DeployResult r = await w.DeployAsync();
            Assert.Equal((DeployOutcome.Failed, DeployPhase.P3), (r.Outcome, r.LastPhase));
            Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0");
        }

        // ---- every command from P2 to P7 -----------------------------------------------------------------

        [Theory]
        [InlineData(false, 8)]
        [InlineData(true, 8)]
        [InlineData(false, 9)]
        [InlineData(true, 9)]
        public async Task A_crash_at_any_command_from_p2_to_p7_leaves_a_state_that_two_restarts_never_change_and_one_confirmation_closes(bool afterTheEffect, int packageSchema)
        {
            World clean = NewWorld(7, packageSchema);
            Assert.True((await clean.DeployAsync()).Succeeded);
            int last = LastCommandOfP7(clean.Nas);
            Assert.True(last > 80, "commands up to P7: " + last);

            var ways = new HashSet<RunResolution>();
            for (int cut = 0; cut <= last; cut++)
            {
                World w = NewWorld(7, packageSchema);
                string before = w.Nas.Text(StatefulNas.Env) + w.Nas.Text(StatefulNas.Compose) + w.Nas.Text(StatefulNas.Production);
                bool dead = false;
                int at = cut;
                w.Nas.Intercept = (index, after) =>
                {
                    dead |= index == at && after == afterTheEffect;
                    if (dead)
                    {
                        throw new DeployerException(DeployerErrorCode.ConnectionFailed, "the Deployer is gone");
                    }
                };
                string where = "cut at command " + cut + " of " + last + ": " + clean.Nas.Commands[cut] + " " + string.Join(" ", clean.Nas.Commands[cut].Args.Skip(2).Take(3));

                DeployResult crashed = await w.DeployAsync();
                Assert.False(crashed.Succeeded, where);
                w.Restart();
                string left = w.Nas.Fingerprint();
                DeploymentJournalRecord? run = w.Unfinished();

                // Never a stopped server that no journal knows about, and never other rights or lost data.
                Assert.True(run is not null || w.Nas.Running, where);
                Assert.Equal(StatefulNas.DefaultMapping, RightsOf(w.Nas));
                Assert.Equal("order-1", w.Nas.Db.Orders);

                if (run is null)
                {
                    // Before the first journal write or after the last one: the next run simply works.
                    Assert.True((await w.DeployAsync()).Succeeded, where);
                    continue;
                }

                for (int restart = 1; restart <= 2; restart++)
                {
                    DeployResult blocked = await w.DeployAsync();
                    Assert.True(blocked.Code == DeployerErrorCode.UnfinishedRun && blocked.LastPhase == DeployPhase.P2, where + " restart " + restart + ": " + blocked.Code);
                    Assert.True(left == w.Nas.Fingerprint(), where + " restart " + restart + " changed the NAS");
                }

                RunRecovery recovery = w.Recovery();
                RunResolution way = await recovery.InspectAsync(run, CancellationToken.None);
                ways.Add(way);
                Assert.True(left == w.Nas.Fingerprint(), where + ": looking changed the NAS");
                if (!run.StartRequested)
                {
                    Assert.Equal(RunResolution.ResumePrevious, way);
                    await recovery.ResolveAsync(run, way, "owner@pc", CancellationToken.None);
                    Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0", where);
                    Assert.True(before == w.Nas.Text(StatefulNas.Env) + w.Nas.Text(StatefulNas.Compose) + w.Nas.Text(StatefulNas.Production), where + ": configuration");
                    Assert.Equal((StatefulNas.DeploymentId, 7, 0, "order-1"), w.Nas.Db);
                }
                else
                {
                    // After start_requested the old version never comes back on its own or by this action.
                    await Assert.ThrowsAsync<DeployerException>(() => recovery.ResolveAsync(run, RunResolution.ResumePrevious, "owner@pc", CancellationToken.None));
                    Assert.True(left == w.Nas.Fingerprint(), where);
                    if (way == RunResolution.RestoreNeeded)
                    {
                        Assert.NotEqual("1.1.0", w.Nas.Container);
                        await Assert.ThrowsAsync<DeployerException>(() => recovery.ResolveAsync(run, way, "owner@pc", CancellationToken.None));
                        Assert.NotNull(w.Unfinished());
                        continue;
                    }

                    Assert.Equal(RunResolution.KeepNewVersion, way);
                    int commands = w.Nas.Commands.Count;
                    await recovery.ResolveAsync(run, way, "owner@pc", CancellationToken.None);
                    Assert.DoesNotContain(w.Nas.Commands.Skip(commands), c => c.Args.FirstOrDefault() is "stop" or "restart" or "compose");
                    Assert.True(w.Nas.Running && w.Nas.Container == "1.1.0", where);
                }

                Assert.Null(w.Unfinished());
                DeploymentJournalRecord closed = w.Nas.Journals().Single(j => j.RunId == run.RunId);
                Assert.Equal("owner@pc", closed.ResolvedBy);
                Assert.False(string.IsNullOrEmpty(closed.Resolution));
                Assert.True((await w.DeployAsync()).Succeeded, where);
            }

            Assert.Equal(new[] { RunResolution.ResumePrevious, RunResolution.KeepNewVersion, RunResolution.RestoreNeeded }.OrderBy(x => x), ways.OrderBy(x => x));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_failure_or_cancel_at_any_command_before_p6_brings_the_old_server_back_or_leaves_the_run_open(bool cancel)
        {
            World clean = NewWorld();
            Assert.True((await clean.DeployAsync()).Succeeded);
            int startAt = clean.Nas.Commands.FindIndex(c => c.Stdin is not null && c.Stdin.Contains("\"start_requested\": true"));
            int resumed = 0;
            for (int cut = 0; cut < startAt; cut++)
            {
                World w = NewWorld();
                string before = w.Nas.Text(StatefulNas.Env) + w.Nas.Text(StatefulNas.Compose) + w.Nas.Text(StatefulNas.Production);
                using var cts = new CancellationTokenSource();
                int at = cut;
                if (cancel)
                {
                    w.Nas.Intercept = (index, after) =>
                    {
                        if (index == at && after)
                        {
                            cts.Cancel();
                            throw new OperationCanceledException(cts.Token);
                        }
                    };
                }
                else
                {
                    w.Nas.FailAt = cut;
                }

                DeployResult r = await w.DeployAsync(null, cts.Token);
                string where = "command " + cut + ": " + clean.Nas.Commands[cut] + " " + string.Join(" ", clean.Nas.Commands[cut].Args.Skip(2).Take(3)) + " -> " + r.Outcome + " " + r.Message;
                Assert.Equal(StatefulNas.DefaultMapping, RightsOf(w.Nas));
                if (r.Outcome is DeployOutcome.LockLost or DeployOutcome.RollbackFailed)
                {
                    // Not everything could be put back: then the journal must say so, or nothing was stopped yet.
                    Assert.True(w.Unfinished() is not null || w.Nas.Running, where);
                    continue;
                }

                if (r.Succeeded)
                {
                    // An answer that is only read as "not there" (the partial backup, an image) does not fail the run.
                    continue;
                }

                Assert.Equal(DeployOutcome.Failed, r.Outcome);
                Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0", where);
                Assert.True(before == w.Nas.Text(StatefulNas.Env) + w.Nas.Text(StatefulNas.Compose) + w.Nas.Text(StatefulNas.Production), where + ": configuration");
                Assert.True(w.Unfinished() is null, where + ": journal");
                resumed += w.Nas.Commands.Any(c => c.Args.FirstOrDefault() == "restart") ? 1 : 0;
            }

            Assert.True(resumed > 40, "runs that brought the server back: " + resumed);
        }

        [Fact]
        public async Task A_previous_server_that_does_not_answer_again_leaves_the_run_open_for_manual_recovery()
        {
            World w = NewWorld();
            w.Nas.FailAt = 10_000;
            w.Nas.Intercept = (index, after) =>
            {
                if (after && w.Nas.Commands[index].Args.FirstOrDefault() == "load")
                {
                    w.Nas.SchemaOf["1.0.0"] = 6;
                    throw new DeployerException(DeployerErrorCode.StepFailed, "load failed");
                }
            };
            DeployResult r = await w.DeployAsync();
            Assert.Equal(DeployOutcome.RollbackFailed, r.Outcome);
            Assert.False(w.Nas.Running);
            Assert.Equal("NeedsManualRecovery", w.Unfinished()!.IntendedPhase);
        }

        [Fact]
        public async Task The_journal_names_the_old_version_and_that_it_ran_before_the_server_is_stopped()
        {
            World w = NewWorld();
            DeploymentJournalRecord? atStop = null;
            w.Nas.Intercept = (index, after) =>
            {
                if (!after && w.Nas.Commands[index].Args.FirstOrDefault() == "stop")
                {
                    atStop = w.Unfinished();
                }
            };
            await w.DeployAsync();
            Assert.Equal(("P3", true, "1.0.0"), (atStop!.IntendedPhase, atStop.InitiallyRunning, atStop.PreviousVersion));
            Assert.Equal(SnapshotService.ComputeRevision(StatefulNas.DefaultMapping), atStop.RoleMappingRevision);
        }

        [Fact]
        public async Task A_role_mapping_changed_while_the_server_was_down_is_never_started_again()
        {
            World w = NewWorld();
            w.Nas.Intercept = (index, after) =>
            {
                if (!after && w.Nas.Commands[index].Args.FirstOrDefault() == "load")
                {
                    w.Nas.Put(StatefulNas.Mapping, StatefulNas.DefaultMapping.Replace("\"operator\"", "\"manager\""), "0640");
                    throw new DeployerException(DeployerErrorCode.StepFailed, "load failed");
                }
            };
            DeployResult r = await w.DeployAsync();
            Assert.Equal(DeployOutcome.RollbackFailed, r.Outcome);
            Assert.False(w.Nas.Running);

            w.Restart();
            DeploymentJournalRecord run = w.Unfinished()!;
            await Assert.ThrowsAsync<DeployerException>(() => w.Recovery().ResolveAsync(run, RunResolution.ResumePrevious, "owner@pc", CancellationToken.None));
            Assert.False(w.Nas.Running);
            Assert.NotNull(w.Unfinished());
        }

        [Theory]
        [InlineData("writer")]
        [InlineData("identity")]
        [InlineData("schema")]
        [InlineData("rights")]
        public async Task The_old_configuration_is_not_put_back_when_the_nas_is_no_longer_as_p3_left_it(string change)
        {
            World w = NewWorld();
            string old = w.Nas.Text(StatefulNas.Compose)!;
            w.Nas.Intercept = (index, after) =>
            {
                if (!after && w.Nas.Commands[index].Args.Contains("config"))
                {
                    w.Nas.Running = change == "writer";
                    w.Nas.Db = (change == "identity" ? "22222222-2222-4222-8222-222222222222" : StatefulNas.DeploymentId, change == "schema" ? 8 : 7, 0, "order-1");
                    w.Nas.Put(StatefulNas.Mapping, StatefulNas.DefaultMapping + (change == "rights" ? " " : string.Empty), "0640");
                    throw new DeployerException(DeployerErrorCode.ConfigInvalid, "compose says no");
                }
            };
            DeployResult r = await w.DeployAsync();
            Assert.Equal((DeployOutcome.RollbackFailed, DeployPhase.P5), (r.Outcome, r.LastPhase));
            Assert.NotEqual(old, w.Nas.Text(StatefulNas.Compose));
            Assert.DoesNotContain(w.Nas.Commands, c => c.Args.FirstOrDefault() == "restart");
            Assert.NotNull(w.Unfinished());
        }

        [Fact]
        public async Task The_journal_is_closed_even_when_the_log_line_cannot_be_written()
        {
            World w = NewWorld();
            w.Nas.Intercept = (index, after) =>
            {
                if (!after && w.Nas.Commands[index].Args.Any(a => a.EndsWith("/deploy.log", StringComparison.Ordinal)))
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "disk full");
                }
            };
            Assert.True((await w.DeployAsync()).Succeeded);
            Assert.Null(w.Unfinished());
        }

        // ---- P7 rights mismatch (owner decision 2026-12-25) -----------------------------------------------

        [Fact]
        public async Task A_rights_mismatch_at_p7_never_stops_the_server_and_names_what_changed_until_the_owner_closes_the_run()
        {
            World w = NewWorld();
            string changed = StatefulNas.DefaultMapping.Replace("\"role\":\"coordinator\"", "\"role\":\"operator\"");
            w.Nas.OnStart = version =>
            {
                if (version == "1.1.0")
                {
                    w.Nas.SaveMappingOnTheServer(changed);
                }
            };
            DeployResult r = await w.DeployAsync();

            Assert.Equal((DeployOutcome.Failed, DeployPhase.P7), (r.Outcome, r.LastPhase));
            int up = w.Nas.Commands.FindIndex(c => c.Args.Contains("up"));
            Assert.DoesNotContain(w.Nas.Commands.Skip(up + 1), c => c.Args.FirstOrDefault() is "stop" or "restart" or "rm" or "compose");
            Assert.True(w.Nas.Running);
            Assert.Equal(changed, RightsOf(w.Nas));
            Assert.Contains("rights differ for Office Dept.: coordinator before, operator now", r.Warnings);
            Assert.Contains(r.Warnings, x => x.Contains("still running with the current rights"));
            Assert.Equal("NeedsManualRecovery", w.Unfinished()!.IntendedPhase);

            w.Restart();
            Assert.Equal(DeployerErrorCode.UnfinishedRun, (await w.DeployAsync()).Code);
            DeploymentJournalRecord run = w.Unfinished()!;
            Assert.Equal(RunResolution.KeepNewVersion, await w.Recovery().InspectAsync(run, CancellationToken.None));
            await w.Recovery().ResolveAsync(run, RunResolution.KeepNewVersion, "owner@pc", CancellationToken.None);
            Assert.Equal("new-version-kept;rights-differences=1", w.Nas.Journals().Single().Resolution);
            Assert.True(w.Nas.Running);
        }

        // ---- bootstrap -----------------------------------------------------------------------------------

        [Fact]
        public async Task A_bootstrap_over_existing_data_keeps_the_live_role_mapping_and_checks_p7_against_it()
        {
            World w = NewWorld();
            w.Nas.Container = null;
            w.Nas.Running = false;
            w.Nas.Nodes.Remove(StatefulNas.Env);
            w.Candidate = StatefulNas.DefaultMapping.Replace("\"operator\"", "\"coordinator\"");

            DeployResult r = await w.DeployAsync(new ModeDecision(DeployMode.Bootstrap, DeploymentIdSource.ReadFromDatabase));

            Assert.True(r.Succeeded, r.Message);
            Assert.Equal(StatefulNas.DefaultMapping, RightsOf(w.Nas));
            Assert.Equal(StatefulNas.DefaultMapping, w.Nas.LoadedMapping);
            Assert.Equal("order-1", w.Nas.Db.Orders);
        }

        [Fact]
        public async Task A_bootstrap_stops_before_p5_on_an_invalid_live_role_mapping()
        {
            World w = NewWorld();
            w.Nas.Container = null;
            w.Nas.Running = false;
            const string invalid = "{\"schema_version\":1,\"entries\":[]}";
            w.Nas.Put(StatefulNas.Mapping, invalid, "0640");
            w.Candidate = StatefulNas.DefaultMapping;
            w.Expected = StatefulNas.DefaultMapping;
            string config = w.Nas.Text(StatefulNas.Env)! + w.Nas.Text(StatefulNas.Compose);
            DeployResult r = await w.DeployAsync(new ModeDecision(DeployMode.Bootstrap, DeploymentIdSource.ReadFromDatabase));
            Assert.Equal((DeployerErrorCode.RoleMappingInvalid, DeployPhase.P3), (r.Code, r.LastPhase));
            Assert.Equal(invalid, RightsOf(w.Nas));
            Assert.Equal(config, w.Nas.Text(StatefulNas.Env)! + w.Nas.Text(StatefulNas.Compose));
        }

        [Fact]
        public async Task A_first_install_writes_its_mapping_once_and_takes_it_back_when_p5_fails()
        {
            World Fresh()
            {
                World n = NewWorld();
                n.Nas.Container = null;
                n.Nas.Running = false;
                foreach (string path in new[] { StatefulNas.Env, StatefulNas.Compose, StatefulNas.Production, StatefulNas.Mapping, StatefulNas.Database })
                {
                    n.Nas.Nodes.Remove(path);
                }

                n.Candidate = StatefulNas.DefaultMapping;
                return n;
            }

            var decision = new ModeDecision(DeployMode.Bootstrap, DeploymentIdSource.Generate);
            World failing = Fresh();
            failing.Nas.Intercept = (index, after) =>
            {
                if (!after && failing.Nas.Commands[index].Args.Contains("config"))
                {
                    throw new DeployerException(DeployerErrorCode.ConfigInvalid, "compose says no");
                }
            };
            Assert.Equal(DeployPhase.P5, (await failing.DeployAsync(decision)).LastPhase);
            Assert.Null(failing.Nas.Text(StatefulNas.Mapping));
            Assert.Null(failing.Unfinished());

            // A run that never got as far as a container or a database is closed without a restore.
            World stuck = Fresh();
            stuck.Nas.Intercept = (index, after) =>
            {
                if (!after && stuck.Nas.Commands[index].Args.Contains("up"))
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "port in use");
                }
            };
            Assert.Equal(DeployPhase.P6, (await stuck.DeployAsync(decision)).LastPhase);
            stuck.Restart();
            Assert.Equal(RunResolution.NothingInstalled, await stuck.Recovery().InspectAsync(stuck.Unfinished()!, CancellationToken.None));
            await stuck.Recovery().ResolveAsync(stuck.Unfinished()!, RunResolution.NothingInstalled, "owner@pc", CancellationToken.None);
            Assert.Null(stuck.Unfinished());
        }

        // ---- P5 checks -----------------------------------------------------------------------------------

        [Fact]
        public async Task A_canary_that_is_no_manager_in_the_mapping_on_the_nas_stops_before_the_configuration_is_written()
        {
            World w = NewWorld();
            w.CanarySids = new[] { "S-1-5-21-1-2-3-1002" };
            string config = w.Nas.Text(StatefulNas.Env)!;
            DeployResult r = await w.DeployAsync();
            Assert.Equal((DeployerErrorCode.RoleMappingInvalid, DeployPhase.P5, DeployOutcome.Failed), (r.Code, r.LastPhase, r.Outcome));
            Assert.Equal(config, w.Nas.Text(StatefulNas.Env));
            Assert.True(w.Nas.Running);
        }

        [Fact]
        public async Task An_image_tag_that_is_already_there_is_replaced_by_the_signed_package()
        {
            World w = NewWorld();
            w.Nas.Images.Add("printwork-server:1.1.0");
            Assert.True((await w.DeployAsync()).Succeeded);
            Assert.Equal(2, w.Nas.Commands.Count(c => c.Args.FirstOrDefault() == "load"));
        }

        // ---- trust in deploy-state -----------------------------------------------------------------------

        [Fact]
        public async Task A_missing_deploy_state_is_fine_on_a_first_upgrade_and_stops_every_later_one()
        {
            World w = NewWorld();
            Assert.DoesNotContain(StatefulNas.State, w.Nas.Nodes.Keys);
            Assert.True((await w.DeployAsync()).Succeeded);

            foreach (string path in w.Nas.Nodes.Keys.Where(k => k.StartsWith(StatefulNas.State, StringComparison.Ordinal)).ToArray())
            {
                w.Nas.Nodes.Remove(path);
            }

            string left = w.Nas.Fingerprint();
            for (int attempt = 1; attempt <= 2; attempt++)
            {
                DeployResult r = await w.DeployAsync();
                Assert.Equal((DeployerErrorCode.ConfigInvalid, DeployPhase.P2), (r.Code, r.LastPhase));
                Assert.Equal(left, w.Nas.Fingerprint());
            }
        }

        [Fact]
        public async Task A_deploy_state_of_an_older_deployer_is_taken_over_once_and_a_replaced_one_stops_the_run()
        {
            World w = NewWorld();
            w.Nas.Nodes[StatefulNas.State] = new StatefulNas.Node { IsFolder = true, Uid = 1026, Mode = "0700" };
            Assert.True((await w.DeployAsync()).Succeeded);
            Assert.Equal((0, "0700"), (w.Nas.Nodes[StatefulNas.State].Uid, w.Nas.Nodes[StatefulNas.State].Mode));

            // The PrintWork account owns the parent folder, so it could move the real folder away and offer its own.
            w.Nas.Nodes[StatefulNas.State] = new StatefulNas.Node { IsFolder = true, Uid = 1026, Mode = "0700" };
            Assert.Equal(DeployerErrorCode.ConfigInvalid, (await w.DeployAsync()).Code);

            World linked = NewWorld();
            linked.Nas.Nodes[StatefulNas.State] = new StatefulNas.Node { IsFolder = true, IsLink = true, Uid = 0, Mode = "0700" };
            Assert.False((await linked.DeployAsync()).Succeeded);
            Assert.True(linked.Nas.Running);
        }

        [Theory]
        [InlineData("/.env")]
        [InlineData("/docker-compose.yml")]
        public async Task A_saved_config_that_is_not_the_one_from_p3_is_never_put_back(string saved)
        {
            World w = NewWorld();
            w.Nas.Intercept = (index, after) =>
            {
                if (!after && w.Nas.Commands[index].Args.Contains("config"))
                {
                    string copy = w.Nas.Nodes.Keys.Single(k => k.StartsWith(StatefulNas.State + "/2026", StringComparison.Ordinal) && k.EndsWith(saved, StringComparison.Ordinal));
                    w.Nas.Put(copy, "tampered", "0600", 0);
                    throw new DeployerException(DeployerErrorCode.ConfigInvalid, "compose says no");
                }
            };
            DeployResult r = await w.DeployAsync();
            Assert.Equal(DeployOutcome.RollbackFailed, r.Outcome);
            Assert.DoesNotContain(new[] { StatefulNas.Env, StatefulNas.Compose }, p => w.Nas.Text(p) == "tampered");
            Assert.False(w.Nas.Running);
            Assert.NotNull(w.Unfinished());
        }

        [Fact]
        public async Task A_role_mapping_that_is_a_link_is_never_copied_by_root()
        {
            World w = NewWorld();
            w.Nas.Nodes[StatefulNas.Mapping].IsLink = true;
            DeployResult r = await w.DeployAsync();
            Assert.Equal(DeployPhase.P3, r.LastPhase);
            Assert.DoesNotContain(w.Nas.Nodes.Keys, k => k.StartsWith(StatefulNas.State + "/2026", StringComparison.Ordinal));
        }
    }
}
