using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;

namespace PrintWork.Core.ViewModels
{
    public sealed class WorkshopShellViewModel : ObservableObject
    {
        private readonly ApiClient _apiClient;
        private readonly LocalConfigStore _configStore;
        private readonly ILocalSmbProbe _smbProbe;
        private readonly ILocalizationProvider _loc;

        private readonly HashSet<long> _urgentAlertOrderIds = new();
        private readonly Dictionary<long, List<long>> _printerMatrix = new();
        private ActorInfo _currentActor = new();
        private OrderRowItem? _selectedOrder;
        private LiveConnectionState _connectionState = LiveConnectionState.Disconnected;

        private bool _isDetailOpen = true;
        private double _detailWidth = 360.0;
        private bool _isBusy;
        private string _statusMessage = string.Empty;

        public WorkshopShellViewModel(
            ApiClient apiClient,
            LocalConfigStore configStore,
            ILocalSmbProbe smbProbe,
            ILocalizationProvider loc)
        {
            _apiClient = apiClient;
            _configStore = configStore;
            _smbProbe = smbProbe;
            _loc = loc;

            Detail = new OrderDetailViewModel(loc);
            UiPreferences prefs = _configStore.LoadUiPreferences();
            _isDetailOpen = prefs.DetailPanelOpen;
            _detailWidth = prefs.DetailPanelWidth;
        }

        public event EventHandler<string>? UrgentAlertArrived;

        public OrderDetailViewModel Detail { get; }
        public ObservableCollection<OrderRowItem> Orders { get; } = new();

        public ActorInfo CurrentActor => _currentActor;
        public string RoleLabel => _loc.Get(LocalizationKeys.RoleKey(_currentActor.RoleCode));

        // Locked invariant: the main orders DataGrid can never be collapsed or hidden.
        public bool IsMainGridVisible => true;

        public bool IsDetailOpen
        {
            get => _isDetailOpen;
            set
            {
                if (SetProperty(ref _isDetailOpen, value))
                {
                    PersistUiPreferences();
                }
            }
        }

        public double DetailWidth
        {
            get => _detailWidth;
            set => SetProperty(ref _detailWidth, Math.Max(260.0, value));
        }

        public bool IsBusy
        {
            get => _isBusy;
            private set => SetProperty(ref _isBusy, value);
        }

        public string StatusMessage
        {
            get => _statusMessage;
            private set => SetProperty(ref _statusMessage, value);
        }

        public string ConnectionBadgeText => _connectionState switch
        {
            LiveConnectionState.ConnectedSse => _loc.Get(LocalizationKeys.ConnLiveSse),
            LiveConnectionState.ConnectedWs => _loc.Get(LocalizationKeys.ConnLiveWs),
            LiveConnectionState.Connecting => _loc.Get(LocalizationKeys.ConnConnecting),
            _ => _loc.Get(LocalizationKeys.ConnFallbackPoll),
        };

        public OrderRowItem? SelectedOrder
        {
            get => _selectedOrder;
            set => SetProperty(ref _selectedOrder, value);
        }

        public IReadOnlyCollection<long> UrgentAlertOrderIds => _urgentAlertOrderIds;

        public void SetActor(ActorInfo actor)
        {
            _currentActor = actor;
            Detail.SetRole(actor.RoleCode);
            OnPropertyChanged(nameof(CurrentActor));
            OnPropertyChanged(nameof(RoleLabel));
        }

        public void SetConnectionState(LiveConnectionState state)
        {
            _connectionState = state;
            OnPropertyChanged(nameof(ConnectionBadgeText));
        }

        public void PersistUiPreferences()
        {
            UiPreferences prefs = _configStore.LoadUiPreferences();
            prefs.DetailPanelOpen = IsDetailOpen;
            prefs.DetailPanelWidth = DetailWidth;
            _configStore.SaveUiPreferences(prefs);
        }

        public async Task InitializeAsync(ActorInfo actor, CancellationToken ct = default)
        {
            SetActor(actor);
            List<PrinterRecord> printers = await _apiClient.ListPrintersAsync(ct);
            List<SimpleCatalogRecord> materials = await _apiClient.ListMaterialsAsync(ct);
            List<SimpleCatalogRecord> postProcesses = await _apiClient.ListPostProcessesAsync(ct);
            Detail.UpdateCatalogs(printers, materials, postProcesses, _printerMatrix);
            await RefreshQueueAsync(ct);
        }

