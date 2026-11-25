using System;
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

        private string _serverBaseUrl = string.Empty;
        private string _username = string.Empty;
        private string _errorMessage = string.Empty;
        private bool _isBusy;
        private bool _isConnectionExpanded;
        private bool _hasSoftUpdate;
        private string _softUpdateText = string.Empty;
        private ReleaseManifestResponse? _availableManifest;

        public LoginViewModel(
            ApiClient apiClient,
            LocalConfigStore configStore,
            UpdateService updateService,
            ILocalizationProvider loc)
        {
            _apiClient = apiClient;
            _configStore = configStore;
            _updateService = updateService;
            _loc = loc;

            ClientConfig cfg = _configStore.LoadConfig();
            _serverBaseUrl = cfg.ServerBaseUrl;
            _isConnectionExpanded = false;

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
            set => SetProperty(ref _isBusy, value);
        }

        public bool IsConnectionExpanded
        {
            get => _isConnectionExpanded;
            set => SetProperty(ref _isConnectionExpanded, value);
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
            cfg.ServerBaseUrl = ServerBaseUrl;
            _configStore.SaveConfig(cfg);
            ServerBaseUrl = cfg.ServerBaseUrl;
            ErrorMessage = string.Empty;
        }

        public void ReloadConnectionConfig()
        {
            ServerBaseUrl = _configStore.LoadConfig().ServerBaseUrl;
            ErrorMessage = string.Empty;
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
            if (IsBusy)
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
                _configStore.LogError($"Login failed for server '{ServerBaseUrl}': {ex}");
                ErrorMessage = ViewModelHelpers.TranslateException(ex, _loc, ServerBaseUrl);
                return null;
            }
            finally
            {
                IsBusy = false;
            }
        }
    }
}
