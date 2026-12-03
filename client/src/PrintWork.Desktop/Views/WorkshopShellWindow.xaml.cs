using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Hardcodet.Wpf.TaskbarNotification;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Controls;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Services;
using PrintWork.Desktop.Themes;

namespace PrintWork.Desktop.Views
{
    public partial class WorkshopShellWindow : Window
    {
        private readonly WorkshopShellViewModel _vm;
        private readonly LocalConfigStore _configStore;
        private readonly SseEventListener _events;
        private readonly RouteSelector _routes;
        private readonly App _app;
        private readonly Func<Task> _onLogout;
        private readonly IDisposable _gridPersistence;
        private readonly TableFilterController<OrderRowItem> _filterController;
        private bool _suppressSelectionChanged;
        private bool _stagingRowByMouse;
        private bool _preparingBatchCompletion;
        private bool _isClosed;
        private readonly CancellationTokenSource _workLifetime = new();
        private readonly DeliveryCalendarViewModel _calendarVm = new();
        private bool _calendarSyncPending;

        public WorkshopShellWindow(
            WorkshopShellViewModel vm,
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

            if (thumbScheduler is not null && thumbImageCache is not null)
            {
                WorkshopCardGrid.ConfigureThumbnails(thumbScheduler, thumbImageCache);
                WorkshopThumbPreview.Configure(
                    thumbScheduler,
                    thumbImageCache,
                    onKeyChanged: () => _vm.SelectedOrder is not null
                        ? _vm.SelectOrderAndMarkSeenAsync(_vm.SelectedOrder, WorkCancellation)
                        : Task.CompletedTask);
            }
            WorkshopCardGrid.OrderSelected += OnCardOrderSelected;
            WorkshopCardGrid.OpenFileRequested += OnCardOpenFileRequested;
            WorkshopCardGrid.CompleteRequested += OnCardCompleteRequested;
            WorkshopCardGrid.CardStageToggled += OnCardStageToggled;
            WorkshopCalendarView.BindViewModel(_calendarVm);
            _calendarVm.OrderSelected += OnCalendarOrderSelected;
            _vm.Orders.CollectionChanged += (_, _) => ScheduleCalendarSync();
            _calendarVm.UpdateOrders(_vm.Orders);

            _vm.Detail.PropertyChanged += OnDetailPropertyChanged;
            RefreshDetailThumbnail();

            ColumnLayout.ApplyTablePresentation(
                WorkshopOrdersGrid,
                _vm.ShowHorizontalGridLines,
                _vm.ShowVerticalGridLines,
                _vm.RowAlternationMode,
                frozenColumnCount: 0);

            _gridPersistence = DataGridColumnPersistence.Attach(WorkshopOrdersGrid, "workshop.orders", configStore);
            _filterController = new TableFilterController<OrderRowItem>(
                WorkshopOrdersGrid,
                _vm.OrdersFilterEngine,
                DesktopLocalizationProvider.Instance,
                onPopupSortChanged: UpdateWorkshopSort);
            _filterController.ViewFiltered += OnViewFiltered;
            _vm.OrdersFilterEngine.FiltersChanged += OnOrdersFilterChanged;
            _vm.Orders.CollectionChanged += OnOrdersCollectionChanged;

            WorkshopFilterStrip.ChipRemoveRequested += OnStripChipRemoveRequested;
            WorkshopFilterStrip.ClearAllRequested += OnStripClearAllRequested;
            WorkshopFilterStrip.RevealAlertsRequested += OnStripRevealAlertsRequested;

            ApplyDetailDrawerVisibility();
            ApplyWorkshopViewMode(initial: true);
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            _vm.UrgentAlertArrived += OnUrgentAlertArrived;

            _events.ConnectionStateChanged += OnConnectionStateChanged;
            _routes.ActiveTransportChanged += OnActiveTransportChanged;
            UpdateRouteBadge();
            _events.EventReceived += OnServerEventReceived;
            _events.FallbackPollRequested += OnFallbackPollRequested;
            _events.DeploymentMismatch += OnDeploymentMismatch;
            _events.NetworkZoneRejected += OnNetworkZoneRejected;
            ThemeManager.ThemeChanged += OnThemeChanged;
            SyncThemePills(ThemeManager.CurrentRequestedMode);

            Loaded += OnWindowLoaded;
            Closed += OnWindowClosed;
        }

