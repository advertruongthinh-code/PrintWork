using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;

namespace PrintWork.Core.ViewModels
{
    public sealed class LoginViewModel : ObservableObject
    {
        private readonly ApiClient _apiClient;
        private readonly LocalConfigStore _configStore;
        private readonly UpdateService _updateService;
        private readonly ILocalizationProvider _loc;
        private readonly bool _requireTrustedRoutes;

        private string _serverBaseUrl = string.Empty;
        private string? _serverInput;
        private string _username = string.Empty;
        private string _errorMessage = string.Empty;
        private bool _isBusy;
        private bool _rememberLogin;
        private bool _isDiscoveringRoutes;
        private int _routeLook;
        private string _selectedEndpointId = string.Empty;
        private string _connectionStatus = string.Empty;
        private IReadOnlyList<LoginEndpointChoice> _endpointChoices = Array.Empty<LoginEndpointChoice>();
        private bool _hasSoftUpdate;
        private string _softUpdateText = string.Empty;
        private ReleaseManifestResponse? _availableManifest;

        public LoginViewModel(
            ApiClient apiClient,
            LocalConfigStore configStore,
            UpdateService updateService,
            ILocalizationProvider loc,
            bool requireTrustedRoutes = false)
        {
            _apiClient = apiClient;
            _configStore = configStore;
            _updateService = updateService;
            _loc = loc;
            _requireTrustedRoutes = requireTrustedRoutes;

            ClientConfig cfg = _configStore.LoadConfig();
            _serverBaseUrl = cfg.ServerBaseUrl;
            _endpointChoices = _apiClient.Routes.Endpoints.Select(endpoint =>
                new LoginEndpointChoice(endpoint.Id, LocalizeEndpointLabel(endpoint.Id, endpoint.Label, _loc))).ToArray();
            _selectedEndpointId = _endpointChoices.Any(choice => choice.Id == cfg.SelectedEndpointId)
                ? cfg.SelectedEndpointId
                : _endpointChoices.FirstOrDefault()?.Id ?? string.Empty;
            if (_requireTrustedRoutes && _endpointChoices.Count == 0)
            {
                _connectionStatus = _loc.Get(LocalizationKeys.LoginNoTrustedRoutes);
            }

            SaveConnectionCommand = new RelayCommand(() =>
            {
                try
                {
                    SaveConnectionConfig();
                }
                catch (ArgumentException)
                {
                    ErrorMessage = _loc.Get(LocalizationKeys.LoginInvalidServerUrl);
                }
            });
        }

        public event EventHandler<LoginResponse>? LoginSucceeded;
        public event EventHandler<ReleaseManifestResponse?>? MandatoryUpdateTriggered;

        public IRelayCommand SaveConnectionCommand { get; }

        public string ClientVersion => _apiClient.ClientVersion;

        public static string LocalizeEndpointLabel(string id, string rawLabel, ILocalizationProvider loc)
        {
            return (id, rawLabel) switch
            {
                ("lan-office", "NAS Van Phong (10.0.0.10)") => loc.Get(LocalizationKeys.SettingsEndpointOffice) + " (10.0.0.10)",
                ("lan-workshop", "NAS Xuong (192.168.1.10)") => loc.Get(LocalizationKeys.SettingsEndpointWorkshop) + " (192.168.1.10)",
                ("public-tunnel", "Tu xa (pw.truongthinhads.vn)") => loc.Get(LocalizationKeys.SettingsEndpointRemote) + " (pw.truongthinhads.vn)",
                _ => rawLabel,
            };
        }

        public string ServerBaseUrl
        {
            get => _serverBaseUrl;
            set => SetProperty(ref _serverBaseUrl, value);
        }

        public string Username
        {
            get => _username;
            set => SetProperty(ref _username, value);
        }

