using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Views.Tabs
{
    public partial class AdminWorkspaceView : UserControl
    {
        private OfficeShellViewModel? _shellVm;
        private bool _isHooked;
        private bool _suppressTabGuard;
        private bool _isDisposed;
        private int _lastSubTabIndex;
        private TabItem? _lastSubTabItem;

        public AdminWorkspaceView()
        {
            InitializeComponent();
            _lastSubTabItem = PrintersTab;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            DataContextChanged += OnDataContextChanged;
        }

        public Func<string, string, bool>? ConfirmDiscardCompatChanges { get; set; }

        public bool IsOnCrossStatsSubTab => AdminSubTabs.SelectedIndex == 3;

        public void InitializeServices(LocalConfigStore configStore)
        {
            PrintersView.InitializePersistence(configStore);
            MaterialsView.InitializePersistence(configStore);
            PostProcessesView.InitializePersistence(configStore);
            CrossStatsView.InitializePersistence(configStore);
            SystemSessionsView.InitializePersistence(configStore);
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
            PrintersView.DisposeResources();
            MaterialsView.DisposeResources();
            PostProcessesView.DisposeResources();
            CrossStatsView.DisposeResources();
            SystemSessionsView.DisposeResources();
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => Hook();

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _shellVm?.CrossStats.CancelBackgroundWork();
            Unhook();
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            Unhook();
            _shellVm = DataContext as OfficeShellViewModel;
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
            _shellVm ??= DataContext as OfficeShellViewModel;
            if (_shellVm is null)
            {
                return;
            }
            _isHooked = true;
            _shellVm.Admin.PropertyChanged += OnAdminPropertyChanged;
            ClampSubTabForRole();
        }

        private void Unhook()
        {
            if (!_isHooked)
            {
                return;
            }
            _isHooked = false;
            if (_shellVm is not null)
            {
                _shellVm.Admin.PropertyChanged -= OnAdminPropertyChanged;
            }
        }

        private void OnAdminPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(AdminCatalogViewModel.IsManager))
            {
                ClampSubTabForRole();
            }
        }

        private void ClampSubTabForRole()
        {
            if (_shellVm is null)
            {
                return;
            }
            if (!_shellVm.Admin.IsManager && AdminSubTabs.SelectedIndex == 4)
            {
                _suppressTabGuard = true;
                try
                {
                    AdminSubTabs.SelectedIndex = 0;
                    _lastSubTabIndex = 0;
                    _lastSubTabItem = PrintersTab;
                }
                finally
                {
                    _suppressTabGuard = false;
                }
            }
        }

        private void OnSubTabSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressTabGuard || !ReferenceEquals(e.Source, AdminSubTabs) || _shellVm is null)
            {
                return;
            }

            int nextIdx = AdminSubTabs.SelectedIndex;
            var nextItem = AdminSubTabs.SelectedItem as TabItem;
            if (!_shellVm.Admin.IsManager && nextIdx == 4)
            {
                _suppressTabGuard = true;
                try
                {
                    AdminSubTabs.SelectedIndex = 0;
                    _lastSubTabIndex = 0;
                    _lastSubTabItem = PrintersTab;
                }
                finally
                {
                    _suppressTabGuard = false;
                }
                return;
            }

            if (ReferenceEquals(_lastSubTabItem, PrintersTab) &&
                !ReferenceEquals(nextItem, PrintersTab) &&
                _shellVm.Admin.HasUnsavedCompatChanges)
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
                    _suppressTabGuard = true;
                    try
                    {
                        AdminSubTabs.SelectedItem = PrintersTab;
                    }
                    finally
                    {
                        _suppressTabGuard = false;
                    }
                    return;
                }
                _shellVm.Admin.RevertCompatChanges();
            }

            if (_lastSubTabIndex == 3 && nextIdx != 3)
            {
                _shellVm.CrossStats.CancelBackgroundWork();
            }

            _lastSubTabIndex = nextIdx;
            _lastSubTabItem = nextItem;
        }
    }
}
