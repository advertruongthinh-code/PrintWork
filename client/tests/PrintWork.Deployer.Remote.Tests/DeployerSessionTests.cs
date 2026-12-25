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
            });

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

        [Fact]
        public async Task A_run_whose_new_version_never_started_is_closed_only_by_a_confirmed_restore()
        {
            AllowRestore();
            using (DeployerSession session = Open())
            {
                await ConnectAsync(session);
                bool dead = false;
                _nas.Intercept = (index, _) =>
                {
                    dead |= _nas.Commands[index].Args.Contains("up");
                    if (dead)
                    {
                        throw new DeployerException(DeployerErrorCode.ConnectionFailed, "gone");
                    }
                };
                await DeployAsync(session);
            }

            _nas.Intercept = null;
            _nas.Clock = _nas.Clock.AddMinutes(31);
            Assert.Equal(("1.0.0", false), (_nas.Container, _nas.Running));
            using DeployerSession next = Open();
            await ConnectAsync(next);
            await PrepareAsync(next);
            string left = _nas.Fingerprint();
            _answer = true;
            await next.ResolveRunAsync();
            Assert.Empty(_asked);
            Assert.Equal(left, _nas.Fingerprint());

            await next.Data.RefreshCommand.ExecuteAsync(null);
            BackupEntry backup = Assert.Single(next.Data.Backups);
            string runId = Assert.Single(_nas.Journals()).RunId;
            _answer = false;
            await next.RestoreBackupAsync(backup);
            Assert.Contains(runId, Assert.Single(_asked).Summary, StringComparison.Ordinal);
            Assert.Equal(left, _nas.Fingerprint());

            // Snapshot folders and backups are named by the second, and an existing one is refused.
            await Task.Delay(TimeSpan.FromSeconds(1.1));
            _answer = true;
            await next.RestoreBackupAsync(backup);
            Assert.True(_nas.Journals().Single().IsTerminal, next.DataFeedback);
            Assert.Equal("restored:" + backup.Name, _nas.Journals().Single().Resolution);
            Assert.Equal(("1.1.0", true), (_nas.Container, _nas.Running));
            Assert.Equal((StatefulNas.DeploymentId, 8, 0, "order-1"), _nas.Db);
            Assert.False(next.HasPendingRun);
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
                Assert.StartsWith("admin@", _nas.Journals().Single().ResolvedBy, StringComparison.Ordinal);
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
            _nas.Intercept = null;
            _nas.Clock = _nas.Clock.AddMinutes(31);
            using DeployerSession next = Open();
            await ConnectAsync(next);
            Assert.True(next.HasPendingRun && next.CanResolveRun);
            _answer = true;
            await next.ResolveRunAsync();
            Assert.False(next.HasPendingRun, next.DataFeedback);
            Assert.True(_nas.Running && _nas.Container == "1.0.0");
        }
    }
}
