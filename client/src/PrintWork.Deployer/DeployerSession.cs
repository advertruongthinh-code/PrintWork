using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintWork.Core.Contracts;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Core.ViewModels;
using PrintWork.Deployer.Remote;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Nas;
using PrintWork.Deployer.Remote.Sources;
using PrintWork.Deployer.Remote.Ssh;
using PrintWork.Deployer.Resources;
using PrintWork.Deployer.Views;

namespace PrintWork.Deployer
{
    public sealed partial class DeployerSession : ObservableObject, IDisposable
    {
        private readonly Func<Window?> _window;
        private readonly SettingsStore _store;
        private readonly string _folder;
        private readonly HttpClient _releaseHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        private readonly HttpClient _probeHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        private readonly RemoteCapabilities _caps;
        private readonly DeployerSettings _settings;
        private readonly ManifestVerifier _verifier;
        private readonly RolesStep _rolesStep;
        private readonly Func<ConnectionInput, CancellationToken, Task<ISshSession>> _open;
        private readonly Func<string, string, IReadOnlyList<string>, CancellationToken, bool> _confirm;
        private readonly Func<RestorePlan, string, CancellationToken, bool> _confirmRestore;
        private ISshSession? _ssh;
        private string? _nasUser;
        private string _nasPassword = string.Empty;
        private string? _installedVersion;
        private string _packageFolder = string.Empty;
        private string _packageFeedback = string.Empty;
        private string _advancedFeedback = string.Empty;
        private bool _working;
        private bool _disposed;
        private readonly string _currentDeployerVersion;

        /// <summary>Waiting between two health checks; a test does not wait.</summary>
        internal Func<TimeSpan, CancellationToken, Task> PollDelay { get; set; } = Task.Delay;

        public DeployerSession(string folder, Func<Window?> window)
            : this(folder, window, null, null, null, null)
        {
        }

        /// <summary>For tests: a fake NAS, another signing key and answers to the confirmation windows. null means the real one.</summary>
        internal DeployerSession(
            string folder,
            Func<Window?> window,
            Func<ConnectionInput, CancellationToken, Task<ISshSession>>? open,
            ManifestVerifier? verifier,
            Func<string, string, IReadOnlyList<string>, CancellationToken, bool>? confirm,
            Func<RestorePlan, string, CancellationToken, bool>? confirmRestore)
        {
            _open = open ?? OpenNasAsync;
            _confirm = confirm ?? ConfirmChange;
            _confirmRestore = confirmRestore ?? ConfirmRestore;
            _folder = folder;
            _window = window;
            _store = new SettingsStore(folder);
            _settings = _store.LoadSettings();
            _caps = new RemoteCapabilities { SamLdbPath = _settings.SamLdbPath };
            var version = typeof(DeployerSession).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!PrintWorkSemVer.TryParse(version, out PrintWorkSemVer? parsed) || parsed is null)
            {
                throw new DeployerException(DeployerErrorCode.VersionInvalid, "invalid Deployer version");
            }

