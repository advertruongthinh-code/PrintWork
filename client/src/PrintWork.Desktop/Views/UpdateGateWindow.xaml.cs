using System;
using System.Windows;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Views
{
    public partial class UpdateGateWindow : Window
    {
        private readonly ApiClient _apiClient;
        private readonly UpdateService _updateService;
        private readonly Action _exitForInstaller;
        private ReleaseManifestResponse? _manifest;

        public UpdateGateWindow(
            ApiClient apiClient,
            UpdateService updateService,
            ReleaseManifestResponse? preloadedManifest,
            Action exitForInstaller)
        {
            InitializeComponent();
            _apiClient = apiClient;
            _updateService = updateService;
            _manifest = preloadedManifest;
            _exitForInstaller = exitForInstaller;

            CurrentVerText.Text = apiClient.ClientVersion;
            Loaded += async (_, _) => await RefreshManifestAsync();
        }

        private async System.Threading.Tasks.Task RefreshManifestAsync()
        {
            if (_manifest is null)
            {
                try
                {
                    UpdateEvaluationResult check = await _updateService.CheckForUpdatesAsync();
                    _manifest = check.Manifest;
                }
                catch
                {
                    _manifest = null;
                }
            }
            if (_manifest is null)
            {
                StatusText.Text = DesktopLocalizationProvider.Instance.Get(LocalizationKeys.ErrorKey("manifest_unavailable"));
                UpdateBtn.IsEnabled = false;
                return;
            }

            LatestVerText.Text = _manifest.LatestVersion;
            MinVerText.Text = _manifest.MinSupportedVersion;
            ReleaseNotesBox.Text = _manifest.ReleaseNotes;
            UpdateBtn.IsEnabled = true;
        }

        private async void OnDownloadAndUpdateClick(object sender, RoutedEventArgs e)
        {
            if (_manifest is null)
            {
                return;
            }
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            UpdateBtn.IsEnabled = false;
            StatusText.Text = loc.Get(LocalizationKeys.UpdateDownloading);
            var progress = new Progress<double>(ratio => DownloadProgress.Value = ratio * 100.0);

            try
            {
                (bool ok, string? errorKey) = await _updateService.DownloadVerifyAndLaunchInstallerAsync(
                    _manifest,
                    _exitForInstaller,
                    progress);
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
            catch (Exception ex)
            {
                StatusText.Text = ex.Message;
                UpdateBtn.IsEnabled = true;
            }
        }

        private void OnCloseClick(object sender, RoutedEventArgs e)
        {
            Application.Current.Shutdown(0);
        }
    }
}
