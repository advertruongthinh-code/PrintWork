using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Microsoft.Win32;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Controls;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Services;
using DragDrop = GongSolutions.Wpf.DragDrop.DragDrop;

namespace PrintWork.Desktop.Views.Tabs
{
    public partial class OrdersWorkspaceView : UserControl
    {
        private OfficeShellViewModel? _vm;
        private LocalConfigStore? _configStore;
        private ThumbnailFetchScheduler? _thumbScheduler;
        private WpfThumbnailImageCache? _thumbImageCache;
        private TableFilterController<OrderRowItem>? _filterController;
        private IDisposable? _gridPersistence;
        private OfficeDragDropHandler? _ordersDropHandler;
        private OfficeDragDropHandler? _detailDropHandler;
        private bool _isHooked;
        private bool _isDisposed;
        private bool _suppressSelectionChanged;
        private bool _stagingRowByMouse;
        private bool _confirmingBatch;

        public OrdersWorkspaceView()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            DataContextChanged += OnDataContextChanged;
        }

        public void InitializeServices(
            LocalConfigStore configStore,
            ThumbnailFetchScheduler? thumbScheduler = null,
            WpfThumbnailImageCache? thumbImageCache = null)
        {
            _configStore = configStore;
            _thumbScheduler = thumbScheduler;
            _thumbImageCache = thumbImageCache;
            if (_thumbScheduler is not null && _thumbImageCache is not null)
            {
                DropzoneExplorer.ConfigureThumbnails(_thumbScheduler, _thumbImageCache);
                OrderThumbPreview.Configure(
                    _thumbScheduler,
                    _thumbImageCache,
                    onKeyChanged: () => _vm is not null && _vm.SelectedOrder is not null
                        ? _vm.SelectOrderAsync(_vm.SelectedOrder)
                        : Task.CompletedTask);
            }
            EnsureInitializedOnce();
        }

        public void DisposeResources()
        {
            if (_isDisposed)
            {
                return;
            }
            _isDisposed = true;
            Loaded -= OnLoaded;
            Unloaded -= OnUnloaded;
            DataContextChanged -= OnDataContextChanged;
            Unhook();
            DropzoneExplorer.DisposeResources();
            OrderThumbPreview.DisposeResources();
            DragDrop.SetDropHandler(OfficeOrdersGrid, null);
            DragDrop.SetDropHandler(DetailDrawer, null);
            _ordersDropHandler = null;
            _detailDropHandler = null;
            _filterController?.Dispose();
            _filterController = null;
            _gridPersistence?.Dispose();
            _gridPersistence = null;
        }

        private void EnsureInitializedOnce()
        {
            if (_vm is null || _configStore is null)
            {
                return;
            }
            _gridPersistence ??= DataGridColumnPersistence.Attach(OfficeOrdersGrid, "office.orders", _configStore, canShowSource: () => _vm?.IsManager == true);

            _ordersDropHandler = new OfficeDragDropHandler(
                OfficeDropMode.CreateDraftFromDropzone,
                canReplaceFile: null,
                onDropCreateDrafts: paths => _vm.CreateBatchDraftsFromDropzoneAsync(paths),
                onDropReplaceFile: _ => Task.CompletedTask);
            DragDrop.SetDropHandler(OfficeOrdersGrid, _ordersDropHandler);

            _detailDropHandler = new OfficeDragDropHandler(
                OfficeDropMode.ReplaceFileFromDropzone,
                canReplaceFile: () => _vm.Detail.CanReplaceFile,
                onDropCreateDrafts: _ => Task.CompletedTask,
                onDropReplaceFile: relPath =>
                {
                    var dlg = new ReplaceFileDialog(_vm.DropzoneFiles, _vm.Detail.RequiresReasonForLifecycle, relPath)
                    {
                        Owner = Window.GetWindow(this),
                    };
                    if (dlg.ShowDialog() == true)
                    {
                        return _vm.ReplaceFileAsync(dlg.SelectedDropzoneRelPath, dlg.SelectedReasonCode, dlg.EnteredReasonText);
                    }
                    return Task.CompletedTask;
                });
            DragDrop.SetDropHandler(DetailDrawer, _detailDropHandler);
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => Hook();
        private void OnUnloaded(object sender, RoutedEventArgs e) => Unhook();

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            Unhook();
            _filterController?.Dispose();
            _filterController = null;
            _vm = DataContext as OfficeShellViewModel;
            EnsureInitializedOnce();
            if (IsLoaded)
            {
                Hook();
            }
        }

        private void Hook()
        {
            if (_isHooked || _isDisposed)
            {
                return;
            }
            _vm ??= DataContext as OfficeShellViewModel;
            if (_vm is null)
            {
                return;
            }

            EnsureInitializedOnce();
            _isHooked = true;
            NewOrderRowPresenter.DataContext = _vm.NewOrderRow;
            _vm.PropertyChanged += OnVmPropertyChanged;
            _vm.Detail.PropertyChanged += OnDetailPropertyChanged;
            ApplyPanelVisibility();
            ApplyTablePresentation();
            SyncFrozenCountPills();
            UpdateBatchActionSummary();
            RefreshOrderThumbnail();

            _filterController ??= new TableFilterController<OrderRowItem>(
                OfficeOrdersGrid,
                _vm.OrdersFilterEngine,
                DesktopLocalizationProvider.Instance,
                OpenNewOrderRow);
            _filterController.ViewFiltered += OnViewFiltered;
            _filterController.RefreshView();

            OrdersFilterStrip.ChipRemoveRequested += OnStripChipRemoveRequested;
            OrdersFilterStrip.ClearAllRequested += OnStripClearAllRequested;
            OrdersFilterStrip.LoadMoreRequested += OnStripLoadMoreRequested;
            OrdersFilterStrip.RevealAlertsRequested += OnStripRevealAlertsRequested;
            OrdersFilterStrip.RevealCreatedOrderRequested += OnStripRevealCreatedOrderRequested;
            UpdateFilterStrip();
        }

