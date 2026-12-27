using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Core.ViewModels;
using PrintWork.Deployer.Remote.Nas;
using PrintWork.Deployer.Remote.Probe;
using PrintWork.Deployer.Remote.Ssh;
using PrintWork.Deployer.Resources;

namespace PrintWork.Deployer
{
    public sealed partial class DeployerSession
    {
        private async Task<DeployResult> RunDeployAsync(IProgress<string> progress, CancellationToken ct)
        {
            ISshSession ssh = NeedSsh();
            ModeDecision mode = Package.Mode ?? throw new DeployerException(DeployerErrorCode.SettingsInvalid, "select a release");
            string version = Package.SelectedVersion?.Version ??
                throw new DeployerException(DeployerErrorCode.VersionInvalid, "select a release");
            CanaryAccount canary = Roles.Canary ??
                throw new DeployerException(DeployerErrorCode.RoleMappingInvalid, "a canary is required");
            string canaryRole = _canaryRole ??
                throw new DeployerException(DeployerErrorCode.RoleMappingInvalid, "check the canary role");
            EnvSettings env = Advanced.Settings.Clone();
            NasLayout layout = Layout();
            if (!MatchesConnectedLayout(layout))
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "reconnect after changing the home");
            }

            if (mode.Mode == DeployMode.Bootstrap && (SmbPassword.Length == 0 || WorkshopPassword.Length == 0))
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "bootstrap requires service credentials");
            }

            if (ModeChanged(await ReadModeAsync(ssh, layout, ct), mode))
            {
                throw new DeployerException(DeployerErrorCode.SettingsInvalid, "the target state changed; reconnect before deploying");
            }

            string? currentImage = await ReadContainerVersionAsync(ssh, ct);
            if (currentImage is not null && !string.Equals(currentImage, _installedVersion, StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.VersionInvalid, "the running version changed; reconnect before deploying");
            }

            IPackageSource source = ActiveSource;
            string signedJson = await source.GetManifestJsonAsync(version, ct);
            ManifestVerification verified = _verifier.Verify(signedJson, _store.LoadSeen());
            if (!string.Equals(verified.Manifest.Version, version, StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.ManifestInvalid, "the signed manifest version differs from the selected release");
            }
            if (verified.Manifest.FindPackage("printwork-server-" + version + ".tar.gz")?.MaxSchemaVersion is int packageMaxSchema)
            {
                Data.UpdateMaxSchemaVersion(packageMaxSchema);
            }

            string threshold = await ReadPackageThresholdAsync(verified, source, ct);
            env.AppVersion = version;
            env.MinSupportedVersion = threshold;

            Advanced.IsUpgrade = mode.Mode == DeployMode.Upgrade;
            Advanced.Validate();
            var draft = env.Clone();
            if (mode.Mode == DeployMode.Bootstrap && draft.DeploymentId.Length == 0)
            {
                draft.DeploymentId = Guid.NewGuid().ToString("D");
            }

            var validation = new AdvancedViewModel(draft, Advanced.OfficeLanCidrs);
            if (!validation.IsValid || !TryEndpoint(OfficeUrl, out Uri? office) ||
                !TryEndpoint(WorkshopUrl, out Uri? workshop) || !TryEndpoint(ExternalUrl, out Uri? external))
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "check the advanced settings");
            }

            if (!Uri.TryCreate("http://" + env.PublicListenAddr + "/", UriKind.Absolute, out Uri? listener) ||
                !string.Equals(listener.Host, "127.0.0.1", StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "office canary requires the NAS loopback listener");
            }

            // A mapping that is already on the NAS holds the rights in use: a Bootstrap keeps it, and an invalid one stops the run right here.
            string? candidateRoleJson = null;
            string? keptRoleJson = null;
            RoleMappingFile? expectedRoles = null;
            if (mode.Mode == DeployMode.Bootstrap)
            {
                candidateRoleJson = ConfigGenerator.GenerateRoleMapping(Roles.Entries, DateTime.UtcNow);
                keptRoleJson = await new NasShell(ssh, layout, _caps).ReadTextAsync(layout.RoleMappingFile, 1024 * 1024, ct);
                expectedRoles = RoleMappingFile.Parse(keptRoleJson ?? candidateRoleJson);
            }

            var request = new DeployRequest(mode, verified, "printwork-server-" + version + ".tar.gz",
                "PrintWork-Portable-" + version + "-x64.zip", _installedVersion, _currentManifestThreshold, _currentEnvThreshold,
                threshold, Advanced.KeepOldMinSupportedVersion, expectedRoles?.Entries.Count ?? Roles.Entries.Count, canaryRole,
                mode.Mode == DeployMode.Upgrade ? env.DeploymentId : null, workshop is not null, external is not null,
                expectedRoles is null ? null : SnapshotService.ComputeRevision(keptRoleJson ?? candidateRoleJson!), expectedRoles?.CanonicalHash(), _canarySids);

            // Mandatory M0b preservation guard: Upgrade ALWAYS passes RoleMappingJson = null; only a Bootstrap without a mapping sends one.
            var options = new DeployOperationsOptions
            {
                Env = env,
                RoleMappingJson = keptRoleJson is null ? candidateRoleJson : null,
                Secrets = mode.Mode == DeployMode.Bootstrap ? new NasSecrets(SmbPassword, WorkshopPassword) : null,
                LocalSpoolDir = Path.Combine(_folder, "spool", Guid.NewGuid().ToString("N")),
                CreatedBy = _nasUser ?? "deployer",
                Delay = PollDelay,
            };
            var probe = new RunProbe(ssh, _probeHttp, listener, workshop, external, request.DeploymentId, version);
            var fs = new SshRemoteFileSystem(ssh);
            var checks = new DeployChecks(ssh, null, _caps, layout, options);
            var operations = new DeployOperations(ssh, fs, source, probe, checks, _caps, layout, options);
            var planner = new DeployPlanner(operations, probe, await MakeLockAsync(ssh, ct),
                validateTarget: async token =>
                {
                    if (ModeChanged(await ReadModeAsync(ssh, layout, token), mode))
                    {
                        throw new DeployerException(DeployerErrorCode.SettingsInvalid, "the target state changed before deployment");
                    }

                    await RequireOwnedStackAsync(ssh, layout, mode, token);
                    await PrepareLockHomeAsync(ssh, layout, mode, env, token);
                },
                captureResult: (result, token) => RecordRollbackTargetAsync(operations, request, result, ssh, layout, token));

            _store.RecordManifest(verified.Manifest.Sequence, verified.PayloadSha256);
            AdminLog log = MakeLog();
            using var progressLog = new ProgressLog(progress, log);
            if (HasPermissionWarnings && PermissionsAcknowledged)
            {
                progressLog.Report("PermissionWarningsAcknowledged");
            }
            if (keptRoleJson is not null && expectedRoles!.CanonicalHash() != RoleMappingFile.Parse(candidateRoleJson!).CanonicalHash())
            {
                progressLog.Report("RoleMappingKept");
            }
            if (mode.Mode == DeployMode.Upgrade && await HasUnloadedRightsAsync(ssh, layout, probe, ct))
            {
                progressLog.Report("RightsTakeEffect");
            }
            DeployResult result = await planner.RunAsync(request, async (attempt, token) =>
            {
                CanaryAccount? account = attempt == 1 ? canary : await AskCanaryAgainAsync(canary.Username, attempt, token);
                log.AddSecret(account?.Password ?? string.Empty);
                return account;
            }, ct, progressLog);
            if (!result.Succeeded && result.LastPhase >= DeployPhase.P2)
            {
                // Before anything else can fail: the run may still be open. What the NAS says below is more exact and replaces this.
                SavePendingRun(Connect.NasName, LocExtension.Format("PendingRun", version, Connect.NasName));
            }

            foreach (string warning in result.Warnings)
            {
                log.Write("WARN", warning);
            }

            progressLog.Report(result.Outcome.ToString());
            if (result.Code is DeployerErrorCode error)
            {
                progressLog.Report(error.ToString());
            }
            if (result.LastPhase >= DeployPhase.P10)
            {
                progressLog.Report("WorkshopRightsNotChecked");
            }

            if (result.Succeeded && probe.DeploymentId is string id)
            {
                Advanced.Settings.DeploymentId = id;
                _installedVersion = version;
                _mode = VersionPolicy.DecideMode(true, true, false);
                Advanced.IsUpgrade = true;
                _currentManifestThreshold = result.FinalMinSupportedVersion;
                _currentEnvThreshold = result.FinalMinSupportedVersion;
                OnPropertyChanged(nameof(DeploymentId));
                ExportEndpoints(id, office, workshop, external, progress);
            }

            // Not with ct: after a cancelled run the owner needs this warning most.
            using var refresh = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await RefreshPendingRunAsync(ssh, layout, Connect.NasName, refresh.Token);
            }
            catch (OperationCanceledException)
            {
                // The next connection reads it again.
            }

            return result;
        }

        // The server only reads role-mapping.json when it starts, so an upgrade puts into effect what somebody edited there before.
        private async Task<bool> HasUnloadedRightsAsync(ISshSession ssh, NasLayout layout, IServerProbe probe, CancellationToken ct)
        {
            try
            {
                string? file = await new NasShell(ssh, layout, _caps).ReadTextAsync(layout.RoleMappingFile, 1024 * 1024, ct);
                return file is not null && (await probe.GetHealthAsync(NetworkZone.OfficeLan, ct)).HasOtherRights(RoleMappingFile.Parse(file).CanonicalHash());
            }
            catch (DeployerException)
            {
                // Only a notice: P3 stops at a broken file, and a server that does not answer uses no rights.
                return false;
            }
        }

        /// <summary>The log of this PC, which masks every password this session knows.</summary>
        internal AdminLog MakeLog()
        {
            var log = new AdminLog(Path.Combine(_folder, "logs"), () => DateTime.UtcNow);
            foreach (string secret in new[] { _nasPassword, SmbPassword, WorkshopPassword, Roles.CanaryPassword })
            {
                log.AddSecret(secret);
            }

            return log;
        }

        private async Task<ModeDecision> ReadModeAsync(ISshSession ssh, NasLayout layout, CancellationToken ct)
        {
            var shell = new NasShell(ssh, layout, _caps);
            bool database = await shell.ExistsAsync(layout.DatabaseFile, ct);
            bool knownEnv = ValidInstalledEnv(await ReadTargetEnvAsync(ssh, layout, ct));
            return VersionPolicy.DecideMode(database, knownEnv, false);
        }

        private async Task PrepareLockHomeAsync(ISshSession ssh, NasLayout layout, ModeDecision mode, EnvSettings env, CancellationToken ct)
        {
            var shell = new NasShell(ssh, layout, _caps);
            if (!await shell.ExistsAsync(layout.Home, ct))
            {
                if (mode.Mode != DeployMode.Bootstrap || layout.Home == layout.VolumeRoot)
                {
                    throw new DeployerException(DeployerErrorCode.ConfigInvalid, "the selected PrintWork home is unavailable");
                }

                string parent = layout.Home.Substring(0, layout.Home.LastIndexOf('/'));
                await RequireOrdinaryPathAsync(ssh, parent, "-d", ct);
                await shell.MakeDirectoryAsync(layout.Home, "0750", env.PrintworkUid, env.PrintworkGid, ct);
            }

            await RequireOrdinaryPathAsync(ssh, layout.Home, "-d", ct);
        }

        private static bool ModeChanged(ModeDecision current, ModeDecision chosen) =>
            current.Mode != chosen.Mode || current.IdSource != chosen.IdSource;

        private static async Task<string> ReadPackageThresholdAsync(
            ManifestVerification verified, IPackageSource source, CancellationToken ct)
        {
            const string name = "release-manifest.json";
            DeployManifestPackage? declared = verified.Manifest.FindPackage(name);
            if (declared is null || declared.Size <= 0 || declared.Size > 128 * 1024)
            {
                throw new DeployerException(DeployerErrorCode.ManifestInvalid, "the signed release manifest size is invalid");
            }

            using Stream remote = await source.OpenPackageAsync(verified.Manifest.Version, name, ct);
            var bytes = new byte[checked((int)declared.Size + 1)];
            int read = 0;
            while (read < bytes.Length)
            {
                int count = await remote.ReadAsync(bytes, read, bytes.Length - read, ct);
                if (count == 0)
                {
                    break;
                }

                read += count;
            }

            using var content = new MemoryStream(bytes, 0, read, writable: false);
            ManifestVerifier.VerifyPackage(verified, name, content);
            return ManifestValue(System.Text.Encoding.UTF8.GetString(bytes, 0, read), "min_supported_version");
        }

        private static async Task<DeployLockService> MakeLockAsync(ISshSession ssh, CancellationToken ct)
        {
            string clock = (await RunTextAsync(ssh, new RemoteCommand("date", new[] { "-u", "+%s" }), ct)).Trim();
            if (!long.TryParse(clock, out long seconds) || seconds < 0 || seconds > 253402300799L)
            {
                throw new DeployerException(DeployerErrorCode.DeployLockHeld, "the NAS UTC clock could not be read");
            }

            DateTime baseUtc = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
            Stopwatch elapsed = Stopwatch.StartNew();
            using Process process = Process.GetCurrentProcess();
            return new DeployLockService(ssh, "/var/lock/printwork-deployer.lock", Environment.MachineName,
                Environment.UserName, process.Id, () => baseUtc + elapsed.Elapsed);
        }

        private Task<CanaryAccount?> AskCanaryAgainAsync(string account, int attempt, CancellationToken token) =>
            Application.Current.Dispatcher.InvokeAsync(() =>
            {
                var password = new PasswordBox { MinWidth = 260 };
                System.Windows.Automation.AutomationProperties.SetName(password, LocExtension.Get("CanaryPassword"));
                var dialog = new Window
                {
                    Title = LocExtension.Get("CanaryPassword"),
                    Owner = _window(),
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    ResizeMode = ResizeMode.NoResize,
                    SizeToContent = SizeToContent.WidthAndHeight,
                    ShowInTaskbar = false,
                };
                dialog.SetResourceReference(Window.BackgroundProperty, "PaperBgBrush");
                var panel = new StackPanel { Margin = new Thickness(20), MaxWidth = 420 };
                panel.Children.Add(new TextBlock { Text = LocExtension.Format("CanaryRetry", account, attempt), TextWrapping = TextWrapping.Wrap });
                panel.Children.Add(password);
                var confirm = new Button { Content = LocExtension.Get("Confirm"), IsDefault = true, IsEnabled = false };
                password.PasswordChanged += (_, _) => confirm.IsEnabled = password.SecurePassword.Length > 0;
                confirm.Click += (_, _) => dialog.DialogResult = true;
                var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
                actions.Children.Add(new Button { Content = LocExtension.Get("Cancel"), IsCancel = true });
                actions.Children.Add(confirm);
                panel.Children.Add(actions);
                dialog.Content = panel;
                dialog.Loaded += (_, _) => password.Focus();
                bool accepted = dialog.ShowDialog() == true;
                var result = accepted ? new CanaryAccount(account, password.Password) : null;
                password.Clear();
                return result;
            }, System.Windows.Threading.DispatcherPriority.Normal, token).Task;

        private static bool TryEndpoint(string text, out Uri? endpoint)
        {
            endpoint = null;
            if (string.IsNullOrWhiteSpace(text))
            {
                return true;
            }

            return Uri.TryCreate(text.Trim(), UriKind.Absolute, out endpoint) && endpoint.Scheme == Uri.UriSchemeHttps &&
                endpoint.UserInfo.Length == 0 && endpoint.AbsolutePath == "/" && endpoint.Query.Length == 0 && endpoint.Fragment.Length == 0;
        }

        internal void ExportEndpoints(string id, Uri? office, Uri? workshop, Uri? external, IProgress<string> progress)
        {
            var endpoints = new System.Collections.Generic.List<EndpointSpec>();
            if (office is not null) endpoints.Add(new EndpointSpec("office-lan", LocExtension.Get("OfficeEndpoint"), office.AbsoluteUri));
            if (workshop is not null) endpoints.Add(new EndpointSpec("workshop-lan", LocExtension.Get("WorkshopEndpoint"), workshop.AbsoluteUri));
            if (external is not null) endpoints.Add(new EndpointSpec("external-internet", LocExtension.Get("ExternalEndpoint"), external.AbsoluteUri));
            if (endpoints.Count == 0)
            {
                return;
            }

            try
            {
                DateTime today = DateTime.UtcNow;
                string json = ConfigGenerator.GenerateTrustedEndpoints(id, endpoints, today.Year * 10000 + today.Month * 100 + today.Day);
                AtomicFile.WriteAllText(Path.Combine(_folder, "export", "trusted-endpoints.json"), json);
                progress.Report("EndpointsExported");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is DeployerException)
            {
                // Every other refusal was checked before the deployment: a numeric address has no name to put in the catalog.
                bool unnamed = ex is DeployerException && endpoints.Any(e => new Uri(e.Url).HostNameType != UriHostNameType.Dns);
                progress.Report(unnamed ? "EndpointNameUnknown" : "EndpointsExportFailed");
            }
        }

        private sealed class RunProbe : IServerProbe
        {
            private readonly ISshSession _ssh;
            private readonly System.Net.Http.HttpClient _http;
            private readonly Uri _listener;
            private readonly Uri? _workshop;
            private readonly Uri? _external;
            private readonly string _version;

            public RunProbe(ISshSession ssh, System.Net.Http.HttpClient http, Uri listener, Uri? workshop, Uri? external, string? id, string version)
            {
                _ssh = ssh;
                _http = http;
                _listener = listener;
                _workshop = workshop;
                _external = external;
                DeploymentId = id;
                _version = version;
            }

            public string? DeploymentId { get; private set; }

            private SshCurlServerProbe OfficeProbe() =>
                new SshCurlServerProbe(_ssh, z => z == NetworkZone.OfficeLan ? _listener : null, DeploymentId ?? "bootstrap", _version);

            public async Task<HealthSnapshot> GetHealthAsync(NetworkZone zone, CancellationToken ct)
            {
                if (zone != NetworkZone.OfficeLan)
                {
                    var remote = new HttpServerProbe(_http, z => z == NetworkZone.WorkshopLan ? _workshop : _external,
                        DeploymentId ?? string.Empty, _version);
                    return await remote.GetHealthAsync(zone, ct).ConfigureAwait(false);
                }

                HealthSnapshot health = await OfficeProbe().GetHealthAsync(zone, ct).ConfigureAwait(false);
                DeploymentId ??= health.DeploymentId;
                return health;
            }

            public Task<CanaryResult> LoginCanaryAsync(CanaryAccount account, CancellationToken ct) =>
                OfficeProbe().LoginCanaryAsync(account, ct);

            public Task<AdminRoleMappingProbeResult> VerifyAdminRoleMappingAsync(
                CanaryAccount account,
                RoleMappingExpectation expectation,
                CancellationToken ct) =>
                OfficeProbe().VerifyAdminRoleMappingAsync(account, expectation, ct);

            public Task<UpdateProbeResult> TryDownloadUpdateAsync(NetworkZone zone, CancellationToken ct) =>
                OfficeProbe().TryDownloadUpdateAsync(zone, ct);
        }

        private sealed class ProgressLog : IProgress<string>, IDisposable
        {
            private readonly IProgress<string> _progress;
            private readonly AdminLog _log;

            public ProgressLog(IProgress<string> progress, AdminLog log)
            {
                _progress = progress;
                _log = log;
            }

            public void Report(string value)
            {
                _log.Write("INFO", value);
                _progress.Report(value);
            }

            public void Dispose() => _log.PruneOlderThan(30);
        }
    }
}
