using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Controls;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Views.Admin
{
    public partial class SimpleCatalogView : UserControl
    {
        private AdminCatalogViewModel? _vm;
        private InlineNewSimpleCatalogViewModel? _rowVm;
        private TableFilterEngine<SimpleCatalogRecord>? _engine;
        private TableFilterController<SimpleCatalogRecord>? _filterController;
        private IDisposable? _columnPersistence;
        private LocalConfigStore? _configStore;
        private bool _isHooked;
        private bool _isDisposed;

        public SimpleCatalogView()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            DataContextChanged += OnDataContextChanged;
        }

        public string CatalogKind { get; set; } = "materials";

        public void InitializePersistence(LocalConfigStore configStore)
        {
            _configStore = configStore;
            EnsurePersistenceAttached();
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
            _filterController?.Dispose();
            _filterController = null;
            _columnPersistence?.Dispose();
            _columnPersistence = null;
        }

        private void EnsurePersistenceAttached()
        {
            if (_columnPersistence is null && _configStore is not null)
            {
                string prefix = string.Equals(CatalogKind, "materials", StringComparison.Ordinal)
                    ? "admin.materials"
                    : "admin.postprocesses";
                _columnPersistence = DataGridColumnPersistence.Attach(CatalogGrid, prefix, _configStore, SyncActionsVisibility);
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => Hook();
        private void OnUnloaded(object sender, RoutedEventArgs e) => Unhook();

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            Unhook();
            _filterController?.Dispose();
            _filterController = null;
            _vm = DataContext as AdminCatalogViewModel;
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
            _vm ??= DataContext as AdminCatalogViewModel;
            if (_vm is null)
            {
                return;
            }

            _isHooked = true;
            EnsurePersistenceAttached();
            bool isMaterial = string.Equals(CatalogKind, "materials", StringComparison.Ordinal);
            _rowVm = isMaterial ? _vm.NewMaterialRow : _vm.NewPostProcessRow;
            _engine = isMaterial ? _vm.MaterialsFilterEngine : _vm.PostProcessesFilterEngine;
            CatalogGrid.ItemsSource = isMaterial ? _vm.Materials : _vm.PostProcesses;

            // Bind inline row state explicitly because RowContent holds a shared SimpleCatalogView template.
            BindingOperations.SetBinding(CatalogGrid, InlineCreateBehavior.IsRowOpenProperty, new Binding(nameof(InlineNewSimpleCatalogViewModel.IsOpen)) { Source = _rowVm });
            BindingOperations.SetBinding(NewNameBox, TextBox.TextProperty, new Binding(nameof(InlineNewSimpleCatalogViewModel.Name)) { Source = _rowVm, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });

            SyncActionsVisibility();
            SyncNewRowStatus();
            _vm.PropertyChanged += OnVmPropertyChanged;
            _rowVm.PropertyChanged += OnRowVmPropertyChanged;

            _filterController ??= new TableFilterController<SimpleCatalogRecord>(
                CatalogGrid,
                _engine,
                DesktopLocalizationProvider.Instance,
                OpenNewRecord);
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
            System.Windows.Data.BindingOperations.ClearBinding(CatalogGrid, Controls.InlineCreateBehavior.IsRowOpenProperty);
            System.Windows.Data.BindingOperations.ClearBinding(NewNameBox, TextBox.TextProperty);
            if (_vm is not null)
            {
                _vm.PropertyChanged -= OnVmPropertyChanged;
            }
            if (_rowVm is not null)
            {
                _rowVm.PropertyChanged -= OnRowVmPropertyChanged;
            }
            if (_filterController is not null)
            {
                _filterController.ViewFiltered -= OnViewFiltered;
            }
            FilterStrip.ChipRemoveRequested -= OnStripChipRemoveRequested;
            FilterStrip.ClearAllRequested -= OnStripClearAllRequested;
        }

        private void SyncActionsVisibility()
        {
            ActionsColumn.Visibility = _vm is not null && _vm.IsManager
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void SyncNewRowStatus()
        {
            if (_rowVm is null)
            {
                return;
            }
            SubmitBtn.IsEnabled = !_rowVm.IsSubmitting;
            if (_rowVm.HasValidationError)
            {
                ErrorBannerText.Text = _rowVm.ValidationError;
                ErrorBanner.Visibility = Visibility.Visible;
            }
            else
            {
                ErrorBanner.Visibility = Visibility.Collapsed;
            }
        }

        private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AdminCatalogViewModel.IsManager))
            {
                SyncActionsVisibility();
            }
        }

        private void OnRowVmPropertyChanged(object? sender, PropertyChangedEventArgs e) => SyncNewRowStatus();

        private void OnViewFiltered(object? sender, EventArgs e)
        {
            if (_engine is null || _filterController is null)
            {
                return;
            }
            FilterStrip.UpdateState(
                _engine.BuildActiveChips(DesktopLocalizationProvider.Instance),
                _filterController.VisibleRowCount,
                _filterController.TotalRowCount,
                hasMoreOrders: false,
                _engine.HasActiveFilters,
                hiddenAlertCount: 0,
                hiddenCreatedOrderCode: null);
        }

        private void OnStripChipRemoveRequested(object? sender, FilterChipSummary chip)
            => _engine?.ClearColumnFilter(chip.ColumnKey);

        private void OnStripClearAllRequested(object? sender, EventArgs e)
        {
            SearchBox.Text = string.Empty;
            _engine?.ClearAllClientFilters();
            ChipAll.IsChecked = true;
            ChipOn.IsChecked = false;
            ChipOff.IsChecked = false;
        }

        private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
        {
            if (_engine is not null)
            {
                _engine.QuickSearchText = SearchBox.Text;
            }
        }

        private void OnStatusChipClick(object sender, RoutedEventArgs e)
        {
            string tag = (sender as FrameworkElement)?.Tag as string ?? string.Empty;
            ChipAll.IsChecked = string.IsNullOrEmpty(tag);
            ChipOn.IsChecked = string.Equals(tag, "active", StringComparison.Ordinal);
            ChipOff.IsChecked = string.Equals(tag, "inactive", StringComparison.Ordinal);
            if (_engine is not null)
            {
                _engine.QuickStatusFilter = tag;
            }
        }

        private void OnOpenNewRecordClick(object sender, RoutedEventArgs e) => OpenNewRecord();

        private void OpenNewRecord()
        {
            if (_vm is null || !_vm.IsManager || _rowVm is null)
            {
                return;
            }
            _rowVm.Open();
            Dispatcher.BeginInvoke(new Action(() => NewNameBox.Focus()));
        }

        private async void OnSubmitNewRowClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null)
            {
                await _vm.CreateSimpleCatalogInlineAsync(CatalogKind);
                if (_rowVm?.IsOpen == true)
                {
                    NewNameBox.Focus();
                }
            }
        }

        private void OnCancelNewRowClick(object sender, RoutedEventArgs e)
            => _rowVm?.CancelAndCollapse();

        private async void OnNewRowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                _rowVm?.CancelAndCollapse();
            }
            else if (e.Key == Key.Enter && _vm is not null)
            {
                e.Handled = true;
                await _vm.CreateSimpleCatalogInlineAsync(CatalogKind);
                if (_rowVm?.IsOpen == true)
                {
                    NewNameBox.Focus();
                }
            }
        }

        private void OnEditItemClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null || !_vm.IsManager || (sender as FrameworkElement)?.DataContext is not SimpleCatalogRecord item)
            {
                return;
            }
            var model = new CatalogEditModel
            {
                CatalogKind = CatalogKind,
                Id = item.Id,
                Name = item.Name,
                IsPrinter = false,
            };
            var dlg = new CatalogItemEditDialog(
                model,
                edited => _vm.UpdateSimpleCatalogAsync(CatalogKind, edited.Id, edited.Name))
            {
                Owner = Window.GetWindow(this),
            };
            dlg.ShowDialog();
        }

        private async void OnToggleItemClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && (sender as FrameworkElement)?.DataContext is SimpleCatalogRecord item)
            {
                await _vm.ToggleSimpleItemActiveAsync(CatalogKind, item);
            }
        }
    }
}
