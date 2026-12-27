using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Nas;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    /// <summary>
    /// The App session from connecting to deploying and closing a run, against <see cref="StatefulNas"/>. No window is opened: the only
    /// question on this path, the confirmation, is answered by the test.
    /// </summary>
    public sealed class DeployerSessionTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "pw-session-tests-" + Guid.NewGuid().ToString("N"));
        private readonly RSA _key = RSA.Create(2048);
        private readonly StatefulNas _nas = new StatefulNas();
        private readonly List<(string Summary, IReadOnlyList<string> Facts)> _asked = new List<(string, IReadOnlyList<string>)>();
        private bool _answer;

        public DeployerSessionTests()
        {
            Directory.CreateDirectory(Packages);
            File.WriteAllText(Path.Combine(Packages, "printwork-server-1.1.0.tar.gz"), "server");
            File.WriteAllText(Path.Combine(Packages, "printwork-thumbs-1.1.0.tar.gz"), "thumbs");
            string client = Path.Combine(Packages, "PrintWork-Portable-1.1.0-x64.zip");
            File.WriteAllText(client, "client");
            File.WriteAllText(Path.Combine(Packages, "release-manifest.json"),
                "{\"latest_version\":\"1.1.0\",\"min_supported_version\":\"1.0.0\",\"filename\":\"PrintWork-Portable-1.1.0-x64.zip\",\"sha256\":\"" + StatefulNas.Sha(File.ReadAllBytes(client)) + "\"}");

            PayloadPackage[] packages = Directory.GetFiles(Packages).Select(f => new PayloadPackage(Path.GetFileName(f),
                new FileInfo(f).Length.ToString(CultureInfo.InvariantCulture), StatefulNas.Sha(File.ReadAllBytes(f)), f.Contains("printwork-server-") ? "8" : null)).ToArray();
            string payload = DeployManifestPayload.Build("1.1.0", "7", "0.8.0", packages);
            string signature = Convert.ToBase64String(_key.SignData(new UTF8Encoding(false).GetBytes(payload), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            File.WriteAllText(Path.Combine(Packages, "deploy-manifest.json"),
                "{\"schema_version\":1,\"version\":\"1.1.0\",\"sequence\":7,\"min_deployer_version\":\"0.8.0\",\"created_utc\":\"2026-12-25T00:00:00Z\",\"packages\":["
                + string.Join(",", packages.Select(p => "{\"name\":\"" + p.Name + "\",\"size\":" + p.Size + ",\"sha256\":\"" + p.Sha256 + "\""
                    + (p.MaxSchemaVersion is null ? string.Empty : ",\"max_schema_version\":" + p.MaxSchemaVersion) + "}"))
                + "],\"signature\":\"" + signature + "\"}");
        }

        public void Dispose()
        {
            _key.Dispose();
            Directory.Delete(_root, true);
        }

        private string Packages => Path.Combine(_root, "packages");

        private string Profile => Path.Combine(_root, "profile");

        private string Log => string.Concat(Directory.GetFiles(Path.Combine(Profile, "logs")).Select(File.ReadAllText));

        private DeployerSession Open() => new DeployerSession(
            Profile,
            () => null,
            (_, __) => Task.FromResult<ISshSession>(_nas),
            new ManifestVerifier(_key.ToXmlString(false), PrintWorkSemVer.Parse("0.8.0")),
            (_, summary, facts, __) =>
            {
                _asked.Add((summary, facts));
                return _answer;
            },
            (_, details, __) =>
            {
                _asked.Add((details, Array.Empty<string>()));
                return _answer;
            })
        {
            PollDelay = (_, __) => Task.CompletedTask,
        };

        private static Task RunHere(Action action)
        {
            action();
            return Task.CompletedTask;
        }

        private static async Task ConnectAsync(DeployerSession session)
        {
            session.Connect.Host = "192.0.2.10";
            session.Connect.Username = "admin";
            session.Connect.Password = "pw-not-logged";
            await session.Connect.ConnectCommand.ExecuteAsync(null);
            Assert.True(session.Connect.IsConnected, session.Connect.Status);
        }

        private async Task DeployAsync(DeployerSession session)
        {
            await PrepareAsync(session);
            Assert.True(session.Review.CanDeploy, session.RolesFeedback);
            await session.Review.DeployCommand.ExecuteAsync(null);
        }

        // The release and the canary, which a restore needs as well.
        private async Task PrepareAsync(DeployerSession session)
        {
            session.PackageFolder = Packages;
            await session.Package.RefreshCommand.ExecuteAsync(null);
            session.Package.SelectedVersion = session.Package.Versions.Single();
            session.Roles.CanaryUsername = "qa";
            session.Roles.CanaryPassword = "canary-not-logged";
            await session.CheckRolesAsync();
            session.PermissionsAcknowledged = true;
        }

        private void AllowRestore() => new SettingsStore(Profile).SaveSettings(new DeployerSettings(
            true, DeployerSettings.DefaultGitHubRepo, DeployerSettings.DefaultSamLdbPath, Array.Empty<string>(), null));

        // The process that deployed is gone and its lock has run out.
        private void Restart()
        {
            _nas.Intercept = null;
            _nas.Clock = _nas.Clock.AddMinutes(31);
        }

        [Fact]
        public async Task A_new_version_that_never_works_has_a_way_out_with_default_settings_and_a_restore_is_none()
        {
            _nas.OnStart = version => _nas.Running = version != "1.1.0";
            using (DeployerSession session = Open())
            {
                await ConnectAsync(session);
                await DeployAsync(session);
                Assert.Equal(DeployPhase.P6, session.Review.Result!.LastPhase);

                // Nobody can work: that is the first thing the banner says, and nothing about rights in use.
                Assert.Equal("PrintWork \u0111ang D\u1eeaNG tr\u00ean NAS, ch\u01b0a ai d\u00f9ng \u0111\u01b0\u1ee3c. L\u01b0\u1ee3t n\u00e2ng c\u1ea5p l\u00ean 1.1.0 ch\u01b0a xong. "
                    + "M\u1edf tab D\u1eef li\u1ec7u v\u00e0 b\u1ea5m X\u1eed l\u00fd l\u01b0\u1ee3t tri\u1ec3n khai d\u1edf.", session.PendingRunWarning);
            }

            Restart();
            AllowRestore();
            using DeployerSession next = Open();
            await ConnectAsync(next);
            await PrepareAsync(next);
            await next.Data.RefreshCommand.ExecuteAsync(null);
            string left = _nas.Fingerprint();
            _answer = true;
            await next.RestoreBackupAsync(next.Data.Backups.Single());
            Assert.Equal(Resources.LocExtension.Status(nameof(DeployerErrorCode.UnfinishedRun)), next.DataFeedback);

            // Looking changes nothing; what is lost, and since when, is said before anything happens.
            _answer = false;
            await next.ResolveRunAsync();
            Assert.Equal(left, _nas.Fingerprint());
            (string summary, IReadOnlyList<string> facts) = Assert.Single(_asked);
            Assert.Contains("L\u1ec7nh t\u1ea1o sau th\u1eddi \u0111i\u1ec3m sao l\u01b0u s\u1ebd m\u1ea5t", summary, StringComparison.Ordinal);
            Assert.StartsWith("Th\u1eddi \u0111i\u1ec3m sao l\u01b0u", facts[0], StringComparison.Ordinal);
            int technical = facts.ToList().IndexOf(Resources.LocExtension.Get("RunTechnical"));
            string runId = _nas.Journals().Single().RunId;
            Assert.True(technical > 0 && facts.Skip(technical).Any(f => f.Contains(runId)) && !facts.Take(technical).Any(f => f.Contains(runId)));
            Assert.Contains(facts.Skip(technical), f => f.Contains("HealthCheckFailed"));

            await Task.Delay(TimeSpan.FromSeconds(1.1));
            _answer = true;
            await next.ResolveRunAsync();
            Assert.True(_nas.Journals().Single().IsTerminal, next.DataFeedback);
            Assert.True(_nas.Running && _nas.Container == "1.0.0");
            Assert.False(next.HasPendingRun);
            Assert.Null(next.Package.SelectedVersion);
        }

        [Theory]
        [InlineData(7, false)]
        [InlineData(8, true)]
        public async Task A_manual_rollback_is_refused_once_the_new_version_has_migrated_the_database(int oldSchema, bool allowed)
        {
            _nas.SchemaOf["1.0.0"] = oldSchema;
            _nas.Db = (StatefulNas.DeploymentId, oldSchema, 0, "order-1");
            using DeployerSession session = Open();
            session.ConfirmRollback = () => true;
            session.OnUiThread = RunHere;
            await ConnectAsync(session);
            await DeployAsync(session);
            Assert.True(session.CanRollback, session.RollbackFeedback);
            Assert.Equal(("1.1.0", 8), (_nas.Container, _nas.Db.Schema));
            string left = _nas.Fingerprint();
            int before = _nas.Commands.Count;

            // The copies of the configuration are kept in a folder named after the second.
            await Task.Delay(TimeSpan.FromSeconds(1.1));
            await session.RollbackAsync();
            Assert.Equal(allowed ? Resources.LocExtension.Format("RollbackDone", "1.0.0") : Resources.LocExtension.Status(nameof(DeployerErrorCode.RestoreBlocked)),
                session.RollbackFeedback);
            Assert.Equal((allowed ? "1.0.0" : "1.1.0", true, "order-1"), (_nas.Container, _nas.Running, _nas.Db.Orders));
            if (!allowed)
            {
                Assert.Equal(left, _nas.Fingerprint());
                Assert.DoesNotContain(_nas.Commands.Skip(before), c => c.Args.FirstOrDefault() is "stop" or "restart" or "compose");
            }
        }

        [Fact]
        public async Task A_manual_rollback_that_is_not_confirmed_changes_nothing()
        {
            _nas.SchemaOf["1.0.0"] = 8;
            _nas.Db = (StatefulNas.DeploymentId, 8, 0, "order-1");
            using DeployerSession session = Open();
            Assert.Null(session.ConfirmRollback);
            session.ConfirmRollback = () => false;
            session.OnUiThread = RunHere;
            await ConnectAsync(session);
            await DeployAsync(session);
            Assert.True(session.CanRollback, session.RollbackFeedback);
            string left = _nas.Fingerprint();

            // Without this wait a rollback would stop by itself: its copies of the configuration need a new second.
            await Task.Delay(TimeSpan.FromSeconds(1.1));
            await session.RollbackAsync();
            Assert.Equal(left, _nas.Fingerprint());
            Assert.True(session.CanRollback);
        }

        [Fact]
        public async Task A_restore_never_installs_a_prepared_copy_that_changed_before_the_server_was_down()
        {
            AllowRestore();
            using (DeployerSession session = Open())
            {
                await ConnectAsync(session);
                await DeployAsync(session);
            }

            using DeployerSession next = Open();
            await ConnectAsync(next);
            await PrepareAsync(next);
            await next.Data.BackUpNowCommand.ExecuteAsync(null);
            BackupEntry backup = next.Data.Backups.Single(b => b.Name.Contains("-s8-"));
            _nas.Intercept = (index, after) =>
            {
                if (!after && _nas.Commands[index].Args.FirstOrDefault() == "stop")
                {
                    string stage = _nas.Nodes.Keys.Single(k => k.Contains("/data/.restore-"));
                    _nas.Put(stage, _nas.Text(stage)!.Replace("order-1", "order-x"));
                }
            };
            await Task.Delay(TimeSpan.FromSeconds(1.1));
            _answer = true;
            await next.RestoreBackupAsync(backup);
            Assert.Equal(Resources.LocExtension.Status(nameof(DeployerErrorCode.BackupInvalid)), next.DataFeedback);
            Assert.Equal("order-1", _nas.Db.Orders);
            Assert.True(_nas.Running);
        }

        [Fact]
        public async Task A_way_back_uses_the_installed_account_and_never_touches_a_container_of_another_project()
        {
            _nas.OnStart = version => _nas.Running = version != "1.1.0";
            using DeployerSession session = Open();
            await ConnectAsync(session);
            await DeployAsync(session);

            // Edited on the Advanced tab, never installed.
            session.Advanced.Settings.PrintworkUid = 9999;
            _nas.Project = "/volume1/other";
            string left = _nas.Fingerprint();
            _answer = true;
            await session.ResolveRunAsync();
            Assert.Empty(_asked);
            Assert.Equal(Resources.LocExtension.Status(nameof(DeployerErrorCode.ConfigInvalid)), session.DataFeedback);
            Assert.Equal(left, _nas.Fingerprint());

            _nas.Project = StatefulNas.Home;
            await Task.Delay(TimeSpan.FromSeconds(1.1));
            await session.ResolveRunAsync();
            Assert.True(_nas.Running && _nas.Container == "1.0.0", session.DataFeedback);
            Assert.Equal((1026, 1026, 1026), (_nas.Nodes[StatefulNas.Env].Uid, _nas.Nodes[StatefulNas.Compose].Uid, _nas.Nodes[StatefulNas.Database].Uid));
        }

        [Fact]
        public async Task A_first_install_that_left_a_container_but_no_database_can_be_connected_to_and_closed()
        {
            foreach (string path in new[] { StatefulNas.Env, StatefulNas.Compose, StatefulNas.Production, StatefulNas.Mapping, StatefulNas.Database })
            {
                _nas.Nodes.Remove(path);
            }

            _nas.Container = "1.1.0";
            _nas.Running = false;
            using DeployerSession next = Open();
            next.Connect.Host = "192.0.2.10";
            next.Connect.Username = "admin";
            next.Connect.Password = "pw-not-logged";
            await next.Connect.ConnectCommand.ExecuteAsync(null);
            Assert.False(next.Connect.IsConnected, "containers of somebody else must still be refused");

            var run = new DeploymentJournalRecord("0123456789abcdef0123456789abcdef", "Bootstrap", null, null, "1.1.0", new string('a', 64), "NeedsManualRecovery", "P5",
                true, null, 8, null, null, null, null, null, 3, "2026-12-25T00:00:00Z");
            _nas.Nodes[StatefulNas.State] = new StatefulNas.Node { IsFolder = true, Mode = "0700" };
            _nas.Put(StatefulNas.State + "/journal-" + run.RunId + ".json", run.ToJson(), "0600", 0);
            await ConnectAsync(next);
            Assert.True(next.HasPendingRun);
            _answer = true;
            await next.ResolveRunAsync();
            Assert.Null(_nas.Container);
            Assert.False(next.HasPendingRun, next.DataFeedback);
        }

        [Fact]
        public async Task The_log_masks_every_password_of_the_session_should_one_ever_be_in_a_message()
        {
            using DeployerSession session = Open();
            await ConnectAsync(session);
            session.Roles.CanaryPassword = "canary-not-logged";
            session.SmbPassword = "smb-not-logged";
            session.WorkshopPassword = "workshop-not-logged";
            session.MakeLog().Write("WARN", "sudo pw-not-logged, canary-not-logged, smb-not-logged, workshop-not-logged");
            Assert.Contains(" WARN sudo ***, ***, ***, ***\n", Log, StringComparison.Ordinal);
        }

        [Fact]
        public async Task A_run_whose_state_cannot_be_read_afterwards_still_leaves_a_warning_on_this_pc()
        {
            using (DeployerSession session = Open())
            {
                await ConnectAsync(session);
                bool dead = false;
                _nas.Intercept = (index, after) =>
                {
                    dead |= after && _nas.Commands[index].Args.Contains("up");
                    if (dead)
                    {
                        throw new DeployerException(DeployerErrorCode.ConnectionFailed, "gone");
                    }
                };
                await DeployAsync(session);
                Assert.True(session.HasPendingRun);
            }

            using (DeployerSession offline = Open())
            {
                Assert.Contains("1.1.0", offline.PendingRunWarning, StringComparison.Ordinal);
            }

            // A PC without that memory at least says that it does not know.
            File.Delete(Path.Combine(Profile, "pending-run.txt"));
            Restart();
            _nas.Intercept = (index, after) =>
            {
                if (!after && _nas.Commands[index].Args.Any(a => a.Contains("/journal-")))
                {
                    _nas.FailAt = index;
                }
            };
            using DeployerSession other = Open();
            await ConnectAsync(other);
            Assert.Equal(Resources.LocExtension.Format("PendingRunUnread", "NAS"), other.PendingRunWarning);
        }

        [Theory]
        [InlineData("{ cut off")]
        [InlineData("{}")]
        public async Task A_damaged_journal_is_set_aside_after_a_confirmation_and_nothing_else_is_touched(string damaged)
        {
            using (DeployerSession session = Open())
            {
                await ConnectAsync(session);
                await DeployAsync(session);
            }

            string good = _nas.Nodes.Keys.Single(k => k.StartsWith(StatefulNas.State + "/journal-", StringComparison.Ordinal));
            string bad = StatefulNas.State + "/journal-0123456789abcdef0123456789abcdef.json";
            _nas.Put(bad, damaged, "0600", 0);
            using DeployerSession next = Open();
            await ConnectAsync(next);
            Assert.Equal(Resources.LocExtension.Status(nameof(DeployerErrorCode.DeployStateLost)), next.PendingRunWarning);
            _answer = false;
            await next.ResolveRunAsync();
            Assert.Equal(damaged, _nas.Text(bad));
            Assert.Equal(new[] { bad }, Assert.Single(_asked).Facts);

            _answer = true;
            await next.ResolveRunAsync();
            Assert.False(next.HasPendingRun, next.DataFeedback);
            Assert.Contains(" INFO deploy-state-recreated files=" + bad + "\n", Log, StringComparison.Ordinal);
            string aside = _nas.Nodes.Keys.Single(k => k.StartsWith(bad + ".unreadable-", StringComparison.Ordinal));
            Assert.Matches(@"\.unreadable-[0-9]{8}T[0-9]{6}Z\z", aside);
            Assert.Equal(damaged, _nas.Text(aside));
            Assert.NotNull(_nas.Text(good));
        }

        [Fact]
        public async Task A_journal_of_a_newer_deployer_is_not_damaged_and_never_set_aside()
        {
            using (DeployerSession session = Open())
            {
                await ConnectAsync(session);
                await DeployAsync(session);
            }

            string newer = StatefulNas.State + "/journal-0123456789abcdef0123456789abcdef.json";
            _nas.Put(newer, "{\"schema_version\":2}", "0600", 0);
            using DeployerSession next = Open();
            await ConnectAsync(next);
            string text = Resources.LocExtension.Status(nameof(DeployerErrorCode.DeployStateNewer));
            Assert.NotEqual(Resources.LocExtension.Status(nameof(DeployerErrorCode.StepFailed)), text);
            Assert.Equal(text, next.PendingRunWarning);
            _answer = true;
            await next.ResolveRunAsync();
            Assert.Empty(_asked);
            Assert.Equal(text, next.DataFeedback);

            // Not even next to one that really is damaged, whichever is read first.
            foreach (string id in new[] { "00000000000000000000000000000000", "ffffffffffffffffffffffffffffffff" })
            {
                string bad = StatefulNas.State + "/journal-" + id + ".json";
                _nas.Put(bad, "{ cut off", "0600", 0);
                await next.ResolveRunAsync();
                Assert.Empty(_asked);
                Assert.NotNull(_nas.Text(bad));
                Assert.NotNull(_nas.Text(newer));
                _nas.Nodes.Remove(bad);
            }
        }

        [Fact]
        public async Task A_journal_that_ssh_did_not_deliver_is_never_set_aside()
        {
            using DeployerSession session = Open();
            await ConnectAsync(session);
            await DeployAsync(session);
            string journal = _nas.Nodes.Keys.Single(k => k.StartsWith(StatefulNas.State + "/journal-", StringComparison.Ordinal));
            _nas.Intercept = (index, after) =>
            {
                if (!after && _nas.Commands[index].Args.Any(a => a == journal))
                {
                    _nas.FailAt = index;
                }
            };
            _answer = true;
            await session.ResolveRunAsync();
            Assert.Empty(_asked);
            Assert.NotNull(_nas.Text(journal));
        }

        [Fact]
        public async Task A_lost_deploy_state_is_explained_and_made_again_after_a_confirmation()
        {
            using (DeployerSession session = Open())
            {
                await ConnectAsync(session);
                await DeployAsync(session);
            }

            foreach (string path in _nas.Nodes.Keys.Where(k => k.StartsWith(StatefulNas.State, StringComparison.Ordinal)).ToArray())
            {
                _nas.Nodes.Remove(path);
            }

            string text = Resources.LocExtension.Status(nameof(DeployerErrorCode.DeployStateLost));
            using DeployerSession next = Open();
            await ConnectAsync(next);
            Assert.Equal(text, next.PendingRunWarning);
            await DeployAsync(next);
            Assert.Equal((DeployPhase.P2, DeployerErrorCode.DeployStateLost), (next.Review.Result!.LastPhase, next.Review.Result.Code!.Value));

            _answer = false;
            await next.ResolveRunAsync();
            Assert.Equal(new[] { StatefulNas.State }, Assert.Single(_asked).Facts);
            Assert.DoesNotContain(StatefulNas.State, _nas.Nodes.Keys);
            _answer = true;
            await next.ResolveRunAsync();
            Assert.False(next.HasPendingRun, next.DataFeedback);
            Assert.Equal((0, "0700"), (_nas.Nodes[StatefulNas.State].Uid, _nas.Nodes[StatefulNas.State].Mode));

            await ConnectAsync(next);
            await DeployAsync(next);
            Assert.Equal(DeployOutcome.KeptNewVersion, next.Review.Result!.Outcome);
        }

        [Fact]
        public async Task Going_back_from_a_version_that_works_without_logins_is_asked_separately_and_only_after_no()
        {
            _nas.LoginError = "ad_unavailable";
            using DeployerSession session = Open();
            await ConnectAsync(session);
            await DeployAsync(session);
            string left = _nas.Fingerprint();
            _answer = false;
            await session.ResolveRunAsync();
            Assert.Equal(new[] { "KeepNewVersion", "ReturnInstead" }.Select(k => Resources.LocExtension.Format("ResolveRun_" + k, "1.0.0", "1.1.0")), _asked.Select(a => a.Summary));
            Assert.Contains(Resources.LocExtension.Get("ReturnHint"), _asked[0].Facts);
            Assert.All(_asked, a => Assert.Contains(a.Facts, f => f.Contains("ad_unavailable")));
            Assert.Equal(left, _nas.Fingerprint());

            _asked.Clear();
            _answer = true;
            await session.ResolveRunAsync();
            Assert.Single(_asked);
            Assert.True(_nas.Running && _nas.Container == "1.1.0");
        }

        private static string ProductionBecameManager =>
            Resources.LocExtension.Format("RightsDifference", "Production Dept.", Resources.LocExtension.Get("Operator"), Resources.LocExtension.Get("Manager"));

        private static string ManagerEdit => StatefulNas.DefaultMapping.Replace("\"operator\"", "\"manager\"");

        [Theory]
        [InlineData("load")]
        [InlineData(".backup ")]
        public async Task Rights_edited_while_the_server_was_down_are_shown_like_a_mismatch_at_p7(string step)
        {
            using DeployerSession session = Open();
            await ConnectAsync(session);
            _nas.Intercept = (index, after) =>
            {
                if (!after && _nas.Commands[index].Args.Any(a => a.StartsWith(step, StringComparison.Ordinal)))
                {
                    _nas.Put(StatefulNas.Mapping, ManagerEdit, "0640");
                    if (step == "load")
                    {
                        throw new DeployerException(DeployerErrorCode.StepFailed, "failed");
                    }
                }
            };
            await DeployAsync(session);
            Assert.True(_nas.Running && _nas.Container == "1.0.0");
            string changed = ProductionBecameManager;
            Assert.Equal(Resources.LocExtension.Format("PendingRun", "1.1.0", "NAS") + " " + Resources.LocExtension.Format("PendingRunRights", changed), session.PendingRunWarning);

            Restart();
            _answer = true;
            await session.ResolveRunAsync();
            Assert.Contains(changed, Assert.Single(_asked).Facts);
            Assert.DoesNotContain(Resources.LocExtension.Get("RightsNotReported"), _asked[0].Facts);
            Assert.False(session.HasPendingRun, session.DataFeedback);
            Assert.True(_nas.Running);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task An_old_version_that_reports_no_rights_can_be_closed_on_and_the_owner_reads_that_it_does_not(bool died)
        {
            string line = Resources.LocExtension.Get("RightsNotReported");
            _nas.SilentVersion = "1.0.0";
            using DeployerSession session = Open();
            await ConnectAsync(session);
            bool dead = false;
            _nas.Intercept = (index, after) =>
            {
                if (dead || (!after && _nas.Commands[index].Args.FirstOrDefault() == "load"))
                {
                    dead = died;
                    _nas.Put(StatefulNas.Mapping, ManagerEdit, "0640");
                    throw new DeployerException(died ? DeployerErrorCode.ConnectionFailed : DeployerErrorCode.StepFailed, "failed");
                }
            };
            await DeployAsync(session);
            Assert.Equal(!died, _nas.Running);
            Restart();
            await ConnectAsync(session);
            Assert.Equal(died ? Resources.LocExtension.Format("PendingRunDown", "1.1.0", "NAS")
                : Resources.LocExtension.Format("PendingRun", "1.1.0", "NAS") + " " + Resources.LocExtension.Format("PendingRunRights", ProductionBecameManager) + " " + line,
                session.PendingRunWarning);

            // A server that is down cannot be asked before it runs again: then the closing message says it.
            _answer = true;
            await session.ResolveRunAsync();
            IReadOnlyList<string> facts = Assert.Single(_asked).Facts;
            Assert.Contains(ProductionBecameManager, facts);
            Assert.Equal(!died, facts.Contains(line));
            Assert.Equal(Resources.LocExtension.Get("ResolveRunDone") + " " + line, session.DataFeedback);
            Assert.False(session.HasPendingRun);
            Assert.True(_nas.Running);
            Assert.Contains(" run-resolved rights-in-use=not-reported\n", Log, StringComparison.Ordinal);
        }

        [Theory]
        [InlineData("stop")]
        [InlineData(".backup ")]
        [InlineData("load")]
        public async Task A_stopped_server_with_a_broken_rights_file_says_how_to_repair_it_from_the_copy_of_p3(string step)
        {
            using DeployerSession session = Open();
            await ConnectAsync(session);
            _nas.Intercept = (index, after) =>
            {
                if (after == (step == "stop") && _nas.Commands[index].Args.Any(a => a.StartsWith(step, StringComparison.Ordinal)))
                {
                    _nas.Put(StatefulNas.Mapping, "{ broken", "0640");
                    if (step == "load")
                    {
                        throw new DeployerException(DeployerErrorCode.StepFailed, "failed");
                    }
                }
            };
            await DeployAsync(session);
            Assert.False(_nas.Running);
            string invalid = Resources.LocExtension.Get("RightsFileInvalid");
            Assert.Equal(Resources.LocExtension.Format("PendingRunDown", "1.1.0", "NAS") + " " + invalid, session.PendingRunWarning);
            Restart();
            _answer = true;
            await session.ResolveRunAsync();
            Assert.Empty(_asked);
            Assert.False(_nas.Running);

            // The command that is shown puts back the rights the server was stopped with.
            string copy = StatefulNas.State + "/" + _nas.Journals().Single().SnapshotFolder + "/role-mapping.json";
            Assert.Equal(invalid + " " + Resources.LocExtension.Get("RightsFileRepair"), session.DataFeedback);
            Assert.Equal("sudo install -T -m 0640 -o 1026 -g 100 " + copy + " " + StatefulNas.Mapping, session.RepairCommand);
            _nas.Put(StatefulNas.Mapping, _nas.Text(copy)!, "0640");
            await session.ResolveRunAsync();
            Assert.False(session.HasPendingRun, session.DataFeedback);
            Assert.Equal((StatefulNas.DefaultMapping, string.Empty), (_nas.LoadedMapping, session.RepairCommand));
        }

        [Fact]
        public async Task A_running_server_with_a_broken_rights_file_is_not_to_be_restarted_before_the_repair()
        {
            _nas.LoginError = "ad_unavailable";
            using DeployerSession session = Open();
            await ConnectAsync(session);
            await DeployAsync(session);
            _nas.LoginError = null;
            _nas.Put(StatefulNas.Mapping, "{ broken", "0640");
            string running = Resources.LocExtension.Get("RightsFileInvalidRunning");
            _answer = true;
            await session.ResolveRunAsync();
            Assert.Empty(_asked);
            Assert.StartsWith(running + " " + Resources.LocExtension.Get("RightsFileRepair"), session.DataFeedback, StringComparison.Ordinal);
            await ConnectAsync(session);
            Assert.EndsWith(" " + running, session.PendingRunWarning, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Rights_changed_while_a_run_is_being_closed_are_named_at_once_and_the_server_runs()
        {
            using DeployerSession session = Open();
            await ConnectAsync(session);
            bool dead = false;
            _nas.Intercept = (index, after) =>
            {
                dead |= after && _nas.Commands[index].Args.FirstOrDefault() == "load";
                if (dead)
                {
                    throw new DeployerException(DeployerErrorCode.ConnectionFailed, "gone");
                }
            };
            await DeployAsync(session);
            Restart();
            _nas.Intercept = (index, after) =>
            {
                if (!after && _nas.Commands[index].Args.FirstOrDefault() == "restart")
                {
                    _nas.Put(StatefulNas.Mapping, ManagerEdit, "0640");
                }
            };
            _answer = true;
            await session.ResolveRunAsync();
            Assert.Equal(Resources.LocExtension.Status(nameof(DeployerErrorCode.RightsChanged)), session.DataFeedback);
            Assert.True(_nas.Running && _nas.Container == "1.0.0");
            Assert.Equal(Resources.LocExtension.Format("PendingRun", "1.1.0", "NAS") + " " + Resources.LocExtension.Format("PendingRunRights", ProductionBecameManager), session.PendingRunWarning);
        }

        [Fact]
        public async Task After_a_return_that_failed_the_owner_is_told_where_the_newer_data_is()
        {
            _nas.OnStart = version => _nas.Running = version != "1.1.0";
            using DeployerSession session = Open();
            await ConnectAsync(session);
            await DeployAsync(session);
            Restart();
            _nas.Intercept = (index, after) =>
            {
                if (!after && _nas.Commands[index].Args.Contains("up"))
                {
                    _nas.FailAt = index;
                }
            };
            _answer = true;
            await Task.Delay(TimeSpan.FromSeconds(1.1));
            await session.ResolveRunAsync();
            Assert.Equal(Resources.LocExtension.Status(nameof(DeployerErrorCode.StepFailed)), session.DataFeedback);
            string kept = Path.GetFileName(_nas.Nodes.Keys.Single(k => k.Contains("/backup/printwork-db-1.1.0-") && k.EndsWith(".sqlite", StringComparison.Ordinal)));

            _asked.Clear();
            await session.ResolveRunAsync();
            (string summary, IReadOnlyList<string> facts) = Assert.Single(_asked);
            Assert.Equal(Resources.LocExtension.Format("ResolveRun_RetryInstall", "1.0.0", "1.1.0"), summary);
            Assert.Equal(Resources.LocExtension.Format("RunKeptDatabase", kept), facts[0]);
            Assert.Equal((true, kept), (_nas.Journals().Single().IsTerminal, _nas.Journals().Single().KeptDatabase));
        }

        [Theory]
        [InlineData(false, null, false)]
        [InlineData(true, null, true)]
        [InlineData(true, "1.0.0", false)]
        public async Task An_upgrade_that_will_put_edited_rights_into_effect_says_so_first_and_goes_on(bool edited, string? silent, bool told)
        {
            // An old version that does not report its rights gives nothing to compare, so nothing is claimed.
            _nas.SilentVersion = silent;
            if (edited)
            {
                _nas.Put(StatefulNas.Mapping, ManagerEdit, "0640");
            }

            using DeployerSession session = Open();
            await ConnectAsync(session);
            await DeployAsync(session);
            Assert.Equal(DeployOutcome.KeptNewVersion, session.Review.Result!.Outcome);
            int notice = Log.IndexOf(" INFO RightsTakeEffect\n", StringComparison.Ordinal);
            Assert.Equal(told, notice >= 0 && notice < Log.IndexOf(" INFO P1\n", StringComparison.Ordinal));
        }

        [Fact]
        public async Task The_banner_says_when_the_server_uses_other_rights_than_the_file_holds()
        {
            _nas.LoginError = "ad_unavailable";
            using DeployerSession session = Open();
            await ConnectAsync(session);
            await DeployAsync(session);
            Assert.DoesNotContain(Resources.LocExtension.Get("PendingRunRightsNotLoaded"), session.PendingRunWarning, StringComparison.Ordinal);
            _nas.Put(StatefulNas.Mapping, StatefulNas.DefaultMapping.Replace("\"operator\"", "\"manager\""), "0640");
            await ConnectAsync(session);
            Assert.EndsWith(" " + Resources.LocExtension.Get("PendingRunRightsNotLoaded"), session.PendingRunWarning, StringComparison.Ordinal);
            Assert.DoesNotContain("Production Dept.", session.PendingRunWarning, StringComparison.Ordinal);

            // The connection itself reads the file first; only the later read, for the banner, fails here.
            int reads = 0;
            _nas.Intercept = (index, after) =>
            {
                if (!after && _nas.Commands[index].Args.Any(a => a == StatefulNas.Mapping) && ++reads == 2)
                {
                    _nas.FailAt = index;
                }
            };
            await ConnectAsync(session);
            Assert.EndsWith(" " + Resources.LocExtension.Get("RightsNotCompared"), session.PendingRunWarning, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Rights_that_the_server_has_not_loaded_are_never_confirmed_and_the_server_keeps_running()
        {
            _nas.LoginError = "ad_unavailable";
            using DeployerSession session = Open();
            await ConnectAsync(session);
            await DeployAsync(session);
            _nas.LoginError = null;
            _nas.Put(StatefulNas.Mapping, StatefulNas.DefaultMapping.Replace("\"operator\"", "\"manager\""), "0640");
            _answer = true;
            await session.ResolveRunAsync();
            Assert.Empty(_asked);
            Assert.Equal(Resources.LocExtension.Status(nameof(DeployerErrorCode.RightsNotLoaded)), session.DataFeedback);
            Assert.True(_nas.Running);
            Assert.False(_nas.Journals().Single().IsTerminal);
        }

        [Fact]
        public async Task A_kept_version_never_claims_a_login_that_failed_and_says_that_workstations_have_no_update()
        {
            _nas.LoginError = "ad_unavailable";
            using DeployerSession session = Open();
            await ConnectAsync(session);
            await DeployAsync(session);
            Assert.Equal(DeployPhase.P7, session.Review.Result!.LastPhase);

            // The canary of this session is not there after a restart, so the login cannot be repeated.
            session.Roles.CanaryPassword = string.Empty;
            _answer = true;
            await session.ResolveRunAsync();
            (string summary, IReadOnlyList<string> facts) = Assert.Single(_asked);
            Assert.DoesNotContain("\u0111\u1ea1t ki\u1ec3m tra", summary, StringComparison.Ordinal);
            Assert.Equal(Resources.LocExtension.Get("LoginNotRepeated"), facts[0]);
            Assert.Contains(facts, f => f.Contains("ad_unavailable"));
            Assert.Equal(Resources.LocExtension.Format("ResolveRunDone_KeepNewVersion", "1.1.0"), session.DataFeedback);
            Assert.True(_nas.Running && _nas.Container == "1.1.0");
        }

        [Fact]
        public async Task A_backup_with_an_unfinished_role_mapping_change_is_refused_before_anything_is_asked_or_stopped()
        {
            AllowRestore();
            using (DeployerSession session = Open())
            {
                await ConnectAsync(session);
                await DeployAsync(session);
                Assert.Equal(DeployOutcome.KeptNewVersion, session.Review.Result!.Outcome);
            }

            using DeployerSession next = Open();
            await ConnectAsync(next);
            await PrepareAsync(next);
            _nas.Db = (StatefulNas.DeploymentId, 8, 1, "order-1");
            await next.Data.BackUpNowCommand.ExecuteAsync(null);
            _nas.Db = (StatefulNas.DeploymentId, 8, 0, "order-1");
            BackupEntry backup = next.Data.Backups.Single(b => b.Name.Contains("-s8-"));
            string left = _nas.Fingerprint();
            _answer = true;
            await next.RestoreBackupAsync(backup);
            Assert.Empty(_asked);
            Assert.Equal(Resources.LocExtension.Status(nameof(DeployerErrorCode.BackupInvalid)), next.DataFeedback);
            Assert.Equal(left, _nas.Fingerprint());
        }

        [Theory]
        [InlineData("https://10.0.0.10:8443/", "EndpointsExported")]
        [InlineData("https://198.51.100.7:8443/", "EndpointNameUnknown")]
        public void The_catalog_for_workstations_asks_for_the_certificate_name_of_an_unknown_numeric_address(string office, string told)
        {
            using DeployerSession session = Open();
            var steps = new List<string>();
            session.ExportEndpoints("77dd6a1d-342f-4ae7-a534-b27334063f13", new Uri(office), null, null, new Steps(steps));

            Assert.Equal(told, Assert.Single(steps));
            Assert.Equal(told == "EndpointsExported", File.Exists(Path.Combine(Profile, "export", "trusted-endpoints.json")));
            Assert.NotEqual(Resources.LocExtension.Status(nameof(DeployerErrorCode.StepFailed)), Resources.LocExtension.Status(told));
        }

        private sealed class Steps : IProgress<string>
        {
            private readonly List<string> _seen;

            public Steps(List<string> seen) => _seen = seen;

            public void Report(string value) => _seen.Add(value);
        }

        [Fact]
        public async Task A_deployment_is_logged_from_its_first_phase_and_gets_past_it()
        {
            using DeployerSession session = Open();
            await ConnectAsync(session);
            _nas.Images.Remove("printwork-server:1.0.0");
            await DeployAsync(session);

            // The old image is gone, so P3 cannot back up: far enough to write every kind of line.
            DeployResult result = session.Review.Result!;
            Assert.True((DeployPhase.P3, DeployerErrorCode.BackupInvalid) == (result.LastPhase, result.Code!.Value), result.LastPhase + " " + result.Message + " after " + _nas.Commands.Last() + string.Join(" ", _nas.Commands.Last().Args));
            foreach (string line in new[] { " INFO PermissionWarningsAcknowledged", " INFO P1", " INFO P3", " INFO Failed", " INFO BackupInvalid" })
            {
                Assert.Contains(line + "\n", Log, StringComparison.Ordinal);
            }

            Assert.DoesNotContain("not-logged", Log, StringComparison.Ordinal);
            Assert.True(_nas.Running);
            Assert.False(session.HasPendingRun);
        }

        [Fact]
        public async Task A_rights_mismatch_is_shown_at_every_start_until_the_owner_closes_the_run_and_the_server_keeps_running()
        {
            string changed = StatefulNas.DefaultMapping.Replace("\"role\":\"coordinator\"", "\"role\":\"manager\"");
            _nas.OnStart = version =>
            {
                if (version == "1.1.0")
                {
                    _nas.SaveMappingOnTheServer(changed);
                }
            };
            string warning;
            using (DeployerSession session = Open())
            {
                Assert.False(session.HasPendingRun);
                await ConnectAsync(session);
                await DeployAsync(session);
                Assert.Equal(DeployPhase.P7, session.Review.Result!.LastPhase);
                warning = session.PendingRunWarning;
            }

            // Who, before and now, that the server still runs, and when to handle it.
            foreach (string part in new[] { "Office Dept. (tr\u01b0\u1edbc: \u0110i\u1ec1u ph\u1ed1i vi\u00ean, nay: Qu\u1ea3n l\u00fd s\u1ea3n xu\u1ea5t)", "v\u1eabn \u0111ang ch\u1ea1y", "sau ca l\u00e0m vi\u1ec7c" })
            {
                Assert.Contains(part, warning, StringComparison.Ordinal);
            }

            Assert.Contains(" WARN rights differ for Office Dept.: coordinator before, manager now\n", Log, StringComparison.Ordinal);

            for (int start = 1; start <= 2; start++)
            {
                using DeployerSession again = Open();
                Assert.Equal(warning, again.PendingRunWarning);
                await ConnectAsync(again);
                Assert.Equal(warning, again.PendingRunWarning);

                // Looking without confirming closes nothing.
                _answer = false;
                await again.ResolveRunAsync();
                Assert.Equal(warning, again.PendingRunWarning);
                Assert.Single(_nas.Journals(), j => !j.IsTerminal);
                Assert.Contains(_asked.Last().Facts, f => f.Contains("Office Dept."));
            }

            // Another PC that never saw the run learns of it from the NAS.
            File.Delete(Path.Combine(Profile, "pending-run.txt"));
            int before = _nas.Commands.Count;
            using (DeployerSession closing = Open())
            {
                Assert.False(closing.HasPendingRun);
                await ConnectAsync(closing);
                Assert.Equal(warning, closing.PendingRunWarning);
                _answer = true;
                await closing.ResolveRunAsync();
                Assert.False(closing.HasPendingRun);
                Assert.Equal("admin@" + Environment.MachineName + " (" + Environment.UserName + ")", _nas.Journals().Single().ResolvedBy);
            }

            Assert.DoesNotContain(_nas.Commands.Skip(before), c => c.Args.FirstOrDefault() is "stop" or "restart" or "compose");
            Assert.True(_nas.Running && _nas.Container == "1.1.0");
            using DeployerSession last = Open();
            Assert.False(last.HasPendingRun);
        }

        [Fact]
        public async Task A_run_that_died_with_the_server_stopped_is_put_right_from_the_data_tab()
        {
            using (DeployerSession session = Open())
            {
                await ConnectAsync(session);
                bool dead = false;
                _nas.Intercept = (index, after) =>
                {
                    dead |= after && _nas.Commands[index].Args.FirstOrDefault() == "load";
                    if (dead)
                    {
                        throw new DeployerException(DeployerErrorCode.ConnectionFailed, "gone");
                    }
                };
                await DeployAsync(session);
                Assert.Equal(DeployOutcome.LockLost, session.Review.Result!.Outcome);
            }

            Assert.False(_nas.Running);
            Restart();
            using DeployerSession next = Open();
            await ConnectAsync(next);
            Assert.True(next.HasPendingRun && next.CanResolveRun);
            Assert.Equal(Resources.LocExtension.Format("PendingRunDown", "1.1.0", "NAS"), next.PendingRunWarning);
            _answer = true;
            await next.ResolveRunAsync();
            Assert.False(next.HasPendingRun, next.DataFeedback);
            Assert.True(_nas.Running && _nas.Container == "1.0.0");
        }
    }
}
