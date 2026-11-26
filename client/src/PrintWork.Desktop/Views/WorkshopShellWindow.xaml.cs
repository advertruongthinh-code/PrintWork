using System;
using System.ComponentModel;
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
        private readonly App _app;
        private readonly Func<Task> _onLogout;
        private readonly IDisposable _gridPersistence;
        private readonly TableFilterController<OrderRowItem> _filterController;
        private bool _suppressSelectionChanged;
        private bool _isClosed;
        private readonly CancellationTokenSource _workLifetime = new();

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
            _app = app;
            _onLogout = onLogout;
            DataContext = vm;
            VersionText.Text = $"v{apiClient.ClientVersion}";

            if (thumbScheduler is not null && thumbImageCache is not null)
            {
                WorkshopThumbPreview.Configure(
                    thumbScheduler,
                    thumbImageCache,
                    onKeyChanged: () => _vm.SelectedOrder is not null
                        ? _vm.SelectOrderAndMarkSeenAsync(_vm.SelectedOrder, WorkCancellation)
                        : Task.CompletedTask);
            }
            _vm.Detail.PropertyChanged += OnDetailPropertyChanged;
            RefreshDetailThumbnail();

            _gridPersistence = DataGridColumnPersistence.Attach(WorkshopOrdersGrid, "workshop.orders", configStore);
            _filterController = new TableFilterController<OrderRowItem>(
                WorkshopOrdersGrid,
                _vm.OrdersFilterEngine,
                DesktopLocalizationProvider.Instance);
            _filterController.ViewFiltered += OnViewFiltered;

            WorkshopFilterStrip.ChipRemoveRequested += OnStripChipRemoveRequested;
            WorkshopFilterStrip.ClearAllRequested += OnStripClearAllRequested;
            WorkshopFilterStrip.RevealAlertsRequested += OnStripRevealAlertsRequested;

            ApplyDetailDrawerVisibility();
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            _vm.UrgentAlertArrived += OnUrgentAlertArrived;

            _events.ConnectionStateChanged += OnConnectionStateChanged;
            _events.EventReceived += OnServerEventReceived;
            _events.FallbackPollRequested += OnFallbackPollRequested;
            _events.DeploymentMismatch += OnDeploymentMismatch;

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
            _filterController.RefreshView();
            UpdateFilterStrip();
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(WorkshopShellViewModel.IsDetailOpen))
            {
                ApplyDetailDrawerVisibility();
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
        }

        private void OnViewFiltered(object? sender, EventArgs e) => UpdateFilterStrip();

        private void UpdateFilterStrip()
        {
            WorkshopFilterStrip.UpdateState(
                _vm.OrdersFilterEngine.BuildActiveChips(DesktopLocalizationProvider.Instance),
                _filterController.VisibleRowCount,
                _filterController.TotalRowCount,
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
                _vm.DetailWidth = DetailColumn.ActualWidth;
                _vm.PersistUiPreferences();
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
            if (_suppressSelectionChanged || _isClosed)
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

        private void OnToggleThemeClick(object sender, RoutedEventArgs e)
        {
            ThemeMode next = ThemeManager.IsDarkActive ? ThemeMode.Light : ThemeMode.Dark;
            UiPreferences prefs = _configStore.LoadUiPreferences();
            prefs.ThemeMode = next;
            _configStore.SaveUiPreferences(prefs);
            ThemeManager.ApplyTheme(next);
        }

        private async void OnLogoutClick(object sender, RoutedEventArgs e)
        {
            if (_vm.HasPendingSyncForLogout)
            {
                ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                MessageBoxResult confirm = MessageBox.Show(
                    this,
                    loc.Get(LocalizationKeys.MsgLogoutPendingOutboxConfirm),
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
            _events.EventReceived -= OnServerEventReceived;
            _events.FallbackPollRequested -= OnFallbackPollRequested;
            _events.DeploymentMismatch -= OnDeploymentMismatch;
        }
    }
}