        public string ErrorMessage
        {
            get => _errorMessage;
            set => SetProperty(ref _errorMessage, value);
        }

        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    OnPropertyChanged(nameof(CanSubmit));
                }
            }
        }

        public bool RememberLogin
        {
            get => _rememberLogin;
            set => SetProperty(ref _rememberLogin, value);
        }

        public bool IsDiscoveringRoutes
        {
            get => _isDiscoveringRoutes;
            private set
            {
                if (SetProperty(ref _isDiscoveringRoutes, value))
                {
                    OnPropertyChanged(nameof(CanSubmit));
                    OnPropertyChanged(nameof(CanDiscoverRoutes));
                }
            }
        }

        public bool CanSubmit
        {
            get
            {
                if (IsBusy || IsDiscoveringRoutes || !_requireTrustedRoutes)
                {
                    return !IsBusy && !IsDiscoveringRoutes;
                }
                string? id = _serverInput is null ? SelectedEndpointId : FindConfiguredServerId(_serverInput);
                TrustedEndpoint? active = _apiClient.Routes.State.ActiveDataEndpoint;
                return id is not null && (active?.Id == id ||
                    FindDeploymentOffer(id) is not null ||
                    FindRoute(id) is { } route && ((active is not null && route.ExpectedDeploymentId != Guid.Empty) ||
                        _apiClient.GetPendingLanCertificate(route) is not null));
            }
        }

        public string ActiveTransportBadgeText =>
            _apiClient.Routes.ActiveTransportKind == ActiveTransportKind.Offline && NeedsRouteConfirmation(SelectedEndpointId)
                ? _loc.Get(LocalizationKeys.LoginServerFoundPendingConfirm)
                : _loc.Get(LocalizationKeys.RouteTransportKey(_apiClient.Routes.ActiveTransportKind));

        public string SelectedEndpointLabel =>
            _endpointChoices.FirstOrDefault(choice => choice.Id == SelectedEndpointId)?.Label ?? string.Empty;

        private TrustedEndpoint? SelectedRoute => FindRoute(SelectedEndpointId);

        private TrustedEndpoint? FindRoute(string id) => _apiClient.Routes.Endpoints.FirstOrDefault(
            route => route.Id == id);

        private EndpointProbeResult? FindDeploymentOffer(string endpointId) => _apiClient.Routes.State.Probes.FirstOrDefault(
            probe => probe.Endpoint.Id == endpointId && probe.Endpoint.ExpectedDeploymentId == Guid.Empty &&
            probe.ObservedDeploymentId is Guid deployment && TrustedEndpointCatalog.IsVersion4(deployment));

        /// <summary>The window says one plain sentence; what an administrator has to compare goes to the log.</summary>
        private bool IsWrongServer(ActiveEndpointState state, TrustedEndpoint? server)
        {
            if (server is not { } route)
            {
                return false;
            }
            if (_apiClient.GetLanCertificateMismatch(route) is { } certificate)
            {
                _configStore.LogWarning($"Wrong server at {route.Origin}: certificate {certificate.CertSha256}, trusted {certificate.PinnedSha256}");
                return true;
            }
            if (route.ExpectedDeploymentId != Guid.Empty && state.Probes.FirstOrDefault(probe => probe.Endpoint.Id == route.Id) is
                { ObservedDeploymentId: Guid observed, DeploymentMatches: false })
            {
                _configStore.LogWarning($"Wrong server at {route.Origin}: deployment {observed:D}, expected {route.ExpectedDeploymentId:D}");
                return true;
            }
            return false;
        }

        private bool NeedsRouteConfirmation(string endpointId) =>
            !string.IsNullOrEmpty(endpointId) && (
                FindDeploymentOffer(endpointId) is not null ||
                (FindRoute(endpointId) is { } route && _apiClient.GetPendingLanCertificate(route) is not null));

        /// <summary>The check that a pick in the list started because nothing was known about that server.</summary>
        internal Task PickedRouteCheck { get; private set; } = Task.CompletedTask;

        public bool CanDiscoverRoutes => !IsDiscoveringRoutes && _endpointChoices.Count > 0;

        public IReadOnlyList<LoginEndpointChoice> EndpointChoices => _endpointChoices;

        public string SelectedEndpointId
        {
            get => _selectedEndpointId;
            set
            {
                if (SelectEndpoint(value))
                {
                    LookAtPick();
                }
            }
        }

        /// <summary>A pick whose button stays off has to say why, or what comes next, without another click. During a sign-in it waits for the end.</summary>
        private void LookAtPick()
        {
            if (_requireTrustedRoutes && !IsBusy && !CanSubmit)
            {
                PickedRouteCheck = LookAtRoutesAsync(picked: true, CancellationToken.None);
            }
        }

        private bool SelectEndpoint(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                return false;
            }
            bool changed = SetProperty(ref _selectedEndpointId, id, nameof(SelectedEndpointId));
            bool clearedInput = SetProperty(ref _serverInput, null, nameof(SelectedEndpointId));
            if (changed)
            {
                OnPropertyChanged(nameof(SelectedEndpointLabel));
                OnPropertyChanged(nameof(ActiveTransportBadgeText));
            }
            if (changed || clearedInput)
            {
                OnPropertyChanged(nameof(CanSubmit));
            }
            return changed;
        }

        public string ConnectionStatus
        {
            get => _connectionStatus;
            private set => SetProperty(ref _connectionStatus, value);
        }

        public bool HasSoftUpdate
        {
            get => _hasSoftUpdate;
            set => SetProperty(ref _hasSoftUpdate, value);
        }

        public string SoftUpdateText
        {
            get => _softUpdateText;
            set => SetProperty(ref _softUpdateText, value);
        }

        public ReleaseManifestResponse? AvailableManifest => _availableManifest;

        public void SaveConnectionConfig()
        {
            ClientConfig cfg = _configStore.LoadConfig();
            if (_requireTrustedRoutes || _apiClient.Routes.IsConfigured)
            {
                cfg.SelectedEndpointId = SelectedEndpointId;
            }
            else
            {
                cfg.ServerBaseUrl = ServerBaseUrl;
            }
            _configStore.SaveConfig(cfg);
            ServerBaseUrl = _apiClient.Routes.State.ActiveDataEndpoint?.Origin.ToString() ?? cfg.ServerBaseUrl;
            ErrorMessage = string.Empty;
        }

        public void ReloadConnectionConfig()
        {
            ClientConfig config = _configStore.LoadConfig();
            ServerBaseUrl = config.ServerBaseUrl;
            ErrorMessage = string.Empty;
            string prior = SelectedEndpointId;
            _endpointChoices = _apiClient.Routes.Endpoints.Select(endpoint =>
                new LoginEndpointChoice(endpoint.Id, LocalizeEndpointLabel(endpoint.Id, endpoint.Label, _loc))).ToArray();
            _selectedEndpointId = _endpointChoices.Any(choice => choice.Id == prior)
                ? prior : _endpointChoices.FirstOrDefault()?.Id ?? string.Empty;
            OnPropertyChanged(nameof(EndpointChoices));
            _serverInput = null;
            OnPropertyChanged(nameof(SelectedEndpointId));
            OnPropertyChanged(nameof(SelectedEndpointLabel));
            OnPropertyChanged(nameof(CanDiscoverRoutes));
            OnPropertyChanged(nameof(CanSubmit));
            OnPropertyChanged(nameof(ActiveTransportBadgeText));
        }

        public void UpdateServerInput(string input)
        {
            if (SetProperty(ref _serverInput, input))
            {
                OnPropertyChanged(nameof(CanSubmit));
            }
        }

        private string? FindConfiguredServerId(string input)
        {
            string server = input.Trim();
            LoginEndpointChoice[] matchingLabels = EndpointChoices
                .Where(candidate => string.Equals(candidate.Label, server, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (matchingLabels.Any(candidate => candidate.Id == SelectedEndpointId))
            {
                return SelectedEndpointId;
            }
            if (LocalConfigStore.TryNormalizeEndpointOrigin(server, out string origin) &&
                _apiClient.Routes.GetEndpoint(new Uri(origin)) is { } endpoint)
            {
                return endpoint.Id;
            }
            return matchingLabels.Length == 1 ? matchingLabels[0].Id : null;
        }

        public bool TrySelectConfiguredServer(string input)
        {
            if (!_requireTrustedRoutes && EndpointChoices.Count == 0)
            {
                return true;
            }
            if (FindConfiguredServerId(input) is { } id)
            {
                SelectEndpoint(id); // the caller signs in or looks at the routes itself
                return true;
            }
            ErrorMessage = _loc.Get(LocalizationKeys.LoginConfiguredServerOnly);
            return false;
        }

        public async Task InitializeConnectionAsync(CancellationToken ct = default)
        {
            if (_requireTrustedRoutes || _apiClient.Routes.IsConfigured)
            {
                await DiscoverRoutesAsync(ct);
                while (!PickedRouteCheck.IsCompleted)
                {
                    await PickedRouteCheck; // the version check looks at the routes as well and would cancel this look
                }
            }
            if (!ct.IsCancellationRequested)
            {
                await CheckVersionOnStartupAsync(ct);
            }
        }

        public Task DiscoverRoutesAsync(CancellationToken ct = default) =>
            CanDiscoverRoutes ? LookAtRoutesAsync(picked: false, ct) : Task.CompletedTask;

        /// <summary><paramref name="picked"/>: the user just picked this server, so the selection stays where it is.</summary>
        private async Task LookAtRoutesAsync(bool picked, CancellationToken ct)
        {
            int look = ++_routeLook; // the latest look wins; an earlier one says nothing any more
            IsDiscoveringRoutes = true;
            ConnectionStatus = _loc.Get(LocalizationKeys.LoginCheckingRoutes);
            // Only a person leaves a built-in server for one added by hand, however fast that one answers.
            bool MayMoveTo(TrustedEndpoint target) =>
                !picked && (SelectedRoute is not { } current || !_apiClient.IsBuiltIn(current) || _apiClient.IsBuiltIn(target));
            try
            {
                SaveConnectionConfig();
                ActiveEndpointState result = await _apiClient.RefreshRoutesAsync(ct);
                if (look != _routeLook)
                {
                    return;
                }
                if (!picked && result.ActiveDataEndpoint is { } byHand && !MayMoveTo(byHand))
                {
                    // It answered first and ended the look early: the built-in servers get their full time, and it is never used in their place.
                    EndpointProbeResult[] own = await _apiClient.Routes.ProbeRecoveryRoutesAsync(_apiClient.Routes.Endpoints.Where(_apiClient.IsBuiltIn), ct);
                    if (look != _routeLook)
                    {
                        return;
                    }
                    TrustedEndpoint? best = ApiClient.BestMatches(own).FirstOrDefault();
                    _apiClient.Routes.InvalidateDataEndpoint(byHand.Origin);
                    if (best is not null)
                    {
                        _apiClient.Routes.PinDataEndpoint(best);
                    }
                    result = new ActiveEndpointState(best, result.ActiveUpdateEndpoint, own.Concat(result.Probes).ToArray());
                }
                bool wrongServer = result.ActiveDataEndpoint is null && IsWrongServer(result, SelectedRoute);
                if (!picked && !wrongServer && result.ActiveDataEndpoint is null && !NeedsRouteConfirmation(SelectedEndpointId) &&
                    ApiClient.BestMatches(result.Probes.Where(probe => _apiClient.IsBuiltIn(probe.Endpoint))).FirstOrDefault() is { } builtIn)
                {
                    // The selected server is off and has no known deployment, so the look above could not use the built-in one that answers.
                    _selectedEndpointId = builtIn.Id;
                    SaveConnectionConfig();
                    result = await _apiClient.RefreshRoutesAsync(ct);
                    if (look != _routeLook)
                    {
                        return;
                    }
                    wrongServer = result.ActiveDataEndpoint is null && IsWrongServer(result, SelectedRoute);
                }
                _endpointChoices = _apiClient.Routes.Endpoints.Select(endpoint =>
                {
                    var probe = result.Probes.FirstOrDefault(entry => entry.Endpoint.Id == endpoint.Id);
                    string label = LocalizeEndpointLabel(endpoint.Id, endpoint.Label, _loc);
                    return new LoginEndpointChoice(endpoint.Id, probe?.RoundtripMs is long latency
                        ? _loc.Format(LocalizationKeys.LoginRouteLatency, label, latency)
                        : label);
                }).ToArray();
                OnPropertyChanged(nameof(EndpointChoices));

                if (result.ActiveDataEndpoint is { } active)
                {
                    if (MayMoveTo(active))
                    {
                        _selectedEndpointId = active.Id;
                    }
                    ServerBaseUrl = active.Origin.ToString();
                    ConnectionStatus = string.Empty;
                }
                else
                {
                    if (!NeedsRouteConfirmation(_selectedEndpointId))
                    {
                        TrustedEndpoint? candidate = _apiClient.Routes.Endpoints
                            .Where(endpoint => NeedsRouteConfirmation(endpoint.Id) && MayMoveTo(endpoint))
                            .OrderByDescending(endpoint => endpoint.IsLanRoute)
                            .ThenBy(endpoint => result.Probes
                                .FirstOrDefault(probe => probe.Endpoint.Id == endpoint.Id)?.RoundtripMs ?? long.MaxValue)
                            .FirstOrDefault();
                        if (candidate is not null)
                        {
                            _selectedEndpointId = candidate.Id;
                        }
                    }
                    bool needsApproval = NeedsRouteConfirmation(SelectedEndpointId);
                    bool missingRoot = SelectedRoute is { } target && _apiClient.HasUntrustedPublicRoot(target);
                    ConnectionStatus = _loc.Get(needsApproval ? LocalizationKeys.LoginServerFoundPendingPrompt :
                        wrongServer ? LocalizationKeys.LoginWrongServer :
                        missingRoot ? LocalizationKeys.LoginPublicRootRequired : LocalizationKeys.LoginNoVerifiedRoute);
                }
                _serverInput = null;
                OnPropertyChanged(nameof(SelectedEndpointId));
                OnPropertyChanged(nameof(SelectedEndpointLabel));
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                if (look == _routeLook)
                {
                    _configStore.LogWarning($"Trusted route discovery stopped: {ex.GetType().Name}");
                    ConnectionStatus = _loc.Get(LocalizationKeys.LoginNoVerifiedRoute);
                }
            }
            finally
            {
                if (look == _routeLook)
                {
                    IsDiscoveringRoutes = false;
                    OnPropertyChanged(nameof(CanSubmit));
                    OnPropertyChanged(nameof(ActiveTransportBadgeText));
                }
            }
        }

        public async Task CheckVersionOnStartupAsync(CancellationToken ct = default)
        {
            try
            {
                UpdateEvaluationResult result = await _updateService.CheckForUpdatesAsync(ct);
                _availableManifest = result.Manifest;
                if (result.Status == UpdateEvaluationStatus.MandatoryUpdateRequired)
                {
                    MandatoryUpdateTriggered?.Invoke(this, result.Manifest);
                }
                else if (result.Status == UpdateEvaluationStatus.SoftUpdateAvailable && result.Manifest is not null)
                {
                    HasSoftUpdate = true;
                    SoftUpdateText = _loc.Format(LocalizationKeys.LoginSoftUpdateBanner, result.Manifest.LatestVersion);
                }
                else
                {
                    HasSoftUpdate = false;
                    SoftUpdateText = string.Empty;
                }
            }
            catch (Exception ex)
            {
                _configStore.LogWarning($"Startup version check failed: {ex.Message}");
                HasSoftUpdate = false;
                SoftUpdateText = string.Empty;
                if (!ApiClient.IsTransientNetworkOrGatewayError(ex))
                {
                    ErrorMessage = ViewModelHelpers.TranslateException(ex, _loc, ServerBaseUrl);
                }
            }
        }

        public async Task<LoginResponse?> LoginAsync(string password, CancellationToken ct = default,
            Func<string, bool>? confirm = null)
        {
            if (!CanSubmit)
            {
                return null;
            }

            ErrorMessage = string.Empty;
            if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrWhiteSpace(password))
            {
                ErrorMessage = _loc.Get(LocalizationKeys.LoginRequiredInputs);
                return null;
            }

            try
            {
                SaveConnectionConfig();
            }
            catch (ArgumentException)
            {
                ErrorMessage = _loc.Get(LocalizationKeys.LoginInvalidServerUrl);
                return null;
            }

            string triedId = SelectedEndpointId;
            LoginResponse? resp = null;
            IsBusy = true;
            try
            {
                TrustedEndpoint? confirmed = null;
                if (_requireTrustedRoutes && SelectedRoute is { } selected)
                {
                    if (selected.ExpectedDeploymentId != Guid.Empty)
                    {
                        confirmed = selected;
                    }
                    string? digest = _apiClient.GetPendingLanCertificate(selected);
                    if (digest is not null)
                    {
                        if (confirm?.Invoke(_loc.Format(LocalizationKeys.LoginLanCertificateConfirmFormat,
                            selected.Origin.GetLeftPart(UriPartial.Authority), digest)) != true)
                        {
                            return null;
                        }
                        if (!_apiClient.ConfirmLanCertificate(selected, digest))
                        {
                            // The server offered another certificate while the dialog was open.
                            ErrorMessage = _loc.Get(LocalizationKeys.LoginStaleOffer);
                            return null;
                        }
                        await _apiClient.Routes.RefreshAsync(selected.Id, null, ct, requireSelected: true);
                    }
                    if (selected.ExpectedDeploymentId == Guid.Empty)
                    {
                        EndpointProbeResult? offered = FindDeploymentOffer(selected.Id);
                        if (offered?.ObservedDeploymentId is not Guid deployment ||
                            confirm?.Invoke(_loc.Format(LocalizationKeys.LoginDeploymentConfirmFormat,
                                selected.Origin.GetLeftPart(UriPartial.Authority), deployment)) != true)
                        {
                            ErrorMessage = _loc.Get(LocalizationKeys.LoginVerifyServerRequired);
                            return null;
                        }
                        confirmed = _apiClient.ConfirmDeployment(offered);
                        if (confirmed is null)
                        {
                            ErrorMessage = _loc.Get(LocalizationKeys.LoginNoVerifiedRoute);
                            return null;
                        }
                    }
                }
                resp = await _apiClient.LoginAsync(Username.Trim(), password, ct, confirmed);
                LoginSucceeded?.Invoke(this, resp);
                return resp;
            }
            catch (ApiException ex) when (ex.ErrorCode == "client_upgrade_required")
            {
                ErrorMessage = ViewModelHelpers.TranslateException(ex, _loc);
                ReleaseManifestResponse? manifest = _availableManifest;
                if (manifest is null)
                {
                    try
                    {
                        manifest = await _apiClient.GetVersionAsync(ct);
                    }
                    catch
                    {
                        // Ignore manifest fetch failure and still open gate.
                    }
                }
                MandatoryUpdateTriggered?.Invoke(this, manifest);
                return null;
            }
            catch (Exception ex)
            {
                _configStore.LogError($"Login failed for server: {ex.GetType().Name}");
                TrustedEndpoint? tried = FindRoute(triedId); // the list stays usable meanwhile: the selection may be another server by now
                ErrorMessage = IsWrongServer(_apiClient.Routes.State, tried) || ex is ApiException { ErrorCode: "deployment_mismatch" }
                    ? _loc.Get(LocalizationKeys.LoginWrongServer)
                    : tried is not null && _apiClient.HasUntrustedPublicRoot(tried) ? _loc.Get(LocalizationKeys.LoginPublicRootRequired)
                    : ViewModelHelpers.TranslateException(ex, _loc, tried?.Origin.ToString() ?? ServerBaseUrl);
                return null;
            }
            finally
            {
                IsBusy = false;
                OnPropertyChanged(nameof(CanSubmit));
                OnPropertyChanged(nameof(ActiveTransportBadgeText));
                if (resp is null && SelectedEndpointId != triedId)
                {
                    string error = ErrorMessage.Length == 0 || FindRoute(triedId) is not { } tried ? ErrorMessage
                        : LocalizeEndpointLabel(tried.Id, tried.Label, _loc) + ": " + ErrorMessage;
                    LookAtPick();
                    ErrorMessage = error; // the look cleared it, but this one is about the server that was tried
                }
            }
        }
    }

    public sealed class LoginEndpointChoice
    {
        public LoginEndpointChoice(string id, string label)
        {
            Id = id;
            Label = label;
        }

        public string Id { get; }
        public string Label { get; }
    }
}
