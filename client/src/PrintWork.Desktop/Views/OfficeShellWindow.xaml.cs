using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Hardcodet.Wpf.TaskbarNotification;
using Microsoft.Win32;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Views
{
    public partial class OfficeShellWindow : Window
    {
        private readonly OfficeShellViewModel _vm;
        private readonly LocalConfigStore _configStore;
        private readonly SseEventListener _events;
        private readonly App _app;
        private readonly Func<Task> _onLogout;
        private readonly IDisposable _gridPersistence;
        private bool _suppressSelectionChanged;

        public OfficeShellWindow(
            OfficeShellViewModel vm,
            ApiClient apiClient,
            LocalConfigStore configStore,
            SseEventListener events,
            App app,
            Func<Task> onLogout)
        {
            InitializeComponent();
            _vm = vm;
            _configStore = configStore;
            _events = events;
            _app = app;
            _onLogout = onLogout;
            DataContext = vm;
            VersionText.Text = $"v{apiClient.ClientVersion}";

            _gridPersistence = DataGridColumnPersistence.Attach(OfficeOrdersGrid, "office", configStore);
            ApplyPanelVisibility();
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            _vm.UrgentAlertArrived += OnUrgentAlertArrived;

            _events.ConnectionStateChanged += OnConnectionStateChanged;
            _events.EventReceived += OnServerEventReceived;
            _events.FallbackPollRequested += OnFallbackPollRequested;

            Closed += OnWindowClosed;
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(OfficeShellViewModel.IsDropzoneOpen) ||
                e.PropertyName == nameof(OfficeShellViewModel.IsDetailOpen))
            {
                ApplyPanelVisibility();
            }
        }

        private void ApplyPanelVisibility()
        {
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

        private void OnDropzoneSplitterDragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (_vm.IsDropzoneOpen && DropzoneColumn.ActualWidth >= 180)
            {
                _vm.DropzoneWidth = DropzoneColumn.ActualWidth;
                _vm.PersistUiPreferences();
            }
        }

        private void OnDetailSplitterDragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (_vm.IsDetailOpen && DetailColumn.ActualWidth >= 260)
            {
                _vm.DetailWidth = DetailColumn.ActualWidth;
                _vm.PersistUiPreferences();
            }
        }

        private void OnConnectionStateChanged(object? sender, LiveConnectionState state)
        {
            Dispatcher.Invoke(() => _vm.SetConnectionState(state));
        }

        private void OnServerEventReceived(object? sender, ServerEventMessage ev)
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    await _vm.HandleServerEventAsync(ev);
                }
                catch (Exception ex)
                {
                    _configStore.LogWarning($"Office event refresh error: {ex.Message}");
                }
            }));
        }

        private void OnFallbackPollRequested(object? sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    await _vm.RefreshAllOrdersTabAsync();
                }
                catch (Exception ex)
                {
                    _configStore.LogWarning($"Office fallback poll error: {ex.Message}");
                }
            }));
        }

        private async void OnRefreshClick(object sender, RoutedEventArgs e)
        {
            await _vm.RefreshAllOrdersTabAsync();
        }

        private void OnSettingsClick(object sender, RoutedEventArgs e)
        {
            _app.OpenSettingsModal(this);
        }

        private async void OnLogoutClick(object sender, RoutedEventArgs e)
        {
            await _onLogout();
        }

        private async void OnOrderSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSelectionChanged)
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

        private async void OnApplyFiltersClick(object sender, RoutedEventArgs e)
        {
            await _vm.LoadOrdersAsync(resetCursor: true);
        }

        private async void OnClearFiltersClick(object sender, RoutedEventArgs e)
        {
            _vm.ClearFilters();
            await _vm.LoadOrdersAsync(resetCursor: true);
        }

        private async void OnLoadMoreClick(object sender, RoutedEventArgs e)
        {
            await _vm.LoadOrdersAsync(resetCursor: false);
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
        {
            DropzoneDropTarget.BorderThickness = new Thickness(1);
        }

        private async void OnDropzoneDrop(object sender, DragEventArgs e)
        {
            DropzoneDropTarget.BorderThickness = new Thickness(1);
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                return;
            }
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
            {
                await _vm.StageDropzoneLocalPathsAsync(files, isDirectoryCheck: Directory.Exists);
            }
        }

        private async void OnDropzoneBrowseClick(object sender, MouseButtonEventArgs e)
        {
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
            if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
            {
                await _vm.StageDropzoneLocalPathsAsync(dlg.FileNames, isDirectoryCheck: Directory.Exists);
            }
        }

        private async void OnCreateBatchDraftClick(object sender, RoutedEventArgs e)
        {
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            List<DropzoneRowItem> selectedRows = _vm.DropzoneFiles
                .Where(d => d.IsSelected)
                .ToList();
            if (selectedRows.Count == 0)
            {
                _vm.SetStatusMessage(loc.Get(LocalizationKeys.MsgDropzoneNothingSelected));
                return;
            }

            List<string> paths = selectedRows
                .Where(d => d.IsSelectableForDraft)
                .Select(d => d.RelPath)
                .ToList();
            if (paths.Count == 0)
            {
                _vm.SetStatusMessage(loc.Get(LocalizationKeys.MsgDropzoneNoSelectableFiles));
                return;
            }
            await _vm.CreateBatchDraftsFromDropzoneAsync(paths);
        }

        private async void OnRemoveDropzoneClick(object sender, RoutedEventArgs e)
        {
            List<string> paths = _vm.DropzoneFiles
                .Where(d => d.IsSelected)
                .Select(d => d.RelPath)
                .ToList();
            await _vm.RemoveDropzoneFilesAsync(paths);
        }

        private async void OnNewManualOrderClick(object sender, RoutedEventArgs e)
        {
            var dlg = new ManualOrderDialog(_vm.Printers, _vm.Materials) { Owner = this };
            if (dlg.ShowDialog() == true && dlg.ResultRequest is not null)
            {
                await _vm.CreateManualOrderAsync(dlg.ResultRequest);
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

            var dlg = new ReasonDialog(defaultCode) { Owner = this };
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
            if (!PromptReasonIfNeeded(_vm.Detail.RequiresReasonForPatch, "data_entry_correction", out string? rc, out string? rt))
            {
                return;
            }
            await _vm.SaveSelectedOrderPatchAsync(rc, rt);
        }

        private async void OnPublishOrderClick(object sender, RoutedEventArgs e)
        {
            await _vm.PublishSelectedOrderAsync();
        }

        private async void OnDuplicateOrderClick(object sender, RoutedEventArgs e)
        {
            await _vm.DuplicateSelectedOrderAsync();
        }

        private async void OnReplaceFileClick(object sender, RoutedEventArgs e)
        {
            var dlg = new ReplaceFileDialog(_vm.DropzoneFiles, _vm.Detail.RequiresReasonForLifecycle) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                await _vm.ReplaceFileAsync(dlg.SelectedDropzoneRelPath, dlg.SelectedReasonCode, dlg.EnteredReasonText);
            }
        }

        private async void OnChangePrinterClick(object sender, RoutedEventArgs e)
        {
            var dlg = new ChangePrinterDialog(
                _vm.Printers,
                _vm.Detail.CurrentDetail?.Order.PrinterId,
                _vm.Detail.RequiresReasonForLifecycle)
            {
                Owner = this,
            };
            if (dlg.ShowDialog() == true)
            {
                await _vm.ChangePrinterAsync(dlg.SelectedPrinterId, dlg.SelectedReasonCode, dlg.EnteredReasonText);
            }
        }

        private async void OnCompleteOnBehalfClick(object sender, RoutedEventArgs e)
        {
            if (!PromptReasonIfNeeded(_vm.Detail.RequiresReasonForComplete, "late_completion_cover", out string? rc, out string? rt))
            {
                return;
            }
            await _vm.CompleteSelectedOrderAsync(rc, rt);
        }

        private async void OnReopenOrderClick(object sender, RoutedEventArgs e)
        {
            if (!PromptReasonIfNeeded(_vm.Detail.RequiresReasonForLifecycle, "print_defect_reprint", out string? rc, out string? rt))
            {
                return;
            }
            await _vm.ReopenSelectedOrderAsync(rc, rt);
        }

        private async void OnCancelOrderClick(object sender, RoutedEventArgs e)
        {
            bool require = _vm.Detail.IsPublished && _vm.Detail.RequiresReasonForLifecycle;
            if (!PromptReasonIfNeeded(require, "customer_cancelled", out string? rc, out string? rt))
            {
                return;
            }
            await _vm.CancelSelectedOrderAsync(rc, rt);
        }

        private async void OnSoftDeleteOrderClick(object sender, RoutedEventArgs e)
        {
            if (!PromptReasonIfNeeded(_vm.Detail.RequiresReasonForLifecycle, "duplicate_order", out string? rc, out string? rt))
            {
                return;
            }
            await _vm.SoftDeleteSelectedOrderAsync(rc, rt);
        }

        private async void OnRefreshReportsClick(object sender, RoutedEventArgs e)
        {
            await _vm.LoadMonthlyReportsAsync();
        }

        private async void OnFinalizeReportClick(object sender, RoutedEventArgs e)
        {
            await _vm.FinalizeMonthlyReportAsync();
        }

        private async void OnExportSelectedReportXlsxClick(object sender, RoutedEventArgs e)
        {
            if (_vm.SelectedReport is null)
            {
                return;
            }
            var dlg = new SaveFileDialog
            {
                Filter = "Excel Workbook (*.xlsx)|*.xlsx",
                FileName = $"printwork-report-{_vm.ReportYearMonth}-r{_vm.SelectedReport.Source.RevisionNo}.xlsx",
            };
            if (dlg.ShowDialog(this) == true)
            {
                await _vm.ExportMonthlyXlsxAsync(_vm.SelectedReport.Id, dlg.FileName);
            }
        }

        private async void OnExportFilteredXlsxClick(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                Filter = "Excel Workbook (*.xlsx)|*.xlsx",
                FileName = "printwork-orders-export.xlsx",
            };
            if (dlg.ShowDialog(this) == true)
            {
                await _vm.ExportFilteredXlsxAsync(dlg.FileName);
            }
        }

        private async void OnAddPrinterClick(object sender, RoutedEventArgs e) => await _vm.Admin.AddPrinterAsync();
        private async void OnTogglePrinterClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is PrinterRecord p)
            {
                await _vm.Admin.TogglePrinterActiveAsync(p);
            }
        }

        private async void OnAddMaterialClick(object sender, RoutedEventArgs e) => await _vm.Admin.AddMaterialAsync();
        private async void OnToggleMaterialClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is SimpleCatalogRecord m)
            {
                await _vm.Admin.ToggleSimpleItemActiveAsync("materials", m);
            }
        }

        private async void OnAddPostProcessClick(object sender, RoutedEventArgs e) => await _vm.Admin.AddPostProcessAsync();
        private async void OnTogglePostProcessClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is SimpleCatalogRecord pp)
            {
                await _vm.Admin.ToggleSimpleItemActiveAsync("post-processes", pp);
            }
        }

        private async void OnCompatPrinterChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_vm.Admin.IsLoadingAdminData && _vm.Admin.SelectedCompatPrinter is not null)
            {
                await _vm.Admin.LoadPrinterMaterialsAsync(_vm.Admin.SelectedCompatPrinter.Id);
            }
        }

        private async void OnSaveCompatMatrixClick(object sender, RoutedEventArgs e) => await _vm.Admin.SavePrinterMaterialsAsync();
        private async void OnSaveRetentionClick(object sender, RoutedEventArgs e) => await _vm.Admin.SaveRetentionDaysAsync();
        private async void OnRefreshAdminClick(object sender, RoutedEventArgs e) => await _vm.Admin.LoadAdminDataAsync();
        private async void OnRevokeAllSessionsClick(object sender, RoutedEventArgs e) => await _vm.Admin.RevokeAllSessionsAsync();
        private async void OnRevokeSessionClick(object sender, RoutedEventArgs e)
        {
            if ((sender as FrameworkElement)?.DataContext is SessionDisplayItem s)
            {
                await _vm.Admin.RevokeSessionAsync(s.Id);
            }
        }

        private void OnUrgentAlertArrived(object? sender, string message)
        {
            Dispatcher.Invoke(() =>
            {
                _app.ShowTrayBalloon(
                    DesktopLocalizationProvider.Instance.Get(LocalizationKeys.TrayUrgentTitle),
                    message,
                    BalloonIcon.Warning);
            });
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            _gridPersistence.Dispose();
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.UrgentAlertArrived -= OnUrgentAlertArrived;
            _events.ConnectionStateChanged -= OnConnectionStateChanged;
            _events.EventReceived -= OnServerEventReceived;
            _events.FallbackPollRequested -= OnFallbackPollRequested;
        }
    }
}
