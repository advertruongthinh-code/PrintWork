using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;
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
        private readonly Action<ReleaseManifestResponse?> _launchSoftUpdate;
        private readonly LocalSmbProbe? _smbProbe;
        private readonly ApiClient? _api;
        private List<UserEndpointEntry> _endpoints;
        private UserEndpointEntry? _editingEndpoint;
        private bool _endpointDraftChanged;

        public SettingsDialog(
            LocalConfigStore configStore,
            UpdateService updateService,
            Action<ReleaseManifestResponse?> launchUpdateGate,
            ApiClient? api = null,
            LocalSmbProbe? smbProbe = null,
            bool rememberLogin = false,
            bool hasSession = false,
            Version? osVersionOverride = null,
            Action<ReleaseManifestResponse?>? launchSoftUpdate = null)
        {
            InitializeComponent();
            _configStore = configStore;
            _updateService = updateService;
            _launchUpdateGate = launchUpdateGate;
            _launchSoftUpdate = launchSoftUpdate ?? launchUpdateGate;
            _api = api;
            _smbProbe = smbProbe;
            if (SystemParameters.WorkArea.Height > 220)
            {
                MaxHeight = Math.Min(700, SystemParameters.WorkArea.Height - 24);
            }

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
                : loc.Format(LocalizationKeys.SettingsActiveEndpoint, endpoint.Origin.GetLeftPart(UriPartial.Authority));
            string? trustedSha = endpoint?.Pins.FirstOrDefault()?.Value;
            if (endpoint is not null && trustedSha is null &&
                configStore.TryGetTofuPin(CertificatePinValidator.GetPinKey(endpoint.Origin), out TofuPinEntry? tofu))
            {
                trustedSha = tofu?.CertSha256;
            }
            TrustedTlsText.Text = endpoint is null ? string.Empty : loc.Format(
                trustedSha is null ? LocalizationKeys.SettingsTlsChainVerified : LocalizationKeys.SettingsTlsPinVerified,
                endpoint.ExpectedDnsName);
            if (!string.IsNullOrWhiteSpace(api?.Routes.CatalogDiagnostic) &&
                !string.Equals(api!.Routes.CatalogDiagnostic, "endpoint_catalog_empty", StringComparison.Ordinal))
            {
                TrustedTlsText.Text = string.IsNullOrEmpty(TrustedTlsText.Text)
                    ? loc.Get(LocalizationKeys.SettingsCatalogOverrideRejected)
                    : TrustedTlsText.Text + Environment.NewLine + loc.Get(LocalizationKeys.SettingsCatalogOverrideRejected);
            }
            if (trustedSha is not null)
            {
                TrustedSha256Text.Text = loc.Format(LocalizationKeys.SettingsTlsSha256Format, trustedSha);
                TrustedSha256Text.Visibility = Visibility.Visible;
            }

            _endpoints = configStore.LoadUserEndpoints();
            RefreshEndpointRows();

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
            PreviewKeyDown += OnDialogPreviewKeyDown;
            Closed += OnDialogClosed;
        }

        private void OnDialogPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (EndpointEditor.IsVisible && EndpointEditor.IsKeyboardFocusWithin)
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    CloseEndpointEditor();
                    return;
                }
                if (e.Key == Key.Enter && e.OriginalSource is System.Windows.Controls.TextBox)
                {
                    e.Handled = true;
                    TryApplyEndpointEditor();
                    return;
                }
            }
            if (e.Key == Key.F1 && Application.Current is App app)
            {
                e.Handled = true;
                app.OpenHelpWindow(this, "settings", null);
            }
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
            PreviewKeyDown -= OnDialogPreviewKeyDown;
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

        private void RefreshEndpointRows()
        {
            EndpointsList.ItemsSource = _endpoints.Select(entry => new EndpointRow(entry, GetEndpointLabel(entry))).ToArray();
            EndpointDraftText.Visibility = _endpointDraftChanged ? Visibility.Visible : Visibility.Collapsed;
        }

        private static string GetEndpointLabel(UserEndpointEntry entry)
        {
            string? defaultKey = (entry.IsDefault, entry.Id, entry.Label) switch
            {
                (true, "lan-office", "NAS Van Phong (10.0.0.10)") => LocalizationKeys.SettingsEndpointOffice,
                (true, "lan-workshop", "NAS Xuong (192.168.1.10)") => LocalizationKeys.SettingsEndpointWorkshop,
                (true, "public-tunnel", "Tu xa (pw.truongthinhads.vn)") => LocalizationKeys.SettingsEndpointRemote,
                _ => null,
            };
            return defaultKey is null ? entry.Label : DesktopLocalizationProvider.Instance.Get(defaultKey);
        }

        private void OnAddEndpointClick(object sender, RoutedEventArgs e)
        {
            if (_endpoints.Count >= LocalConfigStore.MaxUserEndpoints)
            {
                ShowEndpointError(DesktopLocalizationProvider.Instance.Format(
                    LocalizationKeys.SettingsEndpointLimitFormat, LocalConfigStore.MaxUserEndpoints));
                return;
            }
            OpenEndpointEditor(null);
        }

        private void OnEditEndpointClick(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { DataContext: EndpointRow row })
            {
                OpenEndpointEditor(row.Entry);
            }
        }

        private void OpenEndpointEditor(UserEndpointEntry? entry)
        {
            _editingEndpoint = entry;
            EndpointLabelBox.Text = entry is null ? string.Empty : GetEndpointLabel(entry);
            EndpointUrlBox.Text = entry?.BaseUrl ?? string.Empty;
            EndpointDeleteButton.Visibility = entry is null ? Visibility.Collapsed : Visibility.Visible;
            EndpointBrowser.Visibility = Visibility.Collapsed;
            EndpointEditor.Visibility = Visibility.Visible;
            EndpointsErrorText.Visibility = Visibility.Collapsed;
            EndpointLabelBox.Focus();
            EndpointLabelBox.SelectAll();
        }

        private void CloseEndpointEditor()
        {
            _editingEndpoint = null;
            EndpointEditor.Visibility = Visibility.Collapsed;
            EndpointBrowser.Visibility = Visibility.Visible;
            EndpointsErrorText.Visibility = Visibility.Collapsed;
            EndpointAddButton.Focus();
        }

        private void OnCloseEndpointEditorClick(object sender, RoutedEventArgs e) => CloseEndpointEditor();

        private void OnApplyEndpointClick(object sender, RoutedEventArgs e) => TryApplyEndpointEditor();

        private bool TryApplyEndpointEditor()
        {
            UserEndpointEntry? entry = _editingEndpoint;
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            if (!LocalConfigStore.TryNormalizeEndpointOrigin(EndpointUrlBox.Text, out string normalized))
            {
                ShowEndpointError(loc.Get(LocalizationKeys.SettingsEndpointInvalidUrlErr));
                EndpointUrlBox.Focus();
                return false;
            }
            if (_endpoints.Exists(candidate => !ReferenceEquals(candidate, entry) &&
                string.Equals(candidate.BaseUrl, normalized, StringComparison.OrdinalIgnoreCase)))
            {
                ShowEndpointError(loc.Get(LocalizationKeys.SettingsEndpointDuplicateErr));
                EndpointUrlBox.Focus();
                return false;
            }

            var origin = new Uri(normalized);
            string label = string.IsNullOrWhiteSpace(EndpointLabelBox.Text) ? origin.Host : EndpointLabelBox.Text.Trim();
            bool sameOrigin = string.Equals(entry?.BaseUrl, normalized, StringComparison.OrdinalIgnoreCase);
            if (entry is not null && sameOrigin && GetEndpointLabel(entry) == label)
            {
                CloseEndpointEditor();
                return true;
            }

            if (entry is null)
            {
                entry = new UserEndpointEntry { Id = $"custom-{Guid.NewGuid():N}" };
                _endpoints.Add(entry);
            }
            if (!sameOrigin)
            {
                entry.IsDefault = false;
                entry.ExpectedDeploymentId = null;
            }
            entry.Label = label;
            entry.BaseUrl = normalized;
            entry.Kind = CertificatePinValidator.IsLanHost(origin.Host) ? "lan" : "tunnel";
            _endpointDraftChanged = true;
            RefreshEndpointRows();
            CloseEndpointEditor();
            return true;
        }

        private void OnDeleteEndpointClick(object sender, RoutedEventArgs e)
        {
            if (_editingEndpoint is null)
            {
                return;
            }
            if (_endpoints.Count <= 1)
            {
                ShowEndpointError(DesktopLocalizationProvider.Instance.Get(LocalizationKeys.SettingsEndpointLastDeleteErr));
                return;
            }
            _endpoints.Remove(_editingEndpoint);
            _endpointDraftChanged = true;
            RefreshEndpointRows();
            CloseEndpointEditor();
        }

        private void OnResetEndpointsClick(object sender, RoutedEventArgs e)
        {
            _endpoints = _configStore.GetDefaultUserEndpoints();
            _endpointDraftChanged = true;
            EndpointsErrorText.Visibility = Visibility.Collapsed;
            RefreshEndpointRows();
        }

        private sealed class EndpointRow
        {
            public EndpointRow(UserEndpointEntry entry, string label)
            {
                Entry = entry;
                Label = label;
            }

            public UserEndpointEntry Entry { get; }
            public string Label { get; }
            public string BaseUrl => Entry.BaseUrl;
        }

        private void ShowEndpointError(string message)
        {
            EndpointsErrorText.Text = message;
            EndpointsErrorText.Visibility = Visibility.Visible;
        }

        private void OnSaveClick(object sender, RoutedEventArgs e)
        {
            SaveErrorText.Visibility = Visibility.Collapsed;
            if (EndpointEditor.Visibility == Visibility.Visible)
            {
                EndpointSettingsExpander.IsExpanded = true;
                if (!TryApplyEndpointEditor())
                {
                    return;
                }
            }

            try
            {
                ClientConfig cfg = _configStore.LoadConfig();
                cfg.WorkshopUncRoot = WorkshopUncBox.Text.Trim();
                cfg.OfficeDropzoneUncRoot = OfficeDropzoneUncBox.Text.Trim();
                cfg.EventsTransport = (TransportCombo.SelectedValue as string) ?? "auto";
                cfg.RenderSoftwareOnly = SoftwareRenderCheck.IsChecked == true;
                _configStore.SaveConfig(cfg);
                if (_endpointDraftChanged)
                {
                    _configStore.SaveUserEndpoints(_endpoints);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _configStore.LogWarning($"Saving settings failed: {ex.GetType().Name}");
                SaveErrorText.Text = DesktopLocalizationProvider.Instance.Get(LocalizationKeys.SettingsSaveFailed);
                SaveErrorText.Visibility = Visibility.Visible;
                return;
            }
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
                if (res.Status == UpdateEvaluationStatus.MandatoryUpdateRequired)
                {
                    Close();
                    _launchUpdateGate(res.Manifest);
                    return;
                }
                if (res.Status == UpdateEvaluationStatus.SoftUpdateAvailable)
                {
                    Close();
                    _launchSoftUpdate(res.Manifest);
                }
            }
            catch (Exception ex)
            {
                UpdateCheckStatus.Text = ViewModelHelpers.TranslateException(ex, loc, _configStore.LoadConfig().ServerBaseUrl);
            }
        }
    }
}