        public async Task RefreshQueueAsync(CancellationToken ct = default)
        {
            IsBusy = true;
            StatusMessage = string.Empty;
            long? prevSelectedId = Detail.OrderId;
            try
            {
                OrderListResponse page = await _apiClient.ListOrdersAsync(new OrderListQuery { Limit = 50 }, ct);
                Orders.Clear();
                foreach (OrderListItemResponse item in page.Items)
                {
                    bool highlighted = _urgentAlertOrderIds.Contains(item.Id);
                    Orders.Add(new OrderRowItem(item, _loc, highlighted));
                }

                if (prevSelectedId.HasValue)
                {
                    SelectedOrder = Orders.FirstOrDefault(o => o.Id == prevSelectedId.Value);
                }
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task SelectOrderAndMarkSeenAsync(OrderRowItem? row, CancellationToken ct = default)
        {
            SelectedOrder = row;
            if (row is null)
            {
                Detail.LoadDetail(null);
                return;
            }

            try
            {
                StatusMessage = string.Empty;
                OrderDetailResponse detail = await _apiClient.GetOrderDetailAsync(row.Id, ct);
                if (detail.Order.Status == "pending" &&
                    detail.Order.FileVersion >= 1 &&
                    detail.Order.SeenAt is null)
                {
                    SeenResult seen = await _apiClient.MarkSeenAsync(detail.Order.Id, detail.Order.FileVersion, ct);
                    _urgentAlertOrderIds.Remove(detail.Order.Id);
                    if (seen.IgnoredStale)
                    {
                        detail = await _apiClient.GetOrderDetailAsync(row.Id, ct);
                    }
                    else
                    {
                        detail.Order.SeenAt = seen.SeenAt;
                        detail.Order.Revision = seen.Revision;
                    }
                }
                else
                {
                    _urgentAlertOrderIds.Remove(detail.Order.Id);
                }

                Detail.LoadDetail(detail);

                if (!string.IsNullOrWhiteSpace(detail.Order.FileRelPath))
                {
                    LocalSmbCheckResult smb = await _smbProbe.CheckFileExistsAsync(detail.Order.FileRelPath, null, ct);
                    Detail.SetLocalSmbResult(smb);
                }
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
        }

        public Task<bool> OpenSelectedFileAsync(CancellationToken ct = default)
        {
            string? path = Detail.CurrentDetail?.Order.FileRelPath;
            return _smbProbe.OpenInExplorerAsync(path, ct);
        }

        public bool OpenSelectedFile()
        {
            string? path = Detail.CurrentDetail?.Order.FileRelPath;
            return _smbProbe.OpenInExplorer(path);
        }

        // Single-click completion at the workshop without modal confirmation dialogs.
        public async Task<bool> CompleteSelectedOrderOneClickAsync(CancellationToken ct = default)
        {
            if (Detail.CurrentDetail is null)
            {
                return false;
            }

            IsBusy = true;
            try
            {
                OrderDetailResponse updated = await _apiClient.CompleteOrderAsync(
                    Detail.CurrentDetail.Order.Id,
                    Detail.CurrentDetail.Order.Revision,
                    null,
                    null,
                    ct);
                _urgentAlertOrderIds.Remove(updated.Order.Id);
                Detail.LoadDetail(updated);
                await RefreshQueueAsync(ct);
                StatusMessage = _loc.Get(LocalizationKeys.MsgCompleted);
                return true;
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
                return false;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task HandleServerEventAsync(ServerEventMessage ev, CancellationToken ct = default)
        {
            if (string.Equals(ev.Type, "order_urgent_alert", StringComparison.Ordinal))
            {
                if (ev.OrderId.HasValue)
                {
                    _urgentAlertOrderIds.Add(ev.OrderId.Value);
                }
                string msg = string.IsNullOrWhiteSpace(ev.AlertKind)
                    ? _loc.Get(LocalizationKeys.TrayUrgentTitle)
                    : _loc.Get(LocalizationKeys.AlertKindKey(ev.AlertKind!));
                UrgentAlertArrived?.Invoke(this, msg);
                await RefreshQueueAsync(ct);
            }
            else if (string.Equals(ev.Type, "orders_changed", StringComparison.Ordinal))
            {
                await RefreshQueueAsync(ct);
            }
        }
    }
}
