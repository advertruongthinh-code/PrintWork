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
        private SimpleCatalogRecord? _pendingDelete;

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

            BindingOperations.SetBinding(NewNameBox, TextBox.TextProperty, new Binding(nameof(InlineNewSimpleCatalogViewModel.Name)) { Source = _rowVm, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });

            SyncActionsVisibility();
            SyncNewRowStatus();
            _vm.PropertyChanged += OnVmPropertyChanged;
            _rowVm.PropertyChanged += OnRowVmPropertyChanged;

            _filterController ??= new TableFilterController<SimpleCatalogRecord>(
                CatalogGrid,
                _engine,
                DesktopLocalizationProvider.Instance,
                FocusNewRecord);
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
            _pendingDelete = null;
            DeleteConfirmation.Visibility = Visibility.Collapsed;
            BindingOperations.ClearBinding(NewNameBox, TextBox.TextProperty);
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

        private void FocusNewRecord()
        {
            if (_vm is null || !_vm.IsManager || _rowVm is null)
            {
                return;
            }
            Dispatcher.BeginInvoke(new Action(() => NewNameBox.Focus()));
        }

        private async void OnSubmitNewRowClick(object sender, RoutedEventArgs e)
            => await SubmitNewRowAsync();

        private async System.Threading.Tasks.Task SubmitNewRowAsync()
        {
            if (_vm is not null)
            {
                await _vm.CreateSimpleCatalogInlineAsync(CatalogKind);
                if (_rowVm?.HasValidationError == true)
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
            else if (e.Key == Key.Enter && Keyboard.FocusedElement is TextBox)
            {
                e.Handled = true;
                await SubmitNewRowAsync();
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
            string expectedToken = item.ReadToken;
            var dlg = new CatalogItemEditDialog(
                model,
                async edited =>
                {
                    string? error = await _vm.UpdateSimpleCatalogAsync(CatalogKind, edited.Id, edited.Name, expectedToken: expectedToken);
                    if (error is not null && _vm.IsReloadedCatalogConflict(error))
                    {
                        SimpleCatalogRecord? latest = CatalogKind == "materials"
                            ? _vm.CatalogStore.FindMaterial(item.Id) : _vm.CatalogStore.FindPostProcess(item.Id);
                        expectedToken = latest?.ReadToken ?? expectedToken;
                        error += Environment.NewLine + latest?.Name;
                    }
                    return error;
                })
            {
                Owner = Window.GetWindow(this),
            };
            dlg.ShowDialog();
        }

        private void OnDeleteItemClick(object sender, RoutedEventArgs e)
        {
            if (_vm?.IsManager != true || (sender as FrameworkElement)?.DataContext is not SimpleCatalogRecord item)
            {
                return;
            }
            _pendingDelete = item;
            DeleteConfirmation.Message = item.Name + Environment.NewLine + DesktopLocalizationProvider.Instance.Get(
                item.DeleteAction == "hard_deleted" ? "Admin_DeleteHardConfirm" : "Admin_DeleteArchiveConfirm");
            DeleteConfirmation.Visibility = Visibility.Visible;
            DeleteConfirmation.FocusPrimaryInput();
        }

        private async void OnDeleteConfirmed(object? sender, InlineConfirmEventArgs e)
        {
            SimpleCatalogRecord? item = _pendingDelete;
            if (_vm is null || item is null || !DeleteConfirmation.IsEnabled)
            {
                return;
            }
            DeleteConfirmation.IsEnabled = false;
            try
            {
                bool deleted = await _vm.DeleteCatalogItemAsync(CatalogKind, item.Id, item.ReadToken, item.DeleteAction);
                if (!deleted && _vm.TryGetEscalatedSimpleDelete(CatalogKind, item) is SimpleCatalogRecord escalated)
                {
                    _pendingDelete = escalated;
                    DeleteConfirmation.Message = escalated.Name + Environment.NewLine + DesktopLocalizationProvider.Instance.Get("Admin_DeleteHardConfirm");
                    DeleteConfirmation.Visibility = Visibility.Visible;
                    DeleteConfirmation.IsEnabled = true;
                    DeleteConfirmation.FocusPrimaryInput();
                    return;
                }
                OnDeleteCancelled(this, EventArgs.Empty);
            }
            finally
            {
                DeleteConfirmation.IsEnabled = true;
            }
        }

        private void OnDeleteCancelled(object? sender, EventArgs e)
        {
            _pendingDelete = null;
            DeleteConfirmation.Visibility = Visibility.Collapsed;
        }

        private async void OnToggleItemClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && (sender as FrameworkElement)?.DataContext is SimpleCatalogRecord item && !item.Active)
            {
                await _vm.ToggleSimpleItemActiveAsync(CatalogKind, item);
            }
        }
    }
}
