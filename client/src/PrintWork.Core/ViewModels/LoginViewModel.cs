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
        private string _username = string.Empty;
        private string _errorMessage = string.Empty;
        private bool _isBusy;
        private bool _rememberLogin;
        private bool _isDiscoveringRoutes;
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
            _endpointChoices = _apiClient.Routes.Endpoints.Select(endpoint => new LoginEndpointChoice(endpoint.Id, endpoint.Label)).ToArray();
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

        public bool CanSubmit => !IsBusy && !IsDiscoveringRoutes &&
            (!_requireTrustedRoutes || _apiClient.Routes.State.ActiveDataEndpoint?.Id == SelectedEndpointId);
        public bool CanDiscoverRoutes => !IsDiscoveringRoutes && _endpointChoices.Count > 0;

        public IReadOnlyList<LoginEndpointChoice> EndpointChoices => _endpointChoices;

        public string SelectedEndpointId
        {
            get => _selectedEndpointId;
            set
            {
                if (!string.IsNullOrWhiteSpace(value) && SetProperty(ref _selectedEndpointId, value))
                {
                    OnPropertyChanged(nameof(CanSubmit));
                }
            }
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
            ServerBaseUrl = _configStore.LoadConfig().ServerBaseUrl;
            ErrorMessage = string.Empty;
        }

        public async Task InitializeConnectionAsync(CancellationToken ct = default)
        {
            if (_requireTrustedRoutes || _apiClient.Routes.IsConfigured)
            {
                await DiscoverRoutesAsync(ct);
            }
            if (!ct.IsCancellationRequested)
            {
                await CheckVersionOnStartupAsync(ct);
            }
        }

        public async Task DiscoverRoutesAsync(CancellationToken ct = default)
        {
            if (!CanDiscoverRoutes)
            {
                return;
            }

            IsDiscoveringRoutes = true;
            ConnectionStatus = _loc.Get(LocalizationKeys.LoginCheckingRoutes);
            try
            {
                SaveConnectionConfig();
                var result = await _apiClient.RefreshRoutesAsync(ct);
                _endpointChoices = _apiClient.Routes.Endpoints.Select(endpoint =>
                {
                    var probe = result.Probes.FirstOrDefault(entry => entry.Endpoint.Id == endpoint.Id);
                    return new LoginEndpointChoice(endpoint.Id, probe?.RoundtripMs is long latency
                        ? _loc.Format(LocalizationKeys.LoginRouteLatency, endpoint.Label, latency)
                        : endpoint.Label);
                }).ToArray();
                OnPropertyChanged(nameof(EndpointChoices));

                if (result.ActiveDataEndpoint is { } active)
                {
                    SelectedEndpointId = active.Id;
                    OnPropertyChanged(nameof(SelectedEndpointId));
                    ServerBaseUrl = active.Origin.ToString();
                    ConnectionStatus = string.Empty;
                }
                else
                {
                    OnPropertyChanged(nameof(SelectedEndpointId));
                    ConnectionStatus = result.Probes.Any(probe => probe.RoundtripMs.HasValue && !probe.DeploymentMatches)
                        ? _loc.Get(LocalizationKeys.ErrorDeploymentMismatch)
                        : _loc.Get(LocalizationKeys.LoginNoVerifiedRoute);
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                _configStore.LogWarning($"Trusted route discovery stopped: {ex.GetType().Name}");
                ConnectionStatus = _loc.Get(LocalizationKeys.LoginNoVerifiedRoute);
            }
            finally
            {
                IsDiscoveringRoutes = false;
                OnPropertyChanged(nameof(CanSubmit));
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

        public async Task<LoginResponse?> LoginAsync(string password, CancellationToken ct = default)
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

            IsBusy = true;
            try
            {
                LoginResponse resp = await _apiClient.LoginAsync(Username.Trim(), password, ct);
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
                ErrorMessage = ViewModelHelpers.TranslateException(ex, _loc, ServerBaseUrl);
                return null;
            }
            finally
            {
                IsBusy = false;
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
