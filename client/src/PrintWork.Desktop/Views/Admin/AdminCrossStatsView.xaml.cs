using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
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
        private readonly HashSet<long> _selectedIds = new();
        private CrossStatsViewModel? _vm;
        private TableFilterController<OrderRowItem>? _filterController;
        private IDisposable? _columnPersistence;
        private bool _restoringSelection;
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
            _columnPersistence ??= DataGridColumnPersistence.Attach(CrossStatsGrid, "admin.order-statistics", configStore);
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
            Detach();
            _columnPersistence?.Dispose();
            _columnPersistence = null;
        }

        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            Attach();
            if (_vm is CrossStatsViewModel vm && !vm.CanExport && !vm.IsLoading)
            {
                await vm.LoadAsync();
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs e) => Detach();

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            Detach();
            _selectedIds.Clear();
            if (IsLoaded)
            {
                Attach();
            }
        }

        private void Attach()
        {
            if (_filterController is not null || _isDisposed || DataContext is not CrossStatsViewModel vm)
            {
                return;
            }
            _vm = vm;
            _filterController = new TableFilterController<OrderRowItem>(
                CrossStatsGrid, vm.FilterEngine, DesktopLocalizationProvider.Instance);
            _filterController.ViewFiltered += OnViewFiltered;
            FilterStrip.ChipRemoveRequested += OnStripChipRemoveRequested;
            FilterStrip.ClearAllRequested += OnStripClearAllRequested;
            _filterController.RefreshView();
        }

        private void Detach()
        {
            _vm?.CancelBackgroundWork();
            if (_filterController is not null)
            {
                _filterController.ViewFiltered -= OnViewFiltered;
                _filterController.Dispose();
                _filterController = null;
            }
            FilterStrip.ChipRemoveRequested -= OnStripChipRemoveRequested;
            FilterStrip.ClearAllRequested -= OnStripClearAllRequested;
            _vm = null;
        }

        private void OnViewFiltered(object? sender, EventArgs e)
        {
            if (_vm is not CrossStatsViewModel vm || _filterController is null)
            {
                return;
            }
            FilterStrip.UpdateState(vm.FilterEngine.BuildActiveChips(DesktopLocalizationProvider.Instance),
                _filterController.VisibleRowCount, _filterController.TotalRowCount, false,
                vm.FilterEngine.HasActiveFilters, hiddenAlertCount: 0, hiddenCreatedOrderCode: null);
            if (_selectedIds.Count != 0)
            {
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(RestoreVisibleSelection));
            }
        }

        private void RestoreVisibleSelection()
        {
            if (_vm is null || _selectedIds.Count == 0)
            {
                return;
            }
            _restoringSelection = true;
            try
            {
                var shown = new HashSet<long>(CrossStatsGrid.SelectedItems.OfType<OrderRowItem>().Select(row => row.Id));
                foreach (OrderRowItem row in CrossStatsGrid.Items.OfType<OrderRowItem>())
                {
                    if (_selectedIds.Contains(row.Id) && shown.Add(row.Id))
                    {
                        CrossStatsGrid.SelectedItems.Add(row);
                    }
                }
            }
            finally
            {
                _restoringSelection = false;
            }
        }

        private void OnStatsSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_restoringSelection || _vm is not CrossStatsViewModel vm || !ReferenceEquals(e.OriginalSource, CrossStatsGrid))
            {
                return;
            }
            foreach (OrderRowItem row in e.RemovedItems.OfType<OrderRowItem>())
            {
                if (vm.Rows.Contains(row) && vm.FilterEngine.Matches(row))
                {
                    _selectedIds.Remove(row.Id);
                }
            }
            foreach (OrderRowItem row in e.AddedItems.OfType<OrderRowItem>())
            {
                _selectedIds.Add(row.Id);
            }
        }

        private void OnClearSelectionClick(object sender, RoutedEventArgs e)
        {
            _selectedIds.Clear();
            CrossStatsGrid.UnselectAll();
        }

        private void OnStripChipRemoveRequested(object? sender, FilterChipSummary chip) =>
            _vm?.FilterEngine.ClearColumnFilter(chip.ColumnKey);

        private void OnStripClearAllRequested(object? sender, EventArgs e)
        {
            SearchBox.Text = string.Empty;
            _vm?.FilterEngine.ClearAllClientFilters();
        }

        private async void OnLoadStatsClick(object sender, RoutedEventArgs e)
        {
            if (_vm is CrossStatsViewModel vm)
            {
                await vm.LoadAsync();
            }
        }

        private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
        {
            if (_vm is CrossStatsViewModel vm)
            {
                vm.FilterEngine.QuickSearchText = SearchBox.Text;
            }
        }

        private void OnExportXlsxClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not CrossStatsViewModel vm)
            {
                return;
            }
            string exportedBy = (Window.GetWindow(this)?.DataContext as OfficeShellViewModel)?.CurrentActor.DisplayName ?? string.Empty;
            FilteredExportDocument? doc = vm.BuildExportDocument(exportedBy, _selectedIds);
            if (doc is null)
            {
                return;
            }
            var dlg = new SaveFileDialog
            {
                Filter = "Excel Workbook (*.xlsx)|*.xlsx",
                FileName = "printwork-order-statistics.xlsx",
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) == true)
            {
                try
                {
                    ClientXlsxExporter.Export(doc, dlg.FileName);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(Window.GetWindow(this), ex.Message, DesktopLocalizationProvider.Instance.Get(LocalizationKeys.AppTitle),
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }
    }
}
