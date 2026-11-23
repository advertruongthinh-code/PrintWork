using System;
using System.Collections.Generic;
using System.Windows;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Themes;

namespace PrintWork.Desktop.Views
{
    public partial class SettingsDialog : Window
    {
        private readonly LocalConfigStore _configStore;
        private readonly UpdateService _updateService;
        private readonly Action<ReleaseManifestResponse?> _launchUpdateGate;

        public SettingsDialog(
            LocalConfigStore configStore,
            UpdateService updateService,
            Action<ReleaseManifestResponse?> launchUpdateGate)
        {
            InitializeComponent();
            _configStore = configStore;
            _updateService = updateService;
            _launchUpdateGate = launchUpdateGate;

            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            ClientConfig cfg = configStore.LoadConfig();
            UiPreferences prefs = configStore.LoadUiPreferences();

            ServerUrlBox.Text = cfg.ServerBaseUrl;
            WorkshopUncBox.Text = cfg.WorkshopUncRoot;
            OfficeDropzoneUncBox.Text = cfg.OfficeDropzoneUncRoot;
            PinnedCertHostBox.Text = cfg.PinnedCertHost;
            PinnedCertSha256Box.Text = cfg.PinnedCertSha256;
            SoftwareRenderCheck.IsChecked = cfg.RenderSoftwareOnly;

            TransportCombo.ItemsSource = new List<LocalizedChoice>
            {
                new("sse", "SSE (Server-Sent Events)"),
                new("ws", "WebSocket (RFC 6455)"),
            };
            TransportCombo.SelectedValue = cfg.EventsTransport;

            var themes = new List<LocalizedChoice>
            {
                new(ThemeMode.Light.ToString(), loc.Get(LocalizationKeys.ThemeLight)),
                new(ThemeMode.Dark.ToString(), loc.Get(LocalizationKeys.ThemeDark)),
            };
            if (ThemePolicy.IsAutoThemeSupported(Environment.OSVersion.Version))
            {
                themes.Add(new LocalizedChoice(ThemeMode.Auto.ToString(), loc.Get(LocalizationKeys.ThemeAuto)));
            }
            ThemeCombo.ItemsSource = themes;
            ThemeCombo.SelectedValue = prefs.ThemeMode.ToString();
        }

        private void OnSaveClick(object sender, RoutedEventArgs e)
        {
            if (!LocalConfigStore.TryNormalizeBaseUrl(ServerUrlBox.Text, out string normalizedUrl))
            {
                UpdateCheckStatus.Text = DesktopLocalizationProvider.Instance.Get(LocalizationKeys.LoginInvalidServerUrl);
                return;
            }
            if (!LocalConfigStore.TryNormalizeCertPin(
                PinnedCertHostBox.Text,
                PinnedCertSha256Box.Text,
                out string normalizedPinHost,
                out string normalizedPinSha))
            {
                UpdateCheckStatus.Text = DesktopLocalizationProvider.Instance.Get(LocalizationKeys.SettingsInvalidPin);
                return;
            }
            ClientConfig cfg = _configStore.LoadConfig();
            cfg.ServerBaseUrl = normalizedUrl;
            cfg.PinnedCertHost = normalizedPinHost;
            cfg.PinnedCertSha256 = normalizedPinSha;
            cfg.WorkshopUncRoot = WorkshopUncBox.Text.Trim();
            cfg.OfficeDropzoneUncRoot = OfficeDropzoneUncBox.Text.Trim();
            cfg.EventsTransport = (TransportCombo.SelectedValue as string) ?? "sse";
            cfg.RenderSoftwareOnly = SoftwareRenderCheck.IsChecked == true;
            _configStore.SaveConfig(cfg);

            UiPreferences prefs = _configStore.LoadUiPreferences();
            if (Enum.TryParse((ThemeCombo.SelectedValue as string) ?? nameof(ThemeMode.Light), out ThemeMode mode))
            {
                prefs.ThemeMode = mode;
            }
            _configStore.SaveUiPreferences(prefs);
            ThemeManager.ApplyTheme(prefs.ThemeMode);
            DialogResult = true;
        }

        private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
        {
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            try
            {
                UpdateEvaluationResult res = await _updateService.CheckForUpdatesAsync();
                if (res.Status == UpdateEvaluationStatus.ManifestUnavailable || res.Manifest is null)
                {
                    UpdateCheckStatus.Text = loc.Get(LocalizationKeys.ErrorKey("manifest_unavailable"));
                    return;
                }
                if (res.Status == UpdateEvaluationStatus.UpToDate)
                {
                    UpdateCheckStatus.Text = $"{loc.Get(LocalizationKeys.UpdateCurrentVersion)}: {res.CurrentVersion}";
                    return;
                }
                Close();
                _launchUpdateGate(res.Manifest);
            }
            catch (Exception ex)
            {
                UpdateCheckStatus.Text = ViewModelHelpers.TranslateException(ex, loc, _configStore.LoadConfig().ServerBaseUrl);
            }
        }
    }
}
