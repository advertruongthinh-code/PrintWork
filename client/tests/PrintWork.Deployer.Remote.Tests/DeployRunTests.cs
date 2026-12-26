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

            /// <summary>P1 with the real checks instead of none.</summary>
            public bool RealChecks { get; set; }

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
                    upgrade ? Nas.Db.Id : null, false, false,
                    expected is null ? null : SnapshotService.ComputeRevision(expected), expected is null ? null : RoleMappingFile.Parse(expected).CanonicalHash(), CanarySids);
                var probe = new NasProbe(Nas);
                var ops = new DeployOperations(Nas, new SshRemoteFileSystem(Nas), _source, probe,
                    RealChecks ? new DeployChecks(Nas, null, new RemoteCapabilities(), Layout, options) : new NoChecks(), new RemoteCapabilities(), Layout, options);
                var locks = new DeployLockService(Nas, StatefulNas.LockFile, "pc", "owner", 1, () => Nas.Clock);
                return await new DeployPlanner(ops, probe, locks).RunAsync(request, (_, __) => Task.FromResult<CanaryAccount?>(new CanaryAccount("qa", "pw")), ct);
            }

            public RunRecovery Recovery() =>
                new RunRecovery(Nas, new SshRemoteFileSystem(Nas), new NasProbe(Nas), new RemoteCapabilities(), Layout, Options());

            public Task<RunInspection> InspectAsync(bool withLogin = true) =>
                Recovery().InspectAsync(Unfinished()!, withLogin ? new CanaryAccount("qa", "pw") : null, CancellationToken.None);

            public Task ResolveAsync(RunInspection seen) =>
                Recovery().ResolveAsync(Unfinished()!, seen, "owner@pc", _ => Task.CompletedTask, CancellationToken.None);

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
        [InlineData(7, 10)]
        [InlineData(8, 10)]
        [InlineData(9, 10)]
        [InlineData(10, 10)]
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
        [InlineData("false", "false")]
        [InlineData("true", "true")]
        [InlineData("", null)]
        [InlineData(null, null)]
        public async Task An_upgrade_keeps_the_installed_choice_about_the_automatic_closing(string? installed, string? expected)
        {
            World w = NewWorld(9, 10);
            if (installed is not null)
            {
                w.Nas.Put(StatefulNas.Env, w.Nas.Text(StatefulNas.Env) + "MONTHLY_AUTO_CLOSE=" + installed + "\n");
            }

            Assert.Equal(DeployOutcome.Succeeded, (await w.DeployAsync()).Outcome);
            string[] lines = w.Nas.Text(StatefulNas.Env)!.Split('\n').Where(l => l.Contains("MONTHLY_AUTO_CLOSE")).ToArray();
            Assert.Equal(expected is null ? Array.Empty<string>() : new[] { "MONTHLY_AUTO_CLOSE=" + expected }, lines);
        }

        [Fact]
        public async Task An_automatic_closing_value_the_server_would_refuse_stops_the_run_before_anything_changes()
        {
            World w = NewWorld(9, 10);
            w.RealChecks = true;
            w.Nas.Put(StatefulNas.Env, w.Nas.Text(StatefulNas.Env) + "MONTHLY_AUTO_CLOSE=off\n");
            string before = w.Nas.Fingerprint();

            DeployResult r = await w.DeployAsync();
            Assert.Equal((DeployOutcome.Failed, DeployPhase.P1, DeployerErrorCode.AutoCloseInvalid), (r.Outcome, r.LastPhase, r.Code));
            Assert.Contains("MONTHLY_AUTO_CLOSE", r.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("off", r.Message, StringComparison.Ordinal);
            Assert.Equal(before, w.Nas.Fingerprint());
        }

        [Theory]
        [InlineData(9, 8)]
        [InlineData(10, 9)]
        [InlineData(11, 10)]
        [InlineData(6, 10)]
        [InlineData(6, 8)]
        [InlineData(6, 9)]
        [InlineData(4, 8)]
        public async Task A_database_without_a_supported_path_to_the_package_keeps_its_old_server(int oldSchema, int packageSchema)
        {
            World w = NewWorld(oldSchema, packageSchema);

            // As the real v1.0.0: schema 4, and nothing about rights in its health.
            w.Nas.SilentVersion = oldSchema < 6 ? "1.0.0" : null;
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
        [InlineData(9, 10, 9)]
        public async Task P7_does_not_pass_a_server_that_left_the_database_below_the_schema_of_its_package(int oldSchema, int packageSchema, int reached)
        {
            World w = NewWorld(oldSchema, packageSchema);
            w.Nas.SchemaOf["1.1.0"] = reached;
            DeployResult r = await w.DeployAsync();
            Assert.Equal((DeployOutcome.Failed, DeployPhase.P7, DeployerErrorCode.HealthCheckFailed), (r.Outcome, r.LastPhase, r.Code));
            Assert.Contains("schema v" + reached + " does not match expected target schema v" + packageSchema, r.Message, StringComparison.Ordinal);
            Assert.True(w.Nas.Running && w.Nas.Container == "1.1.0");
            Assert.Equal(RunResolution.ReturnToPrevious, (await w.InspectAsync()).Way);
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

                RunInspection seen = await w.InspectAsync();
                ways.Add(seen.Way);
                Assert.True(left == w.Nas.Fingerprint(), where + ": looking changed the NAS");
                if (!run.StartRequested)
                {
                    Assert.Equal(RunResolution.ResumePrevious, seen.Way);
                    await w.ResolveAsync(seen);
                    Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0", where);
                    Assert.True(before == w.Nas.Text(StatefulNas.Env) + w.Nas.Text(StatefulNas.Compose) + w.Nas.Text(StatefulNas.Production), where + ": configuration");
                    Assert.Equal((StatefulNas.DeploymentId, 7, 0, "order-1"), w.Nas.Db);
                }
                else
                {
                    // After start_requested the old version never comes back without the backup that belongs to it.
                    RunResolution way = seen.Way;
                    seen.Way = RunResolution.ResumePrevious;
                    await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(seen));
                    Assert.True(left == w.Nas.Fingerprint(), where);
                    seen.Way = way;
                    int commands = w.Nas.Commands.Count;
                    await w.ResolveAsync(seen);
                    if (way == RunResolution.ReturnToPrevious)
                    {
                        Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0", where);
                        Assert.True(before == w.Nas.Text(StatefulNas.Env) + w.Nas.Text(StatefulNas.Compose) + w.Nas.Text(StatefulNas.Production), where + ": configuration");
                        Assert.Equal((StatefulNas.DeploymentId, 7, 0, "order-1"), w.Nas.Db);
                    }
                    else
                    {
                        Assert.Equal(RunResolution.KeepNewVersion, way);
                        Assert.DoesNotContain(w.Nas.Commands.Skip(commands), c => c.Args.FirstOrDefault() is "stop" or "restart" or "compose");
                        Assert.True(w.Nas.Running && w.Nas.Container == "1.1.0", where);
                    }
                }

                Assert.Null(w.Unfinished());
                DeploymentJournalRecord closed = w.Nas.Journals().Single(j => j.RunId == run.RunId);
                Assert.Equal("owner@pc", closed.ResolvedBy);
                Assert.False(string.IsNullOrEmpty(closed.Resolution));
                Assert.True((await w.DeployAsync()).Succeeded, where);
            }

            Assert.Equal(new[] { RunResolution.ResumePrevious, RunResolution.KeepNewVersion, RunResolution.ReturnToPrevious }.OrderBy(x => x), ways.OrderBy(x => x));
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
        public async Task Rights_edited_while_the_server_was_down_do_not_keep_it_down_and_stay_open_for_the_owner()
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

            // Owner, 2026-12-25: the workshop works on with the rights of now, and somebody looks at them after the shift.
            Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0");
            Assert.Equal(RightsOf(w.Nas), w.Nas.LoadedMapping);
            Assert.Equal(DeployOutcome.RollbackFailed, r.Outcome);
            Assert.Contains("rights differ for Production Dept.: operator before, manager now", r.Warnings);
            Assert.Contains(r.Warnings, x => x.Contains("still running with the current rights") && x.Contains("after the shift"));

            w.Restart();
            Assert.Equal(DeployerErrorCode.UnfinishedRun, (await w.DeployAsync()).Code);
            RunInspection seen = await w.InspectAsync();
            Assert.Equal(RunResolution.ResumePrevious, seen.Way);
            Assert.Equal(("Production Dept.", PrintWorkRole.Operator, PrintWorkRole.Manager), (seen.Rights!.Single().Name, seen.Rights!.Single().Before, seen.Rights!.Single().Now));

            // The confirmation counts for the rights on the screen, not for whatever is there a minute later.
            string accepted = RightsOf(w.Nas);
            w.Nas.Put(StatefulNas.Mapping, StatefulNas.DefaultMapping.Replace("\"coordinator\"", "\"manager\""), "0640");
            Assert.Equal(DeployerErrorCode.RightsChanged, (await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(seen))).Code);
            Assert.NotNull(w.Unfinished());

            // Closing it interrupts nobody: the old configuration is in place already.
            w.Nas.Put(StatefulNas.Mapping, accepted, "0640");
            int commands = w.Nas.Commands.Count;
            await w.ResolveAsync(seen);
            Assert.DoesNotContain(w.Nas.Commands.Skip(commands), c => c.Args.FirstOrDefault() is "stop" or "restart" or "compose");
            Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0");
            Assert.Equal(accepted, w.Nas.LoadedMapping);
            Assert.Equal("previous-version-resumed;rights=" + SnapshotService.ComputeRevision(accepted) + ";rights-differences=1", w.Nas.Journals().Single().Resolution);
        }

        [Fact]
        public async Task Rights_edited_before_p5_failed_do_not_keep_the_old_configuration_away_either()
        {
            World w = NewWorld();
            string before = w.Nas.Text(StatefulNas.Env) + w.Nas.Text(StatefulNas.Compose) + w.Nas.Text(StatefulNas.Production);
            string edited = StatefulNas.DefaultMapping.Replace("\"operator\"", "\"coordinator\"");
            w.Nas.Intercept = (index, after) =>
            {
                if (!after && w.Nas.Commands[index].Args.Contains("config"))
                {
                    w.Nas.Put(StatefulNas.Mapping, edited, "0640");
                    throw new DeployerException(DeployerErrorCode.ConfigInvalid, "compose says no");
                }
            };
            Assert.Equal(DeployOutcome.RollbackFailed, (await w.DeployAsync()).Outcome);
            Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0");
            Assert.Equal(edited, w.Nas.LoadedMapping);
            Assert.Equal(before, w.Nas.Text(StatefulNas.Env) + w.Nas.Text(StatefulNas.Compose) + w.Nas.Text(StatefulNas.Production));
            Assert.NotNull(w.Unfinished());
        }

        [Fact]
        public async Task Rights_edited_between_the_stop_and_the_snapshot_are_a_change_and_never_the_rights_of_before()
        {
            World w = NewWorld();
            string edited = StatefulNas.DefaultMapping.Replace("\"operator\"", "\"manager\"");
            w.Nas.Intercept = (index, after) =>
            {
                if (!after && w.Nas.Commands[index].Args.Any(a => a.StartsWith(".backup ", StringComparison.Ordinal)))
                {
                    w.Nas.Put(StatefulNas.Mapping, edited, "0640");
                }
            };
            DeployResult r = await w.DeployAsync();
            Assert.Equal((DeployOutcome.RollbackFailed, DeployPhase.P3, DeployerErrorCode.RoleMappingInvalid), (r.Outcome, r.LastPhase, r.Code));
            Assert.Contains("rights differ for Production Dept.: operator before, manager now", r.Warnings);
            Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0");
            Assert.Equal(edited, w.Nas.LoadedMapping);
            Assert.Equal((SnapshotService.ComputeRevision(StatefulNas.DefaultMapping), RoleMappingFile.Parse(StatefulNas.DefaultMapping).CanonicalHash()),
                (w.Unfinished()!.RoleMappingRevision, w.Unfinished()!.RoleMappingHash));

            w.Restart();
            RunInspection seen = await w.InspectAsync();
            Assert.Equal((RunResolution.ResumePrevious, "Production Dept."), (seen.Way, seen.Rights!.Single().Name));
            await w.ResolveAsync(seen);
            Assert.EndsWith(";rights-differences=1", w.Nas.Journals().Single().Resolution, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_lost_answer_to_the_stop_does_not_lose_the_warning_about_changed_rights()
        {
            World w = NewWorld();
            string edited = StatefulNas.DefaultMapping.Replace("\"operator\"", "\"manager\"");
            w.Nas.Intercept = (index, after) =>
            {
                if (after && w.Nas.Commands[index].Args.FirstOrDefault() == "stop")
                {
                    w.Nas.Put(StatefulNas.Mapping, edited, "0640");
                    throw new DeployerException(DeployerErrorCode.ConnectionFailed, "no answer");
                }
            };
            DeployResult r = await w.DeployAsync();
            Assert.Equal((DeployOutcome.RollbackFailed, DeployPhase.P3), (r.Outcome, r.LastPhase));
            Assert.Contains(r.Warnings, x => x.Contains("the rights changed while the server was down"));
            Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0");
            Assert.NotNull(w.Unfinished());

            // No copy was made yet, so nobody can be named, and that is what the owner is told.
            Assert.Null((await w.InspectAsync()).Rights);
        }

        [Fact]
        public async Task A_run_stays_open_while_the_old_server_uses_other_rights_than_the_file_the_owner_saw()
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
            await w.DeployAsync();
            w.Restart();

            // Put back by hand: the file says that nothing changed, the server still works with the edit.
            w.Nas.Put(StatefulNas.Mapping, StatefulNas.DefaultMapping, "0640");
            RunInspection seen = await w.InspectAsync();
            Assert.Equal((RunResolution.ResumePrevious, true, 0), (seen.Way, seen.RightsNotLoaded, seen.Rights!.Count));
            Assert.Equal(DeployerErrorCode.RightsNotLoaded, (await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(seen))).Code);
            Assert.NotNull(w.Unfinished());
            Assert.True(w.Nas.Running);

            // The way out: a restart, after which the server works with the file.
            w.Nas.LoadedMapping = RightsOf(w.Nas);
            await w.ResolveAsync(await w.InspectAsync());
            Assert.Null(w.Unfinished());
        }

        // A run that died with the old server stopped, in P4 (nothing written yet) or in P5 (the new configuration is in place).
        private async Task<World> StoppedWorldAsync(string lastCommand)
        {
            World w = NewWorld();
            bool dead = false;
            w.Nas.Intercept = (index, after) =>
            {
                dead |= after && w.Nas.Commands[index].Args.Contains(lastCommand);
                if (dead)
                {
                    throw new DeployerException(DeployerErrorCode.ConnectionFailed, "gone");
                }
            };
            await w.DeployAsync();
            w.Restart();
            Assert.False(w.Nas.Running);
            return w;
        }

        [Fact]
        public async Task Rights_the_old_server_loaded_while_it_was_brought_back_are_checked_before_the_run_is_closed()
        {
            World w = await StoppedWorldAsync("load");
            RunInspection seen = await w.InspectAsync();
            w.Nas.Intercept = (index, after) =>
            {
                if (w.Nas.Commands[index].Args.FirstOrDefault() == "restart")
                {
                    w.Nas.Put(StatefulNas.Mapping, after ? StatefulNas.DefaultMapping : StatefulNas.DefaultMapping.Replace("\"operator\"", "\"manager\""), "0640");
                }
            };
            Assert.Equal(DeployerErrorCode.RightsNotLoaded, (await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(seen))).Code);
            Assert.True(w.Nas.Running);
            Assert.NotNull(w.Unfinished());
        }

        [Fact]
        public async Task Rights_saved_right_before_the_stop_of_a_resolution_do_not_keep_the_old_server_down()
        {
            World w = await StoppedWorldAsync("config");
            string edited = StatefulNas.DefaultMapping.Replace("\"operator\"", "\"manager\"");

            // Somebody started the old server by hand, and a manager saves until the very last moment.
            w.Nas.Running = true;
            RunInspection seen = await w.InspectAsync();
            w.Nas.Intercept = (index, after) =>
            {
                if (!after && w.Nas.Commands[index].Args.FirstOrDefault() == "stop")
                {
                    w.Nas.SaveMappingOnTheServer(edited);
                }
            };
            Assert.Equal(DeployerErrorCode.RightsChanged, (await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(seen))).Code);
            Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0");
            Assert.Equal((edited, "old compose"), (w.Nas.LoadedMapping, w.Nas.Text(StatefulNas.Compose)));

            w.Restart();
            seen = await w.InspectAsync();
            Assert.Equal("Production Dept.", seen.Rights!.Single().Name);
            await w.ResolveAsync(seen);
            Assert.Null(w.Unfinished());
        }

        [Theory]
        [InlineData("restart")]
        [InlineData("up")]
        public async Task An_old_version_whose_container_does_not_start_is_tried_once_and_then_another_way_is_offered(string start)
        {
            World w = start == "restart" ? await StoppedWorldAsync("load") : BrokenWorld();
            if (start == "up")
            {
                await w.DeployAsync();
                w.Restart();
            }

            RunInspection seen = await w.InspectAsync();
            Assert.Equal(start == "restart" ? RunResolution.ResumePrevious : RunResolution.ReturnToPrevious, seen.Way);
            w.Nas.Intercept = (index, after) =>
            {
                if (!after && w.Nas.Commands[index].Args.Contains(start))
                {
                    w.Nas.FailAt = index;
                }
            };
            Assert.Equal(DeployerErrorCode.StepFailed, (await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(seen))).Code);
            Assert.False(w.Nas.Running);
            Assert.Equal(RunResolution.RetryInstall, (await w.InspectAsync()).Way);
        }

        [Theory]
        [InlineData("{ broken")]
        [InlineData(null)]
        public async Task An_old_server_is_never_started_on_a_role_mapping_that_lets_nobody_in(string? file)
        {
            World w = NewWorld();
            w.Nas.Intercept = (index, after) =>
            {
                if (!after && w.Nas.Commands[index].Args.FirstOrDefault() == "load")
                {
                    w.Nas.Nodes.Remove(StatefulNas.Mapping);
                    if (file is not null)
                    {
                        w.Nas.Put(StatefulNas.Mapping, file, "0640");
                    }

                    throw new DeployerException(DeployerErrorCode.StepFailed, "load failed");
                }
            };
            Assert.Equal(DeployOutcome.RollbackFailed, (await w.DeployAsync()).Outcome);
            Assert.False(w.Nas.Running);
            w.Restart();
            RunInspection seen = await w.InspectAsync();
            Assert.Equal((RunResolution.ResumePrevious, true), (seen.Way, seen.RightsFileInvalid));
            Assert.Equal(DeployerErrorCode.RightsFileInvalid, (await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(seen))).Code);
            Assert.False(w.Nas.Running);

            w.Nas.Put(StatefulNas.Mapping, StatefulNas.DefaultMapping, "0640");
            await w.ResolveAsync(await w.InspectAsync());
            Assert.True(w.Nas.Running);
            Assert.Null(w.Unfinished());
        }

        [Fact]
        public async Task Going_back_waits_until_the_rights_file_is_repaired_and_touches_nothing_before()
        {
            World w = BrokenWorld();
            await w.DeployAsync();
            w.Restart();
            w.Nas.Put(StatefulNas.Mapping, "{ broken", "0640");
            string left = w.Nas.Fingerprint();
            RunInspection seen = await w.InspectAsync();
            Assert.Equal((RunResolution.ReturnToPrevious, true), (seen.Way, seen.RightsFileInvalid));
            Assert.Equal(DeployerErrorCode.RightsFileInvalid, (await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(seen))).Code);
            Assert.Equal(left, w.Nas.Fingerprint());

            w.Nas.Put(StatefulNas.Mapping, StatefulNas.DefaultMapping, "0640");
            await w.ResolveAsync(await w.InspectAsync());
            Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0");
        }

        [Theory]
        [InlineData("load")]
        [InlineData("config")]
        public async Task A_label_that_was_corrected_while_the_server_was_down_does_not_keep_it_down(string failingStep)
        {
            World w = NewWorld();
            string labelled = StatefulNas.DefaultMapping.Replace("Office Dept.", "Office");
            w.Nas.Intercept = (index, after) =>
            {
                if (!after && w.Nas.Commands[index].Args.Contains(failingStep))
                {
                    w.Nas.Put(StatefulNas.Mapping, labelled, "0640");
                    throw new DeployerException(DeployerErrorCode.StepFailed, "failed");
                }
            };
            Assert.Equal(DeployOutcome.Failed, (await w.DeployAsync()).Outcome);
            Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0");
            Assert.Equal(labelled, RightsOf(w.Nas));
            Assert.Null(w.Unfinished());
        }

        [Fact]
        public async Task An_upgrade_never_stops_a_server_whose_role_mapping_file_is_broken()
        {
            World w = NewWorld();
            w.Nas.Put(StatefulNas.Mapping, "{ broken", "0640");
            DeployResult r = await w.DeployAsync();
            Assert.Equal((DeployPhase.P3, DeployerErrorCode.RoleMappingInvalid), (r.LastPhase, r.Code));
            Assert.DoesNotContain(w.Nas.Commands, c => c.Args.FirstOrDefault() is "stop" or "restart");
            Assert.Equal(StatefulNas.DefaultMapping, w.Nas.LoadedMapping);
        }

        [Fact]
        public async Task A_run_cut_off_while_the_old_server_still_ran_is_closed_with_the_rights_a_manager_saved_since()
        {
            World w = NewWorld(8, 9);
            bool dead = false;
            w.Nas.Intercept = (index, after) =>
            {
                dead |= !after && w.Nas.Commands[index].Args.FirstOrDefault() == "stop";
                if (dead)
                {
                    throw new DeployerException(DeployerErrorCode.ConnectionFailed, "gone");
                }
            };
            await w.DeployAsync();
            w.Restart();
            string saved = StatefulNas.DefaultMapping.Replace("\"role\":\"coordinator\"", "\"role\":\"operator\"");
            w.Nas.SaveMappingOnTheServer(saved);
            RunInspection seen = await w.InspectAsync();
            Assert.Equal(RunResolution.ResumePrevious, seen.Way);

            // No copy of the old rights was made yet, and that is said instead of "nothing changed".
            Assert.Null(seen.Rights);

            // Running alone closes nothing: the old server has to answer with a sound database.
            w.Nas.DbOk = false;
            Assert.Equal(DeployerErrorCode.HealthCheckFailed, (await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(seen))).Code);
            Assert.NotNull(w.Unfinished());
            w.Nas.DbOk = true;
            seen = await w.InspectAsync();
            int commands = w.Nas.Commands.Count;
            await w.ResolveAsync(seen);
            Assert.DoesNotContain(w.Nas.Commands.Skip(commands), c => c.Args.FirstOrDefault() is "stop" or "restart" or "compose");
            Assert.Equal(saved, RightsOf(w.Nas));
            Assert.Null(w.Unfinished());
        }

        // ---- an old version that does not report its rights (v1.0.0) ----------------------------------------

        private const string NotReported = ";rights-in-use=not-reported";

        [Fact]
        public async Task A_run_is_closed_on_an_old_version_that_reports_no_rights_and_the_journal_says_so()
        {
            World w = NewWorld();
            w.Nas.SilentVersion = "1.0.0";
            w.Nas.Intercept = (index, after) =>
            {
                if (!after && w.Nas.Commands[index].Args.FirstOrDefault() == "load")
                {
                    w.Nas.Put(StatefulNas.Mapping, StatefulNas.DefaultMapping.Replace("\"operator\"", "\"manager\""), "0640");
                    throw new DeployerException(DeployerErrorCode.StepFailed, "load failed");
                }
            };
            DeployResult r = await w.DeployAsync();
            Assert.Contains("rights differ for Production Dept.: operator before, manager now", r.Warnings);
            Assert.DoesNotContain(r.Warnings, x => x.Contains("the server has loaded other rights"));

            w.Restart();
            RunInspection seen = await w.InspectAsync();
            Assert.Equal((RunResolution.ResumePrevious, false), (seen.Way, seen.RightsNotLoaded));
            await w.ResolveAsync(seen);
            Assert.EndsWith(";rights-differences=1" + NotReported, w.Nas.Journals().Single().Resolution, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_restart_or_a_return_to_an_old_version_that_reports_no_rights_closes_the_run(bool back)
        {
            World w = back ? BrokenWorld() : await StoppedWorldAsync("config");
            w.Nas.SilentVersion = "1.0.0";
            if (back)
            {
                await w.DeployAsync();
                w.Restart();
            }

            RunInspection seen = await w.InspectAsync();
            Assert.Equal(back ? RunResolution.ReturnToPrevious : RunResolution.ResumePrevious, seen.Way);
            await w.ResolveAsync(seen);
            Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0");
            Assert.EndsWith(";rights-differences=0" + NotReported, w.Nas.Journals().Single().Resolution, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_new_version_that_reports_no_rights_never_passes_and_is_never_kept()
        {
            World w = NewWorld();
            w.Nas.SilentVersion = "1.1.0";
            DeployResult r = await w.DeployAsync();
            Assert.Equal(DeployOutcome.Failed, r.Outcome);
            Assert.NotEqual("P7", w.Unfinished()!.CompletedPhase);
            w.Restart();
            Assert.Equal(RunResolution.ReturnToPrevious, (await w.InspectAsync()).Way);

            // Not even when nobody could tell which rights it should have.
            w.Nas.Put(StatefulNas.Mapping, "{ broken", "0640");
            Assert.NotEqual(RunResolution.KeepNewVersion, (await w.InspectAsync()).Way);
        }

        // ---- a new version that does not work ---------------------------------------------------------------

        // The new version migrates, takes an order and then never answers.
        private World BrokenWorld(int oldSchema = 7, int packageSchema = 8)
        {
            World w = NewWorld(oldSchema, packageSchema);
            w.Nas.OnStart = version =>
            {
                if (version == "1.1.0")
                {
                    w.Nas.Db = (w.Nas.Db.Id, packageSchema, 0, "order-1,order-2");
                    w.Nas.Running = false;
                }
            };
            return w;
        }

        [Theory]
        [InlineData(7, 8)]
        [InlineData(8, 9)]
        [InlineData(9, 9)]
        [InlineData(8, 10)]
        [InlineData(9, 10)]
        public async Task A_new_version_that_does_not_work_goes_back_with_its_backup_and_keeps_the_rights_of_today(int oldSchema, int packageSchema)
        {
            World w = BrokenWorld(oldSchema, packageSchema);
            const string manifest = StatefulNas.Home + "/updates/release-manifest.json";
            string before = w.Nas.Text(StatefulNas.Env) + w.Nas.Text(StatefulNas.Compose) + w.Nas.Text(StatefulNas.Production) + w.Nas.Text(manifest);
            Assert.Equal(DeployPhase.P6, (await w.DeployAsync()).LastPhase);

            // Left by the new version, or by a run that was cut off in P8.
            w.Nas.Put(StatefulNas.Database + "-wal", StatefulNas.DeploymentId + "|" + packageSchema + "|0|order-of-the-log", "0640");
            w.Nas.Put(StatefulNas.Database + "-shm", "index of the log", "0640");
            w.Nas.Put(manifest, "{\"latest_version\":\"1.1.0\",\"min_supported_version\":\"1.0.0\"}", "0644");
            string today = StatefulNas.DefaultMapping.Replace("\"operator\"", "\"coordinator\"");
            w.Nas.Put(StatefulNas.Mapping, today, "0640");
            w.Restart();

            RunInspection seen = await w.InspectAsync();
            Assert.Equal(RunResolution.ReturnToPrevious, seen.Way);
            int commands = w.Nas.Commands.Count;
            await w.ResolveAsync(seen);

            Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0");
            Assert.Equal((StatefulNas.DeploymentId, oldSchema, 0, "order-1"), w.Nas.Db);
            Assert.Equal(before, w.Nas.Text(StatefulNas.Env) + w.Nas.Text(StatefulNas.Compose) + w.Nas.Text(StatefulNas.Production) + w.Nas.Text(manifest));
            Assert.DoesNotContain(w.Nas.Nodes.Keys, k => k.StartsWith(StatefulNas.Database + "-", StringComparison.Ordinal));
            Assert.Equal(today, w.Nas.LoadedMapping);

            // The orders since the backup are not in use any more, but they are not gone.
            string kept = w.Nas.Nodes.Keys.Single(k => k.Contains("/backup/printwork-db-1.1.0-") && k.EndsWith(".sqlite", StringComparison.Ordinal));
            Assert.EndsWith("|order-1,order-2", w.Nas.Text(kept), StringComparison.Ordinal);
            Assert.StartsWith("returned-to-previous;before=" + Path.GetFileName(kept) + ";rights=", w.Nas.Journals().Single().Resolution, StringComparison.Ordinal);

            // Sessions that were revoked since the backup must not come back: revoked in the copy, before it becomes the database.
            List<RemoteCommand> done = w.Nas.Commands.Skip(commands).ToList();
            int revoked = done.FindIndex(c => c.Args.Any(a => a.Contains("UPDATE sessions SET revoked_at")));
            Assert.InRange(revoked, 0, done.FindIndex(c => c.Args.Count > 1 && c.Args[1].Contains("mv -f -- \"$1\" \"$2\"")));
            Assert.DoesNotContain(w.Nas.Nodes.Keys, k => k.Contains("/data/.restore-"));
            Assert.Equal(0, w.Nas.WritableBackupOpens);
            Assert.Null(w.Unfinished());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_return_that_is_cut_off_at_any_command_can_be_finished_and_never_loses_a_database(bool afterTheEffect)
        {
            World clean = BrokenWorld();
            await clean.DeployAsync();
            clean.Restart();
            RunInspection plan = await clean.InspectAsync();
            int first = clean.Nas.Commands.Count;
            await clean.ResolveAsync(plan);
            int count = clean.Nas.Commands.Count - first;
            Assert.True(count > 40, "commands of a return: " + count);
            int backAgain = 0;

            for (int cut = 0; cut < count; cut++)
            {
                World w = BrokenWorld();
                await w.DeployAsync();
                w.Restart();
                RunInspection seen = await w.InspectAsync();
                int at = w.Nas.Commands.Count + cut;
                bool dead = false;
                w.Nas.Intercept = (index, after) =>
                {
                    dead |= index == at && after == afterTheEffect;
                    if (dead)
                    {
                        throw new DeployerException(DeployerErrorCode.ConnectionFailed, "gone");
                    }
                };
                string where = "cut at command " + cut + " of " + count + ": " + clean.Nas.Commands[first + cut] + " " + string.Join(" ", clean.Nas.Commands[first + cut].Args.Skip(2).Take(3));
                await Record.ExceptionAsync(() => w.ResolveAsync(seen));
                w.Restart();
                Assert.True(w.Nas.Nodes.Any(n => n.Value.Text.EndsWith("|order-1,order-2", StringComparison.Ordinal)), where + ": the later orders are gone");
                if (w.Unfinished() is null)
                {
                    continue;
                }

                // Once the backup is in use, the journal says where the later orders are.
                Assert.True(w.Nas.Db.Orders == "order-1,order-2" || w.Unfinished()!.KeptDatabase is not null, where + ": the kept database has no name");

                // The old server already works again: what it took since then must survive the second confirmation.
                bool alreadyBack = w.Nas.Running && w.Nas.Container == "1.0.0";
                if (alreadyBack)
                {
                    backAgain++;
                    w.Nas.Db = (StatefulNas.DeploymentId, 7, 0, "order-1,order-3");
                }

                seen = await w.InspectAsync();
                Assert.True(seen.Way == (alreadyBack ? RunResolution.ResumePrevious : RunResolution.ReturnToPrevious), where + ": " + seen.Way);
                await w.ResolveAsync(seen);
                Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0", where);
                Assert.True((StatefulNas.DeploymentId, 7, 0, alreadyBack ? "order-1,order-3" : "order-1") == w.Nas.Db, where + ": " + w.Nas.Db);
                Assert.Null(w.Unfinished());
            }

            Assert.True(backAgain > 0, "no cut hit a return that had already started the old server");
        }

        [Theory]
        [InlineData("backup")]
        [InlineData("backup with a matching descriptor")]
        [InlineData("configuration")]
        [InlineData("server image")]
        [InlineData("thumbs image")]
        public async Task Without_a_usable_way_back_the_server_is_stopped_and_a_corrected_version_can_be_deployed_on_the_same_data(string lost)
        {
            World w = BrokenWorld();
            await w.DeployAsync();
            w.Restart();
            DeploymentJournalRecord run = w.Unfinished()!;
            string backup = StatefulNas.Home + "/backup/" + run.BackupId;
            switch (lost)
            {
                case "backup":
                    w.Nas.Put(backup, w.Nas.Text(backup)!.Replace("order-1", "order-x"), "0640");
                    break;
                case "backup with a matching descriptor":
                    // The server's account can write both files. What P3 made is known only from the journal, which is root's.
                    string was = StatefulNas.Sha(w.Nas.Nodes[backup].Bytes);
                    w.Nas.Put(backup, w.Nas.Text(backup)!.Replace("order-1", "order-x"), "0640");
                    w.Nas.Put(backup + ".json", w.Nas.Text(backup + ".json")!.Replace(was, StatefulNas.Sha(w.Nas.Nodes[backup].Bytes)), "0640");
                    break;
                case "configuration":
                    w.Nas.Put(StatefulNas.State + "/" + run.SnapshotFolder + "/docker-compose.yml", "tampered", "0600", 0);
                    break;
                default:
                    w.Nas.Images.Remove(lost == "thumbs image" ? "printwork-thumbs:1.0.0" : "printwork-server:1.0.0");
                    break;
            }

            RunInspection seen = await w.InspectAsync();
            Assert.Equal(RunResolution.RetryInstall, seen.Way);
            await w.ResolveAsync(seen);
            Assert.False(w.Nas.Running);
            Assert.Equal("order-1,order-2", w.Nas.Db.Orders);

            w.Nas.OnStart = null;
            w.Nas.SchemaOf["1.1.0"] = 8;
            Assert.True((await w.DeployAsync()).Succeeded);
            Assert.Equal("order-1,order-2", w.Nas.Db.Orders);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task An_old_version_that_does_not_work_either_is_tried_once_and_then_another_way_is_offered(bool started)
        {
            World w = started ? BrokenWorld() : NewWorld();
            if (!started)
            {
                w.Nas.Intercept = (index, after) =>
                {
                    if (!after && w.Nas.Commands[index].Args.FirstOrDefault() == "load")
                    {
                        w.Nas.OnStart = _ => w.Nas.Running = false;
                        throw new DeployerException(DeployerErrorCode.StepFailed, "load failed");
                    }
                };
            }

            await w.DeployAsync();
            w.Restart();
            w.Nas.OnStart = _ => w.Nas.Running = false;
            RunInspection first = await w.InspectAsync();
            Assert.Equal(started ? RunResolution.ReturnToPrevious : RunResolution.ResumePrevious, first.Way);

            // Never closed as done while the old server does not answer.
            Assert.Equal(DeployerErrorCode.HealthCheckFailed, (await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(first))).Code);
            Assert.StartsWith("previous-version-failed: ", w.Unfinished()!.Failure, StringComparison.Ordinal);

            RunInspection second = await w.InspectAsync();
            Assert.Equal(RunResolution.RetryInstall, second.Way);

            // Should it come up late after all, it is kept instead of stopped.
            w.Nas.Running = true;
            Assert.Equal(DeployerErrorCode.RunChanged, (await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(second))).Code);
            Assert.Equal(RunResolution.ResumePrevious, (await w.InspectAsync()).Way);

            w.Nas.Running = false;
            await w.ResolveAsync(second);
            Assert.Null(w.Unfinished());
            w.Nas.OnStart = null;
            Assert.True((await w.DeployAsync()).Succeeded);
        }

        [Fact]
        public async Task A_prepared_copy_that_changes_before_the_server_is_down_never_becomes_the_database()
        {
            World w = BrokenWorld();
            await w.DeployAsync();
            w.Restart();
            RunInspection seen = await w.InspectAsync();
            string wal = StatefulNas.Database + "-wal";
            w.Nas.Put(wal, "orders not written back yet", "0640");
            w.Nas.Intercept = (index, after) =>
            {
                if (!after && w.Nas.Commands[index].Args.FirstOrDefault() == "stop")
                {
                    string stage = w.Nas.Nodes.Keys.Single(k => k.Contains("/data/.restore-"));
                    w.Nas.Put(stage, w.Nas.Text(stage)!.Replace("order-1", "order-x"));
                }
            };
            Assert.Equal(DeployerErrorCode.BackupInvalid, (await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(seen))).Code);
            Assert.Equal("order-1,order-2", w.Nas.Db.Orders);
            Assert.NotNull(w.Nas.Text(wal));
            w.Restart();
            await w.ResolveAsync(await w.InspectAsync());
            Assert.Equal("order-1", w.Nas.Db.Orders);
        }

        [Fact]
        public async Task A_damaged_database_does_not_block_the_way_back_and_its_bytes_are_kept()
        {
            World w = BrokenWorld();
            await w.DeployAsync();
            w.Restart();
            RunInspection seen = await w.InspectAsync();
            w.Nas.Intercept = (index, after) =>
            {
                if (!after && w.Nas.Commands[index].Args.Any(a => a.StartsWith(".backup ", StringComparison.Ordinal)))
                {
                    w.Nas.FailAt = index;
                }
            };
            await w.ResolveAsync(seen);
            Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0");
            string kept = w.Nas.Nodes.Keys.Single(k => k.Contains("/data/.before-restore-"));
            Assert.EndsWith("|order-1,order-2", w.Nas.Text(kept), StringComparison.Ordinal);
            Assert.Contains("before=" + Path.GetFileName(kept), w.Nas.Journals().Single().Resolution, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_domain_that_does_not_answer_is_no_reason_to_give_up_the_new_version()
        {
            World w = NewWorld();
            w.Nas.LoginError = "ad_unavailable";
            DeployResult r = await w.DeployAsync();
            Assert.Equal((DeployPhase.P7, DeployerErrorCode.CanaryFailed), (r.LastPhase, r.Code));
            Assert.Equal("CanaryFailed: the canary login failed: ad_unavailable", w.Unfinished()!.Failure);

            // The server, its database and its identity are fine, so keeping it comes first. Going back is only the owner's second choice.
            RunInspection refused = await w.InspectAsync();
            Assert.Equal((RunResolution.KeepNewVersion, false, "ad_unavailable"), (refused.Way, refused.LoginProven, refused.LoginCode));
            Assert.Equal(RunResolution.ReturnToPrevious, refused.Alternative);

            // Without an account to try, the owner may keep it, but is told that nobody proved a login.
            RunInspection untried = await w.InspectAsync(withLogin: false);
            Assert.Equal((RunResolution.KeepNewVersion, false, null), (untried.Way, untried.LoginProven, untried.LoginCode));
            Assert.Null(untried.Alternative);

            // The domain is back: the repeated login is the proof that was missing.
            w.Nas.LoginError = null;
            RunInspection proven = await w.InspectAsync();
            Assert.Equal((RunResolution.KeepNewVersion, true, null), (proven.Way, proven.LoginProven, proven.LoginCode));
            await w.ResolveAsync(proven);
            Assert.StartsWith("new-version-kept;login=ok;rights=", w.Nas.Journals().Single().Resolution, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_login_answer_that_is_no_code_never_reaches_the_journal()
        {
            World w = NewWorld();
            w.Nas.LoginError = "ad_unavailable";
            await w.DeployAsync();

            // As long as it is, a journal with it would be too big to be read again, and would block every later run.
            w.Nas.LoginError = new string('a', 70_000);
            RunInspection seen = await w.InspectAsync();
            Assert.Equal("unknown", seen.LoginCode);
            await w.ResolveAsync(seen);
            Assert.StartsWith("new-version-kept;login=unknown;rights=", w.Nas.Journals().Single().Resolution, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("db_ok")]
        [InlineData("role_mapping.loaded")]
        public async Task A_new_version_that_answers_but_reports_a_problem_is_not_offered_as_working_and_not_kept(string problem)
        {
            World w = NewWorld();
            w.Nas.LoginError = "ad_unavailable";
            await w.DeployAsync();
            w.Nas.LoginError = null;
            RunInspection seen = await w.InspectAsync();
            Assert.Equal(RunResolution.KeepNewVersion, seen.Way);

            // It gets worse between the look and the confirmation: the confirmation looks again.
            w.Nas.DbOk = problem != "db_ok";
            w.Nas.LoadedMapping = problem == "db_ok" ? w.Nas.LoadedMapping : null;
            Assert.Equal(DeployerErrorCode.HealthCheckFailed, (await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(seen))).Code);
            Assert.NotNull(w.Unfinished());
            Assert.Equal(RunResolution.ReturnToPrevious, (await w.InspectAsync()).Way);
        }

        [Fact]
        public async Task The_deploy_lock_is_renewed_right_before_every_step_that_stops_replaces_or_starts_something()
        {
            async Task<string> Steps(World w)
            {
                w.Restart();
                RunInspection seen = await w.InspectAsync();
                var steps = new List<string>();
                w.Nas.Intercept = (index, after) =>
                {
                    IReadOnlyList<string> args = w.Nas.Commands[index].Args;
                    string? step = args.FirstOrDefault() is "stop" or "restart" ? args[0] : args.Contains("up") ? "up"
                        : args.Any(a => a.Contains("mv -f -- \"$1\" \"$2\"")) ? "replace" : null;
                    if (!after && step is not null)
                    {
                        steps.Add(step);
                    }
                };
                await w.Recovery().ResolveAsync(w.Unfinished()!, seen, "owner@pc", _ =>
                {
                    steps.Add("renew");
                    return Task.CompletedTask;
                }, CancellationToken.None);
                return string.Join(" ", steps);
            }

            World broken = BrokenWorld();
            await broken.DeployAsync();
            Assert.Equal("renew stop renew replace renew up renew", await Steps(broken));

            World stopped = NewWorld();
            bool dead = false;
            stopped.Nas.Intercept = (index, after) =>
            {
                dead |= after && stopped.Nas.Commands[index].Args.FirstOrDefault() == "load";
                if (dead)
                {
                    throw new DeployerException(DeployerErrorCode.ConnectionFailed, "gone");
                }
            };
            await stopped.DeployAsync();
            Assert.Equal("renew restart renew", await Steps(stopped));
        }

        [Fact]
        public async Task The_second_choice_goes_back_although_the_new_version_answers_because_the_owner_knew_that()
        {
            World w = NewWorld();
            w.Nas.LoginError = "ad_unavailable";
            await w.DeployAsync();
            RunInspection seen = await w.InspectAsync();
            seen.Way = seen.Alternative!.Value;
            await w.ResolveAsync(seen);
            Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0");
            Assert.Null(w.Unfinished());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_new_version_that_works_again_before_the_confirmation_is_not_thrown_away(bool noWayBack)
        {
            World w = BrokenWorld();
            await w.DeployAsync();
            w.Restart();
            if (noWayBack)
            {
                w.Nas.Images.Remove("printwork-server:1.0.0");
            }

            RunInspection seen = await w.InspectAsync();
            Assert.Equal(noWayBack ? RunResolution.RetryInstall : RunResolution.ReturnToPrevious, seen.Way);
            w.Nas.Running = true;
            w.Nas.LoadedMapping = RightsOf(w.Nas);
            w.Nas.Db = (w.Nas.Db.Id, 8, 0, "order-1,order-2,order-3");
            Assert.Equal(DeployerErrorCode.RunChanged, (await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(seen))).Code);
            Assert.True(w.Nas.Running && w.Nas.Container == "1.1.0");
            Assert.Equal("order-1,order-2,order-3", w.Nas.Db.Orders);
            Assert.Equal(RunResolution.KeepNewVersion, (await w.InspectAsync()).Way);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("1.0.0")]
        public async Task An_old_version_somebody_brought_back_before_the_confirmation_is_not_overwritten(string? silent)
        {
            World w = BrokenWorld();
            w.Nas.SilentVersion = silent;
            await w.DeployAsync();
            w.Restart();
            RunInspection seen = await w.InspectAsync();
            w.Nas.Container = "1.0.0";
            w.Nas.Running = true;
            w.Nas.LoadedMapping = RightsOf(w.Nas);
            w.Nas.Db = (w.Nas.Db.Id, 7, 0, "order-1,order-3");
            Assert.Equal(DeployerErrorCode.RunChanged, (await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(seen))).Code);
            Assert.Equal((StatefulNas.DeploymentId, 7, 0, "order-1,order-3"), w.Nas.Db);
        }

        [Theory]
        [InlineData("{ broken")]
        [InlineData(null)]
        public async Task A_role_mapping_file_that_cannot_be_read_is_no_reason_to_give_up_a_server_that_works(string? file)
        {
            World w = NewWorld();
            w.Nas.LoginError = "ad_unavailable";
            await w.DeployAsync();
            w.Nas.LoginError = null;
            if (file is null)
            {
                w.Nas.Nodes.Remove(StatefulNas.Mapping);
            }
            else
            {
                w.Nas.Put(StatefulNas.Mapping, file, "0640");
            }

            RunInspection seen = await w.InspectAsync();
            Assert.Equal((RunResolution.KeepNewVersion, true, true), (seen.Way, seen.RightsNotLoaded, seen.RightsFileInvalid));
            Assert.Equal(DeployerErrorCode.RightsFileInvalid, (await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(seen))).Code);
            Assert.True(w.Nas.Running && w.Nas.Container == "1.1.0");
        }

        [Fact]
        public async Task A_canary_that_lost_its_rights_says_nothing_against_the_new_version()
        {
            World w = NewWorld();
            w.Nas.OnStart = version =>
            {
                if (version == "1.1.0")
                {
                    w.Nas.SaveMappingOnTheServer(StatefulNas.DefaultMapping.Replace(StatefulNas.ManagerSid, "S-1-5-21-1-2-3-1009"));
                }
            };
            await w.DeployAsync();
            RunInspection seen = await w.InspectAsync();
            Assert.Equal((RunResolution.KeepNewVersion, false, "ad_role_unmapped"), (seen.Way, seen.LoginProven, seen.LoginCode));
            Assert.Null(seen.Alternative);
        }

        [Fact]
        public async Task A_lost_connection_is_never_read_as_a_broken_version()
        {
            World w = NewWorld();
            w.Nas.LoginError = "ad_unavailable";
            await w.DeployAsync();
            w.Nas.LoginError = null;
            w.Nas.Intercept = (index, after) =>
            {
                if (w.Nas.Commands[index].Program == "curl")
                {
                    throw new DeployerException(DeployerErrorCode.ConnectionFailed, "gone");
                }
            };
            Assert.Equal(DeployerErrorCode.ConnectionFailed, (await Assert.ThrowsAsync<DeployerException>(() => w.InspectAsync())).Code);
        }

        [Theory]
        [InlineData("writer")]
        [InlineData("identity")]
        [InlineData("schema")]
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
                    throw new DeployerException(DeployerErrorCode.ConfigInvalid, "compose says no");
                }
            };
            DeployResult r = await w.DeployAsync();
            Assert.Equal((DeployOutcome.RollbackFailed, DeployPhase.P5), (r.Outcome, r.LastPhase));
            Assert.NotEqual(old, w.Nas.Text(StatefulNas.Compose));
            Assert.DoesNotContain(w.Nas.Commands, c => c.Args.FirstOrDefault() == "restart");
            Assert.Equal(change == "writer", w.Nas.Running);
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
            RunInspection seen = await w.InspectAsync();
            Assert.Equal(RunResolution.KeepNewVersion, seen.Way);
            Assert.Equal("Office Dept.", Assert.Single(seen.Rights!).Name);
            await w.ResolveAsync(seen);
            Assert.Equal("new-version-kept;login=ok;rights=" + SnapshotService.ComputeRevision(changed) + ";rights-differences=1", w.Nas.Journals().Single().Resolution);
            Assert.True(w.Nas.Running);
        }

        [Fact]
        public async Task A_role_mapping_file_the_server_has_not_loaded_is_reported_and_blocks_the_confirmation()
        {
            World w = NewWorld();
            w.Nas.OnStart = version =>
            {
                if (version == "1.1.0")
                {
                    // Written past the server, which goes on with the old rights.
                    w.Nas.Put(StatefulNas.Mapping, StatefulNas.DefaultMapping.Replace("\"operator\"", "\"coordinator\""), "0640");
                }
            };
            DeployResult r = await w.DeployAsync();
            Assert.Contains("the server has loaded other rights than role-mapping.json on the NAS holds", r.Warnings);
            RunInspection seen = await w.InspectAsync();
            Assert.Equal((RunResolution.KeepNewVersion, true), (seen.Way, seen.RightsNotLoaded));
            Assert.Equal(DeployerErrorCode.RightsNotLoaded, (await Assert.ThrowsAsync<DeployerException>(() => w.ResolveAsync(seen))).Code);
            Assert.True(w.Nas.Running);
            Assert.NotNull(w.Unfinished());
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

        private static readonly ModeDecision FirstInstall = new ModeDecision(DeployMode.Bootstrap, DeploymentIdSource.Generate);

        private World EmptyWorld()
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

        [Fact]
        public async Task A_first_install_that_made_a_database_and_then_failed_is_stopped_and_can_be_deployed_again()
        {
            World w = EmptyWorld();
            w.Nas.OnStart = _ => w.Nas.Running = false;
            Assert.Equal(DeployPhase.P6, (await w.DeployAsync(FirstInstall)).LastPhase);
            w.Restart();
            string id = w.Nas.Db.Id;
            RunInspection seen = await w.InspectAsync();
            Assert.Equal(RunResolution.RetryInstall, seen.Way);
            await w.ResolveAsync(seen);
            w.Candidate = null;
            w.Nas.OnStart = null;
            Assert.True((await w.DeployAsync()).Succeeded);
            Assert.Equal(id, w.Nas.Db.Id);
        }

        [Fact]
        public async Task A_first_install_that_left_containers_but_no_database_takes_them_away_and_can_be_repeated()
        {
            World w = EmptyWorld();
            w.Nas.OnStart = _ =>
            {
                w.Nas.Running = false;
                w.Nas.Nodes.Remove(StatefulNas.Database);
            };
            Assert.Equal(DeployPhase.P6, (await w.DeployAsync(FirstInstall)).LastPhase);
            Assert.Equal("1.1.0", w.Nas.Container);
            w.Restart();
            RunInspection seen = await w.InspectAsync();
            Assert.Equal(RunResolution.NothingInstalled, seen.Way);
            await w.ResolveAsync(seen);
            Assert.Null(w.Nas.Container);

            // The rights this run brought along go with it, so that the next install starts with the ones chosen then.
            Assert.Null(w.Nas.Text(StatefulNas.Mapping));
            w.Nas.OnStart = null;
            w.Candidate = StatefulNas.DefaultMapping.Replace("\"coordinator\"", "\"operator\"");
            Assert.True((await w.DeployAsync(FirstInstall)).Succeeded);
            Assert.Equal(w.Candidate, w.Nas.LoadedMapping);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_role_mapping_that_was_there_before_or_was_edited_since_survives_a_failed_first_install(bool before)
        {
            World w = EmptyWorld();
            if (before)
            {
                w.Nas.Put(StatefulNas.Mapping, StatefulNas.DefaultMapping, "0640");
                w.Candidate = null;
            }

            w.Nas.OnStart = _ =>
            {
                w.Nas.Running = false;
                w.Nas.Nodes.Remove(StatefulNas.Database);
            };
            await w.DeployAsync(FirstInstall);
            w.Restart();
            string kept = before ? StatefulNas.DefaultMapping : StatefulNas.DefaultMapping.Replace("\"operator\"", "\"coordinator\"");
            w.Nas.Put(StatefulNas.Mapping, kept, "0640");
            RunInspection seen = await w.InspectAsync();
            Assert.Equal(RunResolution.NothingInstalled, seen.Way);
            await w.ResolveAsync(seen);
            Assert.Equal(kept, w.Nas.Text(StatefulNas.Mapping));
        }

        [Fact]
        public async Task An_install_over_a_database_that_is_gone_now_never_says_that_nothing_was_installed()
        {
            World w = NewWorld();
            w.Nas.Container = null;
            w.Nas.Running = false;
            w.Nas.Nodes.Remove(StatefulNas.Env);
            w.Nas.OnStart = _ =>
            {
                w.Nas.Running = false;
                w.Nas.Nodes.Remove(StatefulNas.Database);
            };
            await w.DeployAsync(new ModeDecision(DeployMode.Bootstrap, DeploymentIdSource.ReadFromDatabase));
            w.Restart();
            Assert.NotNull(w.Unfinished()!.BackupId);
            Assert.Equal(RunResolution.RetryInstall, (await w.InspectAsync()).Way);
        }

        [Fact]
        public async Task A_first_install_writes_its_mapping_once_and_takes_it_back_when_p5_fails()
        {
            World failing = EmptyWorld();
            failing.Nas.Intercept = (index, after) =>
            {
                if (!after && failing.Nas.Commands[index].Args.Contains("config"))
                {
                    throw new DeployerException(DeployerErrorCode.ConfigInvalid, "compose says no");
                }
            };
            Assert.Equal(DeployPhase.P5, (await failing.DeployAsync(FirstInstall)).LastPhase);
            Assert.Null(failing.Nas.Text(StatefulNas.Mapping));
            Assert.Null(failing.Unfinished());

            // A run that never got as far as a container or a database is closed without a restore.
            World stuck = EmptyWorld();
            stuck.Nas.Intercept = (index, after) =>
            {
                if (!after && stuck.Nas.Commands[index].Args.Contains("up"))
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "port in use");
                }
            };
            Assert.Equal(DeployPhase.P6, (await stuck.DeployAsync(FirstInstall)).LastPhase);
            stuck.Restart();
            RunInspection seen = await stuck.InspectAsync();
            Assert.Equal(RunResolution.NothingInstalled, seen.Way);
            await stuck.ResolveAsync(seen);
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
                Assert.Equal((DeployerErrorCode.DeployStateLost, DeployPhase.P2), (r.Code, r.LastPhase));
                Assert.Equal(left, w.Nas.Fingerprint());
            }
        }

        [Fact]
        public async Task A_deploy_state_of_an_older_deployer_is_moved_aside_unread_and_a_replaced_one_stops_the_run()
        {
            World w = NewWorld();
            w.Nas.Nodes[StatefulNas.State] = new StatefulNas.Node { IsFolder = true, Uid = 1026, Mode = "0700" };
            var planted = new DeploymentJournalRecord("0123456789abcdef0123456789abcdef", "Upgrade", StatefulNas.DeploymentId, "1.0.0", "1.1.0", new string('a', 64),
                "NeedsManualRecovery", "P5", true, 7, 8, true, "planted.sqlite", "20261224T000000Z", null, null, 3, "2026-12-24T00:00:00Z");
            w.Nas.Put(StatefulNas.State + "/journal-" + planted.RunId + ".json", planted.ToJson());
            Assert.True((await w.DeployAsync()).Succeeded);
            Assert.Equal(StatefulNas.State + ".before-", w.Nas.Nodes.Keys.Single(k => k.EndsWith(planted.RunId + ".json", StringComparison.Ordinal)).Substring(0, StatefulNas.State.Length + 8));
            Assert.Equal((0, "0700"), (w.Nas.Nodes[StatefulNas.State].Uid, w.Nas.Nodes[StatefulNas.State].Mode));

            // The PrintWork account owns the parent folder, so it could move the real folder away and offer its own.
            w.Nas.Nodes[StatefulNas.State] = new StatefulNas.Node { IsFolder = true, Uid = 1026, Mode = "0700" };
            Assert.Equal(DeployerErrorCode.DeployStateLost, (await w.DeployAsync()).Code);

            World linked = NewWorld();
            linked.Nas.Nodes[StatefulNas.State] = new StatefulNas.Node { IsFolder = true, IsLink = true, Uid = 0, Mode = "0700" };
            Assert.True((await linked.DeployAsync()).Succeeded);
            Assert.False(linked.Nas.Nodes[StatefulNas.State].IsLink);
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

            // The workshop goes on with the old server: its container keeps the configuration it was made with. The run stays open.
            Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0");
            Assert.NotNull(w.Unfinished());

            w.Restart();
            RunInspection seen = await w.InspectAsync();
            Assert.Equal((RunResolution.ResumePrevious, true), (seen.Way, seen.ConfigurationLost));
            int commands = w.Nas.Commands.Count;
            await w.ResolveAsync(seen);
            Assert.DoesNotContain(w.Nas.Commands.Skip(commands), c => c.Args.FirstOrDefault() is "stop" or "restart" or "compose");
            Assert.StartsWith("previous-version-resumed;configuration-not-restored;", w.Nas.Journals().Single().Resolution, StringComparison.Ordinal);
            Assert.True((await w.DeployAsync()).Succeeded);
        }

        [Fact]
        public async Task An_old_server_whose_database_cannot_be_read_from_outside_is_started_because_it_checks_that_itself()
        {
            World w = NewWorld();
            bool failed = false;
            w.Nas.Intercept = (index, after) =>
            {
                if (failed && !after && w.Nas.Commands[index].Args.Any(a => a.Contains("deployment_identity")))
                {
                    w.Nas.FailAt = index;
                }

                if (!after && w.Nas.Commands[index].Args.FirstOrDefault() == "load")
                {
                    failed = true;
                    throw new DeployerException(DeployerErrorCode.StepFailed, "load failed");
                }
            };
            Assert.Equal(DeployOutcome.Failed, (await w.DeployAsync()).Outcome);
            Assert.True(w.Nas.Running && w.Nas.Container == "1.0.0");
        }

        [Theory]
        [InlineData("22222222-2222-4222-8222-222222222222", 7)]
        [InlineData(StatefulNas.DeploymentId, 8)]
        public async Task An_old_server_is_never_started_on_a_database_that_was_replaced_while_it_was_down(string id, int schema)
        {
            World w = NewWorld();
            w.Nas.Intercept = (index, after) =>
            {
                if (!after && w.Nas.Commands[index].Args.FirstOrDefault() == "load")
                {
                    w.Nas.Db = (id, schema, 0, "order-1");
                    throw new DeployerException(DeployerErrorCode.StepFailed, "load failed");
                }
            };
            Assert.Equal(DeployOutcome.RollbackFailed, (await w.DeployAsync()).Outcome);
            Assert.False(w.Nas.Running);
            Assert.DoesNotContain(w.Nas.Commands, c => c.Args.FirstOrDefault() == "restart");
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
