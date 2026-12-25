using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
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
    public sealed class DeployOperationsTests : IDisposable
    {
        private const string Home = "/volume1/Setup/PrintWork";
        private const string Id = "11111111-1111-4111-8111-111111111111";
        private const string Docker = "/usr/local/bin/docker";
        private const string Stamp = "20261129T130000Z";
        private const string ServerPkg = "printwork-server-1.1.0.tar.gz";
        private const string ThumbsPkg = "printwork-thumbs-1.1.0.tar.gz";
        private const string ClientPkg = "PrintWork-Portable-1.1.0-x64.zip";
        private const string ReleaseManifest = "release-manifest.json";
        private static readonly DateTime Now = new DateTime(2026, 11, 29, 13, 0, 0, DateTimeKind.Utc);

        private readonly string _spool = Path.Combine(Path.GetTempPath(), "pw-ops-tests-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            if (Directory.Exists(_spool))
            {
                Directory.Delete(_spool, true);
            }
        }

        private static string Sha(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(bytes).Select(b => b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture)));
        }

        private sealed class ScriptedNas
        {
            public HashSet<string> Existing { get; } = new HashSet<string>(StringComparer.Ordinal)
            {
                Home + "/data/printwork.db", Home + "/.env", Home + "/docker-compose.yml", Home + "/docker-compose.production.yml",
                Home + "/data/role-mapping.json", Home + "/updates/release-manifest.json",
            };

            public HashSet<string> Images { get; } = new HashSet<string>(StringComparer.Ordinal) { "printwork-server:1.0.0" };

            public Dictionary<string, string> ShaOf { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

            public Dictionary<string, long> SizeOf { get; } = new Dictionary<string, long>(StringComparer.Ordinal);

            public Dictionary<string, string> Journals { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

            public string RoleMappingContent { get; set; } =
                "{\"schema_version\":1,\"entries\":[{\"sid\":\"S-1-5-21-1-2-3-1001\",\"kind\":\"group\",\"role\":\"manager\"}," +
                "{\"sid\":\"S-1-5-21-1-2-3-1002\",\"kind\":\"group\",\"role\":\"coordinator\"}," +
                "{\"sid\":\"S-1-5-21-1-2-3-1003\",\"kind\":\"group\",\"role\":\"operator\"}]}";

            public string SchemaVersion { get; set; } = "7";

            public string PendingIntentCount { get; set; } = "0";

            public bool ServerRunning { get; set; } = true;

            public bool EnvHasToken { get; set; }

            public bool RejectEnvironmentPreservation { get; set; }

            public bool ContainerInspectFails { get; set; }

            public bool NewFolderExists { get; set; }

            public int RmiExit { get; set; }

            public string? ContainerImage { get; set; }

            public string DbId { get; set; } = Id;

            public int ComposeConfigExit { get; set; }

            public string? FailLoadOf { get; set; }

            public string? FailRemoveOf { get; set; }
            public string ProjectContainers { get; set; } = string.Empty;

            public CommandResult Answer(RemoteCommand c)
            {
                if (c.Program == "install" && c.Args.Count > 0 && c.Args[0] == "-d")
                {
                    Existing.Add(c.Args.Last());
                    return FakeSshSession.Ok();
                }

                if (c.Program == "sh" && c.Args.Count > 3 && c.Args[1].Contains(".pw-jnl."))
                {
                    Journals[c.Args[3]] = c.Stdin ?? string.Empty;
                    Existing.Add(c.Args[3]);
                    return FakeSshSession.Ok();
                }

                if (c.Program == "sh" && c.Args.Count > 3 && c.Args[1].Contains("ls -1A"))
                {
                    string dir = c.Args[3].TrimEnd('/') + "/";
                    var names = Journals.Keys.Where(k => k.StartsWith(dir, StringComparison.Ordinal)).Select(k => k.Substring(dir.Length));
                    return FakeSshSession.Ok(string.Join("\n", names) + (names.Any() ? "\n" : string.Empty));
                }

                if (c.Program == "sh" && c.Args.Count > 3 && c.Args[1].Contains("head -c"))
                {
                    string path = c.Args[3];
                    if (Journals.TryGetValue(path, out string? j))
                    {
                        return FakeSshSession.Ok(j);
                    }

                    if (path.EndsWith("role-mapping.json", StringComparison.Ordinal))
                    {
                        return Existing.Contains(Home + "/data/role-mapping.json") ? FakeSshSession.Ok(RoleMappingContent) : FakeSshSession.Exit(3);
                    }

                    return FakeSshSession.Exit(3);
                }

                if (c.Program == "sh" && c.Args.Count > 3 && c.Args[1].StartsWith("[ -e \"$1\" ] && exit 0", StringComparison.Ordinal))
                {
                    return Existing.Contains(c.Args[3]) ? FakeSshSession.Ok() : FakeSshSession.Exit(3);
                }

                if (c.Program == "sh" && c.Args.Count == 8 && c.Args[1].StartsWith("[ -e \"$4\" ]", StringComparison.Ordinal))
                {
                    if (!Existing.Contains(c.Args[6]))
                    {
                        return FakeSshSession.Exit(3);
                    }

                    Existing.Add(c.Args[7]);
                    return FakeSshSession.Ok();
                }

                if (c.Program == "sh" && c.Args.Count > 1 && c.Args[1].Contains("grep -q"))
                {
                    return EnvHasToken ? FakeSshSession.Ok() : FakeSshSession.Exit(3);
                }

                if (c.Program == "sh" && c.Args.Count > 1 && c.Args[1].Contains(".pw-env."))
                {
                    return RejectEnvironmentPreservation ? FakeSshSession.Exit(4) : FakeSshSession.Ok();
                }

                if (c.Program == "sh" && c.Args.Count > 1 && c.Args[1].StartsWith("mkdir -m", StringComparison.Ordinal))
                {
                    return NewFolderExists ? FakeSshSession.Exit(1) : FakeSshSession.Ok();
                }

                if (c.Program == "sqlite3")
                {
                    return c.Args.Contains("PRAGMA user_version;") ? FakeSshSession.Ok(SchemaVersion + "\n")
                        : c.Args.Contains("PRAGMA integrity_check;") ? FakeSshSession.Ok("ok\n")
                        : c.Args.Any(a => a.Contains("role_mapping_change")) ? FakeSshSession.Ok(PendingIntentCount + "\n")
                        : c.Args.Any(a => a.StartsWith("SELECT deployment_id", StringComparison.Ordinal)) ? FakeSshSession.Ok(DbId + "\n") : FakeSshSession.Ok();
                }

                if (c.Program == "sha256sum")
                {
                    string name = Tail(c.Args[0]);
                    return FakeSshSession.Ok((ShaOf.TryGetValue(name, out string? sha) ? sha : new string('0', 64)) + "  " + c.Args[0] + "\n");
                }

                if (c.Program == "sh" && c.Args.Count > 3 && c.Args[1].Contains("wc -c"))
                {
                    return FakeSshSession.Ok((SizeOf.TryGetValue(Tail(c.Args[3]), out long size) ? size : 4096L).ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n");
                }

                return c.Program == Docker ? Docker_(c) : FakeSshSession.Ok();
            }

            private static string Tail(string path) => path.Substring(path.LastIndexOf('/') + 1);

            private CommandResult Docker_(RemoteCommand c)
            {
                switch (c.Args[0])
                {
                    case "image":
                        return Images.Contains(c.Args.Last()) ? FakeSshSession.Ok("sha256:abc\n") : FakeSshSession.Exit(1);
                    case "load":
                        {
                            string tar = Tail(c.Args.Last());
                            if (tar == FailLoadOf)
                            {
                                return FakeSshSession.Exit(1);
                            }

                            string kind = tar.StartsWith("printwork-server-", StringComparison.Ordinal) ? "printwork-server:" : "printwork-thumbs:";
                            Images.Add(kind + "1.1.0");
                            return FakeSshSession.Ok();
                        }

                    case "rmi":
                        if (RmiExit != 0)
                        {
                            return FakeSshSession.Exit(RmiExit);
                        }

                        Images.Remove(c.Args.Last());
                        return FakeSshSession.Ok();
                    case "inspect":
                        if (c.Args.Contains("{{.Config.Image}}"))
                        {
                            if (ContainerInspectFails)
                            {
                                return FakeSshSession.WithStderr(1, string.Empty, "permission denied");
                            }

                            return ContainerImage is null ? FakeSshSession.WithStderr(1, string.Empty, "Error: No such object: printwork-server") : FakeSshSession.Ok(ContainerImage + "\n");
                        }

                        return FakeSshSession.Ok(ServerRunning ? "true\n" : "false\n");
                    case "stop":
                        ServerRunning = false;
                        return FakeSshSession.Ok();
                    case "compose":
                        if (c.Args.Contains("up"))
                        {
                            ServerRunning = true;
                        }

                        return c.Args.Contains("config") ? FakeSshSession.Exit(ComposeConfigExit) : FakeSshSession.Ok();
                    case "ps":
                        return FakeSshSession.Ok(ProjectContainers);
                    case "rm":
                        return c.Args.Last() == FailRemoveOf
                            ? FakeSshSession.WithStderr(1, string.Empty, "Error response from daemon: cannot remove")
                            : c.Args.Last() == "printwork-cloudflared" ? FakeSshSession.WithStderr(1, string.Empty, "Error: No such container: printwork-cloudflared") : FakeSshSession.Ok();
                    default:
                        if (c.Args.Contains("PRAGMA user_version;"))
                        {
                            return FakeSshSession.Ok(SchemaVersion + "\n");
                        }

                        if (c.Args.Contains("PRAGMA integrity_check;"))
                        {
                            return FakeSshSession.Ok("ok\n");
                        }

                        if (c.Args.Any(a => a.Contains("role_mapping_change")))
                        {
                            return FakeSshSession.Ok(PendingIntentCount + "\n");
                        }

                        return c.Args.Any(a => a.StartsWith("SELECT deployment_id", StringComparison.Ordinal)) ? FakeSshSession.Ok(DbId + "\n") : FakeSshSession.Ok();
                }
            }
        }

        private sealed class FakeProbe : IServerProbe
        {
            public List<object> Script { get; } = new List<object>();

            public int Calls { get; private set; }

            public Task<HealthSnapshot> GetHealthAsync(NetworkZone zone, CancellationToken ct)
            {
                object item = Script[Math.Min(Calls, Script.Count - 1)];
                Calls++;
                if (item is Exception ex)
                {
                    throw ex;
                }

                return Task.FromResult((HealthSnapshot)item);
            }

            public Task<CanaryResult> LoginCanaryAsync(CanaryAccount account, CancellationToken ct) => throw new NotSupportedException();

            public Task<AdminRoleMappingProbeResult> VerifyAdminRoleMappingAsync(
                CanaryAccount account,
                RoleMappingExpectation expectation,
                CancellationToken ct) => throw new NotSupportedException();

            public Task<UpdateProbeResult> TryDownloadUpdateAsync(NetworkZone zone, CancellationToken ct) => throw new NotSupportedException();
        }

        private sealed class FakeChecks : IDeployChecks
        {
            public List<string> Calls { get; } = new List<string>();

            public CheckReport Report { get; set; } = CheckReport.Ok;

            public Task<CheckReport> PreflightAsync(DeployRequest request, CancellationToken ct)
            {
                Calls.Add("preflight");
                return Task.FromResult(Report);
            }

            public Task<CheckReport> ProbePermissionsAsync(DeployRequest request, CancellationToken ct)
            {
                Calls.Add("probe");
                return Task.FromResult(Report);
            }

            public Task<CheckReport> CheckWorkshopNasAsync(DeployRequest request, CancellationToken ct)
            {
                Calls.Add("workshop");
                return Task.FromResult(Report);
            }
        }

        private sealed class Rig
        {
            public Rig(
                DeployMode mode = DeployMode.Upgrade,
                DeploymentIdSource? idSource = null,
                string? installed = "1.0.0",
                string token = "",
                NasSecrets? secrets = null,
                bool listThumbs = true,
                string? releaseFilename = null,
                string spool = "",
                int maxAttempts = 60,
                TimeSpan? tick = null,
                int maxSchema = 8,
                string? roleMappingOverride = null)
            {
                Source.Packages[ServerPkg] = Encoding.ASCII.GetBytes("server-package");
                Source.Packages[ThumbsPkg] = Encoding.ASCII.GetBytes("thumbs-package");
                Source.Packages[ClientPkg] = Encoding.ASCII.GetBytes("client-package");
                string relJson = "{\"latest_version\":\"1.1.0\",\"min_supported_version\":\"1.1.0\",\"filename\":\"" + (releaseFilename ?? ClientPkg)
                    + "\",\"sha256\":\"" + Sha(Source.Packages[ClientPkg]) + "\",\"signature\":\"s\",\"release_notes\":\"n\"}";
                Source.Packages[ReleaseManifest] = Encoding.UTF8.GetBytes(relJson);
                foreach (KeyValuePair<string, byte[]> p in Source.Packages)
                {
                    Nas.ShaOf[p.Key] = Sha(p.Value);
                    Nas.SizeOf[p.Key] = p.Value.Length;
                }

                string Entry(string name) => "{\"name\":\"" + name + "\",\"size\":" + Source.Packages[name].Length + ",\"sha256\":\"" + Sha(Source.Packages[name]) + "\"";
                string json = "{\"schema_version\":1,\"version\":\"1.1.0\",\"sequence\":7,\"min_deployer_version\":\"1.0.0\",\"created_utc\":\"2026-11-29T00:00:00Z\",\"packages\":["
                    + Entry(ServerPkg) + ",\"max_schema_version\":" + maxSchema + "}"
                    + (listThumbs ? "," + Entry(ThumbsPkg) + "}" : string.Empty)
                    + "," + Entry(ClientPkg) + "}," + Entry(ReleaseManifest) + "}],\"signature\":\"AAAA\"}";
                var verified = new ManifestVerification(DeployManifest.Parse(json), new string('a', 64));
                var decision = new ModeDecision(mode, idSource ?? (mode == DeployMode.Upgrade ? DeploymentIdSource.KeepFromEnv : DeploymentIdSource.Generate));
                Request = new DeployRequest(
                    decision, verified, ServerPkg, ClientPkg, installed, mode == DeployMode.Upgrade ? "1.0.0" : null, null, "1.1.0", false, 3, "manager",
                    mode == DeployMode.Upgrade ? Id : null, false, false);

                int clockCalls = 0;
                Ssh = new FakeSshSession(Nas.Answer);

                // What was uploaded now exists on the fake NAS.
                Ssh.OnUpload = (local, remote) => Nas.Existing.Add(remote);
                var options = new DeployOperationsOptions
                {
                    Env = new EnvSettings
                    {
                        TailscaleListenAddr = "100.100.99.123:8080",
                        WorkshopProxyTailscaleIp = "100.111.97.82",
                        AdDcHost = "NAS.adver-tt.local",
                        AdBaseDn = "OU=BENTRE,DC=adver-tt,DC=local",
                        CloudflareTunnelToken = token,
                    },
                    RoleMappingJson = roleMappingOverride ?? (mode == DeployMode.Bootstrap ? Nas.RoleMappingContent : null),
                    Secrets = secrets,
                    LocalSpoolDir = spool,
                    UtcNow = () =>
                    {
                        DateTime t = Now + TimeSpan.FromTicks((tick ?? TimeSpan.Zero).Ticks * clockCalls);
                        clockCalls++;
                        return t;
                    },
                    HealthMaxAttempts = maxAttempts,
                    Delay = (span, ct) =>
                    {
                        Delays.Add(span);
                        return Task.CompletedTask;
                    },
                };
                Ops = new DeployOperations(Ssh, new SshRemoteFileSystem(Ssh), Source, Probe, Checks, new RemoteCapabilities(), new NasLayout(Home, "/volume1"), options);
            }

            public ScriptedNas Nas { get; } = new ScriptedNas();

            public FakePackageSource Source { get; } = new FakePackageSource();

            public FakeProbe Probe { get; } = new FakeProbe();

            public FakeChecks Checks { get; } = new FakeChecks();

            public FakeSshSession Ssh { get; }

            public DeployOperations Ops { get; }

            public DeployRequest Request { get; }

            public List<TimeSpan> Delays { get; } = new List<TimeSpan>();

            public Task Download(Func<CancellationToken, Task>? keepAlive = null) =>
                Ops.DownloadAndVerifyPackagesAsync(Request, keepAlive ?? (_ => Task.CompletedTask), CancellationToken.None);

            public static HealthSnapshot Health(string version) => new HealthSnapshot(true, true, true, 3, Id, version);
        }

        // ---- P4 download ---------------------------------------------------------------------------------

        [Fact]
        public async Task Each_signed_package_is_spooled_checked_uploaded_to_the_tmp_folder_and_checked_again_on_the_nas()
        {
            var rig = new Rig(spool: _spool);
            int keeps = 0;
            string[] spoolDuringUpload = Array.Empty<string>();
            rig.Ssh.OnUpload = (local, remote) => spoolDuringUpload = Directory.GetFiles(_spool);
            await rig.Download(_ =>
            {
                keeps++;
                return Task.CompletedTask;
            });

            Assert.Equal(new[] { ServerPkg, ThumbsPkg, ClientPkg, ReleaseManifest }, rig.Source.Opened.ToArray());
            Assert.Equal(new[] { Home + "/tmp/" + Stamp + "/" + ServerPkg, Home + "/tmp/" + Stamp + "/" + ThumbsPkg, Home + "/tmp/" + Stamp + "/" + ClientPkg, Home + "/tmp/" + Stamp + "/" + ReleaseManifest }, rig.Ssh.Uploads.Select(u => u.Remote).ToArray());
            Assert.Equal(5, keeps);
            Assert.Equal(4, rig.Ssh.Commands.Count(c => c.Program == "sha256sum"));
            Assert.Equal(new[] { Home + "/tmp", Home + "/tmp/" + Stamp }, rig.Ssh.Commands.Take(2).Select(c => c.Args.Last()).ToArray());
            Assert.Single(spoolDuringUpload);
            Assert.Empty(Directory.GetFiles(_spool));
        }

        [Fact]
        public async Task A_package_whose_bytes_differ_from_the_signed_hash_is_never_uploaded()
        {
            var rig = new Rig(spool: _spool);
            rig.Source.Packages[ServerPkg] = Encoding.ASCII.GetBytes("server-package-tampered");
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => rig.Download());
            Assert.Equal(DeployerErrorCode.ManifestPackageMismatch, ex.Code);
            Assert.Empty(rig.Ssh.Uploads);
            Assert.Empty(Directory.GetFiles(_spool));
        }

        [Fact]
        public async Task A_package_that_changed_on_the_way_to_the_nas_is_refused()
        {
            var rig = new Rig(spool: _spool);
            rig.Nas.ShaOf[ThumbsPkg] = new string('f', 64);
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => rig.Download());
            Assert.Equal(DeployerErrorCode.ManifestPackageMismatch, ex.Code);
            Assert.Empty(Directory.GetFiles(_spool));
        }

        [Fact]
        public async Task A_package_that_the_signed_manifest_does_not_list_stops_before_anything_is_touched()
        {
            var rig = new Rig(listThumbs: false, spool: _spool);
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => rig.Download());
            Assert.Equal(DeployerErrorCode.ManifestPackageMismatch, ex.Code);
            Assert.Empty(rig.Ssh.Commands);
            Assert.Empty(rig.Source.Opened);
        }

        [Fact]
        public async Task The_client_release_manifest_must_describe_the_signed_client_package()
        {
            var rig = new Rig(releaseFilename: "Other.zip", spool: _spool);
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => rig.Download());
            Assert.Equal(DeployerErrorCode.ManifestPackageMismatch, ex.Code);
        }

        [Fact]
        public async Task A_lost_lock_from_the_renewal_reaches_the_planner_unchanged()
        {
            var rig = new Rig(spool: _spool);
            var lost = new DeployerException(DeployerErrorCode.DeployLockLost, "lost");
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => rig.Download(_ => throw lost));
            Assert.Same(lost, ex);
            Assert.Empty(rig.Ssh.Uploads);
        }

        [Fact]
        public async Task A_missing_spool_folder_setting_is_an_error_not_a_write_to_the_current_folder()
        {
            var rig = new Rig();
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => rig.Download());
            Assert.Equal(DeployerErrorCode.SettingsInvalid, ex.Code);
        }

        // ---- P4 images -----------------------------------------------------------------------------------

        [Fact]
        public async Task Both_images_are_loaded_from_the_tmp_folder_and_reported_as_new()
        {
            var rig = new Rig(spool: _spool);
            await rig.Download();
            int keeps = 0;
            ImageLoadResult result = await rig.Ops.LoadImageAsync(rig.Request, _ =>
            {
                keeps++;
                return Task.CompletedTask;
            }, CancellationToken.None);

            Assert.True(result.NewlyLoaded);
            Assert.Equal(new[] { Home + "/tmp/" + Stamp + "/" + ServerPkg, Home + "/tmp/" + Stamp + "/" + ThumbsPkg }, rig.Ssh.Commands.Where(c => c.Program == Docker && c.Args[0] == "load").Select(c => c.Args.Last()).ToArray());
            Assert.Contains("printwork-server:1.1.0", rig.Nas.Images);
            Assert.Contains("printwork-thumbs:1.1.0", rig.Nas.Images);
            Assert.True(keeps >= 4);
        }

        [Fact]
        public async Task Images_that_already_exist_are_not_loaded_again_and_are_not_reported_as_new()
        {
            var rig = new Rig(spool: _spool);
            rig.Nas.Images.Add("printwork-server:1.1.0");
            rig.Nas.Images.Add("printwork-thumbs:1.1.0");
            await rig.Download();
            ImageLoadResult result = await rig.Ops.LoadImageAsync(rig.Request, _ => Task.CompletedTask, CancellationToken.None);
            Assert.False(result.NewlyLoaded);
            Assert.DoesNotContain(rig.Ssh.Commands, c => c.Program == Docker && c.Args[0] == "load");
        }

        [Fact]
        public async Task A_failed_second_load_removes_the_first_image_this_call_loaded()
        {
            var rig = new Rig(spool: _spool);
            rig.Nas.FailLoadOf = ThumbsPkg;
            await rig.Download();
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.LoadImageAsync(rig.Request, _ => Task.CompletedTask, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.StepFailed, ex.Code);
            Assert.DoesNotContain("printwork-server:1.1.0", rig.Nas.Images);
            Assert.Contains(rig.Ssh.Commands, c => c.Program == Docker && c.Args[0] == "rmi" && c.Args.Last() == "printwork-server:1.1.0");
        }

        [Fact]
        public async Task Unloading_removes_only_what_this_run_loaded_and_can_be_repeated()
        {
            var rig = new Rig(spool: _spool);
            rig.Nas.Images.Add("printwork-thumbs:1.1.0");
            await rig.Download();
            await rig.Ops.LoadImageAsync(rig.Request, _ => Task.CompletedTask, CancellationToken.None);
            await rig.Ops.UnloadImageAsync(rig.Request, CancellationToken.None);
            Assert.Equal(new[] { "printwork-server:1.1.0" }, rig.Ssh.Commands.Where(c => c.Args.Count > 0 && c.Args[0] == "rmi").Select(c => c.Args.Last()).ToArray());
            Assert.Contains("printwork-thumbs:1.1.0", rig.Nas.Images);

            int before = rig.Ssh.Commands.Count;
            await rig.Ops.UnloadImageAsync(rig.Request, CancellationToken.None);
            Assert.Equal(before, rig.Ssh.Commands.Count);
        }

        // ---- P5, P6 --------------------------------------------------------------------------------------

        [Fact]
        public async Task The_env_gets_the_target_version_the_kept_threshold_and_the_deployment_id_and_compose_checks_it()
        {
            var rig = new Rig(token: "tok_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789");
            rig.Nas.EnvHasToken = true;
            await rig.Ops.WriteConfigAsync(rig.Request, null, CancellationToken.None);
            string env = WrittenFiles.Of(rig.Ssh).Single(f => f.Target == Home + "/.env").Content;
            Assert.Contains("APP_VERSION=1.1.0", env);
            Assert.Contains("MIN_SUPPORTED_VERSION=1.0.0", env);
            Assert.Contains("DEPLOYMENT_ID=" + Id, env);
            RemoteCommand check = rig.Ssh.Commands.Single(c => c.Program == Docker && c.Args.Contains("config"));
            Assert.Equal(new[] { Home + "/docker-compose.yml", Home + "/docker-compose.production.yml" }, check.Args.Where(a => a.EndsWith(".yml", StringComparison.Ordinal)).ToArray());
            Assert.Contains("--profile", check.Args);
            Assert.Contains("tunnel", check.Args);
        }

        [Fact]
        public async Task An_upgrade_preserves_the_existing_token_on_the_nas_without_putting_it_in_the_request()
        {
            var rig = new Rig();
            rig.Nas.EnvHasToken = true;
            await rig.Ops.WriteConfigAsync(rig.Request, null, CancellationToken.None);

            RemoteCommand merge = Assert.Single(rig.Ssh.Commands, c => c.Program == "sh" && c.Args[1].Contains(".pw-env."));
            Assert.True(merge.Elevate);
            Assert.DoesNotContain("\r", merge.Args[1]);
            Assert.Equal(Home + "/.env", merge.Args[3]);
            Assert.Contains("APP_VERSION=1.1.0\n", merge.Stdin);
            Assert.Contains("CLOUDFLARE_TUNNEL_TOKEN=\n", merge.Stdin);
            Assert.DoesNotContain(WrittenFiles.Of(rig.Ssh), write => write.Target == Home + "/.env");
            Assert.Contains("--profile", rig.Ssh.Commands.Single(c => c.Program == Docker && c.Args.Contains("config")).Args);
        }

        [Fact]
        public async Task A_failed_token_preservation_stops_before_compose()
        {
            var rig = new Rig();
            rig.Nas.RejectEnvironmentPreservation = true;
            await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.WriteConfigAsync(rig.Request, null, CancellationToken.None));
            Assert.DoesNotContain(rig.Ssh.Commands, c => c.Program == Docker);
        }

        [Fact]
        public async Task A_docker_failure_is_not_read_as_no_image()
        {
            var boot = new Rig(DeployMode.Bootstrap, DeploymentIdSource.ReadFromDatabase, installed: null);
            boot.Nas.ContainerInspectFails = true;
            await Assert.ThrowsAsync<DeployerException>(() => boot.Ops.BackUpAsync(boot.Request, CancellationToken.None));
            Assert.DoesNotContain(boot.Ssh.Commands, c => c.Program == "sqlite3");
        }

        [Fact]
        public async Task Without_a_tunnel_token_the_tunnel_profile_is_not_used_and_a_bad_compose_check_stops_the_step()
        {
            var rig = new Rig();
            await rig.Ops.WriteConfigAsync(rig.Request, null, CancellationToken.None);
            Assert.DoesNotContain("--profile", rig.Ssh.Commands.Single(c => c.Program == Docker && c.Args.Contains("config")).Args);

            var bad = new Rig();
            bad.Nas.ComposeConfigExit = 1;
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => bad.Ops.WriteConfigAsync(bad.Request, null, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.ConfigInvalid, ex.Code);
        }

        [Fact]
        public async Task The_tunnel_profile_follows_the_env_on_the_nas_and_a_rollback_uses_the_restored_one()
        {
            var rig = new Rig();
            rig.Nas.EnvHasToken = true;
            rig.Probe.Script.Add(Rig.Health("1.1.0"));
            await rig.Ops.StartNewVersionAsync(rig.Request, CancellationToken.None);
            Assert.Contains("--profile", rig.Ssh.Commands.Single(c => c.Program == Docker && c.Args.Contains("up")).Args);
            Assert.All(rig.Ssh.Commands.Where(c => c.Program == "sh" && c.Args[1].Contains("grep -q")), c => Assert.DoesNotContain("tok_", string.Join(" ", c.Args)));

            var plain = new Rig();
            plain.Probe.Script.Add(Rig.Health("1.1.0"));
            await plain.Ops.StartNewVersionAsync(plain.Request, CancellationToken.None);
            Assert.DoesNotContain("--profile", plain.Ssh.Commands.Single(c => c.Program == Docker && c.Args.Contains("up")).Args);
        }

        [Fact]
        public async Task The_health_wait_also_stops_by_the_clock()
        {
            var rig = new Rig(maxAttempts: 60, tick: TimeSpan.FromMinutes(1));
            rig.Probe.Script.Add(Rig.Health("1.0.0"));
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.StartNewVersionAsync(rig.Request, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.HealthCheckFailed, ex.Code);
            Assert.True(rig.Probe.Calls <= 6, "calls: " + rig.Probe.Calls);
        }

        [Fact]
        public async Task A_lost_lock_during_the_load_leaves_the_nas_alone()
        {
            var rig = new Rig(spool: _spool);
            await rig.Download();
            int calls = 0;
            var lost = new DeployerException(DeployerErrorCode.DeployLockLost, "lost");
            Task Keep(CancellationToken t) => ++calls >= 3 ? throw lost : Task.CompletedTask;
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.LoadImageAsync(rig.Request, Keep, CancellationToken.None));
            Assert.Same(lost, ex);
            Assert.DoesNotContain(rig.Ssh.Commands, c => c.Program == Docker && c.Args[0] == "rmi");
        }

        [Fact]
        public async Task A_package_changed_after_the_upload_is_not_loaded()
        {
            var rig = new Rig(spool: _spool);
            await rig.Download();
            rig.Nas.ShaOf[ServerPkg] = new string('e', 64);
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.LoadImageAsync(rig.Request, _ => Task.CompletedTask, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.ManifestPackageMismatch, ex.Code);
            Assert.DoesNotContain(rig.Ssh.Commands, c => c.Program == Docker && c.Args[0] == "load");
        }

        [Fact]
        public async Task An_image_that_cannot_be_removed_makes_the_unload_fail_and_it_can_be_tried_again()
        {
            var rig = new Rig(spool: _spool);
            await rig.Download();
            await rig.Ops.LoadImageAsync(rig.Request, _ => Task.CompletedTask, CancellationToken.None);
            rig.Nas.RmiExit = 1;
            await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.UnloadImageAsync(rig.Request, CancellationToken.None));
            rig.Nas.RmiExit = 0;
            await rig.Ops.UnloadImageAsync(rig.Request, CancellationToken.None);
            Assert.DoesNotContain("printwork-server:1.1.0", rig.Nas.Images);
            Assert.DoesNotContain("printwork-thumbs:1.1.0", rig.Nas.Images);
        }

        [Fact]
        public async Task The_run_folder_is_made_as_the_ssh_account_and_an_existing_one_is_refused()
        {
            var rig = new Rig(spool: _spool);
            rig.Nas.NewFolderExists = true;
            await Assert.ThrowsAsync<DeployerException>(() => rig.Download());
            Assert.Empty(rig.Ssh.Uploads);
            Assert.False(rig.Ssh.Commands.Last().Elevate);
        }

        [Fact]
        public async Task The_new_version_is_started_with_force_recreate_and_only_the_new_version_counts_as_healthy()
        {
            var rig = new Rig();
            rig.Probe.Script.AddRange(new object[] { Rig.Health("1.0.0"), Rig.Health("1.0.0"), new DeployerException(DeployerErrorCode.StepFailed, "refused"), Rig.Health("1.1.0") });
            await rig.Ops.StartNewVersionAsync(rig.Request, CancellationToken.None);

            RemoteCommand up = rig.Ssh.Commands.Single(c => c.Program == Docker && c.Args.Contains("up"));
            Assert.Contains("--force-recreate", up.Args);
            Assert.Equal(2, up.Args.Count(a => a == "-f"));
            Assert.Equal(4, rig.Probe.Calls);
            Assert.Equal(3, rig.Delays.Count);
        }

        [Fact]
        public async Task A_server_that_never_reports_the_new_version_fails_after_a_bounded_wait()
        {
            var rig = new Rig(maxAttempts: 5);
            rig.Probe.Script.Add(Rig.Health("1.0.0"));
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.StartNewVersionAsync(rig.Request, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.HealthCheckFailed, ex.Code);
            Assert.Equal(DeployPhase.P6, ex.Phase);
            Assert.Equal(5, rig.Probe.Calls);
            Assert.Equal(4, rig.Delays.Count);
        }

        [Fact]
        public async Task The_overlay_file_is_left_out_of_the_compose_call_when_the_nas_has_none()
        {
            var rig = new Rig();
            rig.Nas.Existing.Remove(Home + "/docker-compose.production.yml");
            rig.Probe.Script.Add(Rig.Health("1.1.0"));
            await rig.Ops.StartNewVersionAsync(rig.Request, CancellationToken.None);
            Assert.Equal(1, rig.Ssh.Commands.Single(c => c.Program == Docker && c.Args.Contains("up")).Args.Count(a => a == "-f"));
        }

        // ---- P8 ------------------------------------------------------------------------------------------

        [Fact]
        public async Task The_client_package_is_copied_first_and_the_manifest_is_written_last_with_the_given_threshold()
        {
            var rig = new Rig(spool: _spool);
            await rig.Download();
            rig.Ssh.Commands.Clear();
            await rig.Ops.PublishClientPackageAsync(rig.Request, "1.0.0", CancellationToken.None);

            RemoteCommand copy = rig.Ssh.Commands.First(c => c.Program == "sh" && c.Args.Count == 8 && c.Args[1].StartsWith("[ -e \"$4\" ]", StringComparison.Ordinal));
            Assert.Equal(new[] { Home + "/tmp/" + Stamp + "/" + ClientPkg, Home + "/updates/" + ClientPkg }, new[] { copy.Args[6], copy.Args[7] });
            var file = WrittenFiles.Of(rig.Ssh).Single();
            Assert.Equal(Home + "/updates/release-manifest.json", file.Target);
            Assert.Equal("0644", file.Mode);
            using var doc = System.Text.Json.JsonDocument.Parse(file.Content);
            Assert.Equal("1.0.0", doc.RootElement.GetProperty("min_supported_version").GetString());
            Assert.Equal("1.1.0", doc.RootElement.GetProperty("latest_version").GetString());
            Assert.Equal("s", doc.RootElement.GetProperty("signature").GetString());
            Assert.True(rig.Ssh.Commands.IndexOf(copy) < rig.Ssh.Commands.FindIndex(c => c.Program == "sh" && c.Args.Count == 8 && c.Args[1].Contains("install -m") && !c.Args[1].Contains("[ -e")));
        }

        [Fact]
        public async Task A_threshold_above_the_latest_version_or_a_missing_download_publishes_nothing()
        {
            var rig = new Rig(spool: _spool);
            await rig.Download();
            await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.PublishClientPackageAsync(rig.Request, "1.2.0", CancellationToken.None));
            Assert.Empty(WrittenFiles.Of(rig.Ssh));

            var fresh = new Rig(spool: _spool);
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => fresh.Ops.PublishClientPackageAsync(fresh.Request, "1.0.0", CancellationToken.None));
            Assert.Equal(DeployerErrorCode.StepFailed, ex.Code);
            Assert.Empty(fresh.Ssh.Commands);
        }

        // ---- P3 ------------------------------------------------------------------------------------------

        [Fact]
        public async Task A_bootstrap_without_a_database_generates_a_v4_id_and_makes_the_tree_and_secrets()
        {
            var rig = new Rig(DeployMode.Bootstrap, installed: null, secrets: new NasSecrets("smb-secret-1", "probe-secret-2"));
            rig.Nas.Existing.Clear();
            string id = await rig.Ops.PrepareBootstrapAsync(rig.Request, CancellationToken.None);
            Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", id);
            Assert.Contains(rig.Ssh.Commands, c => c.Program == "install" && c.Args.Last() == Home + "/secrets");
            Assert.Contains(WrittenFiles.Of(rig.Ssh), f => f.Target == Home + "/secrets/ds923_smb_password.txt" && f.Content == "smb-secret-1");
        }

        [Fact]
        public async Task A_bootstrap_never_generates_a_new_id_next_to_an_existing_database_and_needs_its_secrets()
        {
            var withDb = new Rig(DeployMode.Bootstrap, installed: null, secrets: new NasSecrets("smb-secret-1", null));
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => withDb.Ops.PrepareBootstrapAsync(withDb.Request, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.StepFailed, ex.Code);
            Assert.DoesNotContain(withDb.Ssh.Commands, c => c.Program == "install");

            var noSecrets = new Rig(DeployMode.Bootstrap, installed: null);
            DeployerException ex2 = await Assert.ThrowsAsync<DeployerException>(() => noSecrets.Ops.PrepareBootstrapAsync(noSecrets.Request, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.SettingsInvalid, ex2.Code);
            Assert.Empty(noSecrets.Ssh.Commands);
        }

        [Fact]
        public async Task A_bootstrap_that_keeps_the_data_reads_the_id_from_the_database_through_the_existing_container_image()
        {
            var rig = new Rig(DeployMode.Bootstrap, DeploymentIdSource.ReadFromDatabase, installed: null, secrets: new NasSecrets("smb-secret-1", null));
            rig.Nas.ContainerImage = "printwork-server:1.0.0";
            rig.Nas.DbId = "22222222-2222-4222-8222-222222222222";
            Assert.Equal("22222222-2222-4222-8222-222222222222", await rig.Ops.PrepareBootstrapAsync(rig.Request, CancellationToken.None));

            var unreadable = new Rig(DeployMode.Bootstrap, DeploymentIdSource.ReadFromDatabase, installed: null, secrets: new NasSecrets("smb-secret-1", null));
            unreadable.Nas.ContainerImage = "printwork-server:1.0.0";
            unreadable.Nas.DbId = "not-an-id";
            await Assert.ThrowsAsync<DeployerException>(() => unreadable.Ops.PrepareBootstrapAsync(unreadable.Request, CancellationToken.None));
            Assert.DoesNotContain(unreadable.Ssh.Commands, c => c.Program == "install");
        }

        [Fact]
        public async Task A_bootstrap_that_keeps_the_data_after_the_images_are_gone_uses_sqlite3_on_the_nas()
        {
            var rig = new Rig(DeployMode.Bootstrap, DeploymentIdSource.ReadFromDatabase, installed: null, secrets: new NasSecrets("smb-secret-1", null));
            rig.Nas.ContainerImage = null;
            rig.Nas.Existing.Remove(Home + "/.env");
            DeploySnapshot snap = await rig.Ops.BackUpAsync(rig.Request, CancellationToken.None);
            Assert.StartsWith("printwork-db-0.0.0-s7-", snap.BackupFileName, StringComparison.Ordinal);
            Assert.Equal(Id, await rig.Ops.PrepareBootstrapAsync(rig.Request, CancellationToken.None));
            Assert.Contains(rig.Ssh.Commands, c => c.Program == "sqlite3" && c.Args.Last().StartsWith(".backup", StringComparison.Ordinal));
            Assert.DoesNotContain(rig.Ssh.Commands, c => c.Program == Docker && (c.Args[0] == "run" || c.Args[0] == "exec"));
            Assert.All(rig.Ssh.Commands.Where(c => c.Program == "sqlite3"), c => Assert.True(c.Elevate));
        }

        [Fact]
        public async Task An_upgrade_stops_the_server_backs_up_the_database_and_snapshots_the_config_with_p3_evidence()
        {
            var rig = new Rig();
            DeploySnapshot snap = await rig.Ops.BackUpAsync(rig.Request, CancellationToken.None);
            Assert.Equal("printwork-db-1.0.0-s7-20261129T130000Z.sqlite", snap.BackupFileName);
            Assert.Equal(Stamp, snap.FolderName);
            Assert.True(snap.HadRoleMapping);
            Assert.True(snap.InitiallyRunning);
            Assert.Equal(Id, snap.DeploymentId);
            Assert.Equal(7, snap.SourceSchemaVersion);
            Assert.Equal(SnapshotService.ComputeRevision(rig.Nas.RoleMappingContent), snap.RoleMappingRevision);
            Assert.Equal(RoleMappingFile.Parse(rig.Nas.RoleMappingContent).CanonicalHash(), snap.RoleMappingHash);
            Assert.Equal(3, snap.RoleMappingEntries);
            Assert.Contains(rig.Ssh.Commands, c => c.Program == Docker && c.Args.Count > 0 && c.Args[0] == "stop");
            Assert.Contains(rig.Ssh.Commands, c => c.Program == Docker && c.Args.Count > 0 && c.Args[0] == "run" && c.Args.Last().StartsWith(".backup", StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_bootstrap_that_keeps_the_data_is_backed_up_even_though_its_env_is_gone()
        {
            var rig = new Rig(DeployMode.Bootstrap, DeploymentIdSource.ReadFromDatabase, installed: null);
            rig.Nas.ContainerImage = "printwork-server:1.0.0";
            rig.Nas.Existing.Remove(Home + "/.env");
            rig.Nas.Existing.Remove(Home + "/docker-compose.yml");
            DeploySnapshot snap = await rig.Ops.BackUpAsync(rig.Request, CancellationToken.None);
            Assert.StartsWith("printwork-db-1.0.0-s7-", snap.BackupFileName, StringComparison.Ordinal);
        }

        // ---- recovery ------------------------------------------------------------------------------------

        [Fact]
        public async Task A_rollback_puts_the_config_back_recreates_the_old_version_and_waits_for_it()
        {
            var rig = new Rig();
            rig.Nas.Images.Add("printwork-server:1.0.0");
            rig.Nas.Images.Add("printwork-thumbs:1.0.0");
            foreach (string f in new[] { ".env", "docker-compose.yml", "docker-compose.production.yml", "role-mapping.json", "snapshot.complete" })
            {
                rig.Nas.Existing.Add(Home + "/deploy-state/" + Stamp + "/" + f);
            }

            rig.Probe.Script.AddRange(new object[] { new DeployerException(DeployerErrorCode.StepFailed, "down"), Rig.Health("1.0.0") });
            await rig.Ops.RollBackToPreviousAsync(rig.Request, new DeploySnapshot(Stamp, null, true, true), CancellationToken.None);
            int restore = rig.Ssh.Commands.FindIndex(c => c.Program == "sh" && c.Args.Count == 8 && c.Args[7] == Home + "/.env");
            int up = rig.Ssh.Commands.FindIndex(c => c.Program == Docker && c.Args.Contains("up"));
            Assert.True(restore >= 0 && up > restore);
            Assert.Equal(2, rig.Probe.Calls);
        }

        [Fact]
        public async Task A_rollback_without_the_previous_image_stops_before_touching_the_containers()
        {
            var rig = new Rig();
            rig.Nas.Existing.Add(Home + "/deploy-state/" + Stamp + "/.env");
            rig.Nas.Existing.Add(Home + "/deploy-state/" + Stamp + "/docker-compose.yml");
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.RollBackToPreviousAsync(rig.Request, new DeploySnapshot(Stamp, null, false, false), CancellationToken.None));
            Assert.Equal(DeployerErrorCode.StepFailed, ex.Code);
            Assert.DoesNotContain(rig.Ssh.Commands, c => c.Program == Docker && c.Args.Contains("up"));

            // The config is not put back while the new containers still run.
            Assert.DoesNotContain(rig.Ssh.Commands, c => c.Program == "sh" && c.Args.Count == 8 && c.Args[7] == Home + "/.env");
        }

        [Fact]
        public async Task Bootstrap_recovery_removes_only_container_ids_owned_by_this_project()
        {
            var rig = new Rig(DeployMode.Bootstrap, installed: null);
            string server = new string('a', 64);
            string thumbs = new string('b', 64);
            string unrelated = new string('c', 64);
            await rig.Ops.RemoveNewContainerAsync(rig.Request, CancellationToken.None);
            Assert.Empty(rig.Ssh.Commands);
            rig.Probe.Script.Add(Rig.Health("1.1.0"));
            await rig.Ops.StartNewVersionAsync(rig.Request, CancellationToken.None);
            rig.Nas.ProjectContainers = server + "|printwork-server\n" + thumbs + "|printwork-thumbs\n" + unrelated + "|other-stack\n";
            await rig.Ops.RemoveNewContainerAsync(rig.Request, CancellationToken.None);
            var removals = rig.Ssh.Commands.Where(c => c.Program == Docker && c.Args.FirstOrDefault() == "rm").ToArray();
            Assert.Equal(new[] { server, thumbs }, removals.Select(c => c.Args.Last()));

            var failing = new Rig(DeployMode.Bootstrap, installed: null);
            failing.Probe.Script.Add(Rig.Health("1.1.0"));
            await failing.Ops.StartNewVersionAsync(failing.Request, CancellationToken.None);
            failing.Nas.ProjectContainers = rig.Nas.ProjectContainers;
            failing.Nas.FailRemoveOf = server;
            await Assert.ThrowsAsync<DeployerException>(() => failing.Ops.RemoveNewContainerAsync(failing.Request, CancellationToken.None));
            Assert.Contains(failing.Ssh.Commands, c => c.Program == Docker && c.Args.FirstOrDefault() == "rm" && c.Args.Last() == thumbs);
        }

        [Fact]
        public async Task Cleaning_removes_this_runs_tmp_folder_and_does_nothing_before_a_download()
        {
            var rig = new Rig(spool: _spool);
            await rig.Ops.CleanTempAsync(CancellationToken.None);
            Assert.Empty(rig.Ssh.Commands);

            await rig.Download();
            rig.Ssh.Commands.Clear();
            await rig.Ops.CleanTempAsync(CancellationToken.None);
            Assert.Equal(new[] { "-rf", Home + "/tmp/" + Stamp }, rig.Ssh.Commands.Single().Args);
        }

        [Fact]
        public async Task The_final_state_goes_to_the_deploy_log_and_the_threshold_to_the_manifest()
        {
            var rig = new Rig();
            await rig.Ops.SaveFinalStateAsync(new DeployResult(DeployOutcome.Succeeded, DeployPhase.None, null, null, null, null, null, "1.1.0"), CancellationToken.None);
            Assert.Equal(Home + "/deploy-state/deploy.log", WrittenFiles.Of(rig.Ssh).Single().Target);
        }

        [Fact]
        public async Task The_read_only_checks_come_from_the_checks_object()
        {
            var rig = new Rig();
            rig.Checks.Report = new CheckReport(new[] { "bad" }, null);
            Assert.True((await rig.Ops.PreflightAsync(rig.Request, CancellationToken.None)).IsBlocked);
            await rig.Ops.ProbePermissionsAsync(rig.Request, CancellationToken.None);
            await rig.Ops.CheckWorkshopNasAsync(rig.Request, CancellationToken.None);
            Assert.Equal(new[] { "preflight", "probe", "workshop" }, rig.Checks.Calls.ToArray());
            Assert.Empty(rig.Ssh.Commands);
        }

        // ---- M0b preservation, schema v8, P3-P5 drift, journal & post-P6 stop rule -----------------------

        [Fact]
        public async Task Upgrade_rejects_package_declaring_max_schema_7_for_db_v8_and_accepts_8_to_8()
        {
            var bad = new Rig(maxSchema: 7);
            bad.Nas.SchemaVersion = "8";
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => bad.Ops.BackUpAsync(bad.Request, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.ManifestInvalid, ex.Code);
            Assert.Contains("max_schema_version (7)", ex.Message, StringComparison.Ordinal);

            var ok = new Rig(maxSchema: 8);
            ok.Nas.SchemaVersion = "8";
            DeploySnapshot snap = await ok.Ops.BackUpAsync(ok.Request, CancellationToken.None);
            Assert.Equal(8, snap.SourceSchemaVersion);
            await ok.Ops.WriteConfigAsync(ok.Request, snap, CancellationToken.None);
            Assert.DoesNotContain(WrittenFiles.Of(ok.Ssh), f => f.Target.EndsWith("role-mapping.json", StringComparison.Ordinal));
        }

        [Fact]
        public async Task Upgrade_rejects_non_null_role_mapping_json_at_p3_and_p5()
        {
            var rig = new Rig(roleMappingOverride: "{\"schema_version\":1,\"entries\":[]}");
            DeployerException exP3 = await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.BackUpAsync(rig.Request, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.ConfigInvalid, exP3.Code);

            DeployerException exP5 = await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.WriteConfigAsync(rig.Request, null, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.ConfigInvalid, exP5.Code);
        }

        [Fact]
        public async Task Concurrent_role_mapping_edit_between_p3_and_p5_aborts_p5_before_writing()
        {
            var rig = new Rig(maxSchema: 8);
            DeploySnapshot snap = await rig.Ops.BackUpAsync(rig.Request, CancellationToken.None);

            // Simulate concurrent PUT modifying display_name_snapshot (same count & hash, different revision).
            rig.Nas.RoleMappingContent = rig.Nas.RoleMappingContent.Replace("1003", "1003") + " ";
            DeployerException ex = await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.WriteConfigAsync(rig.Request, snap, CancellationToken.None));
            Assert.Equal(DeployerErrorCode.RoleMappingInvalid, ex.Code);
            Assert.Contains("changed between P3 and P5", ex.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task RestoreConfig_and_RollBackToPrevious_are_forbidden_after_start_requested()
        {
            var rig = new Rig(maxSchema: 8);
            DeploySnapshot snap = await rig.Ops.BackUpAsync(rig.Request, CancellationToken.None);
            await rig.Ops.RecordPhaseAsync(DeployPhase.P6, false, rig.Request, snap, CancellationToken.None);

            DeployerException exRestore = await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.RestoreConfigAsync(rig.Request, snap, CancellationToken.None));
            Assert.Contains("forbidden after start_requested", exRestore.Message, StringComparison.Ordinal);

            DeployerException exRollback = await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.RollBackToPreviousAsync(rig.Request, snap, CancellationToken.None));
            Assert.Contains("forbidden after start_requested", exRollback.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task Unfinished_post_p6_journal_blocks_subsequent_runs_across_restarts()
        {
            var rig = new Rig(maxSchema: 8);
            await rig.Ops.BeginRunAsync(rig.Request, CancellationToken.None);
            DeploySnapshot snap = await rig.Ops.BackUpAsync(rig.Request, CancellationToken.None);
            await rig.Ops.RecordPhaseAsync(DeployPhase.P6, false, rig.Request, snap, CancellationToken.None);
            await rig.Ops.SaveFinalStateAsync(new DeployResult(DeployOutcome.Failed, DeployPhase.P7, DeployerErrorCode.HealthCheckFailed, "bad", null, snap.BackupFileName, null, null), CancellationToken.None);

            // Second and third run attempts (simulating two restarts) both stop at P2 under lock.
            await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.BeginRunAsync(rig.Request, CancellationToken.None));
            await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.BeginRunAsync(rig.Request, CancellationToken.None));
        }

        [Fact]
        public async Task VerifyPostStart_checks_deployment_id_target_schema_and_on_disk_role_mapping()
        {
            var rig = new Rig(maxSchema: 8);
            DeploySnapshot snap = await rig.Ops.BackUpAsync(rig.Request, CancellationToken.None);
            rig.Nas.SchemaVersion = "8";
            rig.Nas.ServerRunning = true;
            await rig.Ops.VerifyPostStartAsync(rig.Request, snap, CancellationToken.None);

            // Wrong target schema fails P7.
            rig.Nas.SchemaVersion = "7";
            await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.VerifyPostStartAsync(rig.Request, snap, CancellationToken.None));
            rig.Nas.SchemaVersion = "8";

            // Modified role-mapping on disk (same count, changed role) fails P7.
            rig.Nas.RoleMappingContent = rig.Nas.RoleMappingContent.Replace("\"operator\"", "\"coordinator\"");
            await Assert.ThrowsAsync<DeployerException>(() => rig.Ops.VerifyPostStartAsync(rig.Request, snap, CancellationToken.None));
        }
    }
}
