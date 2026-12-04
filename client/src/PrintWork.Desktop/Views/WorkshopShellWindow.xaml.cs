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
using System.Windows.Input;
using System.Windows.Media;
using Hardcodet.Wpf.TaskbarNotification;
using MahApps.Metro.IconPacks;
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
        private readonly CancellationTokenSource _workLifetime = new();
        private readonly DeliveryCalendarViewModel _calendarVm;
        private readonly ILocalizationProvider _loc = DesktopLocalizationProvider.Instance;
        private UiPreferences _preferences;
        private bool _refreshQueued;
        private bool _syncingOptions;
        private bool _isClosed;
        private bool _completing;
        private StagedOrderSnapshot[]? _awaitingCompletion;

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
            _vm = vm;
            _configStore = configStore;
            _events = events;
            _routes = apiClient.Routes;
            _app = app;
            _onLogout = onLogout;
            _preferences = configStore.LoadUiPreferences();
            _calendarVm = new DeliveryCalendarViewModel(workshopLocalization: _loc, getActivePrinters: () => vm.ActivePrinterNames);
            InitializeComponent();
            DataContext = vm;
            VersionText.Text = $"v{apiClient.ClientVersion}";

            if (thumbScheduler is not null && thumbImageCache is not null)
            {
                WorkshopThumbPreview.Configure(thumbScheduler, thumbImageCache,
                    onKeyChanged: () => _vm.SelectedOrder is { } order
                        ? _vm.SelectOrderAndMarkSeenAsync(order, WorkCancellation) : Task.CompletedTask);
            }

            WorkshopCardGrid.SelectionChanged += OnCardSelectionChanged;
            WorkshopCardGrid.OpenFileRequested += OnCardOpenFileRequested;
            WorkshopCardGrid.CompletionRequested += OnCompletionRequested;
            WorkshopCardGrid.PinRequested += OnPinRequested;
            WorkshopCardGrid.PinMoveRequested += OnPinMoveRequested;
            WorkshopCardGrid.LaneToggleRequested += OnLaneToggleRequested;
            WorkshopCardGrid.GroupToggleRequested += OnGroupToggleRequested;
            WorkshopCardGrid.InvalidDrop += OnInvalidDrop;
            WorkshopCalendarView.BindViewModel(_calendarVm);
            WorkshopCalendarView.MoveToolbarTo(CalendarSubbarHost);
            _calendarVm.OrderSelected += OnCalendarOrderSelected;

            _vm.Orders.CollectionChanged += OnOrdersCollectionChanged;
            _vm.OrdersFilterEngine.FiltersChanged += OnOrdersFilterChanged;
            _vm.KanbanFileStatesChanged += OnFileStatesChanged;
            _vm.Detail.PropertyChanged += OnDetailPropertyChanged;
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            _vm.UrgentAlertArrived += OnUrgentAlertArrived;
            WorkshopFilterStrip.ChipRemoveRequested += OnStripChipRemoveRequested;
            WorkshopFilterStrip.ClearAllRequested += OnStripClearAllRequested;
            WorkshopFilterStrip.RevealAlertsRequested += OnStripRevealAlertsRequested;

            _events.ConnectionStateChanged += OnConnectionStateChanged;
            _routes.ActiveTransportChanged += OnActiveTransportChanged;
            _events.EventReceived += OnServerEventReceived;
            _events.FallbackPollRequested += OnFallbackPollRequested;
            _events.DeploymentMismatch += OnDeploymentMismatch;
            _events.NetworkZoneRejected += OnNetworkZoneRejected;
            ThemeManager.ThemeChanged += OnThemeChanged;
            SyncThemePills(ThemeManager.CurrentRequestedMode);
            SyncBoardOptions();
            UpdateRouteBadge();
            ApplyDetailDrawerVisibility();
            UpdateInspector();
            RefreshDetailThumbnail();

            Loaded += OnWindowLoaded;
            Closed += OnWindowClosed;
        }

        internal CancellationToken WorkCancellation => _workLifetime.Token;

        internal void CancelPendingWork()
        {
            _workLifetime.Cancel();
            WorkshopThumbPreview.Clear();
        }

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            WindowWorkAreaHelper.ClampToWorkArea(this);
            _calendarVm.UpdateOrders(_vm.ProjectCalendarOrders());
            RefreshBoard();
        }

        private void OnOrdersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleBoardRefresh();

        private void OnFileStatesChanged(object? sender, EventArgs e)
        {
            UpdateInspector();
            ScheduleBoardRefresh();
        }

        private void OnOrdersFilterChanged(object? sender, EventArgs e)
        {
            CancelCompletion();
            ScheduleBoardRefresh();
        }

        private void ScheduleBoardRefresh()
        {
            if (_refreshQueued || _isClosed)
            {
                return;
            }
            _refreshQueued = true;
            _ = Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
            {
                _refreshQueued = false;
                if (!_isClosed)
                {
                    _calendarVm.UpdateOrders(_vm.ProjectCalendarOrders());
                    RefreshBoard();
                }
            }));
        }

        private void RefreshBoard()
        {
            WorkshopKanbanLane[] lanes = _vm.ProjectKanban(_preferences);
            WorkshopCardGrid.SetLanes(lanes, _vm.SelectedOrder?.Id);
            UpdateStaging();
            UpdateFilterStrip();
            UpdateInspector();
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(WorkshopShellViewModel.IsDetailOpen))
            {
                ApplyDetailDrawerVisibility();
            }
            else if (e.PropertyName == nameof(WorkshopShellViewModel.HiddenUrgentAlertCount))
            {
                UpdateFilterStrip();
            }
        }

        private void OnDetailPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(OrderDetailViewModel.OrderId) or nameof(OrderDetailViewModel.ThumbKey))
            {
                RefreshDetailThumbnail();
                UpdateInspector();
            }
        }

        private void RefreshDetailThumbnail()
        {
            WorkshopThumbPreview.LoadOrderThumbnail(
                _vm.Detail.OrderId, _vm.Detail.ThumbKey, _vm.Detail.CurrentFileVersion,
                _vm.Detail.CurrentFilePathDisplay, _vm.Detail.CanOpenWorkshopFile);
        }

        private void UpdateInspector()
        {
            UpdateCalendarCompletion();
            OrderDetailResponse? detail = _vm.Detail.CurrentDetail;
            if (detail is null)
            {
                return;
            }

            OrderRecord order = detail.Order;
            OrderRowItem? row = _vm.Orders.FirstOrDefault(item => item.Id == order.Id);
            LocalSmbCheckResult? check = row is null ? null : _vm.GetKanbanFileCheck(row);
            string? lane = row is not null ? WorkshopKanbanProjector.GetLane(row, check) : order.Status switch
            {
                "pending" => detail.NasStatus.Ds918 == WorkshopKanbanProjector.Ready
                    ? WorkshopKanbanProjector.Ready : WorkshopKanbanProjector.Sync,
                _ => order.Status,
            };
            bool offlineStatus = row?.HasOfflineCompletionState == true;
            InspectorStatus.Tag = offlineStatus ? row!.StatusTone : lane == WorkshopKanbanProjector.Sync ? "syncing" : lane;
            InspectorStatus.Content = offlineStatus ? row!.StatusText : _loc.Get(lane switch
            {
                WorkshopKanbanProjector.Ready => LocalizationKeys.KanbanReady,
                WorkshopKanbanProjector.Sync => LocalizationKeys.KanbanSync,
                WorkshopKanbanProjector.Cancelled => LocalizationKeys.KanbanCancelled,
                _ => LocalizationKeys.KanbanDone,
            });
            InspectorOpenFile.Visibility = WorkshopNavCalendar.IsChecked == true || lane != WorkshopKanbanProjector.Ready
                ? Visibility.Visible : Visibility.Collapsed;
            string? unc = string.IsNullOrWhiteSpace(order.FileRelPath) ? null : LocalSmbProbe.BuildUncPathUnderRoot(
                _configStore.LoadConfig().WorkshopUncRoot, order.FileRelPath!);
            InspectorPath.Text = unc ?? _vm.Detail.CurrentFilePathDisplay;
            InspectorPath.ToolTip = InspectorPath.Text;
            InspectorArea.Text = WorkshopKanbanProjector.FormatArea(order.AreaMm2 ?? 0, _preferences.DisplayAreaUnit);
            InspectorDue.Text = order.ExpectedDeliveryAt.HasValue
                ? ClientXlsxExporter.FormatExpectedDelivery12h(order.ExpectedDeliveryAt) : _loc.Get(LocalizationKeys.KanbanNoDue);
            InspectorDue.SetResourceReference(TextBlock.ForegroundProperty, _vm.Detail.IsDeliveryOverdue ? "StampAlertBrush" : "InkPrimaryBrush");
            InspectorReceived.Text = row?.ReceivedDateText ?? _vm.Detail.ReceivedDate;
            InspectorPrinter.Text = order.PrinterName ?? order.PrinterCode ?? "-";
            InspectorMaterial.Text = order.MaterialName ?? "-";
            InspectorDimensions.Text = WorkshopKanbanProjector.FormatDimensions(order, _preferences.DisplayDimUnit);
            InspectorPerformer.Text = order.PerformerDisplayName ?? order.PerformerUsername ?? "-";
            InspectorAssignee.Text = order.AssigneeDisplayName;
        }

        private void SyncBoardOptions()
        {
            _syncingOptions = true;
            KanbanGroupSelector.SelectedItem = FindOption(KanbanGroupSelector, _preferences.KanbanGroupBy);
            KanbanSortSelector.SelectedItem = FindOption(KanbanSortSelector, _preferences.KanbanSortBy);
            bool ascending = _preferences.KanbanSortDirection == UiPreferences.SortAscending;
            KanbanSortArrow.Kind = ascending ? PackIconLucideKind.ArrowUp : PackIconLucideKind.ArrowDown;
            KanbanSortDirection.ToolTip = _loc.Get(ascending ? LocalizationKeys.KanbanAscending : LocalizationKeys.KanbanDescending);
            UnitMm.IsChecked = _preferences.DisplayDimUnit == "mm";
            UnitCm.IsChecked = _preferences.DisplayDimUnit == "cm";
            UnitM.IsChecked = _preferences.DisplayDimUnit == "m";
            AreaCm.IsChecked = _preferences.DisplayAreaUnit == "cm2";
            AreaM.IsChecked = _preferences.DisplayAreaUnit == "m2";
            _calendarVm.DisplayAreaUnit = _preferences.DisplayAreaUnit;
            _syncingOptions = false;
        }

        private static ComboBoxItem FindOption(ComboBox selector, string value) =>
            selector.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, value))
            ?? (ComboBoxItem)selector.Items[0];

        private void ChangePreferences(Action<UiPreferences> change)
        {
            _preferences = _configStore.UpdateColumnPreferences(change);
            SyncBoardOptions();
            RefreshBoard();
            UpdateInspector();
        }

        private void OnBoardOptionsChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingOptions || !IsLoaded || sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string option } })
            {
                return;
            }
            ChangePreferences(prefs =>
            {
                if (ReferenceEquals(sender, KanbanGroupSelector))
                {
                    prefs.KanbanGroupBy = option;
                }
                else
                {
                    prefs.KanbanSortBy = option;
                }
            });
        }

        private void OnSortDirectionClick(object sender, RoutedEventArgs e)
            => ChangePreferences(prefs => prefs.KanbanSortDirection =
                prefs.KanbanSortDirection == UiPreferences.SortAscending ? UiPreferences.SortDescending : UiPreferences.SortAscending);

        private void OnUnitClick(object sender, RoutedEventArgs e)
        {
            if (sender is RadioButton { Tag: string unit } button)
            {
                ChangePreferences(prefs =>
                {
                    if (button.GroupName == "WorkshopArea")
                    {
                        prefs.DisplayAreaUnit = unit;
                    }
                    else
                    {
                        prefs.DisplayDimUnit = unit;
                    }
                });
            }
        }

        private void OnLaneToggleRequested(object? sender, string lane)
        {
            if (WorkshopCardGrid.Lanes.Count(item => !item.IsCollapsed) == 1 &&
                WorkshopCardGrid.Lanes.Any(item => item.Key == lane && !item.IsCollapsed))
            {
                _vm.ShowKanbanStatus(_loc.Get(LocalizationKeys.KanbanLastLane));
                return;
            }
            ChangePreferences(prefs => WorkshopKanbanProjector.ToggleLane(prefs, lane));
        }

        private void OnGroupToggleRequested(object? sender, string group)
            => ChangePreferences(prefs => TogglePreference(prefs.KanbanCollapsedGroups, group));

        private void OnPinRequested(object? sender, WorkshopKanbanCard card)
            => ChangePreferences(prefs => TogglePreference(prefs.KanbanPinnedOrderIds, WorkshopKanbanProjector.OrderKey(card.Order.Id)));

        private void OnPinMoveRequested(WorkshopKanbanCard source, WorkshopKanbanCard target, bool after)
            => ChangePreferences(prefs => WorkshopKanbanProjector.MovePin(prefs, source.Order.Id, target.Order.Id, after));

        private static void TogglePreference(List<string> values, string key)
        {
            if (!values.Remove(key))
            {
                values.Add(key);
            }
        }

        private void OnInvalidDrop(object? sender, EventArgs e)
            => _vm.ShowKanbanStatus(_loc.Get(LocalizationKeys.KanbanInvalidDrop));

        private async void OnCardSelectionChanged(object? sender, EventArgs e)
        {
            if (WorkshopNavCalendar.IsChecked == true)
            {
                return;
            }
            CancelCompletion();
            UpdateStaging();
            if (WorkshopCardGrid.SelectedCards.Count == 0)
            {
                _vm.IsDetailOpen = false;
                await _vm.SelectOrderAndMarkSeenAsync(null, WorkCancellation);
            }
            else if (WorkshopCardGrid.SelectedCards.Count == 1 && WorkshopCardGrid.ActiveCard is { } card)
            {
                _vm.IsDetailOpen = true;
                if (_vm.SelectedOrder?.Id != card.Order.Id || _vm.Detail.OrderId != card.Order.Id)
                {
                    await _vm.SelectOrderAndMarkSeenAsync(card.Order, WorkCancellation);
                }
            }
        }

        private void UpdateStaging()
        {
            var selection = WorkshopCardGrid.SelectedCards;
            bool batch = WorkshopNavCalendar.IsChecked != true && selection.Count >= 2
                && selection.All(card => card.IsReady && card.CanComplete);
            var wanted = new HashSet<long>(batch ? selection.Select(card => card.Order.Id) : Array.Empty<long>());
            foreach (long id in _vm.StagedSnapshots.Select(snapshot => snapshot.OrderId).Where(id => !wanted.Contains(id)).ToArray())
            {
                _vm.UnstageOrder(id);
            }
            var staged = new HashSet<long>(_vm.StagedSnapshots.Select(snapshot => snapshot.OrderId));
            foreach (WorkshopKanbanCard card in selection.Where(card => wanted.Contains(card.Order.Id) && !staged.Contains(card.Order.Id)))
            {
                _vm.ToggleStageOrder(card.Order, true);
            }
            WorkshopBatchActionBar.Visibility = batch && _awaitingCompletion is null ? Visibility.Visible : Visibility.Collapsed;
            UpdateCalendarCompletion();
        }

        private void UpdateCalendarCompletion()
        {
            CalendarCompletionBar.Visibility = WorkshopNavCalendar.IsChecked == true && _awaitingCompletion is null &&
                _vm.Detail.CanComplete && _vm.SelectedOrder is { EffectiveStatus: EffectiveOrderStatus.Pending } row &&
                row.Id == _vm.Detail.OrderId ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void OnCardOpenFileRequested(object? sender, WorkshopKanbanCard card)
        {
            if (_completing)
            {
                return;
            }
            try
            {
                await _vm.SelectOrderAndMarkSeenAsync(card.Order, WorkCancellation);
                if (_vm.Detail.OrderId == card.Order.Id && _vm.SelectedOrder?.Id == card.Order.Id)
                {
                    await _vm.OpenSelectedFileAsync(WorkCancellation);
                }
            }
            catch (Exception ex)
            {
                _configStore.LogWarning($"Workshop open file error: {ex.Message}");
            }
        }

        private void OnWorkshopBatchCompleteClick(object sender, RoutedEventArgs e)
            => OnCompletionRequested(sender, WorkshopCardGrid.SelectedCards);

        private async void OnCompletionRequested(object? sender, IReadOnlyList<WorkshopKanbanCard> cards)
        {
            if (cards.Count > 0 && cards.All(card => card.CanComplete && card.Lane == cards[0].Lane))
            {
                await RequestCompletionAsync(cards.Select(card => card.Order).ToArray());
            }
        }

        private async void OnCalendarCompleteClick(object sender, RoutedEventArgs e)
        {
            if (CalendarCompletionBar.IsVisible && _vm.SelectedOrder is { } row)
            {
                await RequestCompletionAsync(new[] { row });
            }
        }

        private async Task RequestCompletionAsync(IReadOnlyList<OrderRowItem> rows)
        {
            if (_completing || _awaitingCompletion is not null)
            {
                return;
            }

            bool requestedInCalendar = WorkshopNavCalendar.IsChecked == true;
            _completing = true;
            try
            {
                bool warning = rows.Any(row => WorkshopKanbanProjector.GetLane(row, _vm.GetKanbanFileCheck(row)) == WorkshopKanbanProjector.Sync);
                if (rows.Count == 1)
                {
                    OrderRowItem row = rows[0];
                    await _vm.SelectOrderAndMarkSeenAsync(row, WorkCancellation);
                    if (WorkCancellation.IsCancellationRequested || requestedInCalendar != (WorkshopNavCalendar.IsChecked == true) ||
                        _vm.Detail.OrderId != row.Id ||
                        _vm.SelectedOrder?.Id != row.Id || !_vm.Detail.CanComplete)
                    {
                        return;
                    }
                    warning |= _vm.GetKanbanFileCheck(row) is not LocalSmbCheckResult.Exists;
                    if (!warning)
                    {
                        await _vm.CompleteSelectedOrderOneClickAsync(WorkCancellation);
                        return;
                    }
                    OrderDetailResponse? detail = _vm.Detail.CurrentDetail;
                    if (detail is null)
                    {
                        return;
                    }
                    _awaitingCompletion = new[] { Snapshot(row, detail.Order.Revision, detail.Order.FileVersion, detail.FileGeneration) };
                }
                else
                {
                    IReadOnlyDictionary<long, string> fileStates = await _vm.GetBatchFileStatesAsync(rows, WorkCancellation);
                    if (WorkCancellation.IsCancellationRequested || WorkshopNavCalendar.IsChecked == true ||
                        !new HashSet<long>(rows.Select(row => row.Id)).SetEquals(WorkshopCardGrid.SelectedCards.Select(card => card.Order.Id)))
                    {
                        return;
                    }
                    warning |= fileStates.Values.Any(state => state != WorkshopKanbanProjector.Ready);
                    _awaitingCompletion = rows.Select(row => Snapshot(row, row.Revision, row.FileVersion, row.Source.FileGeneration)).ToArray();
                }

                KanbanConfirmBar.Message = rows.Count == 1
                    ? _loc.Get(LocalizationKeys.KanbanConfirmMissing)
                    : _loc.Format(warning ? LocalizationKeys.KanbanConfirmMissingBatch : LocalizationKeys.KanbanConfirmBatch,
                        rows.Count);
                KanbanConfirmBar.ConfirmText = _loc.Get(LocalizationKeys.BtnComplete);
                KanbanConfirmBar.Visibility = Visibility.Visible;
                _vm.IsDetailOpen = true;
                UpdateStaging();
            }
            catch (OperationCanceledException) when (WorkCancellation.IsCancellationRequested)
            {
            }
            finally
            {
                _completing = false;
            }
        }

        private static StagedOrderSnapshot Snapshot(OrderRowItem row, long revision, int version, string? generation)
            => new()
            {
                OrderId = row.Id,
                OrderCode = row.Code,
                CheckedRevision = revision,
                CheckedFileVersion = version,
                CheckedManualGeneration = generation,
            };

        private async void OnCompletionConfirmed(object? sender, InlineConfirmEventArgs e)
        {
            if (_completing || _awaitingCompletion is not { } snapshots)
            {
                return;
            }
            _completing = true;
            CancelCompletion();
            try
            {
                if (snapshots.Length == 1)
                {
                    StagedOrderSnapshot requested = snapshots[0];
                    OrderDetailResponse? detail = _vm.Detail.CurrentDetail;
                    if (detail?.Order.Id == requested.OrderId && detail.Order.Revision == requested.CheckedRevision &&
                        detail.Order.FileVersion == requested.CheckedFileVersion && _vm.Detail.CanComplete)
                    {
                        await _vm.CompleteSelectedOrderOneClickAsync(WorkCancellation);
                    }
                    else
                    {
                        _vm.ShowKanbanStatus(_loc.Get(LocalizationKeys.KanbanStaleOrder));
                    }
                }
                else
                {
                    BatchActionReport result = await _vm.BatchCompleteStagedOrdersAsync(snapshots, ct: WorkCancellation);
                    string summary = _loc.Format(LocalizationKeys.MsgBatchSummaryFormat, result.Succeeded.Count, result.Failed.Count);
                    if (result.UnprocessedIds.Count > 0)
                    {
                        summary += " " + _loc.Format(LocalizationKeys.MsgBatchUnprocessedFormat, result.UnprocessedIds.Count);
                    }
                    _vm.ShowKanbanStatus(summary);
                }
            }
            catch (OperationCanceledException) when (WorkCancellation.IsCancellationRequested)
            {
            }
            finally
            {
                _completing = false;
            }
        }

        private void OnCompletionCancelled(object? sender, EventArgs e) => CancelCompletion();

        private void CancelCompletion()
        {
            if (_awaitingCompletion is null)
            {
                return;
            }
            _awaitingCompletion = null;
            KanbanConfirmBar.Visibility = Visibility.Collapsed;
            UpdateStaging();
        }

        private void OnWorkshopNavClick(object sender, RoutedEventArgs e)
        {
            CancelCompletion();
            bool showCalendar = WorkshopNavCalendar.IsChecked == true;
            WorkshopMainContent.Visibility = showCalendar ? Visibility.Collapsed : Visibility.Visible;
            BoardToolbar.Visibility = showCalendar ? Visibility.Collapsed : Visibility.Visible;
            WorkshopCalendarView.Visibility = showCalendar ? Visibility.Visible : Visibility.Collapsed;
            CalendarSubbarHost.Visibility = showCalendar ? Visibility.Visible : Visibility.Collapsed;
            UpdateStaging();
            UpdateInspector();
        }

        private async void OnCalendarOrderSelected(object? sender, OrderRowItem order)
        {
            CancelCompletion();
            _vm.IsDetailOpen = true;
            await _vm.SelectOrderAndMarkSeenAsync(order, WorkCancellation);
        }

        private void ApplyDetailDrawerVisibility()
        {
            bool floating = _preferences.InspectorDockMode == UiPreferences.DockModeFloat;
            Panel destination = floating ? FloatingPanes : DockedPanes;
            if (DetailDrawer.Parent is Panel current && !ReferenceEquals(destination, current))
            {
                current.Children.Remove(DetailDrawer);
                destination.Children.Add(DetailDrawer);
            }
            bool docked = _vm.IsDetailOpen && !floating;
            DetailColumn.MinWidth = docked ? 260 : 0;
            DetailColumn.Width = new GridLength(docked ? _vm.DetailWidth : 0);
            DetailDrawer.Width = floating ? _vm.DetailWidth : double.NaN;
            DetailDrawer.HorizontalAlignment = floating ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
            DetailDrawer.Visibility = _vm.IsDetailOpen ? Visibility.Visible : Visibility.Collapsed;
            DetailSplitter.Visibility = docked ? Visibility.Visible : Visibility.Collapsed;
            if (!_vm.IsDetailOpen && WorkshopNavCalendar.IsChecked == true)
            {
                WorkshopCalendarView.ClearOrderSelection();
            }
        }

        private void OnInspectorModeClick(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem { Tag: string mode })
            {
                _preferences = _configStore.UpdateColumnPreferences(prefs => prefs.InspectorDockMode = mode);
                _vm.IsDetailOpen = true;
                ApplyDetailDrawerVisibility();
            }
        }

        private void OnInspectorToggleClick(object sender, RoutedEventArgs e)
        {
            CancelCompletion();
            _vm.IsDetailOpen = !_vm.IsDetailOpen;
        }

        private void OnDetailSplitterDragCompleted(object sender, DragCompletedEventArgs e)
        {
            _vm.DetailWidth = Math.Max(260, Math.Min(DetailColumn.ActualWidth, Math.Min(560, ActualWidth * 0.45)));
            _vm.PersistUiPreferences();
            ApplyDetailDrawerVisibility();
        }

        private void OnDetailSplitterDoubleClick(object sender, MouseButtonEventArgs e)
        {
            _vm.DetailWidth = UiPreferences.DefaultDetailPanelWidth;
            _vm.PersistUiPreferences();
            ApplyDetailDrawerVisibility();
            e.Handled = true;
        }

        private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_vm.IsDetailOpen && _awaitingCompletion is null && ReferenceEquals(DetailDrawer.Parent, FloatingPanes) &&
                e.OriginalSource is Visual source && !DetailDrawer.IsAncestorOf(source) && !SubbarHost.IsAncestorOf(source))
            {
                _vm.IsDetailOpen = false;
            }
        }

        private void OnQuickSearchClick(object sender, RoutedEventArgs e) => FocusQuickSearch();

        private void OnAccountMenuClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button { ContextMenu: { } menu } button)
            {
                menu.PlacementTarget = button;
                menu.Placement = PlacementMode.Bottom;
                menu.IsOpen = true;
            }
        }

        private void FocusQuickSearch()
        {
            if (WorkshopNavCalendar.IsChecked == true)
            {
                WorkshopCalendarView.FocusAgendaSearch();
            }
            else
            {
                WorkshopQuickSearchBar.Focus();
            }
        }

        private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F1)
            {
                OnHelpClick(sender, e);
            }
            else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.B)
            {
                OnInspectorToggleClick(sender, e);
            }
            else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.K)
            {
                FocusQuickSearch();
            }
            else if (e.Key == Key.Escape && _awaitingCompletion is not null)
            {
                CancelCompletion();
            }
            else if (e.Key == Key.Escape && _vm.IsDetailOpen && ReferenceEquals(DetailDrawer.Parent, FloatingPanes))
            {
                _vm.IsDetailOpen = false;
            }
            else if (e.Key == Key.Escape && e.OriginalSource is not TextBox)
            {
                WorkshopCardGrid.ClearSelection();
            }
            else
            {
                return;
            }
            e.Handled = true;
        }

        private void UpdateFilterStrip()
        {
            WorkshopFilterStrip.UpdateState(
                _vm.OrdersFilterEngine.BuildActiveChips(_loc),
                WorkshopCardGrid.Lanes.Sum(lane => lane.Count),
                _vm.Orders.Count(row => WorkshopKanbanProjector.GetLane(row) is not null),
                hasMoreOrders: false, _vm.OrdersFilterEngine.HasActiveFilters,
                _vm.HiddenUrgentAlertCount, hiddenCreatedOrderCode: null);
        }

        private void OnStripChipRemoveRequested(object? sender, FilterChipSummary chip)
            => _vm.OrdersFilterEngine.ClearColumnFilter(chip.ColumnKey);

        private void OnStripClearAllRequested(object? sender, EventArgs e)
        {
            _vm.QuickSearchText = string.Empty;
            _vm.QuickStatusFilter = string.Empty;
            _vm.OrdersFilterEngine.ClearAllClientFilters();
        }

        private void OnStripRevealAlertsRequested(object? sender, EventArgs e)
            => _vm.RevealHiddenUrgentAlerts();

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            _isClosed = true;
            CancelPendingWork();
            _calendarVm.OrderSelected -= OnCalendarOrderSelected;
            _vm.Orders.CollectionChanged -= OnOrdersCollectionChanged;
            _vm.OrdersFilterEngine.FiltersChanged -= OnOrdersFilterChanged;
            _vm.KanbanFileStatesChanged -= OnFileStatesChanged;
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

        // Existing connection and account actions.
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
    }
}
