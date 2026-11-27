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
        private readonly LocalSmbProbe? _smbProbe;
        private readonly ApiClient? _api;

        public SettingsDialog(
            LocalConfigStore configStore,
            UpdateService updateService,
            Action<ReleaseManifestResponse?> launchUpdateGate,
            ApiClient? api = null,
            LocalSmbProbe? smbProbe = null,
            bool rememberLogin = false,
            bool hasSession = false,
            Version? osVersionOverride = null)
        {
            InitializeComponent();
            _configStore = configStore;
            _updateService = updateService;
            _launchUpdateGate = launchUpdateGate;
            _api = api;
            _smbProbe = smbProbe;

            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            ClientConfig cfg = configStore.LoadConfig();
            UiPreferences prefs = configStore.LoadUiPreferences();

            WorkshopUncBox.Text = cfg.WorkshopUncRoot;
            OfficeDropzoneUncBox.Text = cfg.OfficeDropzoneUncRoot;
            RememberLoginCheck.IsChecked = rememberLogin;
            RememberLoginCheck.Visibility = hasSession ? Visibility.Visible : Visibility.Collapsed;
            SoftwareRenderCheck.IsChecked = cfg.RenderSoftwareOnly;
            TrustedEndpoint? endpoint = api?.Routes.State.ActiveDataEndpoint;
            TrustedRouteText.Text = endpoint is null
                ? loc.Get(api?.Routes.IsConfigured == true ? LocalizationKeys.LoginNoVerifiedRoute : LocalizationKeys.LoginNoTrustedRoutes)
                : $"{endpoint.Label} ({endpoint.Origin.GetLeftPart(UriPartial.Authority)})";
            TrustedTlsText.Text = endpoint is null ? string.Empty : loc.Format(
                endpoint.Pins.Count == 0 ? LocalizationKeys.SettingsTlsChainVerified : LocalizationKeys.SettingsTlsPinVerified,
                endpoint.ExpectedDnsName);
            if (!string.IsNullOrWhiteSpace(api?.Routes.CatalogDiagnostic))
            {
                TrustedTlsText.Text = string.IsNullOrEmpty(TrustedTlsText.Text)
                    ? loc.Get(LocalizationKeys.SettingsCatalogOverrideRejected)
                    : TrustedTlsText.Text + Environment.NewLine + loc.Get(LocalizationKeys.SettingsCatalogOverrideRejected);
            }

            TransportCombo.ItemsSource = new List<LocalizedChoice>
            {
                new("auto", loc.Get(LocalizationKeys.SettingsTransportAuto)),
                new("sse", "SSE (Server-Sent Events)"),
                new("ws", "WebSocket (RFC 6455)"),
            };
            TransportCombo.SelectedValue = cfg.EventsTransport;

            bool autoSupported = ThemePolicy.IsAutoThemeSupported(osVersionOverride ?? Environment.OSVersion.Version);
            ThemeAutoBtn.Visibility = autoSupported ? Visibility.Visible : Visibility.Collapsed;
            ThemeAutoBtn.IsEnabled = autoSupported;
            SyncThemePills(prefs.ThemeMode, osVersionOverride ?? Environment.OSVersion.Version);
            ThemeManager.ThemeChanged += OnThemeChanged;
            Closed += OnDialogClosed;
        }

        public bool RememberLogin => RememberLoginCheck.IsChecked == true;

        private void SyncThemePills(ThemeMode requestedMode, Version? osVersion = null)
        {
            bool autoSupported = ThemeAutoBtn.IsEnabled;
            ThemeMode effectiveMode = ThemePolicy.NormalizeThemeMode(requestedMode, osVersion ?? Environment.OSVersion.Version);
            ThemeLightBtn.IsChecked = effectiveMode == ThemeMode.Light;
            ThemeDarkBtn.IsChecked = effectiveMode == ThemeMode.Dark;
            ThemeAutoBtn.IsChecked = effectiveMode == ThemeMode.Auto && autoSupported;
        }

        private void OnThemeChanged(object? sender, EventArgs e)
        {
            if (!Dispatcher.CheckAccess())
            {
                _ = Dispatcher.BeginInvoke(new Action(() => SyncThemePills(ThemeManager.CurrentRequestedMode)));
                return;
            }
            SyncThemePills(ThemeManager.CurrentRequestedMode);
        }

        private void OnDialogClosed(object? sender, EventArgs e)
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
            Closed -= OnDialogClosed;
        }

        private void OnThemePillClick(object sender, RoutedEventArgs e)
        {
            ThemeMode mode = ThemeDarkBtn.IsChecked == true
                ? ThemeMode.Dark
                : (ThemeAutoBtn.IsChecked == true && ThemeAutoBtn.IsEnabled ? ThemeMode.Auto : ThemeMode.Light);
            UiPreferences prefs = _configStore.LoadUiPreferences();
            prefs.ThemeMode = mode;
            _configStore.SaveUiPreferences(prefs);
            ThemeManager.ApplyTheme(mode);
        }

        private void OnSaveClick(object sender, RoutedEventArgs e)
        {
            ClientConfig cfg = _configStore.LoadConfig();
            cfg.WorkshopUncRoot = WorkshopUncBox.Text.Trim();
            cfg.OfficeDropzoneUncRoot = OfficeDropzoneUncBox.Text.Trim();
            cfg.EventsTransport = (TransportCombo.SelectedValue as string) ?? "auto";
            cfg.RenderSoftwareOnly = SoftwareRenderCheck.IsChecked == true;
            _configStore.SaveConfig(cfg);

            UiPreferences prefs = _configStore.LoadUiPreferences();
            ThemeMode mode = ThemeDarkBtn.IsChecked == true
                ? ThemeMode.Dark
                : (ThemeAutoBtn.IsChecked == true && ThemeAutoBtn.IsEnabled ? ThemeMode.Auto : ThemeMode.Light);
            prefs.ThemeMode = mode;
            _configStore.SaveUiPreferences(prefs);
            ThemeManager.ApplyTheme(prefs.ThemeMode);
            DialogResult = true;
        }

        private async void OnDiscoverSmbClick(object sender, RoutedEventArgs e)
        {
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            SmbProbeStatus.Text = loc.Get(LocalizationKeys.SettingsCheckingSmb);
            SmbProbeStatus.Visibility = Visibility.Visible;
            SmbProbeButton.IsEnabled = false;
            try
            {
                if (_smbProbe is not null)
                {
                    var shares = await _smbProbe.DiscoverSharesAsync(_api?.Routes.State.ActiveDataEndpoint);
                    if (!LooksLikeUnc(WorkshopUncBox.Text) && shares.WorkshopUncRoot is not null)
                    {
                        WorkshopUncBox.Text = shares.WorkshopUncRoot;
                    }
                    if (!LooksLikeUnc(OfficeDropzoneUncBox.Text) && shares.OfficeDropzoneUncRoot is not null)
                    {
                        OfficeDropzoneUncBox.Text = shares.OfficeDropzoneUncRoot;
                    }
                    SmbProbeStatus.Text = loc.Get(shares.WorkshopUncRoot is not null || shares.OfficeDropzoneUncRoot is not null
                        ? LocalizationKeys.SettingsSmbVerified
                        : LocalizationKeys.SettingsSmbUnverified);
                }
                else
                {
                    SmbProbeStatus.Text = loc.Get(LocalizationKeys.SettingsSmbUnverified);
                }
            }
            catch (Exception ex)
            {
                _configStore.LogWarning($"SMB discovery failed: {ex.GetType().Name}");
                SmbProbeStatus.Text = loc.Get(LocalizationKeys.SettingsSmbUnverified);
            }
            finally
            {
                SmbProbeButton.IsEnabled = true;
            }
        }

        private static bool LooksLikeUnc(string text)
        {
            string trimmed = text.Trim();
            return trimmed.StartsWith(@"\\", StringComparison.Ordinal) &&
                trimmed.Substring(2).Split('\\').Length >= 2 &&
                Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) && uri.IsUnc;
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