        internal CancellationToken WorkCancellation => _workLifetime.Token;

        internal void CancelPendingWork()
        {
            _workLifetime.Cancel();
            WorkshopThumbPreview.Clear();
        }

        private void OnDetailPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(OrderDetailViewModel.OrderId) ||
                e.PropertyName == nameof(OrderDetailViewModel.ThumbKey) ||
                e.PropertyName == nameof(OrderDetailViewModel.CurrentFilePathDisplay) ||
                e.PropertyName == nameof(OrderDetailViewModel.CanOpenWorkshopFile))
            {
                RefreshDetailThumbnail();
            }
        }

        private void RefreshDetailThumbnail()
        {
            WorkshopThumbPreview.LoadOrderThumbnail(
                _vm.Detail.OrderId,
                _vm.Detail.ThumbKey,
                _vm.Detail.CurrentFileVersion,
                _vm.Detail.CurrentFilePathDisplay,
                _vm.Detail.CanOpenWorkshopFile);
        }

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            WindowWorkAreaHelper.ClampToWorkArea(this);
            if (_vm.IsTableView)
            {
                _filterController.RefreshView();
            }
            else
            {
                RefreshCardsProjection(_vm.SelectedOrder?.Id);
            }
            UpdateFilterStrip();
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(WorkshopShellViewModel.IsDetailOpen))
            {
                ApplyDetailDrawerVisibility();
            }
            else if (e.PropertyName == nameof(WorkshopShellViewModel.WorkshopViewMode))
            {
                ApplyWorkshopViewMode(initial: false);
            }
            else if (e.PropertyName == nameof(WorkshopShellViewModel.QuickStatusFilter))
            {
                SyncQuickFilterChips();
                UpdateFilterStrip();
            }
            else if (e.PropertyName == nameof(WorkshopShellViewModel.HiddenUrgentAlertCount))
            {
                UpdateFilterStrip();
            }
            else if (e.PropertyName == nameof(WorkshopShellViewModel.StagedCount) ||
                     e.PropertyName == nameof(WorkshopShellViewModel.HiddenStagedCount) ||
                     e.PropertyName == nameof(WorkshopShellViewModel.HasStagedSelections))
            {
                UpdateWorkshopBatchSummary();
            }
        }

        private void OnOrdersFilterChanged(object? sender, EventArgs e)
        {
            if (_vm.IsCardView)
            {
                RefreshCardsProjection(WorkshopCardGrid.GetFirstVisibleOrderId() ?? _vm.SelectedOrder?.Id);
            }
            UpdateFilterStrip();
        }

        private void OnOrdersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (_vm.IsCardView)
            {
                RefreshCardsProjection(WorkshopCardGrid.GetFirstVisibleOrderId() ?? _vm.SelectedOrder?.Id);
                UpdateFilterStrip();
            }
        }

        private void OnViewFiltered(object? sender, EventArgs e) => UpdateFilterStrip();

        private void RefreshCardsProjection(long? anchorOrderId)
        {
            IReadOnlyList<OrderRowItem> items = _vm.GetFilteredAndSortedOrders();
            WorkshopCardGrid.SetItems(items, anchorOrderId);
        }

        private void ApplyWorkshopViewMode(bool initial)
        {
            long? anchorOrderId = initial
                ? _vm.SelectedOrder?.Id
                : (_vm.IsCardView
                    ? GetFirstVisibleTableOrderId() ?? _vm.SelectedOrder?.Id
                    : WorkshopCardGrid.GetFirstVisibleOrderId() ?? _vm.SelectedOrder?.Id);

            if (_vm.IsCardView)
            {
                WorkshopOrdersGrid.ItemsSource = null;
                WorkshopOrdersGrid.Visibility = Visibility.Collapsed;
                WorkshopCardGrid.Visibility = Visibility.Visible;
                RefreshCardsProjection(anchorOrderId);
            }
            else
            {
                WorkshopCardGrid.Detach();
                WorkshopCardGrid.Visibility = Visibility.Collapsed;
                WorkshopOrdersGrid.Visibility = Visibility.Visible;
                WorkshopOrdersGrid.ItemsSource = _vm.Orders;
                ApplyTableSortDescription();
                _filterController.RefreshView();
                ScrollTableToOrderOrNext(anchorOrderId);
            }
            UpdateFilterStrip();
        }

        private long? GetFirstVisibleTableOrderId()
        {
            if (WorkshopOrdersGrid.Items.Count == 0)
            {
                return null;
            }
            return (WorkshopOrdersGrid.Items[0] as OrderRowItem)?.Id;
        }

        private void ScrollTableToOrderOrNext(long? anchorOrderId)
        {
            if (WorkshopOrdersGrid.Items.Count == 0)
            {
                return;
            }
            if (anchorOrderId.HasValue)
            {
                foreach (object? item in WorkshopOrdersGrid.Items)
                {
                    if (item is OrderRowItem row && row.Id == anchorOrderId.Value)
                    {
                        WorkshopOrdersGrid.ScrollIntoView(row);
                        return;
                    }
                }
            }
            WorkshopOrdersGrid.ScrollIntoView(WorkshopOrdersGrid.Items[0]);
        }

        private void ApplyTableSortDescription()
        {
            ICollectionView view = System.Windows.Data.CollectionViewSource.GetDefaultView(WorkshopOrdersGrid.ItemsSource);
            if (view is null)
            {
                return;
            }
            DataGridColumn? sortedColumn = WorkshopOrdersGrid.Columns.FirstOrDefault(column =>
                string.Equals(ColumnLayout.GetKey(column), _vm.SortColumnKey, StringComparison.Ordinal));
            ListSortDirection direction = _vm.SortDescending ? ListSortDirection.Descending : ListSortDirection.Ascending;
            using (view.DeferRefresh())
            {
                view.SortDescriptions.Clear();
                if (sortedColumn is not null && !string.IsNullOrWhiteSpace(sortedColumn.SortMemberPath))
                {
                    view.SortDescriptions.Add(new SortDescription(sortedColumn.SortMemberPath, direction));
                }
            }
            foreach (DataGridColumn column in WorkshopOrdersGrid.Columns)
            {
                column.SortDirection = ReferenceEquals(column, sortedColumn) ? direction : null;
            }
        }

        private void OnWorkshopGridSorting(object sender, DataGridSortingEventArgs e)
        {
            ListSortDirection direction = e.Column.SortDirection == ListSortDirection.Ascending
                ? ListSortDirection.Descending
                : ListSortDirection.Ascending;
            UpdateWorkshopSort(e.Column, direction);
        }

        private void UpdateWorkshopSort(DataGridColumn column, ListSortDirection? direction)
        {
            string key = ColumnLayout.GetKey(column);
            if (string.IsNullOrWhiteSpace(key))
            {
                return;
            }
            _vm.SetSortCriteria(direction.HasValue ? key : null, direction == ListSortDirection.Descending);
        }

        private async void OnCardOrderSelected(object? sender, OrderRowItem row)
        {
            try
            {
                await _vm.SelectOrderAndMarkSeenAsync(row, WorkCancellation);
            }
            catch (Exception ex)
            {
                _configStore.LogError($"Workshop card selection error: {ex.Message}");
            }
        }

        private async void OnCardOpenFileRequested(object? sender, OrderRowItem row)
        {
            try
            {
                await _vm.SelectOrderAndMarkSeenAsync(row, WorkCancellation);
                await _vm.OpenSelectedFileAsync(WorkCancellation);
            }
            catch (Exception ex)
            {
                _configStore.LogError($"Workshop card open file error: {ex.Message}");
            }
        }

        private async void OnCardCompleteRequested(object? sender, OrderRowItem row)
        {
            try
            {
                await _vm.SelectOrderAndMarkSeenAsync(row, WorkCancellation);
                await _vm.CompleteSelectedOrderOneClickAsync(WorkCancellation);
            }
            catch (Exception ex)
            {
                _configStore.LogError($"Workshop card complete error: {ex.Message}");
            }
        }

        private void UpdateFilterStrip()
        {
            int visibleCount = _vm.IsCardView
                ? _vm.GetFilteredAndSortedOrders().Count
                : _filterController.VisibleRowCount;
            int totalCount = _vm.IsCardView
                ? _vm.Orders.Count
                : _filterController.TotalRowCount;
            WorkshopFilterStrip.UpdateState(
                _vm.OrdersFilterEngine.BuildActiveChips(DesktopLocalizationProvider.Instance),
                visibleCount,
                totalCount,
                hasMoreOrders: false,
                _vm.OrdersFilterEngine.HasActiveFilters,
                _vm.HiddenUrgentAlertCount,
                hiddenCreatedOrderCode: null);
        }

        private void SyncQuickFilterChips()
        {
            string tag = _vm.QuickStatusFilter;
            FilterAllToggle.IsChecked = string.IsNullOrEmpty(tag);
            FilterPendingToggle.IsChecked = string.Equals(tag, "pending", StringComparison.Ordinal);
            FilterAlertToggle.IsChecked = string.Equals(tag, "alert", StringComparison.Ordinal);
            FilterDoneToggle.IsChecked = string.Equals(tag, "done", StringComparison.Ordinal);
        }

        private void OnStripChipRemoveRequested(object? sender, FilterChipSummary chip)
            => _vm.OrdersFilterEngine.ClearColumnFilter(chip.ColumnKey);

        private void OnStripClearAllRequested(object? sender, EventArgs e)
        {
            _vm.QuickSearchText = string.Empty;
            _vm.QuickStatusFilter = string.Empty;
            _vm.OrdersFilterEngine.ClearAllClientFilters();
            SyncQuickFilterChips();
        }

        private void OnStripRevealAlertsRequested(object? sender, EventArgs e)
        {
            _vm.RevealHiddenUrgentAlerts();
            SyncQuickFilterChips();
            if (_vm.SelectedOrder is not null)
            {
                WorkshopOrdersGrid.ScrollIntoView(_vm.SelectedOrder);
            }
        }

        private void OnQuickFilterChipClick(object sender, RoutedEventArgs e)
        {
            string tag = (sender as FrameworkElement)?.Tag as string ?? string.Empty;
            _vm.QuickStatusFilter = tag;
            SyncQuickFilterChips();
        }

        private void ApplyDetailDrawerVisibility()
        {
            if (_vm.IsDetailOpen)
            {
                DetailColumn.Width = new GridLength(_vm.DetailWidth);
                DetailColumn.MinWidth = 260;
                DetailSplitter.Visibility = Visibility.Visible;
                DetailDrawer.Visibility = Visibility.Visible;
            }
            else
            {
                DetailColumn.MinWidth = 0;
                DetailColumn.Width = new GridLength(0);
                DetailSplitter.Visibility = Visibility.Collapsed;
                DetailDrawer.Visibility = Visibility.Collapsed;
            }
        }

        private void OnDetailSplitterDragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (_vm.IsDetailOpen && DetailColumn.ActualWidth >= 260)
            {
                double maxAllowed = ActualWidth > 0 ? Math.Min(560, Math.Max(260, ActualWidth * 0.45)) : 560;
                double clamped = Math.Max(260, Math.Min(maxAllowed, DetailColumn.ActualWidth));
                DetailColumn.Width = new GridLength(clamped);
                _vm.DetailWidth = clamped;
                _vm.PersistUiPreferences();
            }
        }

        private void OnDetailSplitterDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (_vm.IsDetailOpen)
            {
                const double defaultWidth = 355;
                DetailColumn.Width = new GridLength(defaultWidth);
                _vm.DetailWidth = defaultWidth;
                _vm.PersistUiPreferences();
                e.Handled = true;
            }
        }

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
                if (_isClosed)
                {
                    return;
                }
                _vm.SetConnectionState(state);
            }));
        }

        private void OnDeploymentMismatch(object? sender, EventArgs e)
            => _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosed)
                {
                    _vm.OnDeploymentMismatch();
                }
            }));

        private void OnNetworkZoneRejected(object? sender, string e)
            => _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosed)
                {
                    _vm.OnNetworkZoneRejected();
                }
            }));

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
                    await _vm.HandleServerEventAsync(ev, WorkCancellation);
                }
                catch (Exception ex)
                {
                    _configStore.LogWarning($"Workshop event refresh error: {ex.Message}");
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
                    await _vm.FlushOutboxAndRefreshAsync(WorkCancellation);
                }
                catch (Exception ex)
                {
                    _configStore.LogWarning($"Workshop fallback poll error: {ex.Message}");
                }
            }));
        }

        private async void OnOrderSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSelectionChanged || _stagingRowByMouse || _isClosed)
            {
                return;
            }
            if (WorkshopOrdersGrid.SelectedItem is null &&
                e.AddedItems.Count == 0 &&
                e.RemovedItems.Count > 0 &&
                _vm.SelectedOrder is not null &&
                e.RemovedItems[0] is OrderRowItem removed &&
                !_vm.Orders.Contains(removed))
            {
                return;
            }
            _suppressSelectionChanged = true;
            try
            {
                await _vm.SelectOrderAndMarkSeenAsync(WorkshopOrdersGrid.SelectedItem as OrderRowItem, WorkCancellation);
            }
            catch (Exception ex)
            {
                _configStore.LogWarning($"Workshop order selection error: {ex.Message}");
            }
            finally
            {
                _suppressSelectionChanged = false;
            }
        }

        private async void OnOpenFileClick(object sender, RoutedEventArgs e)
        {
            try
            {
                await _vm.OpenSelectedFileAsync(WorkCancellation);
            }
            catch (Exception ex)
            {
                _configStore.LogWarning($"Open selected file error: {ex.Message}");
            }
        }

        private async void OnCompleteOneClick(object sender, RoutedEventArgs e)
        {
            await _vm.CompleteSelectedOrderOneClickAsync(WorkCancellation);
        }

        private async void OnRefreshClick(object sender, RoutedEventArgs e)
        {
            await _vm.RefreshQueueAsync(WorkCancellation);
        }

        private void OnSettingsClick(object sender, RoutedEventArgs e)
        {
            _app.OpenSettingsModal(this);
        }

        private void OnHelpClick(object sender, RoutedEventArgs e)
            => _app.OpenHelpWindow(this, "workshop", "operator");

        private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.F1)
            {
                e.Handled = true;
                _app.OpenHelpWindow(this, "workshop", "operator");
            }
        }

        private void OnWorkshopColumnsClick(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement anchor)
            {
                DataGridColumnPersistence.OpenColumnPicker(WorkshopOrdersGrid, anchor);
            }
        }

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

        private void OnWorkshopNavClick(object sender, RoutedEventArgs e)
        {
            bool showCalendar = WorkshopNavCalendar.IsChecked == true;
            WorkshopMainContent.Visibility = showCalendar ? Visibility.Collapsed : Visibility.Visible;
            WorkshopCalendarView.Visibility = showCalendar ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnCalendarOrderSelected(object? sender, OrderRowItem order)
        {
            _ = _vm.SelectOrderAndMarkSeenAsync(order, WorkCancellation);
            _vm.IsDetailOpen = true;
            WorkshopNavKanban.IsChecked = true;
            WorkshopMainContent.Visibility = Visibility.Visible;
            WorkshopCalendarView.Visibility = Visibility.Collapsed;
        }

        private async void OnLogoutClick(object sender, RoutedEventArgs e)
        {
            if (_vm.HasPendingSyncForLogout || _vm.IsWaitingWorkshopRoute)
            {
                ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                string message = _vm.HasPendingSyncForLogout && _vm.IsWaitingWorkshopRoute
                    ? loc.Get(LocalizationKeys.MsgLogoutPendingOutboxConfirm) + "\n\n" + loc.Get(LocalizationKeys.LogoutWaitingRouteNote)
                    : (_vm.IsWaitingWorkshopRoute
                        ? loc.Get(LocalizationKeys.LogoutWaitingRouteNote)
                        : loc.Get(LocalizationKeys.MsgLogoutPendingOutboxConfirm));
                MessageBoxResult confirm = MessageBox.Show(
                    this,
                    message,
                    loc.Get(LocalizationKeys.TrayUrgentTitle),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes)
                {
                    return;
                }
            }
            await _onLogout();
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            _isClosed = true;
            CancelPendingWork();
            WorkshopCardGrid.Detach();
            WorkshopCardGrid.OrderSelected -= OnCardOrderSelected;
            WorkshopCardGrid.OpenFileRequested -= OnCardOpenFileRequested;
            WorkshopCardGrid.CompleteRequested -= OnCardCompleteRequested;
            WorkshopCardGrid.CardStageToggled -= OnCardStageToggled;
            _vm.OrdersFilterEngine.FiltersChanged -= OnOrdersFilterChanged;
            _vm.Orders.CollectionChanged -= OnOrdersCollectionChanged;
            _filterController.ViewFiltered -= OnViewFiltered;
            _filterController.Dispose();
            WorkshopFilterStrip.ChipRemoveRequested -= OnStripChipRemoveRequested;
            WorkshopFilterStrip.ClearAllRequested -= OnStripClearAllRequested;
            WorkshopFilterStrip.RevealAlertsRequested -= OnStripRevealAlertsRequested;
            _gridPersistence.Dispose();
            Loaded -= OnWindowLoaded;
            Closed -= OnWindowClosed;
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.Detail.PropertyChanged -= OnDetailPropertyChanged;
            _vm.UrgentAlertArrived -= OnUrgentAlertArrived;
            WorkshopThumbPreview.DisposeResources();
            _events.ConnectionStateChanged -= OnConnectionStateChanged;
            _routes.ActiveTransportChanged -= OnActiveTransportChanged;
            _events.EventReceived -= OnServerEventReceived;
            _events.FallbackPollRequested -= OnFallbackPollRequested;
            _events.DeploymentMismatch -= OnDeploymentMismatch;
            _events.NetworkZoneRejected -= OnNetworkZoneRejected;
            ThemeManager.ThemeChanged -= OnThemeChanged;
        }

        private void UpdateWorkshopBatchSummary()
        {
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            string text = loc.Format(LocalizationKeys.BatchSelectedCountFormat, _vm.StagedCount);
            if (_vm.HiddenStagedCount > 0)
            {
                text += " · " + loc.Format(LocalizationKeys.BatchHiddenCountFormat, _vm.HiddenStagedCount);
            }
            WorkshopStagedSummaryText.Text = text;
        }

        private void OnCardStageToggled(object? sender, OrderRowItem row)
        {
            _vm.ToggleStageOrder(row);
        }

        private void OnWorkshopSelectAllClick(object sender, RoutedEventArgs e)
        {
            if (sender is CheckBox cb && cb.IsChecked == true)
            {
                _vm.StageAllVisibleOrders();
            }
            else
            {
                _vm.ClearStagedSelections();
            }
        }

        private void OnWorkshopRowStageMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            // DataGridCell handles mouse-down even after its child marks it handled.
            object? selected = WorkshopOrdersGrid.SelectedItem;
            _stagingRowByMouse = true;
            e.Handled = true;
            OnWorkshopRowStageClick(sender, e);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                WorkshopOrdersGrid.SelectedItem = selected;
                _stagingRowByMouse = false;
            }));
        }

        private void OnWorkshopRowStageClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is OrderRowItem row)
            {
                _vm.ToggleStageOrder(row);
            }
        }

        private void OnWorkshopBatchClearClick(object sender, RoutedEventArgs e)
        {
            _vm.ClearStagedSelections();
        }

        private void OnWorkshopBatchCopySmbClick(object sender, RoutedEventArgs e)
        {
            if (!_vm.HasStagedSelections)
            {
                return;
            }
            List<string> paths = _vm.BuildSelectedSmbPaths();
            if (paths.Count > 0)
            {
                Clipboard.SetText(string.Join(Environment.NewLine, paths));
            }
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            MessageBox.Show(
                this,
                loc.Format(LocalizationKeys.MsgBatchSmbCopiedFormat, paths.Count),
                loc.Get(LocalizationKeys.BatchCopySmb),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        private async void OnWorkshopBatchCompleteClick(object sender, RoutedEventArgs e)
        {
            if (!_vm.HasStagedSelections || _preparingBatchCompletion || _vm.IsSubmittingBatch)
            {
                return;
            }
            _preparingBatchCompletion = true;
            try
            {
                await ConfirmAndCompleteWorkshopBatchAsync();
            }
            catch (OperationCanceledException) when (WorkCancellation.IsCancellationRequested)
            {
            }
            finally
            {
                _preparingBatchCompletion = false;
            }
        }

        private async Task ConfirmAndCompleteWorkshopBatchAsync()
        {
            List<OrderRowItem> staged = _vm.GetBatchCompletionRows();
            StagedOrderSnapshot[] snapshots = _vm.StagedSnapshots.ToArray();
            IReadOnlyDictionary<long, string> fileStates = await _vm.GetBatchFileStatesAsync(staged, WorkCancellation);
            if (_isClosed)
            {
                return;
            }
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            var dlg = new BatchConfirmDialog(
                BatchDialogMode.Complete,
                loc.Get(LocalizationKeys.BatchWorkshopComplete),
                staged,
                requireReason: false,
                Array.Empty<PrinterRecord>(),
                Array.Empty<SimpleCatalogRecord>(),
                Array.Empty<SimpleCatalogRecord>(),
                Array.Empty<RecentPerformerEntry>(),
                snapshots,
                row => !_vm.OrdersFilterEngine.Matches(row),
                fileStates,
                unavailableCount: snapshots.Length - staged.Count)
            {
                Owner = this,
            };
            if (dlg.ShowDialog() == true && dlg.Result is not null)
            {
                BatchActionReport report = await _vm.BatchCompleteStagedOrdersAsync(
                    dlg.Result.ConfirmedSnapshots,
                    dlg.Result.ReasonCode,
                    dlg.Result.ReasonText,
                    WorkCancellation);
                if (!_isClosed && (report.Succeeded.Count > 0 || report.Failed.Count > 0 || report.UnprocessedIds.Count > 0))
                {
                    string msg = loc.Format(LocalizationKeys.MsgBatchSummaryFormat, report.Succeeded.Count, report.Failed.Count);
                    if (report.Failed.Count > 0)
                    {
                        msg += Environment.NewLine + string.Join(Environment.NewLine, report.Failed.Take(5).Select(f => $"#{f.Id}: {f.Message ?? f.Code}"));
                    }
                    if (report.UnprocessedIds.Count > 0)
                    {
                        msg += Environment.NewLine + loc.Format(LocalizationKeys.MsgBatchUnprocessedFormat, report.UnprocessedIds.Count);
                    }
                    MessageBox.Show(
                        this,
                        msg,
                        loc.Get(LocalizationKeys.BatchWorkshopComplete),
                        MessageBoxButton.OK,
                        report.Failed.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
                }
            }
        }
    }
}
