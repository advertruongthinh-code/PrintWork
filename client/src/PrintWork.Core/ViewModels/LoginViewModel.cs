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
        private string _deviceKey = string.Empty;
        private string _deviceId = string.Empty;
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
            _deviceKey = cfg.DeviceKey;
            _deviceId = cfg.DeviceId;
            _isConnectionExpanded = string.IsNullOrWhiteSpace(cfg.DeviceKey);

            SaveConnectionCommand = new RelayCommand(SaveConnectionConfig);
        }

        public event EventHandler<LoginResponse>? LoginSucceeded;
        public event EventHandler<ReleaseManifestResponse?>? MandatoryUpdateTriggered;

        public IRelayCommand SaveConnectionCommand { get; }

        public string ServerBaseUrl
        {
            get => _serverBaseUrl;
            set => SetProperty(ref _serverBaseUrl, value);
        }

        public string DeviceKey
        {
            get => _deviceKey;
            set => SetProperty(ref _deviceKey, value);
        }

        public string DeviceId
        {
            get => _deviceId;
            set => SetProperty(ref _deviceId, value);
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
            cfg.DeviceKey = DeviceKey.Trim();
            cfg.DeviceId = DeviceId.Trim();
            _configStore.SaveConfig(cfg);
            ErrorMessage = string.Empty;
        }

        public async Task CheckVersionOnStartupAsync(CancellationToken ct = default)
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

        public async Task<LoginResponse?> LoginAsync(string password, CancellationToken ct = default)
        {
            ErrorMessage = string.Empty;
            if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrWhiteSpace(password) || string.IsNullOrWhiteSpace(DeviceKey))
            {
                ErrorMessage = _loc.Get(LocalizationKeys.LoginRequiredInputs);
                return null;
            }

            SaveConnectionConfig();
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
                ErrorMessage = ViewModelHelpers.TranslateException(ex, _loc);
                return null;
            }
            finally
            {
                IsBusy = false;
            }
        }
    }
}
