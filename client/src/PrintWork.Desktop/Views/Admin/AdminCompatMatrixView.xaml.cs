using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Views.Admin
{
    public partial class AdminCompatMatrixView : UserControl
    {
        private AdminCatalogViewModel? _vm;
        private ICollectionView? _printersView;
        private ICollectionView? _materialsView;
        private bool _isHooked;
        private bool _suppressPrinterGuard;
        private bool _isDisposed;

        public AdminCompatMatrixView()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            DataContextChanged += OnDataContextChanged;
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
            if (_printersView is not null)
            {
                _printersView.Filter = null;
                _printersView = null;
            }
            if (_materialsView is not null)
            {
                _materialsView.Filter = null;
                _materialsView = null;
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => Hook();
        private void OnUnloaded(object sender, RoutedEventArgs e) => Unhook();

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            Unhook();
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
            _printersView = CollectionViewSource.GetDefaultView(_vm.Printers);
            _printersView.Filter = FilterPrinter;
            _materialsView = CollectionViewSource.GetDefaultView(_vm.CompatMaterialChoices);
            _materialsView.Filter = FilterCompatMaterial;
            _vm.PropertyChanged += OnVmPropertyChanged;
        }

        private void Unhook()
        {
            if (!_isHooked)
            {
                return;
            }
            _isHooked = false;
            if (_vm is not null)
            {
                _vm.PropertyChanged -= OnVmPropertyChanged;
            }
            if (_printersView is not null)
            {
                _printersView.Filter = null;
                _printersView = null;
            }
            if (_materialsView is not null)
            {
                _materialsView.Filter = null;
                _materialsView = null;
            }
        }

        private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AdminCatalogViewModel.ShowInactiveCatalogItems))
            {
                _printersView?.Refresh();
                _materialsView?.Refresh();
            }
            else if (e.PropertyName == nameof(AdminCatalogViewModel.SelectedCompatPrinter))
            {
                _suppressPrinterGuard = true;
                try
                {
                    PrintersListBox.SelectedItem = _vm?.SelectedCompatPrinter;
                }
                finally
                {
                    _suppressPrinterGuard = false;
                }
            }
        }

        private bool FilterPrinter(object item)
        {
            if (item is not PrinterRecord p || _vm is null)
            {
                return false;
            }
            if (!_vm.ShowInactiveCatalogItems && !p.Active)
            {
                return false;
            }
            string needle = VietnameseTextNormalizer.Normalize(PrinterSearchBox.Text.Trim());
            if (needle.Length == 0)
            {
                return true;
            }
            return VietnameseTextNormalizer.Normalize(p.Name).IndexOf(needle, StringComparison.Ordinal) >= 0 ||
                   VietnameseTextNormalizer.Normalize(p.Code).IndexOf(needle, StringComparison.Ordinal) >= 0;
        }

        private bool FilterCompatMaterial(object item)
        {
            if (item is not SelectableIdItem m || _vm is null)
            {
                return false;
            }
            if (!_vm.ShowInactiveCatalogItems)
            {
                SimpleCatalogRecord? raw = _vm.CatalogStore.FindMaterial(m.Id);
                if (raw is not null && !raw.Active)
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

        private void OnShowInactiveClick(object sender, RoutedEventArgs e)
        {
            _printersView?.Refresh();
            _materialsView?.Refresh();
        }

        private void OnPrinterSearchChanged(object sender, TextChangedEventArgs e) => _printersView?.Refresh();
        private void OnMaterialSearchChanged(object sender, TextChangedEventArgs e) => _materialsView?.Refresh();

        private async void OnPrinterSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressPrinterGuard || _vm is null || _vm.IsLoadingAdminData)
            {
                return;
            }

            if (PrintersListBox.SelectedItem is not PrinterRecord nextPrinter ||
                ReferenceEquals(nextPrinter, _vm.SelectedCompatPrinter))
            {
                return;
            }

            if (_vm.HasUnsavedCompatChanges)
            {
                ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                MessageBoxResult res = MessageBox.Show(
                    Window.GetWindow(this),
                    loc.Get(LocalizationKeys.AdminUnsavedCompatConfirm),
                    loc.Get(LocalizationKeys.AdminCompatibility),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (res != MessageBoxResult.Yes)
                {
                    _suppressPrinterGuard = true;
                    try
                    {
                        PrintersListBox.SelectedItem = _vm.SelectedCompatPrinter;
                    }
                    finally
                    {
                        _suppressPrinterGuard = false;
                    }
                    return;
                }
            }

            _vm.SelectedCompatPrinter = nextPrinter;
            await _vm.LoadPrinterMaterialsAsync(nextPrinter.Id);
            _materialsView?.Refresh();
        }

        private async void OnSaveCompatClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null)
            {
                await _vm.SavePrinterMaterialsAsync();
            }
        }
    }
}

