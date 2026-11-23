using System;
using System.ComponentModel;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Hardcodet.Wpf.TaskbarNotification;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Views
{
    public partial class WorkshopShellWindow : Window
    {
        private readonly WorkshopShellViewModel _vm;
        private readonly LocalConfigStore _configStore;
        private readonly SseEventListener _events;
        private readonly App _app;
        private readonly Func<Task> _onLogout;
        private readonly IDisposable _gridPersistence;
        private bool _suppressSelectionChanged;

        public WorkshopShellWindow(
            WorkshopShellViewModel vm,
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

            _gridPersistence = DataGridColumnPersistence.Attach(WorkshopOrdersGrid, "workshop", configStore);
            ApplyDetailDrawerVisibility();
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            _vm.UrgentAlertArrived += OnUrgentAlertArrived;

            _events.ConnectionStateChanged += OnConnectionStateChanged;
            _events.EventReceived += OnServerEventReceived;
            _events.FallbackPollRequested += OnFallbackPollRequested;

            Closed += OnWindowClosed;
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(WorkshopShellViewModel.IsDetailOpen))
            {
                ApplyDetailDrawerVisibility();
            }
        }

        private void ApplyDetailDrawerVisibility()
        {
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

        private void OnDetailSplitterDragCompleted(object sender, DragCompletedEventArgs e)
        {
            if (_vm.IsDetailOpen && DetailColumn.ActualWidth >= 260)
            {
                _vm.DetailWidth = DetailColumn.ActualWidth;
                _vm.PersistUiPreferences();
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

        private void OnConnectionStateChanged(object? sender, LiveConnectionState state)
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                _vm.SetConnectionState(state);
                if (state == LiveConnectionState.ConnectedSse || state == LiveConnectionState.ConnectedWs)
                {
                    try
                    {
                        await _vm.FlushOutboxAndRefreshAsync();
                    }
                    catch (Exception ex)
                    {
                        _configStore.LogWarning($"Workshop reconnect sync error: {ex.Message}");
                    }
                }
            }));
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
                    _configStore.LogWarning($"Workshop event refresh error: {ex.Message}");
                }
            }));
        }

        private void OnFallbackPollRequested(object? sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                try
                {
                    await _vm.FlushOutboxAndRefreshAsync();
                }
                catch (Exception ex)
                {
                    _configStore.LogWarning($"Workshop fallback poll error: {ex.Message}");
                }
            }));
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
                await _vm.SelectOrderAndMarkSeenAsync(WorkshopOrdersGrid.SelectedItem as OrderRowItem);
            }
            finally
            {
                _suppressSelectionChanged = false;
            }
        }

        private async void OnOpenFileClick(object sender, RoutedEventArgs e)
        {
            await _vm.OpenSelectedFileAsync();
        }

        private async void OnCompleteOneClick(object sender, RoutedEventArgs e)
        {
            await _vm.CompleteSelectedOrderOneClickAsync();
        }

        private async void OnRefreshClick(object sender, RoutedEventArgs e)
        {
            await _vm.RefreshQueueAsync();
        }

        private void OnSettingsClick(object sender, RoutedEventArgs e)
        {
            _app.OpenSettingsModal(this);
        }

        private async void OnLogoutClick(object sender, RoutedEventArgs e)
        {
            if (_vm.HasPendingSyncForLogout)
            {
                ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                MessageBoxResult confirm = MessageBox.Show(
                    this,
                    loc.Get(LocalizationKeys.MsgLogoutPendingOutboxConfirm),
                    loc.Get(LocalizationKeys.TrayUrgentTitle),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes)
                {
                    return;
                }
            }
            await _onLogout();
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
