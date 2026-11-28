using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Controls;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Views.Admin
{
    public partial class AdminSystemSessionsView : UserControl
    {
        private AdminCatalogViewModel? _vm;
        private TableFilterController<SessionDisplayItem>? _filterController;
        private IDisposable? _columnPersistence;
        private bool _isHooked;
        private bool _isDisposed;

        public AdminSystemSessionsView()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            DataContextChanged += OnDataContextChanged;
        }

        public void InitializePersistence(LocalConfigStore configStore)
        {
            _columnPersistence ??= DataGridColumnPersistence.Attach(SessionsGrid, "admin.sessions", configStore, canShowSource: () => true);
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
            _vm.PropertyChanged += OnVmPropertyChanged;
            UpdateBatchRevokeButtonText(_vm);
            _filterController ??= new TableFilterController<SessionDisplayItem>(
                SessionsGrid,
                _vm.SessionsFilterEngine,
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
            if (_vm is not null)
            {
                _vm.PropertyChanged -= OnVmPropertyChanged;
            }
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
                _vm.SessionsFilterEngine.BuildActiveChips(DesktopLocalizationProvider.Instance),
                _filterController.VisibleRowCount,
                _filterController.TotalRowCount,
                hasMoreOrders: false,
                _vm.SessionsFilterEngine.HasActiveFilters,
                hiddenAlertCount: 0,
                hiddenCreatedOrderCode: null);
        }

        private void OnStripChipRemoveRequested(object? sender, FilterChipSummary chip)
            => _vm?.SessionsFilterEngine.ClearColumnFilter(chip.ColumnKey);

        private void OnStripClearAllRequested(object? sender, EventArgs e)
        {
            SearchBox.Text = string.Empty;
            _vm?.SessionsFilterEngine.ClearAllClientFilters();
        }

        private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
        {
            if (_vm is not null)
            {
                _vm.SessionsFilterEngine.QuickSearchText = SearchBox.Text;
            }
        }

        private async void OnSaveRetentionClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null)
            {
                await _vm.SaveRetentionDaysAsync();
            }
        }

        private async void OnRevokeAllSessionsClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && (!_vm.HasCurrentSession || ConfirmCurrentSessionRevocation()))
            {
                await _vm.RevokeAllSessionsAsync();
            }
        }

        private async void OnRevokeSessionClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && (sender as FrameworkElement)?.DataContext is SessionDisplayItem s &&
                (!s.IsCurrentSession || ConfirmCurrentSessionRevocation()))
            {
                await _vm.RevokeSessionAsync(s.Id);
            }
        }

        private bool ConfirmCurrentSessionRevocation()
        {
            var loc = DesktopLocalizationProvider.Instance;
            string message = loc.Get(LocalizationKeys.AdminRevokeCurrentConfirm);
            string title = loc.Get(LocalizationKeys.AdminCurrentSession);
            Window? owner = Window.GetWindow(this);
            return (owner is null
                ? MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
                : MessageBox.Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No))
                == MessageBoxResult.Yes;
        }

        private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (_vm is not null &&
                (e.PropertyName == nameof(AdminCatalogViewModel.StagedSessionCount) ||
                 e.PropertyName == nameof(AdminCatalogViewModel.HasStagedSessions)))
            {
                UpdateBatchRevokeButtonText(_vm);
            }
        }

        private void UpdateBatchRevokeButtonText(AdminCatalogViewModel vm)
        {
            BatchRevokeSelectedButton.Content = DesktopLocalizationProvider.Instance.Format(
                LocalizationKeys.AdminRevokeSelectedFormat,
                vm.StagedSessionCount);
        }

        private void OnSessionStageCheckBoxClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && (sender as FrameworkElement)?.DataContext is SessionDisplayItem session)
            {
                _vm.ToggleStageSession(session.Id);
            }
        }

        private async void OnBatchRevokeSelectedClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not AdminCatalogViewModel vm || !vm.IsManager || !vm.HasStagedSessions || vm.IsSubmittingBatchRevoke)
            {
                return;
            }
            var staged = vm.Sessions.Where(s => s.IsStaged).Take(100).ToList();
            if (staged.Count == 0)
            {
                return;
            }
            var loc = DesktopLocalizationProvider.Instance;
            var dialog = new BatchConfirmDialog(loc.Get(LocalizationKeys.AdminRevokeSelectedTitle), staged)
            {
                Owner = Window.GetWindow(this),
            };
            if (dialog.ShowDialog() != true || dialog.Result is not BatchConfirmResult result ||
                (staged.Any(s => s.IsCurrentSession && result.ConfirmedSessionIds.Contains(s.Id)) && !ConfirmCurrentSessionRevocation()))
            {
                return;
            }
            await vm.BatchRevokeStagedSessionsAsync(confirmedIds: result.ConfirmedSessionIds);
        }
    }
}