            _verifier = verifier ?? ManifestVerifier.CreatePinned(parsed);
            _currentDeployerVersion = parsed.Raw;
            var github = new GitHubReleaseSource(_releaseHttp, _settings.GitHubRepo);
            ActiveSource = github;
            Source = new PackageSourceSelection(() => PackageFolder.Length == 0 ? github : new LocalFolderSource(PackageFolder));
            Connect = new ConnectViewModel(ConnectNasAsync);
            Package = new PackageViewModel(Source);
            Roles = new RolesPermissionsViewModel(_settings.EnableHighRiskFeatures);
            _rolesStep = new RolesStep(Roles);
            _rolesStep.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(RolesStep.HasPermissionWarnings) || e.PropertyName == nameof(RolesStep.PermissionsAcknowledged))
                {
                    OnPropertyChanged(e.PropertyName);
                }
            };
            Advanced = new AdvancedViewModel(new EnvSettings(), _settings.OfficeLanCidrs);
            ExternalUrl = _settings.ExternalHealthUrl ?? string.Empty;
            Data = new DataViewModel(ListBackupsAsync, BackUpNowAsync, () => Connect.NasName, 0, DateTime.UtcNow);
            Review = new ReviewDeployViewModel(RunDeployAsync, IsReady, SetDeployBusy);
            Wizard = new MainViewModel(new IWizardStep[] { Connect, Package, _rolesStep, Review });
            Connect.PropertyChanged += ConnectionChanged;
            Package.PropertyChanged += VersionChanged;
            Roles.PropertyChanged += RolesChanged;
            Roles.Entries.CollectionChanged += (_, _) => RefreshMappings();
            Data.PropertyChanged += (_, _) => RefreshAvailability();
            Wizard.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.CurrentIndex) && Wizard.CurrentIndex == 3)
                {
                    RefreshReview();
                }
            };
            LoadPendingRun();
        }

        public MainViewModel Wizard { get; }
        public ConnectViewModel Connect { get; }
        public PackageViewModel Package { get; }
        public RolesPermissionsViewModel Roles { get; }
        public AdvancedViewModel Advanced { get; private set; }
        public DataViewModel Data { get; }
        public ReviewDeployViewModel Review { get; }
        private PackageSourceSelection Source { get; }
        private IPackageSource ActiveSource { get; set; }
        public string OfficeUrl { get; set; } = string.Empty;
        public string WorkshopUrl { get; set; } = string.Empty;
        public string ExternalUrl { get; set; }
        public string SmbPassword { private get; set; } = string.Empty;
        public string WorkshopPassword { private get; set; } = string.Empty;
        public string DeploymentId => Advanced.Settings.DeploymentId;
        public string DetectedDomain => Connect.IsConnected ? Advanced.Settings.AdRealm : string.Empty;
        public bool CanForgetHostKey => CanEditOptions && Connect.Status == nameof(DeployerErrorCode.HostKeyChanged);
        public bool HasActiveWork => _working || Connect.IsBusy || Package.IsBusy || Data.IsBusy || Review.IsRunning;
        public bool CanEditOptions => !_working && !Review.IsRunning && !Data.IsBusy && !Connect.IsBusy && !Package.IsBusy;
        public bool CanEditConnection => !_working && !Review.IsRunning && !Data.IsBusy && !Package.IsBusy;
        public bool CanUseData => CanEditOptions && Connect.IsConnected && _mode?.Mode == DeployMode.Upgrade;
        public bool CanResolveRun => CanEditOptions && Connect.IsConnected;
        public bool CanManageBackups => CanUseData && Data.IsListCurrent;
        public bool HighRiskEnabled => _settings.EnableHighRiskFeatures;
        public string PackageFeedback { get => _packageFeedback; private set => SetProperty(ref _packageFeedback, value); }
        public string AdvancedFeedback { get => _advancedFeedback; private set => SetProperty(ref _advancedFeedback, value); }

        public string PackageFolder
        {
            get => _packageFolder;
            set
            {
                if (SetProperty(ref _packageFolder, (value ?? string.Empty).Trim()))
                {
                    Package.Reset();
                    Package.Versions.Clear();
                    PackageFeedback = string.Empty;
                }
            }
        }

        private async Task<ISshSession> OpenNasAsync(ConnectionInput input, CancellationToken ct)
        {
            var hostKeys = new HostKeyStore(Path.Combine(_folder, "known_hosts.json"));
            var connector = new SshConnector(hostKeys, (offer, token) =>
                Application.Current.Dispatcher.InvokeAsync(() =>
                {
                    token.ThrowIfCancellationRequested();
                    Window? owner = _window();
                    var dialog = new HostKeyDialog(new HostKeyViewModel(offer.Host + ":" + offer.Port, offer.Fingerprint, null));
                    if (owner is not null)
                    {
                        dialog.Owner = owner;
                    }

                    return dialog.ShowDialog() == true;
                }, System.Windows.Threading.DispatcherPriority.Normal, token).Task);
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
            return await connector.ConnectAsync(
                new SshConnectionOptions(input.Host, input.Port, input.Username, input.Password), pending.Token);
        }

        private async Task<string> ConnectNasAsync(ConnectionInput input, CancellationToken ct)
        {
            ISshSession ssh = await _open(input, ct);
            try
            {
                string hostname = (await RunTextAsync(ssh, new RemoteCommand("hostname"), ct)).Trim();
                if (string.IsNullOrWhiteSpace(hostname) || hostname.Any(char.IsControl))
                {
                    throw new DeployerException(DeployerErrorCode.ConnectionFailed, "no valid NAS hostname");
                }

                var ad = new AdCommands(_caps);
                var groups = await ReadDirectoryAsync(ssh, ad.ListGroups(), MappingEntryKind.Group, ct);
                if (groups.Count == 0)
                {
                    throw new DeployerException(DeployerErrorCode.ConnectionFailed, "no AD groups found on NAS");
                }

                await DiscoverTargetAsync(ssh, input.Host, hostname, groups[0].Dn, ct);
                await RefreshPendingRunAsync(ssh, Layout(), hostname, ct);
                ct.ThrowIfCancellationRequested();
                (_ssh as IDisposable)?.Dispose();
                _ssh = ssh;
                _nasUser = input.Username;
                _nasPassword = input.Password;
                UpdateGroups(groups);
                return hostname;
            }
            catch
            {
                (ssh as IDisposable)?.Dispose();
                throw;
            }
        }

        private void ConnectionChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(ConnectViewModel.IsConnected) && !Connect.IsConnected)
            {
                ResetTarget();
            }

            Review.Refresh();
            RefreshAvailability();
        }

        private void ResetTarget()
        {
            (_ssh as IDisposable)?.Dispose();
            _ssh = null;
            _nasPassword = string.Empty;
            _mode = null;
            _installedVersion = null;
            _connectedHome = null;
            _connectedVolumeRoot = null;
            _currentManifestThreshold = null;
            _currentEnvThreshold = null;
            _directoryRealm = string.Empty;
            _directoryNetbios = null;
            _rollback = null;
            RollbackFeedback = string.Empty;
            Advanced = new AdvancedViewModel(new EnvSettings(), _settings.OfficeLanCidrs);
            OfficeUrl = string.Empty;
            WorkshopUrl = string.Empty;
            ExternalUrl = string.Empty;
            SmbPassword = string.Empty;
            WorkshopPassword = string.Empty;
            Roles.CanaryUsername = string.Empty;
            Roles.CanaryPassword = string.Empty;
            Roles.SetMatrixConfirmed(false);
            Roles.Entries.Clear();
            DirectoryMatches.Clear();
            DesignGroups.Clear();
            DesignGroup = null;
            Data.Backups.Clear();
            Data.SelectedNames.Clear();
            PermissionRows.Clear();
            RolesFeedback = string.Empty;
            DataFeedback = string.Empty;
            LockFeedback = string.Empty;
            AdvancedFeedback = string.Empty;
            OnPropertyChanged(nameof(Advanced));
            OnPropertyChanged(nameof(OfficeUrl));
            OnPropertyChanged(nameof(WorkshopUrl));
            OnPropertyChanged(nameof(ExternalUrl));
            OnPropertyChanged(nameof(DeploymentId));
        }

        private void VersionChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(PackageViewModel.SelectedVersion))
            {
                PackageFeedback = string.Empty;
                if (Package.SelectedVersion is ReleaseInfo version && _mode is ModeDecision mode && Connect.IsConnected)
                {
                    try
                    {
                        VersionPolicy.CheckVersionChange(_installedVersion, version.Version);
                        ActiveSource = Source.Current;
                        Advanced.Settings.AppVersion = version.Version;
                        Package.Mode = mode;
                    }
                    catch (DeployerException ex)
                    {
                        PackageFeedback = LocExtension.Status(ex.Code.ToString());
                    }
                    catch (ArgumentException)
                    {
                        PackageFeedback = LocExtension.Status(nameof(DeployerErrorCode.SourceUnavailable));
                    }
                }
            }

            Review.Refresh();
            RefreshAvailability();
        }

        public void ValidateAdvanced()
        {
            Advanced.Validate();
            EnvSettings draft = Advanced.Settings.Clone();
            draft.AppVersion = Package.SelectedVersion?.Version ?? _installedVersion ?? _currentDeployerVersion;
            draft.MinSupportedVersion = _currentManifestThreshold ?? _currentEnvThreshold ?? draft.AppVersion;
            if (_mode?.Mode != DeployMode.Upgrade && draft.DeploymentId.Length == 0)
            {
                draft.DeploymentId = Guid.NewGuid().ToString("D");
            }

            var validation = new AdvancedViewModel(draft, Advanced.OfficeLanCidrs);
            AdvancedFeedback = validation.IsValid && TryEndpoint(OfficeUrl, out _) &&
                TryEndpoint(WorkshopUrl, out _) && TryEndpoint(ExternalUrl, out _)
                ? LocExtension.Get("SettingsValid")
                : LocExtension.Status(nameof(DeployerErrorCode.ConfigInvalid));
        }

        public void ForgetHostKey()
        {
            if (!CanForgetHostKey || MessageBox.Show(_window(), LocExtension.Format("ForgetKeyPrompt", Connect.Host, Connect.Port),
                    LocExtension.Get("HostKeyTitle"), MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            {
                return;
            }

            try
            {
                var store = new HostKeyStore(Path.Combine(_folder, "known_hosts.json"));
                store.Remove(Connect.Host, Connect.Port);
                MessageBox.Show(_window(), LocExtension.Get("ForgetKeyDone"), LocExtension.Get("HostKeyTitle"));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is DeployerException)
            {
                MessageBox.Show(_window(), LocExtension.Status(nameof(DeployerErrorCode.StepFailed)), LocExtension.Get("HostKeyTitle"));
            }
        }

        private void RefreshAvailability()
        {
            OnPropertyChanged(nameof(CanEditOptions));
            OnPropertyChanged(nameof(CanEditConnection));
            OnPropertyChanged(nameof(DetectedDomain));
            OnPropertyChanged(nameof(CanForgetHostKey));
            OnPropertyChanged(nameof(CanRollback));
            OnPropertyChanged(nameof(CanUseData));
            OnPropertyChanged(nameof(CanResolveRun));
            OnPropertyChanged(nameof(CanManageBackups));
        }

        private void SetDeployBusy(bool value)
        {
            Wizard.IsBusy = value;
            RefreshAvailability();
        }

        private void RefreshReview()
        {
            Review.Summary.Clear();
            Review.Summary.Add(LocExtension.Format("SelectedNas", Connect.NasName));
            Review.Summary.Add(LocExtension.Format("SelectedRelease", Package.SelectedVersion?.Version ?? string.Empty));
            Review.Summary.Add(LocExtension.Format("SelectedCanary", Roles.CanaryUsername));
            Review.Summary.Add(LocExtension.Format("SelectedRoles", Roles.Entries.Count));
            Review.LanWarning = LanGuard.Evaluate(System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses.Select(address => address.Address)),
                Advanced.OfficeLanCidrs) != LanGuardStatus.InOfficeLan;
            Review.Refresh();
        }

        private bool IsReady() => Connect.IsComplete && Package.IsComplete && _rolesStep.IsComplete && !Data.IsBusy && !_working;

        private ISshSession NeedSsh() =>
            _ssh ?? throw new DeployerException(DeployerErrorCode.ConnectionFailed, "the NAS is not connected");

        private static async Task<string> RunTextAsync(ISshSession ssh, RemoteCommand command, CancellationToken ct)
        {
            CommandResult result = await ssh.RunAsync(command, ct);
            if (!result.Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "NAS check failed");
            }

            return result.Stdout;
        }

        private NasLayout Layout() => new NasLayout(Advanced.Settings.PrintworkHome, Advanced.Settings.NasVolumeRoot);

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            (_ssh as IDisposable)?.Dispose();
            _releaseHttp.Dispose();
            _probeHttp.Dispose();
        }

        private sealed class PackageSourceSelection : IPackageSource
        {
            private readonly Func<IPackageSource> _source;

            public PackageSourceSelection(Func<IPackageSource> source) => _source = source;

            public IPackageSource Current => _source();
            public Task<IReadOnlyList<ReleaseInfo>> ListVersionsAsync(CancellationToken ct) => Current.ListVersionsAsync(ct);
            public Task<string> GetManifestJsonAsync(string version, CancellationToken ct) => Current.GetManifestJsonAsync(version, ct);
            public Task<Stream> OpenPackageAsync(string version, string name, CancellationToken ct) => Current.OpenPackageAsync(version, name, ct);
        }
    }

    public sealed class DirectoryChoice
    {
        public DirectoryChoice(string account, string sid, string dn, MappingEntryKind kind)
        {
            Account = account;
            Sid = sid;
            Dn = dn;
            Kind = kind;
        }

        public string Account { get; }
        public string Sid { get; }
        public string Dn { get; }
        public MappingEntryKind Kind { get; }
        public string Label => LocExtension.Format("DirectoryChoice", Account, LocExtension.Get(Kind.ToString()));
    }

    public sealed class MappingRow
    {
        public MappingRow(RoleMappingEntry entry) => Entry = entry;

        public RoleMappingEntry Entry { get; }
        public string Label => LocExtension.Format("RoleRow", Entry.DisplayNameSnapshot ?? Entry.Sid,
            LocExtension.Get(Entry.Kind.ToString()), LocExtension.Get(Entry.Role.ToString()), Entry.Sid);
    }
}
