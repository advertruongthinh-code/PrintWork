using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Controls;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Views.Admin
{
    public partial class AdminCrossStatsView : UserControl
    {
        private CrossStatsViewModel? _vm;
        private TableFilterController<CrossStatsRowItem>? _filterController;
        private IDisposable? _columnPersistence;
        private bool _isHooked;
        private bool _isDisposed;

        public AdminCrossStatsView()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            DataContextChanged += OnDataContextChanged;
        }

        public void InitializePersistence(LocalConfigStore configStore)
        {
            _columnPersistence ??= DataGridColumnPersistence.Attach(CrossStatsGrid, "admin.crossstats", configStore);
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
            _vm?.CancelBackgroundWork();
            _filterController?.Dispose();
            _filterController = null;
            _columnPersistence?.Dispose();
            _columnPersistence = null;
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => Hook();

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _vm?.CancelBackgroundWork();
            Unhook();
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            Unhook();
            _filterController?.Dispose();
            _filterController = null;
            _vm = DataContext as CrossStatsViewModel;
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
            _vm ??= DataContext as CrossStatsViewModel;
            if (_vm is null)
            {
                return;
            }

            _isHooked = true;
            _filterController ??= new TableFilterController<CrossStatsRowItem>(
                CrossStatsGrid,
                _vm.FilterEngine,
                DesktopLocalizationProvider.Instance);
            _filterController.ViewFiltered += OnViewFiltered;
            _filterController.RefreshView();

            FilterStrip.ChipRemoveRequested += OnStripChipRemoveRequested;
            FilterStrip.ClearAllRequested += OnStripClearAllRequested;
        }

        private void Unhook()
        {
            if (!_isHooked)
            {
                return;
            }
            _isHooked = false;
            if (_filterController is not null)
            {
                _filterController.ViewFiltered -= OnViewFiltered;
            }
            FilterStrip.ChipRemoveRequested -= OnStripChipRemoveRequested;
            FilterStrip.ClearAllRequested -= OnStripClearAllRequested;
        }

        private void OnViewFiltered(object? sender, EventArgs e)
        {
            if (_vm is null || _filterController is null)
            {
                return;
            }
            FilterStrip.UpdateState(
                _vm.FilterEngine.BuildActiveChips(DesktopLocalizationProvider.Instance),
                _filterController.VisibleRowCount,
                _filterController.TotalRowCount,
                hasMoreOrders: _vm.CanLoadMore,
                _vm.FilterEngine.HasActiveFilters,
                hiddenAlertCount: 0,
                hiddenCreatedOrderCode: null);
        }

        private void OnStripChipRemoveRequested(object? sender, FilterChipSummary chip)
        {
            if (_vm is null)
            {
                return;
            }
            if (chip.IsAdvancedOrGroup)
            {
                _vm.FilterEngine.RemoveAdvancedOrGroup(chip.OrGroupIndex);
            }
            else
            {
                _vm.FilterEngine.ClearColumnFilter(chip.ColumnKey);
            }
        }

        private void OnStripClearAllRequested(object? sender, EventArgs e)
        {
            SearchBox.Text = string.Empty;
            _vm?.FilterEngine.ClearAllClientFilters();
        }

        private async void OnLoadStatsClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null)
            {
                await _vm.LoadStage1Async();
            }
        }

        private async void OnMonthBoxKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && _vm is not null)
            {
                await _vm.LoadStage1Async();
            }
        }

        private async void OnAnalyzePostProcessClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null)
            {
                await _vm.AnalyzePostProcessesAsync();
            }
        }

        private async void OnLoadMoreClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null)
            {
                await _vm.LoadMoreStage1Async();
            }
        }

        private void OnCancelStage2Click(object sender, RoutedEventArgs e)
            => _vm?.CancelBackgroundWork();

        private async void OnRetryFailedClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null)
            {
                await _vm.RetryFailedOrdersAsync();
            }
        }

        private void OnSortDirectionClick(object sender, RoutedEventArgs e)
        {
            string tag = (sender as FrameworkElement)?.Tag as string ?? "Top";
            bool isTop = string.Equals(tag, "Top", StringComparison.Ordinal);
            ModeTopBtn.IsChecked = isTop;
            ModeBottomBtn.IsChecked = !isTop;
            if (_vm is not null)
            {
                _vm.SortDirection = isTop ? CrossStatsSortDirection.Top : CrossStatsSortDirection.Bottom;
            }
        }

        private void OnRankMetricClick(object sender, RoutedEventArgs e)
        {
            string tag = (sender as FrameworkElement)?.Tag as string ?? "Orders";
            bool isOrders = string.Equals(tag, "Orders", StringComparison.Ordinal);
            MetricOrdersBtn.IsChecked = isOrders;
            MetricAreaBtn.IsChecked = !isOrders;
            if (_vm is not null)
            {
                _vm.RankMetric = isOrders ? CrossStatsRankMetric.Orders : CrossStatsRankMetric.AreaM2;
            }
        }

        private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
        {
            if (_vm is not null)
            {
                _vm.FilterEngine.QuickSearchText = SearchBox.Text;
            }
        }

        private void OnAdvancedFilterClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            List<AdvancedFilterColumnMeta> cols = _vm.FilterEngine.Descriptors
                .Where(d => d.IsFilterable)
                .Select(d => new AdvancedFilterColumnMeta(d.ColumnKey, loc.Get(d.HeaderKey), d.DataType))
                .ToList();
            var dlg = new AdvancedFilterDialog(cols, _vm.FilterEngine.AdvancedOrGroups, loc)
            {
                Owner = Window.GetWindow(this),
            };
            if (dlg.ShowDialog() == true)
            {
                _vm.FilterEngine.SetAdvancedOrGroups(dlg.ResultGroups);
            }
        }

        private void OnExportXlsxClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            var dlg = new SaveFileDialog
            {
                Filter = "Excel Workbook (*.xlsx)|*.xlsx",
                FileName = $"printwork-cross-stats-{_vm.SelectedYearMonth}.xlsx",
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) == true)
            {
                try
                {
                    List<CrossStatsRowItem> visible = CrossStatsGrid.Items.OfType<CrossStatsRowItem>().ToList();
                    string exportedBy = (Window.GetWindow(this)?.DataContext as OfficeShellViewModel)?.CurrentActor.DisplayName ?? string.Empty;
                    FilteredExportDocument doc = _vm.BuildExportDocument(exportedBy, visible);
                    ClientXlsxExporter.Export(doc, dlg.FileName);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(Window.GetWindow(this), ex.Message, DesktopLocalizationProvider.Instance.Get(LocalizationKeys.AppTitle), MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }
    }
}
