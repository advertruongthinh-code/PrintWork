using System;
using System.Collections.Specialized;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Hardcodet.Wpf.TaskbarNotification;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Services;
using PrintWork.Desktop.Themes;

namespace PrintWork.Desktop.Views
{
    public partial class OfficeShellWindow : Window
    {
        private readonly OfficeShellViewModel _vm;
        private readonly LocalConfigStore _configStore;
        private readonly SseEventListener _events;
        private readonly RouteSelector _routes;
        private readonly App _app;
        private readonly Func<Task> _onLogout;
        private readonly DeliveryCalendarViewModel _calendarVm = new();
        private bool _calendarSyncPending;
        private bool _suppressTabGuard;
        private int _lastTabIndex;
        private bool _isClosed;

        public OfficeShellWindow(
            OfficeShellViewModel vm,
            ApiClient apiClient,
            LocalConfigStore configStore,
            SseEventListener events,
            App app,
            Func<Task> onLogout,
            ThumbnailFetchScheduler? thumbScheduler = null,
            WpfThumbnailImageCache? thumbImageCache = null)
        {
            InitializeComponent();
            _vm = vm;
            _configStore = configStore;
            _events = events;
            _routes = apiClient.Routes;
            _app = app;
            _onLogout = onLogout;
            DataContext = vm;
            VersionText.Text = $"v{apiClient.ClientVersion}";

            OrdersTabView.InitializeServices(configStore, thumbScheduler, thumbImageCache);
            ReportsTabView.InitializeServices(configStore);
            AdminTabView.InitializeServices(configStore);
            OrdersTabView.BindCalendar(_calendarVm);
            _calendarVm.OrderSelected += OnCalendarOrderSelected;
            _vm.Orders.CollectionChanged += OnOrdersCollectionChanged;
            _calendarVm.UpdateOrders(_vm.Orders);

            _vm.UrgentAlertArrived += OnUrgentAlertArrived;
            _events.ConnectionStateChanged += OnConnectionStateChanged;
            _routes.ActiveTransportChanged += OnActiveTransportChanged;
            UpdateRouteBadge();
            _events.EventReceived += OnServerEventReceived;
            _events.FallbackPollRequested += OnFallbackPollRequested;
            _events.DeploymentMismatch += OnDeploymentMismatch;
            ThemeManager.ThemeChanged += OnThemeChanged;
            SyncThemePills(ThemeManager.CurrentRequestedMode);
            SyncDisplayUnits(_configStore.LoadUiPreferences());
            Loaded += OnWindowLoaded;
            Closed += OnWindowClosed;
        }

        public Func<string, string, bool>? ConfirmDiscardCompatChanges { get; set; }

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
            => WindowWorkAreaHelper.ClampToWorkArea(this);

        private void OnMainTabSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_vm is null || _suppressTabGuard || !ReferenceEquals(e.Source, OfficeMainTabs))
            {
                return;
            }

            int nextIdx = OfficeMainTabs.SelectedIndex;
            if (_lastTabIndex == 3 && nextIdx != 3 && _vm.Admin.HasUnsavedCompatChanges)
            {
                ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                bool confirmed = ConfirmDiscardCompatChanges is not null
                    ? ConfirmDiscardCompatChanges(loc.Get(LocalizationKeys.AdminUnsavedCompatConfirm), loc.Get(LocalizationKeys.AdminCompatibility))
                    : MessageBox.Show(
                        this,
                        loc.Get(LocalizationKeys.AdminUnsavedCompatConfirm),
                        loc.Get(LocalizationKeys.AdminCompatibility),
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning) == MessageBoxResult.Yes;

                if (!confirmed)
                {
                    _suppressTabGuard = true;
                    try
                    {
                        OfficeMainTabs.SelectedIndex = 3;
                    }
                    finally
                    {
                        _suppressTabGuard = false;
                    }
                    return;
                }
                _vm.Admin.RevertCompatChanges();
            }

            if (_lastTabIndex == 3 && nextIdx != 3)
            {
                _vm.CrossStats.CancelBackgroundWork();
            }

