using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Controls;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Views.Admin
{
    public partial class AdminPrintersView : UserControl
    {
        private AdminCatalogViewModel? _vm;
        private TableFilterController<PrinterRecord>? _filterController;
        private ICollectionView? _materialsView;
        private IDisposable? _columnPersistence;
        private bool _isHooked;
        private bool _suppressPrinterGuard;
        private bool _isDisposed;
        private bool _savingCompatibility;
        private bool _openingCompatibility;
        private PrinterRecord? _pendingDeletePrinter;
        private SimpleCatalogRecord? _pendingDeleteMaterial;
        private SimpleCatalogRecord? _editingMaterial;
        private string _materialEditReadToken = string.Empty;

        public AdminPrintersView()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            DataContextChanged += OnDataContextChanged;
        }

        public Func<string, string, bool>? ConfirmDiscardCompatChanges { get; set; }

        public void InitializePersistence(Core.Services.LocalConfigStore configStore)
        {
            _columnPersistence ??= DataGridColumnPersistence.Attach(PrintersGrid, "admin.printers", configStore, SyncActionsVisibility);
        }

        public static readonly DependencyProperty MaterialsByPrinterProperty = DependencyProperty.Register(
            nameof(MaterialsByPrinter), typeof(IReadOnlyDictionary<long, string[]>), typeof(AdminPrintersView));

        public IReadOnlyDictionary<long, string[]>? MaterialsByPrinter
        {
            get => (IReadOnlyDictionary<long, string[]>?)GetValue(MaterialsByPrinterProperty);
            private set => SetValue(MaterialsByPrinterProperty, value);
        }

        private void RefreshMaterialBadges()
        {
            if (_vm is null)
            {
                return;
            }

            var catalog = _vm.CatalogStore;
            var materialNames = catalog.Materials.ToDictionary(material => material.Id, material => material.Name + (material.Active ? string.Empty : DesktopLocalizationProvider.Instance.Get("Admin_ArchivedSuffix")));
            MaterialsByPrinter = catalog.PrinterMaterials.ToDictionary(
                printer => printer.Key,
                printer => printer.Value.Where(materialNames.ContainsKey).Select(id => materialNames[id]).ToArray());
        }

        private void OnCompatibilityCatalogsChanged(object? sender, EventArgs e)
        {
            if (Dispatcher.CheckAccess())
            {
                RefreshMaterialBadges();
            }
            else
            {
                Dispatcher.BeginInvoke(new Action(RefreshMaterialBadges));
            }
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
            NewRowPresenter.DataContext = _vm.NewPrinterRow;
            SyncActionsVisibility();
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            _vm.CatalogStore.CatalogsChanged += OnCompatibilityCatalogsChanged;
            RefreshMaterialBadges();

            _filterController ??= new TableFilterController<PrinterRecord>(
                PrintersGrid,
                _vm.PrintersFilterEngine,
                DesktopLocalizationProvider.Instance,
                FocusNewRecord);
            _filterController.ViewFiltered += OnViewFiltered;
            _filterController.RefreshView();

            _materialsView = CollectionViewSource.GetDefaultView(_vm.CompatMaterialChoices);
            _materialsView.Filter = FilterCompatMaterial;
            _materialsView.Refresh();

            _suppressPrinterGuard = true;
            try
            {
                PrintersGrid.SelectedItem = _vm.SelectedCompatPrinter ?? _vm.Printers.FirstOrDefault();
            }
            finally
            {
                _suppressPrinterGuard = false;
            }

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
            CloseCompatibilityEditor();
            OnDeleteCancelled(this, EventArgs.Empty);
            NewRowPresenter.DataContext = null;
            if (_vm is not null)
            {
                _vm.PropertyChanged -= OnViewModelPropertyChanged;
                _vm.CatalogStore.CatalogsChanged -= OnCompatibilityCatalogsChanged;
            }
            if (_filterController is not null)
            {
                _filterController.ViewFiltered -= OnViewFiltered;
            }
            if (_materialsView is not null)
            {
                _materialsView.Filter = null;
                _materialsView = null;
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

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AdminCatalogViewModel.IsManager))
            {
                SyncActionsVisibility();
            }
            else if (e.PropertyName == nameof(AdminCatalogViewModel.ShowInactiveCatalogItems))
            {
                _materialsView?.Refresh();
            }
            else if (e.PropertyName == nameof(AdminCatalogViewModel.SelectedCompatPrinter))
            {
                _suppressPrinterGuard = true;
                try
                {
                    PrintersGrid.SelectedItem = _vm?.SelectedCompatPrinter;
                }
                finally
                {
                    _suppressPrinterGuard = false;
                }
            }
        }

        private bool FilterCompatMaterial(object item)
        {
            if (item is not CatalogMaterialChoice m || _vm is null)
            {
                return false;
            }
            if (!_vm.ShowInactiveCatalogItems)
            {
                SimpleCatalogRecord? raw = _vm.CatalogStore.FindMaterial(m.Id);
                if (raw is not null && !raw.Active && !m.IsSelected)
                {
                    return false;
                }
            }
            string needle = VietnameseTextNormalizer.Normalize(MaterialSearchBox.Text.Trim());
            if (needle.Length == 0)
            {
                return true;
            }
            return VietnameseTextNormalizer.Normalize(m.Name).IndexOf(needle, StringComparison.Ordinal) >= 0;
        }

        private void OnMaterialSearchChanged(object sender, TextChangedEventArgs e)
            => _materialsView?.Refresh();

        private async void OnPrintersGridSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressPrinterGuard || CompatibilityPopup.IsOpen || _vm is null || _vm.IsLoadingAdminData)
            {
                return;
            }

            if (PrintersGrid.SelectedItem is not PrinterRecord nextPrinter ||
                ReferenceEquals(nextPrinter, _vm.SelectedCompatPrinter))
            {
                return;
            }

            await SelectCompatibilityPrinterAsync(nextPrinter);
        }

        private async Task<bool> SelectCompatibilityPrinterAsync(PrinterRecord nextPrinter)
        {
            if (_vm is not AdminCatalogViewModel vm || _savingCompatibility || _openingCompatibility)
            {
                return false;
            }

            if (vm.SelectedCompatPrinter?.Id != nextPrinter.Id && vm.HasUnsavedCompatChanges)
            {
                ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                bool confirmed = ConfirmDiscardCompatChanges is not null
                    ? ConfirmDiscardCompatChanges(loc.Get(LocalizationKeys.AdminUnsavedCompatConfirm), loc.Get(LocalizationKeys.AdminCompatibility))
                    : MessageBox.Show(
                        Window.GetWindow(this),
                        loc.Get(LocalizationKeys.AdminUnsavedCompatConfirm),
                        loc.Get(LocalizationKeys.AdminCompatibility),
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning) == MessageBoxResult.Yes;

                if (!confirmed)
                {
                    _suppressPrinterGuard = true;
                    try
                    {
                        PrintersGrid.SelectedItem = _vm.SelectedCompatPrinter;
                    }
                    finally
                    {
                        _suppressPrinterGuard = false;
                    }
                    return false;
                }
            }

            _openingCompatibility = true;
            try
            {
                vm.SelectedCompatPrinter = nextPrinter;
                bool loaded = await vm.LoadPrinterMaterialsAsync(nextPrinter.Id);
                _materialsView?.Refresh();
                return loaded && ReferenceEquals(_vm, vm) && vm.SelectedCompatPrinter?.Id == nextPrinter.Id &&
                    vm.CatalogStore.PrinterMaterials.ContainsKey(nextPrinter.Id);
            }
            finally
            {
                _openingCompatibility = false;
            }
        }

        private async void OnOpenCompatibilityClick(object sender, RoutedEventArgs e)
        {
            if (sender is not Button anchor || anchor.DataContext is not PrinterRecord printer)
            {
                return;
            }

            if (CompatibilityPopup.IsOpen && _vm?.SelectedCompatPrinter?.Id == printer.Id)
            {
                MaterialSearchBox.Focus();
                return;
            }

            if (!await SelectCompatibilityPrinterAsync(printer) || !anchor.IsLoaded ||
                (anchor.DataContext as PrinterRecord)?.Id != printer.Id)
            {
                return;
            }

            CompatibilitySaveError.Visibility = Visibility.Collapsed;
            MaterialSearchBox.Clear();
            CompatibilityPopup.PlacementTarget = anchor;
            CompatibilityPopup.IsOpen = true;
            MaterialSearchBox.Focus();
        }

        private void OnCompatibilityPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && !_savingCompatibility)
            {
                OnCancelCompatClick(sender, e);
                e.Handled = true;
            }
        }

        private void OnCancelCompatClick(object sender, RoutedEventArgs e)
        {
            if (!_savingCompatibility)
            {
                _vm?.RevertCompatChanges();
                CloseCompatibilityEditor();
            }
        }

        private void CloseCompatibilityEditor()
        {
            var anchor = CompatibilityPopup.PlacementTarget as Button;
            _pendingDeleteMaterial = null;
            _editingMaterial = null;
            MaterialDeleteConfirmation.Visibility = Visibility.Collapsed;
            MaterialEditPanel.Visibility = Visibility.Collapsed;
            CompatibilityPopup.IsOpen = false;
            CompatibilityPopup.PlacementTarget = null;
            if (anchor?.IsVisible == true)
            {
                anchor.Focus();
            }
        }

        private async void OnSaveCompatClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not AdminCatalogViewModel vm || _savingCompatibility)
            {
                return;
            }

            _savingCompatibility = true;
            CompatibilitySaveError.Visibility = Visibility.Collapsed;
            CompatibilityEditor.IsEnabled = false;
            try
            {
                await vm.SavePrinterMaterialsAsync();
                if (vm.LastCompatibilitySaveSucceeded)
                {
                    CloseCompatibilityEditor();
                }
                else
                {
                    CompatibilitySaveError.Text = vm.StatusMessage;
                    CompatibilitySaveError.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                _savingCompatibility = false;
                CompatibilityEditor.IsEnabled = true;
            }
        }

        private void OnViewFiltered(object? sender, EventArgs e)
        {
            if (_vm is null || _filterController is null)
            {
                return;
            }
            FilterStrip.UpdateState(
                _vm.PrintersFilterEngine.BuildActiveChips(DesktopLocalizationProvider.Instance),
                _filterController.VisibleRowCount,
                _filterController.TotalRowCount,
                hasMoreOrders: false,
                _vm.PrintersFilterEngine.HasActiveFilters,
                hiddenAlertCount: 0,
                hiddenCreatedOrderCode: null);
        }

        private void OnStripChipRemoveRequested(object? sender, FilterChipSummary chip)
            => _vm?.PrintersFilterEngine.ClearColumnFilter(chip.ColumnKey);

        private void OnStripClearAllRequested(object? sender, EventArgs e)
        {
            SearchBox.Text = string.Empty;
            _vm?.PrintersFilterEngine.ClearAllClientFilters();
            ChipAll.IsChecked = true;
            ChipOn.IsChecked = false;
            ChipOff.IsChecked = false;
        }

        private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
        {
            if (_vm is not null)
            {
                _vm.PrintersFilterEngine.QuickSearchText = SearchBox.Text;
            }
        }

        private void OnStatusChipClick(object sender, RoutedEventArgs e)
        {
            string tag = (sender as FrameworkElement)?.Tag as string ?? string.Empty;
            ChipAll.IsChecked = string.IsNullOrEmpty(tag);
            ChipOn.IsChecked = string.Equals(tag, "active", StringComparison.Ordinal);
            ChipOff.IsChecked = string.Equals(tag, "inactive", StringComparison.Ordinal);
            if (_vm is not null)
            {
                _vm.PrintersFilterEngine.QuickStatusFilter = tag;
            }
        }

        private void FocusNewRecord()
        {
            if (_vm is null || !_vm.IsManager)
            {
                return;
            }
            Dispatcher.BeginInvoke(new Action(() => NewCodeBox.Focus()));
        }

        private async void OnSubmitNewRowClick(object sender, RoutedEventArgs e)
            => await SubmitNewRowAsync();

        private void OnCancelNewRowClick(object sender, RoutedEventArgs e)
            => _vm?.NewPrinterRow.CancelAndCollapse();

        private async void OnNewRowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                _vm?.NewPrinterRow.CancelAndCollapse();
            }
            else if (e.Key == Key.Enter && Keyboard.FocusedElement is TextBox)
            {
                e.Handled = true;
                await SubmitNewRowAsync();
            }
        }

        private async System.Threading.Tasks.Task SubmitNewRowAsync()
        {
            if (_vm is null)
            {
                return;
            }
            await _vm.CreatePrinterInlineAsync();
            switch (_vm.NewPrinterRow.InvalidFieldKey)
            {
                case "Code":
                    NewCodeBox.Focus();
                    break;
                case "Name":
                    NewNameBox.Focus();
                    break;
                case "MaxWidthMm":
                    NewMaxWidthBox.Focus();
                    break;
            }
        }

        private void OnEditPrinterClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null || !_vm.IsManager || (sender as FrameworkElement)?.DataContext is not PrinterRecord printer)
            {
                return;
            }
            var model = new CatalogEditModel
            {
                CatalogKind = "printers",
                Id = printer.Id,
                Code = printer.Code,
                Name = printer.Name,
                MaxWidthMm = (uint)Math.Max(1L, printer.MaxWidthMm),
                IsPrinter = true,
            };
            string expectedToken = printer.ReadToken;
            var dlg = new CatalogItemEditDialog(
                model,
                async edited =>
                {
                    string? error = await _vm.UpdatePrinterAsync(edited.Id, edited.Name, edited.MaxWidthMm, expectedToken: expectedToken);
                    if (error is not null && _vm.IsReloadedCatalogConflict(error))
                    {
                        PrinterRecord? latest = _vm.CatalogStore.FindPrinter(printer.Id);
                        expectedToken = latest?.ReadToken ?? expectedToken;
                        error += Environment.NewLine + latest?.Name + " / " + latest?.MaxWidthMm.ToString(CultureInfo.InvariantCulture);
                    }
                    return error;
                })
            {
                Owner = Window.GetWindow(this),
            };
            dlg.ShowDialog();
        }

        private void OnDeletePrinterClick(object sender, RoutedEventArgs e)
        {
            if (_vm?.IsManager != true || (sender as FrameworkElement)?.DataContext is not PrinterRecord item)
            {
                return;
            }
            _pendingDeletePrinter = item;
            DeleteConfirmation.Message = DeleteMessage(item.Name, item.DeleteAction);
            DeleteConfirmation.Visibility = Visibility.Visible;
            DeleteConfirmation.FocusPrimaryInput();
        }

        private static string DeleteMessage(string name, string action)
            => name + Environment.NewLine + DesktopLocalizationProvider.Instance.Get(
                action == "hard_deleted" ? "Admin_DeleteHardConfirm" : "Admin_DeleteArchiveConfirm");

        private async void OnDeleteConfirmed(object? sender, InlineConfirmEventArgs e)
        {
            PrinterRecord? item = _pendingDeletePrinter;
            if (_vm is null || item is null || !DeleteConfirmation.IsEnabled)
            {
                return;
            }
            DeleteConfirmation.IsEnabled = false;
            try
            {
                bool deleted = await _vm.DeleteCatalogItemAsync("printers", item.Id, item.ReadToken, item.DeleteAction);
                if (!deleted && _vm.TryGetEscalatedPrinterDelete(item) is PrinterRecord escalated)
                {
                    _pendingDeletePrinter = escalated;
                    DeleteConfirmation.Message = DeleteMessage(escalated.Name, escalated.DeleteAction);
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
            _pendingDeletePrinter = null;
            DeleteConfirmation.Visibility = Visibility.Collapsed;
        }

        private async void OnTogglePrinterClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && (sender as FrameworkElement)?.DataContext is PrinterRecord printer && !printer.Active)
            {
                await _vm.TogglePrinterActiveAsync(printer);
            }
        }

        private SimpleCatalogRecord? MaterialFromSender(object sender)
            => (sender as FrameworkElement)?.DataContext is CatalogMaterialChoice item
                ? _vm?.CatalogStore.FindMaterial(item.Id) : null;

        private void OnEditMaterialClick(object sender, RoutedEventArgs e)
        {
            if (_vm?.IsManager != true || MaterialFromSender(sender) is not SimpleCatalogRecord item)
            {
                return;
            }
            _editingMaterial = item;
            _materialEditReadToken = item.ReadToken;
            MaterialEditNameBox.Text = item.Name;
            MaterialEditPanel.Visibility = Visibility.Visible;
            MaterialEditNameBox.Focus();
            MaterialEditNameBox.SelectAll();
        }

        private async void OnSaveMaterialEditClick(object sender, RoutedEventArgs e)
        {
            SimpleCatalogRecord? item = _editingMaterial;
            if (_vm is null || item is null || !MaterialEditPanel.IsEnabled)
            {
                return;
            }
            MaterialEditPanel.IsEnabled = false;
            try
            {
                string? error = await _vm.UpdateSimpleCatalogAsync("materials", item.Id, MaterialEditNameBox.Text, expectedToken: _materialEditReadToken);
                if (error is null)
                {
                    OnCancelMaterialEditClick(sender, e);
                }
                else
                {
                    if (_vm.IsReloadedCatalogConflict(error))
                    {
                        SimpleCatalogRecord? latest = _vm.CatalogStore.FindMaterial(item.Id);
                        _materialEditReadToken = latest?.ReadToken ?? _materialEditReadToken;
                        error += Environment.NewLine + latest?.Name;
                    }
                    CompatibilitySaveError.Text = error;
                    CompatibilitySaveError.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                MaterialEditPanel.IsEnabled = true;
            }
        }

        private void OnCancelMaterialEditClick(object sender, RoutedEventArgs e)
        {
            _editingMaterial = null;
            MaterialEditPanel.Visibility = Visibility.Collapsed;
        }

        private void OnDeleteMaterialClick(object sender, RoutedEventArgs e)
        {
            if (_vm?.IsManager != true || MaterialFromSender(sender) is not SimpleCatalogRecord item)
            {
                return;
            }
            _pendingDeleteMaterial = item;
            MaterialDeleteConfirmation.Message = DeleteMessage(item.Name, item.DeleteAction);
            MaterialDeleteConfirmation.Visibility = Visibility.Visible;
            MaterialDeleteConfirmation.FocusPrimaryInput();
        }

        private async void OnMaterialDeleteConfirmed(object? sender, InlineConfirmEventArgs e)
        {
            SimpleCatalogRecord? item = _pendingDeleteMaterial;
            if (_vm is null || item is null || !MaterialDeleteConfirmation.IsEnabled)
            {
                return;
            }
            MaterialDeleteConfirmation.IsEnabled = false;
            try
            {
                bool saved = await _vm.DeleteCatalogItemAsync("materials", item.Id, item.ReadToken, item.DeleteAction);
                if (!saved && _vm.TryGetEscalatedSimpleDelete("materials", item) is SimpleCatalogRecord escalated)
                {
                    _pendingDeleteMaterial = escalated;
                    MaterialDeleteConfirmation.Message = DeleteMessage(escalated.Name, escalated.DeleteAction);
                    MaterialDeleteConfirmation.Visibility = Visibility.Visible;
                    MaterialDeleteConfirmation.IsEnabled = true;
                    MaterialDeleteConfirmation.FocusPrimaryInput();
                    CompatibilitySaveError.Visibility = Visibility.Collapsed;
                    return;
                }
                CompatibilitySaveError.Text = _vm.StatusMessage;
                CompatibilitySaveError.Visibility = saved ? Visibility.Collapsed : Visibility.Visible;
                OnMaterialDeleteCancelled(this, EventArgs.Empty);
            }
            finally
            {
                MaterialDeleteConfirmation.IsEnabled = true;
            }
        }

        private void OnMaterialDeleteCancelled(object? sender, EventArgs e)
        {
            _pendingDeleteMaterial = null;
            MaterialDeleteConfirmation.Visibility = Visibility.Collapsed;
        }

        private async void OnRestoreMaterialClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && MaterialFromSender(sender) is SimpleCatalogRecord item && !item.Active)
            {
                await _vm.ToggleSimpleItemActiveAsync("materials", item);
            }
        }

        private async void OnCreateMaterialClick(object sender, RoutedEventArgs e) => await CreateMaterialAsync();

        private async void OnNewMaterialPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await CreateMaterialAsync();
            }
        }

        private async Task CreateMaterialAsync()
        {
            if (_vm?.IsManager != true)
            {
                return;
            }
            if (await _vm.CreateAndSelectMaterialAsync() is not null)
            {
                CompatibilitySaveError.Text = _vm.StatusMessage;
                CompatibilitySaveError.Visibility = Visibility.Visible;
                NewMaterialNameBox.Focus();
            }
        }
    }

    public sealed class PrinterMaterialBadgesConverter : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        {
            if (values[0] is long printerId &&
                values[1] is IReadOnlyDictionary<long, string[]> materials &&
                materials.TryGetValue(printerId, out string[] names) && names.Length > 0)
            {
                return parameter is "Tooltip" ? string.Join(Environment.NewLine, names) : (object)names;
            }
            return parameter is "Tooltip" ? DependencyProperty.UnsetValue : new[] { "-" };
        }

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }

}
