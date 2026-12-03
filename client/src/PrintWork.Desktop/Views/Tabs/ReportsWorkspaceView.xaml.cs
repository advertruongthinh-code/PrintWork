using System;
using System.IO;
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
using PrintWork.Desktop.Themes;

namespace PrintWork.Desktop.Views.Tabs
{
    public partial class ReportsWorkspaceView : UserControl
    {
        private OfficeShellViewModel? _vm;
        private LocalConfigStore? _configStore;
        private TableFilterController<MonthlyReportDisplayItem>? _monthlyFilterController;
        private TableFilterController<ReportSnapshotDisplayItem>? _liveFilterController;
        private IDisposable? _monthlyPersistence;
        private IDisposable? _livePersistence;
        private string? _pendingFinalizeMonth;
        private bool _isHooked;
        private bool _isDisposed;

        public ReportsWorkspaceView()
        {
            InitializeComponent();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
            DataContextChanged += OnDataContextChanged;
        }

        public void InitializeServices(LocalConfigStore configStore)
        {
            _configStore = configStore;
            EnsurePersistenceAttached();
            UiPreferences prefs = configStore.LoadUiPreferences();
            double clamped = Math.Max(80, Math.Min(420, prefs.ReportsSnapshotsRowHeight));
            SnapshotsRow.Height = new GridLength(clamped);
        }

        private void OnSnapshotsSplitterDragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        {
            double maxAllowed = ActualHeight > 0 ? Math.Min(420, Math.Max(80, ActualHeight * 0.45)) : 420;
            double clamped = Math.Max(80, Math.Min(maxAllowed, SnapshotsRow.ActualHeight));
            SnapshotsRow.Height = new GridLength(clamped);
            SaveSnapshotsRowHeight(clamped);
        }

        private void OnSnapshotsSplitterDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            const double defaultHeight = 106;
            SnapshotsRow.Height = new GridLength(defaultHeight);
            SaveSnapshotsRowHeight(defaultHeight);
            e.Handled = true;
        }

        private void SaveSnapshotsRowHeight(double height)
        {
            if (_configStore is null)
            {
                return;
            }
            UiPreferences prefs = _configStore.LoadUiPreferences();
            prefs.ReportsSnapshotsRowHeight = height;
            _configStore.SaveUiPreferences(prefs);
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
            _monthlyFilterController?.Dispose();
            _monthlyFilterController = null;
            _liveFilterController?.Dispose();
            _liveFilterController = null;
            _monthlyPersistence?.Dispose();
            _monthlyPersistence = null;
            _livePersistence?.Dispose();
            _livePersistence = null;
        }

        private void EnsurePersistenceAttached()
        {
            if (_configStore is null)
            {
                return;
            }
            _monthlyPersistence ??= DataGridColumnPersistence.Attach(MonthlyReportsGrid, "reports.monthly", _configStore, canShowSource: () => _vm?.IsManager == true);
            _livePersistence ??= DataGridColumnPersistence.Attach(LiveReportGrid, "reports.live", _configStore, canShowSource: () => _vm?.IsManager == true);
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => Hook();
        private void OnUnloaded(object sender, RoutedEventArgs e) => Unhook();

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            Unhook();
            _monthlyFilterController?.Dispose();
            _monthlyFilterController = null;
            _liveFilterController?.Dispose();
            _liveFilterController = null;
            _vm = DataContext as OfficeShellViewModel;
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

            EnsurePersistenceAttached();
            _isHooked = true;
            _vm.MonthlyReportDataUpdated += OnMonthlyReportDataUpdated;
            ThemeManager.ThemeChanged += OnThemeChanged;

            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            _monthlyFilterController ??= new TableFilterController<MonthlyReportDisplayItem>(
                MonthlyReportsGrid,
                _vm.MonthlyReportFilterEngine,
                loc);
            _monthlyFilterController.RefreshView();

            _liveFilterController ??= new TableFilterController<ReportSnapshotDisplayItem>(
                LiveReportGrid,
                _vm.LiveReportFilterEngine,
                loc);
            _liveFilterController.ViewFiltered += OnLiveViewFiltered;
            _liveFilterController.RefreshView();

            LiveFilterStrip.ChipRemoveRequested += OnStripChipRemoveRequested;
            LiveFilterStrip.ClearAllRequested += OnStripClearAllRequested;
            RebuildCharts();
            UpdateLiveFilterStrip();
        }

        private void Unhook()
        {
            if (!_isHooked)
            {
                return;
            }
            _isHooked = false;
            CloseFinalizeConfirmation();
            if (_vm is not null)
            {
                _vm.MonthlyReportDataUpdated -= OnMonthlyReportDataUpdated;
            }
            ThemeManager.ThemeChanged -= OnThemeChanged;
            if (_liveFilterController is not null)
            {
                _liveFilterController.ViewFiltered -= OnLiveViewFiltered;
            }
            LiveFilterStrip.ChipRemoveRequested -= OnStripChipRemoveRequested;
            LiveFilterStrip.ClearAllRequested -= OnStripClearAllRequested;
        }

        private void OnMonthlyReportDataUpdated(object? sender, EventArgs e) => RebuildCharts();
        private void OnThemeChanged(object? sender, EventArgs e) => RebuildCharts();

        private void RebuildCharts()
        {
            if (_vm is null)
            {
                return;
            }
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            OperatorAreaPlot.Model = ReportChartBuilder.BuildHorizontalBarModel(
                loc.Get(LocalizationKeys.ReportChartByOperator),
                _vm.BuildOperatorAreaStats(),
                useAccentBarColor: true);
            PrinterAreaPlot.Model = ReportChartBuilder.BuildHorizontalBarModel(
                loc.Get(LocalizationKeys.ReportChartByPrinter),
                _vm.BuildPrinterAreaStats(),
                useAccentBarColor: false);
        }