        private void Unhook()
        {
            if (!_isHooked)
            {
                return;
            }
            _isHooked = false;
            NewOrderRowPresenter.DataContext = null;
            if (_vm is not null)
            {
                _vm.PropertyChanged -= OnVmPropertyChanged;
                _vm.Detail.PropertyChanged -= OnDetailPropertyChanged;
            }
            OrderThumbPreview.Clear();
            if (_filterController is not null)
            {
                _filterController.ViewFiltered -= OnViewFiltered;
            }
            OrdersFilterStrip.ChipRemoveRequested -= OnStripChipRemoveRequested;
            OrdersFilterStrip.ClearAllRequested -= OnStripClearAllRequested;
            OrdersFilterStrip.LoadMoreRequested -= OnStripLoadMoreRequested;
            OrdersFilterStrip.RevealAlertsRequested -= OnStripRevealAlertsRequested;
            OrdersFilterStrip.RevealCreatedOrderRequested -= OnStripRevealCreatedOrderRequested;
        }

        private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(OfficeShellViewModel.IsDropzoneOpen) ||
                e.PropertyName == nameof(OfficeShellViewModel.IsDetailOpen))
            {
                ApplyPanelVisibility();
            }
            else if (e.PropertyName == nameof(OfficeShellViewModel.QuickStatusFilter))
            {
                SyncQuickStatusToggles();
                UpdateFilterStrip();
            }
            else if (e.PropertyName == nameof(OfficeShellViewModel.HiddenAlertCount) ||
                     e.PropertyName == nameof(OfficeShellViewModel.HiddenCreatedOrderCode) ||
                     e.PropertyName == nameof(OfficeShellViewModel.HasMoreOrders))
            {
                UpdateFilterStrip();
            }
            else if (e.PropertyName == nameof(OfficeShellViewModel.ShowHorizontalGridLines) ||
                     e.PropertyName == nameof(OfficeShellViewModel.ShowVerticalGridLines) ||
                     e.PropertyName == nameof(OfficeShellViewModel.RowAlternationMode) ||
                     e.PropertyName == nameof(OfficeShellViewModel.FrozenColumnCount))
            {
                ApplyTablePresentation();
                SyncFrozenCountPills();
            }
            else if (e.PropertyName == nameof(OfficeShellViewModel.StagedCount) ||
                     e.PropertyName == nameof(OfficeShellViewModel.HiddenStagedCount) ||
                     e.PropertyName == nameof(OfficeShellViewModel.HasStagedSelections))
            {
                UpdateBatchActionSummary();
            }
        }

        private void ApplyTablePresentation()
        {
            if (_vm is null)
            {
                return;
            }
            int frozenColumns = _vm.FrozenColumnCount > 0 ? _vm.FrozenColumnCount + 1 : 0;
            ColumnLayout.ApplyTablePresentation(
                OfficeOrdersGrid,
                _vm.ShowHorizontalGridLines,
                _vm.ShowVerticalGridLines,
                _vm.RowAlternationMode,
                frozenColumns);
        }

        private void SyncFrozenCountPills()
        {
            if (_vm is null)
            {
                return;
            }
            int count = _vm.FrozenColumnCount;
            FrozenCol0Radio.IsChecked = count == 0;
            FrozenCol1Radio.IsChecked = count == 1;
            FrozenCol2Radio.IsChecked = count == 2;
            FrozenCol3Radio.IsChecked = count == 3;
        }

        private void OnFrozenCountPillClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            if (sender is FrameworkElement fe && int.TryParse(fe.Tag as string, out int count))
            {
                _vm.FrozenColumnCount = count;
                SyncFrozenCountPills();
            }
        }

        private void OnViewFiltered(object? sender, EventArgs e) => UpdateFilterStrip();

        private void UpdateFilterStrip()
        {
            if (_vm is null || _filterController is null)
            {
                return;
            }
            OrdersFilterStrip.UpdateState(
                _vm.OrdersFilterEngine.BuildActiveChips(DesktopLocalizationProvider.Instance),
                _filterController.VisibleRowCount,
                _filterController.TotalRowCount,
                _vm.HasMoreOrders,
                _vm.OrdersFilterEngine.HasActiveFilters,
                _vm.HiddenAlertCount,
                _vm.HiddenCreatedOrderCode);
        }

        private void SyncQuickStatusToggles()
        {
            if (_vm is null)
            {
                return;
            }
            string tag = _vm.QuickStatusFilter;
            OfficeFilterAllToggle.IsChecked = string.IsNullOrEmpty(tag);
            OfficeFilterDraftToggle.IsChecked = string.Equals(tag, "draft", StringComparison.Ordinal);
            OfficeFilterPendingToggle.IsChecked = string.Equals(tag, "pending", StringComparison.Ordinal);
            OfficeFilterAlertToggle.IsChecked = string.Equals(tag, "alert", StringComparison.Ordinal);
            OfficeFilterDoneToggle.IsChecked = string.Equals(tag, "done", StringComparison.Ordinal);
        }

        private void ApplyPanelVisibility()
        {
            if (_vm is null)
            {
                return;
            }
            if (_vm.IsDropzoneOpen)
            {
                DropzoneColumn.Width = new GridLength(_vm.DropzoneWidth);
                DropzoneColumn.MinWidth = 180;
                DropzoneSplitter.Visibility = Visibility.Visible;
                DropzoneDrawer.Visibility = Visibility.Visible;
            }
            else
            {
                DropzoneColumn.MinWidth = 0;
                DropzoneColumn.Width = new GridLength(0);
                DropzoneSplitter.Visibility = Visibility.Collapsed;
                DropzoneDrawer.Visibility = Visibility.Collapsed;
            }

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

        private void OnStripChipRemoveRequested(object? sender, FilterChipSummary chip)
        {
            if (_vm is null)
            {
                return;
            }
            _vm.OrdersFilterEngine.ClearColumnFilter(chip.ColumnKey);
        }

        private void OnStripClearAllRequested(object? sender, EventArgs e)
            => _vm?.ClearAllClientFilters();

        private async void OnStripLoadMoreRequested(object? sender, EventArgs e)
        {
            if (_vm is not null)
            {
                await _vm.LoadOrdersAsync(resetCursor: false);
            }
        }

        private void OnStripRevealAlertsRequested(object? sender, EventArgs e)
        {
            _vm?.RevealHiddenAlerts();
            if (_vm?.SelectedOrder is not null)
            {
                OfficeOrdersGrid.ScrollIntoView(_vm.SelectedOrder);
            }
        }

        private void OnStripRevealCreatedOrderRequested(object? sender, EventArgs e)
        {
            _vm?.RevealCreatedOrder();
            if (_vm?.SelectedOrder is not null)
            {
                OfficeOrdersGrid.ScrollIntoView(_vm.SelectedOrder);
            }
        }

        private void OnOfficeQuickStatusClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            string tag = (sender as FrameworkElement)?.Tag as string ?? string.Empty;
            _vm.QuickStatusFilter = tag;
            SyncQuickStatusToggles();
        }

        private void OnExportClientFilteredXlsxClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            var dlg = new SaveFileDialog
            {
                Filter = "Excel Workbook (*.xlsx)|*.xlsx",
                FileName = "printwork-orders-filtered.xlsx",
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) == true)
            {
                try
                {
                    List<OrderRowItem> visible = OfficeOrdersGrid.Items.OfType<OrderRowItem>().ToList();
                    List<OrderRowItem> selected = OfficeOrdersGrid.SelectedItems.OfType<OrderRowItem>().ToList();
                    _vm.ExportFilteredOrdersToXlsx(dlg.FileName, visible, selected);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(Window.GetWindow(this), ex.Message, DesktopLocalizationProvider.Instance.Get(LocalizationKeys.AppTitle), MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private async void OnExportServerDoneXlsxClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            if (_vm.OrdersFilterEngine.HasActiveFilters)
            {
                MessageBoxResult res = MessageBox.Show(
                    Window.GetWindow(this),
                    loc.Get(LocalizationKeys.ExportServerConfirmWithFilter),
                    loc.Get(LocalizationKeys.ExportServerDoneBtn),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (res != MessageBoxResult.Yes)
                {
                    return;
                }
            }
            var dlg = new SaveFileDialog
            {
                Filter = "Excel Workbook (*.xlsx)|*.xlsx",
                FileName = "printwork-orders-done-server.xlsx",
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) == true)
            {
                await _vm.ExportFilteredXlsxAsync(dlg.FileName);
            }
        }

        private void OnOpenNewRecordClick(object sender, RoutedEventArgs e) => OpenNewOrderRow();

        private void OpenNewOrderRow()
        {
            if (_vm is null)
            {
                return;
            }
            if (ActualWidth > 0 && OfficeOrdersGrid.ActualWidth < 1080)
            {
                _vm.IsDropzoneOpen = false;
                _vm.IsDetailOpen = false;
            }
            _vm.NewOrderRow.Open();
            Dispatcher.BeginInvoke(new Action(() => NewCustomerBox.Focus()));
        }

        private async void OnSubmitNewOrderClick(object sender, RoutedEventArgs e)
            => await SubmitNewOrderAsync();

        private void OnCancelNewOrderClick(object sender, RoutedEventArgs e)
            => _vm?.NewOrderRow.CancelAndCollapse();

        private async void OnNewOrderRowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (QuickAddRowPresenter.IsInsideOpenDatePicker(e.OriginalSource as DependencyObject))
            {
                return;
            }
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                _vm?.NewOrderRow.CancelAndCollapse();
            }
            else if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await SubmitNewOrderAsync();
            }
        }

        private async Task SubmitNewOrderAsync()
        {
            if (_vm is null)
            {
                return;
            }
            OrderDetailResponse? created = await _vm.SubmitInlineNewOrderAsync();
            if (created is not null)
            {
                _vm.IsDetailOpen = true;
                _ = Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Input,
                    new Action(() =>
                    {
                        WidthInputBox.Focus();
                        WidthInputBox.SelectAll();
                    }));
            }
            else if (_vm.NewOrderRow.IsOpen)
            {
                if (_vm.NewOrderRow.InvalidFieldKey == "ReceivedDate")
                {
                    NewReceivedDateBox.Focus();
                }
                else
                {
                    NewCustomerBox.Focus();
                }
            }
        }

        private async void OnServerFilterQueryKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && _vm is not null)
            {
                await _vm.ApplyServerFiltersAsync();
            }
        }

        private async void OnApplyServerFiltersClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null)
            {
                await _vm.ApplyServerFiltersAsync();
            }
        }

        private async void OnClearServerFiltersClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null)
            {
                _vm.ClearFilters();
                await _vm.ApplyServerFiltersAsync();
            }
        }

        private async void OnRefreshPendingUpdatesClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null)
            {
                await _vm.RefreshPendingUpdatesAsync();
            }
        }

        private async void OnOrderSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSelectionChanged || _stagingRowByMouse || _vm is null)
            {
                return;
            }
            if (OfficeOrdersGrid.SelectedItem is null &&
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
                await _vm.SelectOrderAsync(OfficeOrdersGrid.SelectedItem as OrderRowItem);
            }
            finally
            {
                _suppressSelectionChanged = false;
            }
        }

        private void OnCloseDropzoneClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null)
            {
                _vm.IsDropzoneOpen = false;
            }
        }

        private void OnOpenHistoryDrawerClick(object sender, RoutedEventArgs e) => HistoryDrawer.IsOpen = true;
        private void OnCloseHistoryDrawerClick(object sender, RoutedEventArgs e) => HistoryDrawer.IsOpen = false;

        private void OnMoreActionsClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && MoreActionsButton.ContextMenu is not null)
            {
                MoreActionsButton.ContextMenu.PlacementTarget = MoreActionsButton;
                MoreActionsButton.ContextMenu.DataContext = _vm.Detail;
                MoreActionsButton.ContextMenu.IsOpen = true;
            }
        }

        private void OnDropzoneSplitterDragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (_vm is not null && _vm.IsDropzoneOpen && DropzoneColumn.ActualWidth >= 180)
            {
                double maxAllowed = ActualWidth > 0 ? Math.Min(420, Math.Max(180, ActualWidth * 0.40)) : 420;
                double clamped = Math.Max(180, Math.Min(maxAllowed, DropzoneColumn.ActualWidth));
                DropzoneColumn.Width = new GridLength(clamped);
                _vm.DropzoneWidth = clamped;
                _vm.PersistUiPreferences();
            }
        }

        private void OnDropzoneSplitterDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (_vm is not null && _vm.IsDropzoneOpen)
            {
                const double defaultWidth = 260;
                DropzoneColumn.Width = new GridLength(defaultWidth);
                _vm.DropzoneWidth = defaultWidth;
                _vm.PersistUiPreferences();
                e.Handled = true;
            }
        }

        private void OnDetailSplitterDragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (_vm is not null && _vm.IsDetailOpen && DetailColumn.ActualWidth >= 260)
            {
                double maxAllowed = ActualWidth > 0 ? Math.Min(560, Math.Max(260, ActualWidth * 0.45)) : 560;
                double clamped = Math.Max(260, Math.Min(maxAllowed, DetailColumn.ActualWidth));
                DetailColumn.Width = new GridLength(clamped);
                _vm.DetailWidth = clamped;
                _vm.PersistUiPreferences();
            }
        }

        private void OnDetailSplitterDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (_vm is not null && _vm.IsDetailOpen)
            {
                const double defaultWidth = 355;
                DetailColumn.Width = new GridLength(defaultWidth);
                _vm.DetailWidth = defaultWidth;
                _vm.PersistUiPreferences();
                e.Handled = true;
            }
        }

        private void OnDropzoneDragOver(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effects = DragDropEffects.Copy;
                DropzoneDropTarget.BorderThickness = new Thickness(2);
            }
            else
            {
                e.Effects = DragDropEffects.None;
            }
            e.Handled = true;
        }

        private void OnDropzoneDragLeave(object sender, DragEventArgs e)
            => DropzoneDropTarget.BorderThickness = new Thickness(1);

        private async void OnDropzoneDrop(object sender, DragEventArgs e)
        {
            DropzoneDropTarget.BorderThickness = new Thickness(1);
            if (_vm is not null && e.Data.GetDataPresent(DataFormats.FileDrop) &&
                e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                await _vm.StageDropzoneLocalPathsAsync(files, isDirectoryCheck: Directory.Exists);
            }
        }

        private void OnOfficeColumnsClick(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement anchor)
            {
                DataGridColumnPersistence.OpenColumnPicker(OfficeOrdersGrid, anchor);
            }
        }

        private async void OnDropzoneBrowseClick(object sender, MouseButtonEventArgs e)
        {
            if (_vm is null || _configStore is null)
            {
                return;
            }
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            string dropzoneRoot = _configStore.LoadConfig().OfficeDropzoneUncRoot;
            string? initialDir = null;
            if (!string.IsNullOrWhiteSpace(dropzoneRoot))
            {
                Task<bool> probeTask = Task.Run(() => Directory.Exists(dropzoneRoot));
                Task completed = await Task.WhenAny(probeTask, Task.Delay(400));
                if (completed == probeTask && await probeTask)
                {
                    initialDir = dropzoneRoot;
                }
            }

            var dlg = new OpenFileDialog
            {
                Multiselect = true,
                CheckFileExists = true,
                DereferenceLinks = true,
                Filter = loc.Get(LocalizationKeys.DropzoneBrowseFilter),
            };
            if (!string.IsNullOrEmpty(initialDir))
            {
                dlg.InitialDirectory = initialDir;
            }
            if (dlg.ShowDialog(Window.GetWindow(this)) == true && dlg.FileNames.Length > 0)
            {
                await _vm.StageDropzoneLocalPathsAsync(dlg.FileNames, isDirectoryCheck: Directory.Exists);
            }
        }

        private async void OnCreateBatchDraftClick(object sender, RoutedEventArgs e)
            => await DropzoneExplorer.ExecuteCreateDraftsFromSelectionAsync();

        private async void OnRemoveDropzoneClick(object sender, RoutedEventArgs e)
            => await DropzoneExplorer.ExecuteRemoveFromSelectionAsync();

        private void OnDetailPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(OrderDetailViewModel.OrderId) ||
                e.PropertyName == nameof(OrderDetailViewModel.ThumbKey) ||
                e.PropertyName == nameof(OrderDetailViewModel.CurrentFilePathDisplay) ||
                e.PropertyName == nameof(OrderDetailViewModel.CanOpenAnyFile))
            {
                RefreshOrderThumbnail();
            }
        }

        private void RefreshOrderThumbnail()
        {
            if (_vm is null)
            {
                OrderThumbPreview.Clear();
                return;
            }
            OrderThumbPreview.LoadOrderThumbnail(
                _vm.Detail.OrderId,
                _vm.Detail.ThumbKey,
                _vm.Detail.CurrentFileVersion,
                _vm.Detail.CurrentFilePathDisplay,
                _vm.Detail.CanOpenAnyFile);
        }

        private void OnOpenOrderFileClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null || _configStore is null)
            {
                return;
            }
            ClientConfig cfg = _configStore.LoadConfig();
            string? uncPath = !string.IsNullOrWhiteSpace(_vm.Detail.FileRelPath)
                ? LocalSmbProbe.BuildUncPathUnderRoot(cfg.WorkshopUncRoot, _vm.Detail.FileRelPath)
                : LocalSmbProbe.BuildUncPathUnderRoot(cfg.OfficeDropzoneUncRoot, _vm.Detail.DropzoneRelPath);

            if (string.IsNullOrWhiteSpace(uncPath))
            {
                return;
            }

            try
            {
                using var _ = Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{uncPath}\"",
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                _configStore.LogWarning($"Failed to open Explorer for order file: {ex.Message}");
            }
        }

        private bool PromptReasonIfNeeded(bool required, string defaultCode, out string? reasonCode, out string? reasonText)
        {
            reasonCode = null;
            reasonText = null;
            if (!required)
            {
                return true;
            }
            var dlg = new ReasonDialog(defaultCode) { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() != true)
            {
                return false;
            }
            reasonCode = dlg.SelectedReasonCode;
            reasonText = dlg.EnteredReasonText;
            return true;
        }

        private async void OnSaveOrderClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && PromptReasonIfNeeded(_vm.Detail.RequiresReasonForPatch, "data_entry_correction", out string? rc, out string? rt))
            {
                await _vm.SaveSelectedOrderPatchAsync(rc, rt);
            }
        }

        private async void OnPublishOrderClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null)
            {
                await _vm.PublishSelectedOrderAsync();
            }
        }

        private async void OnDuplicateOrderClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null)
            {
                await _vm.DuplicateSelectedOrderAsync();
            }
        }

        private async void OnReplaceFileClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            var dlg = new ReplaceFileDialog(_vm.DropzoneFiles, _vm.Detail.RequiresReasonForLifecycle) { Owner = Window.GetWindow(this) };
            if (dlg.ShowDialog() == true)
            {
                await _vm.ReplaceFileAsync(dlg.SelectedDropzoneRelPath, dlg.SelectedReasonCode, dlg.EnteredReasonText);
            }
        }

        private async void OnChangePrinterClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            var dlg = new ChangePrinterDialog(_vm.Printers, _vm.Detail.CurrentDetail?.Order.PrinterId, _vm.Detail.RequiresReasonForLifecycle)
            {
                Owner = Window.GetWindow(this),
            };
            if (dlg.ShowDialog() == true)
            {
                await _vm.ChangePrinterAsync(dlg.SelectedPrinterId, dlg.SelectedReasonCode, dlg.EnteredReasonText);
            }
        }

        private async void OnCompleteOnBehalfClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && PromptReasonIfNeeded(_vm.Detail.RequiresReasonForComplete, "late_completion_cover", out string? rc, out string? rt))
            {
                await _vm.CompleteSelectedOrderAsync(rc, rt);
            }
        }

        private async void OnReopenOrderClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && PromptReasonIfNeeded(_vm.Detail.RequiresReasonForLifecycle, "print_defect_reprint", out string? rc, out string? rt))
            {
                await _vm.ReopenSelectedOrderAsync(rc, rt);
            }
        }

        private async void OnCancelOrderClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            bool require = _vm.Detail.IsPublished && _vm.Detail.RequiresReasonForLifecycle;
            if (PromptReasonIfNeeded(require, "customer_cancelled", out string? rc, out string? rt))
            {
                await _vm.CancelSelectedOrderAsync(rc, rt);
            }
        }

        private async void OnSoftDeleteOrderClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && PromptReasonIfNeeded(_vm.Detail.RequiresReasonForLifecycle, "duplicate_order", out string? rc, out string? rt))
            {
                await _vm.SoftDeleteSelectedOrderAsync(rc, rt);
            }
        }

        private async void OnDeleteDraftOrderClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null || !_vm.Detail.CanDeleteDraft)
            {
                return;
            }
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            MessageBoxResult res = MessageBox.Show(
                Window.GetWindow(this),
                loc.Format(LocalizationKeys.ConfirmDeleteDraft, _vm.Detail.OrderCode),
                loc.Get(LocalizationKeys.BtnDeleteDraft),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (res == MessageBoxResult.Yes)
            {
                await _vm.DeleteSelectedDraftOrderAsync();
            }
        }

        private void UpdateBatchActionSummary()
        {
            if (_vm is null)
            {
                return;
            }
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            string text = loc.Format(LocalizationKeys.BatchSelectedCountFormat, _vm.StagedCount);
            if (_vm.HiddenStagedCount > 0)
            {
                text += " · " + loc.Format(LocalizationKeys.BatchHiddenCountFormat, _vm.HiddenStagedCount);
            }
            OfficeStagedSummaryText.Text = text;
        }

        private void OnOfficeSelectAllClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            if (sender is CheckBox cb && cb.IsChecked == true)
            {
                _vm.StageAllVisibleOrders();
            }
            else
            {
                _vm.ClearStagedSelections();
            }
        }

        private void OnOfficeRowStageMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            // DataGridCell handles mouse-down even after its child marks it handled.
            object? selected = OfficeOrdersGrid.SelectedItem;
            _stagingRowByMouse = true;
            e.Handled = true;
            OnOfficeRowStageClick(sender, e);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, new Action(() =>
            {
                OfficeOrdersGrid.SelectedItem = selected;
                _stagingRowByMouse = false;
            }));
        }

        private void OnOfficeRowStageClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && (sender as FrameworkElement)?.DataContext is OrderRowItem row)
            {
                _vm.ToggleStageOrder(row);
            }
        }

        private void OnBatchClearSelectionClick(object sender, RoutedEventArgs e)
        {
            _vm?.ClearStagedSelections();
        }

        private void OnAcknowledgeUncertainDupClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && (sender as FrameworkElement)?.Tag is string batchOpId)
            {
                _vm.AcknowledgeUncertainDuplicateBatch(batchOpId);
            }
        }

        private void OnOpenButtonContextMenuClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.ContextMenu is ContextMenu cm)
            {
                cm.PlacementTarget = btn;
                cm.Placement = PlacementMode.Bottom;
                cm.IsOpen = true;
            }
        }

        private async Task<BatchConfirmResult?> ShowBatchDialogAsync(BatchDialogMode mode, string titleKey)
        {
            if (_vm is not OfficeShellViewModel vm || !vm.HasStagedSelections || _confirmingBatch)
            {
                return null;
            }
            _confirmingBatch = true;
            try
            {
                List<OrderRowItem> stagedRows = vm.GetStagedOrderRows();
                IReadOnlyCollection<StagedOrderSnapshot> baseline = vm.StagedSnapshots;
                int candidateCount = vm.StagedCount;
                ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                List<RecentPerformerEntry> recents = _configStore?.LoadUiPreferences().RecentPerformers ?? new List<RecentPerformerEntry>();
                while (true)
                {
                    if (mode == BatchDialogMode.Complete)
                    {
                        stagedRows.RemoveAll(row => row.PathSourceType == "manual" &&
                            string.IsNullOrWhiteSpace(row.Source.FileGeneration));
                    }
                    var dlg = new BatchConfirmDialog(
                        mode,
                        loc.Get(titleKey),
                        stagedRows,
                        BatchRequiresReason(vm, mode, stagedRows),
                        vm.Printers,
                        vm.Materials,
                        vm.PostProcesses,
                        recents,
                        baseline,
                        row => !vm.Orders.Contains(row) || !vm.OrdersFilterEngine.Matches(row),
                        unavailableCount: candidateCount - stagedRows.Count)
                    {
                        Owner = Window.GetWindow(this),
                    };
                    if (dlg.ShowDialog() != true || dlg.Result is not BatchConfirmResult result)
                    {
                        return null;
                    }

                    baseline = result.ConfirmedSnapshots;
                    List<OrderRowItem>? fresh = await vm.RefreshConfirmedBatchRowsAsync(result.ConfirmedSnapshots);
                    if (fresh is null || !IsLoaded || !ReferenceEquals(_vm, vm))
                    {
                        return null;
                    }
                    var confirmed = result.ConfirmedSnapshots.ToDictionary(snapshot => snapshot.OrderId);
                    if (fresh.Count == confirmed.Count && fresh.All(row =>
                        confirmed.TryGetValue(row.Id, out StagedOrderSnapshot snapshot) &&
                        snapshot.CheckedRevision == row.Revision && snapshot.CheckedFileVersion == row.FileVersion &&
                        snapshot.CheckedManualGeneration == row.Source.FileGeneration))
                    {
                        return result;
                    }
                    candidateCount = confirmed.Count;
                    stagedRows = fresh;
                }
            }
            finally
            {
                _confirmingBatch = false;
            }
        }

        private static bool BatchRequiresReason(
            OfficeShellViewModel vm, BatchDialogMode mode, IReadOnlyCollection<OrderRowItem> rows)
        {
            if (vm.Admin.IsManager)
            {
                return false;
            }
            return mode switch
            {
                BatchDialogMode.Complete or BatchDialogMode.Reopen or BatchDialogMode.SoftDelete => true,
                BatchDialogMode.AssignPerformer or BatchDialogMode.ChangePrinter or BatchDialogMode.EditCustomer or
                BatchDialogMode.EditReceivedDate or BatchDialogMode.EditMaterialPostProcess or BatchDialogMode.EditNotes or
                BatchDialogMode.Cancel => rows.Any(row => !row.IsDraft),
                _ => false,
            };
        }

        private void ShowBatchReport(BatchActionReport report, string titleKey)
        {
            if (report.Succeeded.Count == 0 && report.Failed.Count == 0 && report.UnprocessedIds.Count == 0)
            {
                return;
            }
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            string msg = loc.Format(LocalizationKeys.MsgBatchSummaryFormat, report.Succeeded.Count, report.Failed.Count);
            if (report.Failed.Count > 0)
            {
                IEnumerable<string> sample = report.Failed.Take(5).Select(f => $"#{f.Id}: {f.Message ?? f.Code}");
                msg += Environment.NewLine + string.Join(Environment.NewLine, sample);
            }
            if (report.UnprocessedIds.Count > 0)
            {
                msg += Environment.NewLine + loc.Format(LocalizationKeys.MsgBatchUnprocessedFormat, report.UnprocessedIds.Count);
            }
            MessageBox.Show(
                Window.GetWindow(this),
                msg,
                loc.Get(titleKey),
                MessageBoxButton.OK,
                report.Failed.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }

        private async void OnBatchPublishClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            BatchConfirmResult? res = await ShowBatchDialogAsync(BatchDialogMode.Publish, LocalizationKeys.BatchPublish);
            if (res is not null)
            {
                BatchActionReport report = await _vm.BatchPublishStagedOrdersAsync(res.ConfirmedSnapshots);
                ShowBatchReport(report, LocalizationKeys.BatchPublish);
            }
        }

        private async void OnBatchAssignPerformerClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            BatchConfirmResult? res = await ShowBatchDialogAsync(BatchDialogMode.AssignPerformer, LocalizationKeys.BatchAssignPerformer);
            if (res is not null)
            {
                var req = new BatchPatchFieldsRequest
                {
                    PerformerUsername = res.PerformerUsername,
                    PerformerDisplayName = res.PerformerDisplayName,
                    ReasonCode = res.ReasonCode,
                    ReasonText = res.ReasonText,
                };
                BatchActionReport report = await _vm.BatchPatchFieldsStagedOrdersAsync(req, res.ConfirmedSnapshots);
                if (report.Succeeded.Count > 0 && res.PerformerUsername is string username)
                {
                    _configStore?.AddRecentPerformer(username, res.PerformerDisplayName ?? username);
                }
                ShowBatchReport(report, LocalizationKeys.BatchAssignPerformer);
            }
        }

        private async void OnBatchFillDraftsClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            BatchConfirmResult? res = await ShowBatchDialogAsync(BatchDialogMode.FillDrafts, LocalizationKeys.BatchFillDrafts);
            if (res is not null)
            {
                var req = new BatchPatchFieldsRequest
                {
                    DraftOnly = true,
                    CustomerName = res.CustomerName,
                    PerformerUsername = res.PerformerUsername,
                    PerformerDisplayName = res.PerformerDisplayName,
                    ReceivedDate = res.ReceivedDate,
                    PrinterId = res.PrinterId,
                    MaterialId = res.MaterialId,
                    PostProcessIds = res.PostProcessIds,
                    PostProcessMode = res.PostProcessMode,
                    Notes = res.Notes,
                    NotesMode = res.NotesMode,
                };
                BatchActionReport report = await _vm.BatchPatchFieldsStagedOrdersAsync(req, res.ConfirmedSnapshots);
                if (report.Succeeded.Count > 0 && res.PerformerUsername is string username)
                {
                    _configStore?.AddRecentPerformer(username, res.PerformerDisplayName ?? username);
                }
                ShowBatchReport(report, LocalizationKeys.BatchFillDrafts);
            }
        }

        private async void OnBatchChangePrinterClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            BatchConfirmResult? res = await ShowBatchDialogAsync(BatchDialogMode.ChangePrinter, LocalizationKeys.BatchChangePrinter);
            if (res is not null && res.PrinterId is long printerId)
            {
                BatchActionReport report = await _vm.BatchChangePrinterStagedOrdersAsync(printerId, res.ConfirmedSnapshots, res.ReasonCode, res.ReasonText);
                ShowBatchReport(report, LocalizationKeys.BatchChangePrinter);
            }
        }

        private async void OnBatchEditCustomerClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            BatchConfirmResult? res = await ShowBatchDialogAsync(BatchDialogMode.EditCustomer, LocalizationKeys.BatchEditCustomer);
            if (res is not null)
            {
                var req = new BatchPatchFieldsRequest
                {
                    CustomerName = res.CustomerName,
                    ReasonCode = res.ReasonCode,
                    ReasonText = res.ReasonText,
                };
                BatchActionReport report = await _vm.BatchPatchFieldsStagedOrdersAsync(req, res.ConfirmedSnapshots);
                ShowBatchReport(report, LocalizationKeys.BatchEditCustomer);
            }
        }

        private async void OnBatchEditReceivedDateClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            BatchConfirmResult? res = await ShowBatchDialogAsync(BatchDialogMode.EditReceivedDate, LocalizationKeys.BatchEditReceivedDate);
            if (res is not null)
            {
                var req = new BatchPatchFieldsRequest
                {
                    ReceivedDate = res.ReceivedDate,
                    ReasonCode = res.ReasonCode,
                    ReasonText = res.ReasonText,
                };
                BatchActionReport report = await _vm.BatchPatchFieldsStagedOrdersAsync(req, res.ConfirmedSnapshots);
                ShowBatchReport(report, LocalizationKeys.BatchEditReceivedDate);
            }
        }

        private async void OnBatchEditMaterialPostProcessClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            BatchConfirmResult? res = await ShowBatchDialogAsync(BatchDialogMode.EditMaterialPostProcess, LocalizationKeys.BatchEditMaterialPostProcess);
            if (res is not null)
            {
                var req = new BatchPatchFieldsRequest
                {
                    MaterialId = res.MaterialId,
                    PostProcessIds = res.PostProcessIds,
                    PostProcessMode = res.PostProcessMode,
                    ReasonCode = res.ReasonCode,
                    ReasonText = res.ReasonText,
                };
                BatchActionReport report = await _vm.BatchPatchFieldsStagedOrdersAsync(req, res.ConfirmedSnapshots);
                ShowBatchReport(report, LocalizationKeys.BatchEditMaterialPostProcess);
            }
        }

        private async void OnBatchEditNotesClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            BatchConfirmResult? res = await ShowBatchDialogAsync(BatchDialogMode.EditNotes, LocalizationKeys.BatchEditNotes);
            if (res is not null)
            {
                var req = new BatchPatchFieldsRequest
                {
                    Notes = res.Notes,
                    NotesMode = res.NotesMode,
                    ReasonCode = res.ReasonCode,
                    ReasonText = res.ReasonText,
                };
                BatchActionReport report = await _vm.BatchPatchFieldsStagedOrdersAsync(req, res.ConfirmedSnapshots);
                ShowBatchReport(report, LocalizationKeys.BatchEditNotes);
            }
        }

        private async void OnBatchDuplicateClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            BatchConfirmResult? res = await ShowBatchDialogAsync(BatchDialogMode.Duplicate, LocalizationKeys.BatchDuplicate);
            if (res is not null)
            {
                BatchActionReport report = await _vm.BatchDuplicateStagedOrdersAsync(res.ReceivedDate, res.ConfirmedSnapshots);
                ShowBatchReport(report, LocalizationKeys.BatchDuplicate);
            }
        }

        private void OnBatchExportXlsxClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null || !_vm.HasStagedSelections)
            {
                return;
            }
            var dlg = new SaveFileDialog
            {
                Filter = "Excel Workbook (*.xlsx)|*.xlsx",
                FileName = "printwork-orders-selected.xlsx",
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) == true)
            {
                try
                {
                    _vm.ExportSelectedOrdersToXlsx(dlg.FileName);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(Window.GetWindow(this), ex.Message, DesktopLocalizationProvider.Instance.Get(LocalizationKeys.AppTitle), MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private void OnBatchCopySmbPathsClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null || !_vm.HasStagedSelections)
            {
                return;
            }
            (List<string> paths, int skipped) = _vm.BuildSelectedSmbPaths();
            if (paths.Count > 0)
            {
                Clipboard.SetText(string.Join(Environment.NewLine, paths));
            }
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            string msg = loc.Format(LocalizationKeys.MsgBatchSmbCopiedFormat, paths.Count);
            if (skipped > 0)
            {
                msg += Environment.NewLine + loc.Format(LocalizationKeys.MsgBatchSmbSkippedFormat, skipped);
            }
            MessageBox.Show(Window.GetWindow(this), msg, loc.Get(LocalizationKeys.BatchCopySmb), MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private async void OnBatchCompleteClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            BatchConfirmResult? res = await ShowBatchDialogAsync(BatchDialogMode.Complete, LocalizationKeys.BatchComplete);
            if (res is not null)
            {
                BatchActionReport report = await _vm.BatchCompleteStagedOrdersAsync(res.ConfirmedSnapshots, res.ReasonCode, res.ReasonText);
                ShowBatchReport(report, LocalizationKeys.BatchComplete);
            }
        }

        private async void OnBatchReopenClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            BatchConfirmResult? res = await ShowBatchDialogAsync(BatchDialogMode.Reopen, LocalizationKeys.BatchReopen);
            if (res is not null)
            {
                BatchActionReport report = await _vm.BatchReopenStagedOrdersAsync(res.ConfirmedSnapshots, res.ReasonCode, res.ReasonText);
                ShowBatchReport(report, LocalizationKeys.BatchReopen);
            }
        }

        private async void OnBatchCancelClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            BatchConfirmResult? res = await ShowBatchDialogAsync(BatchDialogMode.Cancel, LocalizationKeys.BatchCancel);
            if (res is not null)
            {
                BatchActionReport report = await _vm.BatchCancelStagedOrdersAsync(res.ConfirmedSnapshots, res.ReasonCode, res.ReasonText);
                ShowBatchReport(report, LocalizationKeys.BatchCancel);
            }
        }

        private async void OnBatchDeleteDraftsClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            BatchConfirmResult? res = await ShowBatchDialogAsync(BatchDialogMode.DeleteDrafts, LocalizationKeys.BatchDeleteDrafts);
            if (res is not null)
            {
                BatchActionReport report = await _vm.BatchDeleteDraftStagedOrdersAsync(res.ConfirmedSnapshots);
                ShowBatchReport(report, LocalizationKeys.BatchDeleteDrafts);
            }
        }

        private async void OnBatchSoftDeleteClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            BatchConfirmResult? res = await ShowBatchDialogAsync(BatchDialogMode.SoftDelete, LocalizationKeys.BatchSoftDelete);
            if (res is not null)
            {
                BatchActionReport report = await _vm.BatchSoftDeleteStagedOrdersAsync(res.ConfirmedSnapshots, res.ReasonCode, res.ReasonText);
                ShowBatchReport(report, LocalizationKeys.BatchSoftDelete);
            }
        }
    }
}