            _lastTabIndex = nextIdx;
            _vm.SetActiveWorkspaceTab(nextIdx);
            OrdersTabView.Visibility = nextIdx is 0 or 1 ? Visibility.Visible : Visibility.Collapsed;
            OrdersTabView.SetCalendarMode(nextIdx == 1);
            if (nextIdx == 1 && _vm.HasMoreOrders)
            {
                _ = _vm.EnsureAllOrderPagesLoadedAsync();
            }
        }

        private void OnOrdersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleCalendarSync();

        private void ScheduleCalendarSync()
        {
            if (_calendarSyncPending || _isClosed)
            {
                return;
            }
            _calendarSyncPending = true;
            _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
            {
                _calendarSyncPending = false;
                if (!_isClosed)
                {
                    _calendarVm.UpdateOrders(_vm.Orders);
                }
            }));
        }

        private async void OnCalendarOrderSelected(object? sender, OrderRowItem order)
        {
            if (OfficeMainTabs.SelectedIndex == 1 && _vm.SetInspectorSelection(new[] { order }))
            {
                _vm.IsDetailOpen = true;
                await _vm.SelectOrderAsync(order);
            }
        }

        private void OnDeploymentMismatch(object? sender, EventArgs e)
            => _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosed)
                {
                    _vm.OnDeploymentMismatch();
                }
            }));

        private void SyncThemePills(ThemeMode requestedMode)
        {
            bool autoSupported = ThemePolicy.IsAutoThemeSupported(Environment.OSVersion.Version);
            ThemeAutoPill.Visibility = autoSupported ? Visibility.Visible : Visibility.Collapsed;
            ThemeAutoPill.IsEnabled = autoSupported;
            ThemeMode effective = ThemePolicy.NormalizeThemeMode(requestedMode, Environment.OSVersion.Version);
            ThemeLightPill.IsChecked = effective == ThemeMode.Light;
            ThemeDarkPill.IsChecked = effective == ThemeMode.Dark;
            ThemeAutoPill.IsChecked = effective == ThemeMode.Auto && autoSupported;
        }

        private void OnThemeChanged(object? sender, EventArgs e)
        {
            if (_isClosed)
            {
                return;
            }
            if (!Dispatcher.CheckAccess())
            {
                _ = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_isClosed)
                    {
                        SyncThemePills(ThemeManager.CurrentRequestedMode);
                    }
                }));
                return;
            }
            SyncThemePills(ThemeManager.CurrentRequestedMode);
        }

        private void OnThemePillClick(object sender, RoutedEventArgs e)
        {
            ThemeMode next = ThemeDarkPill.IsChecked == true
                ? ThemeMode.Dark
                : (ThemeAutoPill.IsChecked == true && ThemeAutoPill.IsEnabled ? ThemeMode.Auto : ThemeMode.Light);
            UiPreferences prefs = _configStore.LoadUiPreferences();
            prefs.ThemeMode = next;
            _configStore.SaveUiPreferences(prefs);
            ThemeManager.ApplyTheme(next);
        }

        private void OnHelpClick(object sender, RoutedEventArgs e)
            => OpenContextualHelp();

        private void SyncDisplayUnits(UiPreferences prefs)
        {
            DimensionMillimeter.IsChecked = prefs.DisplayDimUnit == "mm";
            DimensionCentimeter.IsChecked = prefs.DisplayDimUnit == "cm";
            DimensionMeter.IsChecked = prefs.DisplayDimUnit == "m";
            AreaSquareCentimeter.IsChecked = prefs.DisplayAreaUnit == "cm2";
            AreaSquareMeter.IsChecked = prefs.DisplayAreaUnit == "m2";
            _vm.UpdateDisplayUnits(prefs.DisplayDimUnit, prefs.DisplayAreaUnit);
            _calendarVm.DisplayAreaUnit = prefs.DisplayAreaUnit;
        }

        private void OnDisplayUnitClick(object sender, RoutedEventArgs e)
        {
            UiPreferences prefs = _configStore.LoadUiPreferences();
            prefs.DisplayDimUnit = DimensionCentimeter.IsChecked == true ? "cm" :
                DimensionMeter.IsChecked == true ? "m" : "mm";
            prefs.DisplayAreaUnit = AreaSquareCentimeter.IsChecked == true ? "cm2" : "m2";
            _configStore.SaveUiPreferences(prefs);
            _vm.UpdateDisplayUnits(prefs.DisplayDimUnit, prefs.DisplayAreaUnit);
            _calendarVm.DisplayAreaUnit = prefs.DisplayAreaUnit;
        }

        private void OnSearchClick(object sender, RoutedEventArgs e) => FocusOrderSearch();

        private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F1)
            {
                e.Handled = true;
                OpenContextualHelp();
            }
            else if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                if (!e.IsRepeat)
                {
                    FocusOrderSearch();
                }
            }
        }

        private void FocusOrderSearch()
        {
            if (OfficeMainTabs.SelectedIndex == 1)
            {
                OrdersTabView.FocusCalendarSearch();
                return;
            }
            OfficeMainTabs.SelectedIndex = 0;
            if (OfficeMainTabs.SelectedIndex == 0)
            {
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
                {
                    if (!_isClosed && OfficeMainTabs.SelectedIndex == 0)
                    {
                        _ = OrdersTabView.OfficeQuickSearchBar.Focus();
                    }
                }));
            }
        }

        private void OpenContextualHelp()
        {
            string screenKey = OfficeMainTabs.SelectedIndex switch
            {
                2 => "office-reports",
                3 => "office-admin",
                _ => "office-orders",
            };
            _app.OpenHelpWindow(this, screenKey, _vm.CurrentActor?.RoleCode);
        }

        private void OnActiveTransportChanged(object? sender, EventArgs e)
        {
            if (!Dispatcher.CheckAccess())
            {
                _ = Dispatcher.BeginInvoke(new Action(UpdateRouteBadge));
                return;
            }
            UpdateRouteBadge();
        }

        private void UpdateRouteBadge()
        {
            RouteBadge.Text = DesktopLocalizationProvider.Instance.Get(
                LocalizationKeys.RouteTransportKey(_routes.ActiveTransportKind));
        }

        private void OnConnectionStateChanged(object? sender, LiveConnectionState state)
        {
            if (_isClosed)
            {
                return;
            }
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosed)
                {
                    _vm.SetConnectionState(state);
                }
            }));
        }

        private void OnServerEventReceived(object? sender, ServerEventMessage ev)
        {
            if (_isClosed)
            {
                return;
            }
            _ = Dispatcher.BeginInvoke(new Action(async () =>
            {
                if (_isClosed)
                {
                    return;
                }
                try
                {
                    await _vm.HandleServerEventAsync(ev);
                }
                catch (Exception ex)
                {
                    _configStore.LogWarning($"Office event refresh error: {ex.Message}");
                }
            }));
        }

        private void OnFallbackPollRequested(object? sender, EventArgs e)
        {
            if (_isClosed)
            {
                return;
            }
            _ = Dispatcher.BeginInvoke(new Action(async () =>
            {
                if (_isClosed)
                {
                    return;
                }
                try
                {
                    await _vm.RefreshAllOrdersTabAsync();
                }
                catch (Exception ex)
                {
                    _configStore.LogWarning($"Office fallback poll error: {ex.Message}");
                }
            }));
        }

        private async void OnRefreshClick(object sender, RoutedEventArgs e)
        {
            switch (OfficeMainTabs.SelectedIndex)
            {
                case 2:
                    await _vm.LoadMonthlyReportsAsync();
                    break;
                case 3:
                    if (!AdminTabView.IsOnCrossStatsSubTab)
                    {
                        await _vm.Admin.RefreshAllCatalogsAsync();
                    }
                    break;
                default:
                    await _vm.RefreshAllOrdersTabAsync();
                    break;
            }
        }

        private void OnSettingsClick(object sender, RoutedEventArgs e)
            => _app.OpenSettingsModal(this);

        private async void OnLogoutClick(object sender, RoutedEventArgs e)
            => await _onLogout();

        private void OnUrgentAlertArrived(object? sender, string message)
        {
            if (_isClosed)
            {
                return;
            }
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isClosed)
                {
                    return;
                }
                _app.ShowTrayBalloon(
                    DesktopLocalizationProvider.Instance.Get(LocalizationKeys.TrayUrgentTitle),
                    message,
                    BalloonIcon.Warning);
            }));
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            _isClosed = true;
            _vm.CrossStats.CancelBackgroundWork();
            OrdersTabView.DisposeResources();
            ReportsTabView.DisposeResources();
            AdminTabView.DisposeResources();

            Loaded -= OnWindowLoaded;
            Closed -= OnWindowClosed;
            _calendarVm.OrderSelected -= OnCalendarOrderSelected;
            _vm.Orders.CollectionChanged -= OnOrdersCollectionChanged;
            _vm.UrgentAlertArrived -= OnUrgentAlertArrived;
            _events.ConnectionStateChanged -= OnConnectionStateChanged;
            _routes.ActiveTransportChanged -= OnActiveTransportChanged;
            _events.EventReceived -= OnServerEventReceived;
            _events.FallbackPollRequested -= OnFallbackPollRequested;
            _events.DeploymentMismatch -= OnDeploymentMismatch;
            ThemeManager.ThemeChanged -= OnThemeChanged;
        }
    }
}