        private void OnLiveViewFiltered(object? sender, EventArgs e) => UpdateLiveFilterStrip();

        private void UpdateLiveFilterStrip()
        {
            if (_vm is null || _liveFilterController is null)
            {
                return;
            }
            LiveFilterStrip.UpdateState(
                _vm.LiveReportFilterEngine.BuildActiveChips(DesktopLocalizationProvider.Instance),
                _liveFilterController.VisibleRowCount,
                _liveFilterController.TotalRowCount,
                hasMoreOrders: false,
                _vm.LiveReportFilterEngine.HasActiveFilters,
                hiddenAlertCount: 0,
                hiddenCreatedOrderCode: null);
        }

        private void OnStripChipRemoveRequested(object? sender, FilterChipSummary chip)
        {
            if (_vm is null)
            {
                return;
            }
            _vm.LiveReportFilterEngine.ClearColumnFilter(chip.ColumnKey);
        }

        private void OnStripClearAllRequested(object? sender, EventArgs e)
        {
            LiveSearchBox.Text = string.Empty;
            _vm?.LiveReportFilterEngine.ClearAllClientFilters();
        }

        private void OnLiveSearchTextChanged(object sender, TextChangedEventArgs e)
        {
            if (_vm is not null)
            {
                _vm.LiveReportFilterEngine.QuickSearchText = LiveSearchBox.Text;
            }
        }

        private async void OnReportMonthChanged(object? sender, string yearMonth)
        {
            CloseFinalizeConfirmation();
            if (_vm is not null)
            {
                try
                {
                    await _vm.LoadMonthlyReportsAsync();
                }
                catch (Exception ex)
                {
                    _configStore?.LogError("ReportsWorkspaceView OnReportMonthChanged failed: " + ex.Message);
                }
            }
        }

        private void OnFinalizeReportClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null || _vm.IsBusy)
            {
                return;
            }
            _pendingFinalizeMonth = _vm.ReportYearMonth;
            FinalizeReportConfirmBar.Message = DesktopLocalizationProvider.Instance.Format(
                LocalizationKeys.ReportFinalizeConfirm,
                _pendingFinalizeMonth);
            FinalizeReportConfirmBar.Visibility = Visibility.Visible;
            FinalizeReportConfirmBar.FocusPrimaryInput();
        }

        private async void OnFinalizeReportConfirmed(object? sender, InlineConfirmEventArgs e)
        {
            if (_vm is null || _pendingFinalizeMonth != _vm.ReportYearMonth)
            {
                CloseFinalizeConfirmation();
                return;
            }
            if (_vm.IsBusy)
            {
                return;
            }

            CloseFinalizeConfirmation();
            try
            {
                await _vm.FinalizeMonthlyReportAsync();
            }
            catch (Exception ex)
            {
                _configStore?.LogError("ReportsWorkspaceView OnFinalizeReportConfirmed failed: " + ex.Message);
            }
            finally
            {
                if (IsVisible && Keyboard.FocusedElement is null)
                {
                    FinalizeReportButton.Focus();
                }
            }
        }

        private void OnFinalizeReportCancelled(object? sender, EventArgs e)
        {
            CloseFinalizeConfirmation();
            FinalizeReportButton.Focus();
        }

        private void CloseFinalizeConfirmation()
        {
            _pendingFinalizeMonth = null;
            FinalizeReportConfirmBar.Visibility = Visibility.Collapsed;
        }

        private async void OnExportSnapshotRowXlsxClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            MonthlyReportDisplayItem? target = (sender as FrameworkElement)?.DataContext as MonthlyReportDisplayItem ?? _vm.SelectedReport;
            if (target is null)
            {
                return;
            }
            var dlg = new SaveFileDialog
            {
                Filter = "Excel Workbook (*.xlsx)|*.xlsx",
                FileName = $"printwork-report-{_vm.ReportYearMonth}-r{target.Source.RevisionNo}.xlsx",
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) == true)
            {
                try
                {
                    await _vm.ExportMonthlyXlsxAsync(target.Id, dlg.FileName);
                }
                catch (Exception ex)
                {
                    _configStore?.LogError("ReportsWorkspaceView OnExportSnapshotRowXlsxClick failed: " + ex.Message);
                }
            }
        }

        private void OnExportLiveReportClick(object sender, RoutedEventArgs e)
        {
            if (_vm is null)
            {
                return;
            }
            var dlg = new SaveFileDialog
            {
                Filter = "Excel Workbook (*.xlsx)|*.xlsx|CSV UTF-8 (*.csv)|*.csv",
                FileName = $"printwork-live-report-{_vm.ReportYearMonth}",
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) == true)
            {
                try
                {
                    var rows = ClientXlsxExporter.ResolveContextualRows(
                        LiveReportGrid.SelectedItems.OfType<ReportSnapshotDisplayItem>(),
                        LiveReportGrid.Items.OfType<ReportSnapshotDisplayItem>());
                    if (string.Equals(Path.GetExtension(dlg.FileName), ".csv", StringComparison.OrdinalIgnoreCase))
                    {
                        _vm.ExportFilteredLiveReportToCsv(dlg.FileName, rows);
                    }
                    else
                    {
                        _vm.ExportFilteredLiveReportToXlsx(dlg.FileName, rows);
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show(Window.GetWindow(this), ex.Message, DesktopLocalizationProvider.Instance.Get(LocalizationKeys.AppTitle), MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }
    }
}
