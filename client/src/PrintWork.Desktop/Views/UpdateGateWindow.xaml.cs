using System;
using System.Threading;
using System.Windows;
using MahApps.Metro.IconPacks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Services;

namespace PrintWork.Desktop.Views
{
    public partial class UpdateGateWindow : Window
    {
        private readonly ApiClient _apiClient;
        private readonly UpdateService _updateService;
        private readonly LocalConfigStore _configStore;
        private readonly Action _exitForInstaller;
        private readonly bool _isMandatory;
        private readonly Action<ReleaseManifestResponse?>? _onMandatoryUpdateRequired;
        private readonly CancellationTokenSource _downloadCts = new();
        private ReleaseManifestResponse? _manifest;

        public UpdateGateWindow(
            ApiClient apiClient,
            UpdateService updateService,
            LocalConfigStore configStore,
            ReleaseManifestResponse? preloadedManifest,
            Action exitForInstaller,
            bool isMandatory = true,
            Action<ReleaseManifestResponse?>? onMandatoryUpdateRequired = null,
            string? failureKey = null)
        {
            InitializeComponent();
            _apiClient = apiClient;
            _updateService = updateService;
            _configStore = configStore;
            _manifest = preloadedManifest;
            _exitForInstaller = exitForInstaller;
            _isMandatory = isMandatory;
            _onMandatoryUpdateRequired = onMandatoryUpdateRequired;

            CurrentVerText.Text = apiClient.ClientVersion;
            StatusText.Text = failureKey is null ? string.Empty : DesktopLocalizationProvider.Instance.Get(failureKey);
            if (!_isMandatory)
            {
                ApplyOptionalModeChrome();
            }
            Closed += (_, _) => _downloadCts.Cancel();
            Loaded += async (_, _) => await RefreshManifestAsync();
        }

        public bool IsMandatory => _isMandatory;

        private void ApplyOptionalModeChrome()
        {
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            Title = loc.Get(LocalizationKeys.LoginUpdateNow);
            HeaderIcon.Kind = PackIconLucideKind.CloudDownload;
            HeaderIcon.SetResourceReference(ForegroundProperty, "StampAccentBrush");
            HeaderTitleText.Text = loc.Get(LocalizationKeys.LoginUpdateNow);
            HeaderTitleText.SetResourceReference(ForegroundProperty, "StampAccentBrush");
            CloseBtn.Content = loc.Get(LocalizationKeys.BtnCancel);
            CloseBtn.IsCancel = true;
            HeaderMessageText.Text = _manifest is null
                ? loc.Get(LocalizationKeys.BtnCheckUpdate)
                : loc.Format(LocalizationKeys.LoginSoftUpdateBanner, _manifest.LatestVersion);
        }

        private async System.Threading.Tasks.Task RefreshManifestAsync()
        {
            CancellationToken ct = _downloadCts.Token;
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            string errorKey = LocalizationKeys.ErrorKey("manifest_unavailable");
            if (_manifest is null)
            {
                UpdateBtn.IsEnabled = false;
                try
                {
                    UpdateEvaluationResult check = await _updateService.CheckForUpdatesAsync(ct);
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    _manifest = check.Manifest;
                    if (check.TimedOut)
                    {
                        errorKey = LocalizationKeys.UpdateTimeout;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch
                {
                    _manifest = null;
                }
            }
            if (ct.IsCancellationRequested)
            {
                return;
            }
            // Without a manifest the button reads it again: a mandatory gate has no other way on.
            UpdateBtnIcon.Kind = _manifest is null ? PackIconLucideKind.RefreshCw : PackIconLucideKind.CloudDownload;
            UpdateBtnText.Text = loc.Get(_manifest is null ? LocalizationKeys.UpdateRetry : LocalizationKeys.BtnDownloadAndUpdate);
            if (_manifest is null)
            {
                StatusText.Text = loc.Get(errorKey);
                UpdateBtn.IsEnabled = true;
                return;
            }

            if (!_isMandatory &&
                UpdateService.EvaluateManifest(_apiClient.ClientVersion, _manifest).Status == UpdateEvaluationStatus.MandatoryUpdateRequired)
            {
                ReleaseManifestResponse escalatedManifest = _manifest;
                Close();
                if (_onMandatoryUpdateRequired is not null)
                {
                    _onMandatoryUpdateRequired(escalatedManifest);
                }
                else
                {
                    Application.Current.Shutdown(0);
                }
                return;
            }

            LatestVerText.Text = _manifest.LatestVersion;
            MinVerText.Text = _manifest.MinSupportedVersion;
            ReleaseNotesBox.Text = _manifest.ReleaseNotes;
            if (!_isMandatory)
            {
                HeaderMessageText.Text = loc.Format(
                    LocalizationKeys.LoginSoftUpdateBanner, _manifest.LatestVersion);
            }
            UpdateBtn.IsEnabled = true;
        }

        private async void OnDownloadAndUpdateClick(object sender, RoutedEventArgs e)
        {
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            CancellationToken ct = _downloadCts.Token;
            // Read again on each press: the server that sent the last manifest may be the one that failed.
            bool retry = _manifest is null;
            _manifest = null;
            StatusText.Text = loc.Get(LocalizationKeys.UpdateChecking);
            await RefreshManifestAsync();
            if (ct.IsCancellationRequested)
            {
                return;
            }
            if (retry || _manifest is null)
            {
                if (_manifest is not null)
                {
                    StatusText.Text = string.Empty;
                }
                UpdateBtn.Focus(); // lost while the button was disabled
                return;
            }
            UpdateBtn.IsEnabled = false;
            StatusText.Text = loc.Get(LocalizationKeys.UpdateDownloading);
            var progress = new Progress<double>(ratio =>
            {
                if (!ct.IsCancellationRequested)
                {
                    DownloadProgress.Value = ratio * 100.0;
                }
            });

            try
            {
                (bool ok, string? errorKey) = await PortableUpdateHandoff.StartAsync(
                    _updateService,
                    _configStore,
                    _manifest,
                    _exitForInstaller,
                    progress,
                    ct);
                if (ct.IsCancellationRequested)
                {
                    return;
                }
                if (!ok)
                {
                    StatusText.Text = loc.Get(errorKey ?? LocalizationKeys.UpdateIntegrityFailed);
                    UpdateBtn.IsEnabled = true;
                }
                else
                {
                    StatusText.Text = loc.Get(LocalizationKeys.UpdateLaunching);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }
                StatusText.Text = ex.Message;
                UpdateBtn.IsEnabled = true;
            }
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            if (!_isMandatory)
            {
                Close();
                return;
            }
            Application.Current.Shutdown(0);
        }
    }
}
