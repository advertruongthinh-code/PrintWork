using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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
        private List<OfflineOutboxItem> _outbox = new();
        private Dictionary<long, OrderDetailResponse> _cachedDetails = new();
        private ActorInfo _currentActor = new();
        private OrderRowItem? _selectedOrder;
        private LiveConnectionState _connectionState = LiveConnectionState.Disconnected;

        private bool _isDetailOpen = true;
        private double _detailWidth = 360.0;
        private bool _isBusy;
        private bool _isOfflineMode;
        private string _statusMessage = string.Empty;
        private int _outboxSyncRunning;
        private int _outboxResyncRequested;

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
            DismissConflictCommand = new RelayCommand(DismissSelectedConflict);
        }

        public event EventHandler<string>? UrgentAlertArrived;

        public IRelayCommand DismissConflictCommand { get; }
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

        public bool IsOfflineMode
        {
            get => _isOfflineMode;
            private set
            {
                if (SetProperty(ref _isOfflineMode, value))
                {
                    OnPropertyChanged(nameof(ConnectionBadgeText));
                    OnPropertyChanged(nameof(ShowOfflineOrOutboxBanner));
                    OnPropertyChanged(nameof(OfflineBannerText));
                }
            }
        }

        public string StatusMessage
        {
            get => _statusMessage;
            private set => SetProperty(ref _statusMessage, value);
        }

        public string ConnectionBadgeText => IsOfflineMode
            ? _loc.Get(LocalizationKeys.ConnOfflineWorkshop)
            : _connectionState switch
            {
                LiveConnectionState.ConnectedSse => _loc.Get(LocalizationKeys.ConnLiveSse),
                LiveConnectionState.ConnectedWs => _loc.Get(LocalizationKeys.ConnLiveWs),
                LiveConnectionState.Connecting => _loc.Get(LocalizationKeys.ConnConnecting),
                _ => _loc.Get(LocalizationKeys.ConnFallbackPoll),
            };

        public int PendingOutboxCount => _outbox.Count(o =>
            string.Equals(o.SyncState, OfflineOutboxItem.SyncStatePending, StringComparison.Ordinal));

        public int ConflictOutboxCount => _outbox.Count(o =>
            string.Equals(o.SyncState, OfflineOutboxItem.SyncStateConflict, StringComparison.Ordinal));

        public bool HasPendingOrConflictOutbox => _outbox.Count > 0;
        public bool HasOutboxConflicts => ConflictOutboxCount > 0;
        public bool ShowOfflineOrOutboxBanner => IsOfflineMode || HasPendingOrConflictOutbox;
        public bool HasPendingSyncForLogout => PendingOutboxCount > 0;

        public string OutboxSummaryText => HasPendingOrConflictOutbox
            ? _loc.Format(LocalizationKeys.OfflineBannerPendingSync, PendingOutboxCount, ConflictOutboxCount)
            : string.Empty;

        public string OfflineBannerText => IsOfflineMode
            ? _loc.Get(LocalizationKeys.OfflineBannerTitle)
            : (HasOutboxConflicts
                ? _loc.Format(LocalizationKeys.OfflineConflictBanner, ConflictOutboxCount)
                : OutboxSummaryText);

        public bool CanDismissSelectedConflict => SelectedConflictOutboxItem is not null;
        public string SelectedConflictMessage => SelectedConflictOutboxItem?.LastError ?? string.Empty;

        public OrderRowItem? SelectedOrder
        {
            get => _selectedOrder;
            set
            {
                if (SetProperty(ref _selectedOrder, value))
                {
                    OnPropertyChanged(nameof(CanDismissSelectedConflict));
                    OnPropertyChanged(nameof(SelectedConflictMessage));
                }
            }
        }

        public IReadOnlyCollection<long> UrgentAlertOrderIds => _urgentAlertOrderIds;

        private OfflineOutboxItem? SelectedConflictOutboxItem
        {
            get
            {
                long? orderId = Detail.OrderId ?? SelectedOrder?.Id;
                if (!orderId.HasValue)
                {
                    return null;
                }
                return _outbox.FirstOrDefault(o =>
                    o.OrderId == orderId.Value &&
                    string.Equals(o.SyncState, OfflineOutboxItem.SyncStateConflict, StringComparison.Ordinal));
            }
        }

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
            _outbox = _configStore.LoadOfflineOutbox(actor.Username);
            OrdersCacheSnapshot cachedOrders = _configStore.LoadOrdersCache(actor.Username);
            _cachedDetails = cachedOrders.CachedOrderDetails ?? new Dictionary<long, OrderDetailResponse>();
            NotifyOutboxProperties();

            List<PrinterRecord> printers;
            List<SimpleCatalogRecord> materials;
            List<SimpleCatalogRecord> postProcesses;
            try
            {
                printers = await _apiClient.ListPrintersAsync(ct);
                materials = await _apiClient.ListMaterialsAsync(ct);
                postProcesses = await _apiClient.ListPostProcessesAsync(ct);
                _configStore.SaveCatalogsCache(new CatalogCacheSnapshot
                {
                    CachedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Printers = printers,
                    Materials = materials,
                    PostProcesses = postProcesses,
                });
            }
            catch (Exception ex) when (ApiClient.IsTransientNetworkOrGatewayError(ex))
            {
                IsOfflineMode = true;
                CatalogCacheSnapshot cachedCats = _configStore.LoadCatalogsCache();
                printers = cachedCats.Printers;
                materials = cachedCats.Materials;
                postProcesses = cachedCats.PostProcesses;
                StatusMessage = _loc.Get(LocalizationKeys.OfflineBannerTitle);
            }

            Detail.UpdateCatalogs(printers, materials, postProcesses, _printerMatrix);
            await RefreshQueueAsync(ct);
            if (!IsOfflineMode && PendingOutboxCount > 0)
            {
                await FlushOutboxAsync(ct);
            }
        }

        public async Task RefreshQueueAsync(CancellationToken ct = default)
        {
            IsBusy = true;
            StatusMessage = string.Empty;
            try
            {
                OrderListResponse page = await _apiClient.ListOrdersAsync(new OrderListQuery { Limit = 50 }, ct);
                IsOfflineMode = false;
                if (!string.IsNullOrWhiteSpace(_currentActor.Username))
                {
                    _configStore.SaveOrdersCache(_currentActor.Username, new OrdersCacheSnapshot
                    {
                        CachedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Items = page.Items,
                        CachedOrderDetails = _cachedDetails,
                    });
                }
                RebuildOrdersFromItems(page.Items);
            }
            catch (Exception ex) when (ApiClient.IsTransientNetworkOrGatewayError(ex))
            {
                IsOfflineMode = true;
                if (Orders.Count == 0 && !string.IsNullOrWhiteSpace(_currentActor.Username))
                {
                    OrdersCacheSnapshot cached = _configStore.LoadOrdersCache(_currentActor.Username);
                    RebuildOrdersFromItems(cached.Items);
                }
                else
                {
                    ReapplyOutboxOverlays();
                }
                StatusMessage = _loc.Get(LocalizationKeys.OfflineBannerTitle);
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc, _configStore.LoadConfig().ServerBaseUrl);
            }
            finally
            {
                NotifyOutboxProperties();
                IsBusy = false;
            }
        }

        public async Task SelectOrderAndMarkSeenAsync(OrderRowItem? row, CancellationToken ct = default)
        {
            SelectedOrder = row;
            if (row is null)
            {
                Detail.LoadDetail(null);
                NotifyOutboxProperties();
                return;
            }

            try
            {
                StatusMessage = string.Empty;
                OrderDetailResponse detail = await _apiClient.GetOrderDetailAsync(row.Id, ct);
                IsOfflineMode = false;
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

                _cachedDetails[detail.Order.Id] = detail;
                if (!string.IsNullOrWhiteSpace(_currentActor.Username))
                {
                    _configStore.SaveOrdersCache(_currentActor.Username, new OrdersCacheSnapshot
                    {
                        CachedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Items = Orders.Select(o => o.Source).ToList(),
                        CachedOrderDetails = _cachedDetails,
                    });
                }
                Detail.LoadDetail(detail);
            }
            catch (Exception ex) when (ApiClient.IsTransientNetworkOrGatewayError(ex))
            {
                IsOfflineMode = true;
                if (!_cachedDetails.TryGetValue(row.Id, out OrderDetailResponse? fallback) || fallback is null)
                {
                    fallback = new OrderDetailResponse
                    {
                        Order = row.Source,
                        NasStatus = row.Source.NasStatus,
                        PostProcessIds = new List<long>(),
                        FileVersions = new List<OrderFileVersionRecord>(),
                        Events = new List<OrderEventRecord>(),
                    };
                }
                Detail.LoadDetail(fallback);
                StatusMessage = _loc.Get(LocalizationKeys.OfflineBannerTitle);
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc, _configStore.LoadConfig().ServerBaseUrl);
            }
            finally
            {
                NotifyOutboxProperties();
            }

            string? fileRelPath = Detail.CurrentDetail?.Order.FileRelPath;
            if (!string.IsNullOrWhiteSpace(fileRelPath))
            {
                LocalSmbCheckResult smb = await _smbProbe.CheckFileExistsAsync(fileRelPath, null, ct);
                Detail.SetLocalSmbResult(smb);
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
            OrderDetailResponse? current = Detail.CurrentDetail;
            if (current is null)
            {
                return false;
            }

            OfflineOutboxItem? existing = _outbox.FirstOrDefault(o => o.OrderId == current.Order.Id);
            if (existing is not null)
            {
                if (string.Equals(existing.SyncState, OfflineOutboxItem.SyncStateConflict, StringComparison.Ordinal))
                {
                    StatusMessage = _loc.Get(LocalizationKeys.ErrorKey("offline_complete_conflict"));
                    return false;
                }
                StatusMessage = _loc.Get(LocalizationKeys.MsgOfflineCompleteQueued);
                return true;
            }

            IsBusy = true;
            try
            {
                if (!IsOfflineMode)
                {
                    try
                    {
                        OrderDetailResponse updated = await _apiClient.CompleteOrderAsync(
                            current.Order.Id,
                            current.Order.Revision,
                            null,
                            null,
                            ct);
                        _urgentAlertOrderIds.Remove(updated.Order.Id);
                        _cachedDetails[updated.Order.Id] = updated;
                        Detail.LoadDetail(updated);
                        await RefreshQueueAsync(ct);
                        StatusMessage = _loc.Get(LocalizationKeys.MsgCompleted);
                        return true;
                    }
                    catch (Exception ex) when (ApiClient.IsTransientNetworkOrGatewayError(ex))
                    {
                        IsOfflineMode = true;
                    }
                }

                EnqueueOfflineComplete(current.Order);
                return true;
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc, _configStore.LoadConfig().ServerBaseUrl);
                return false;
            }
            finally
            {
                NotifyOutboxProperties();
                IsBusy = false;
            }
        }

        public async Task FlushOutboxAndRefreshAsync(CancellationToken ct = default)
        {
            await FlushOutboxAsync(ct);
            await RefreshQueueAsync(ct);
        }

        public async Task FlushOutboxAsync(CancellationToken ct = default)
        {
            if (Interlocked.CompareExchange(ref _outboxSyncRunning, 1, 0) != 0)
            {
                Interlocked.Exchange(ref _outboxResyncRequested, 1);
                return;
            }

            try
            {
                do
                {
                    Interlocked.Exchange(ref _outboxResyncRequested, 0);
                    await FlushOutboxPassAsync(ct);
                }
                while (Volatile.Read(ref _outboxResyncRequested) == 1 && !ct.IsCancellationRequested);
            }
            finally
            {
                Interlocked.Exchange(ref _outboxSyncRunning, 0);
            }
        }

        public void DismissSelectedConflict()
        {
            long? orderId = Detail.OrderId ?? SelectedOrder?.Id;
            if (!orderId.HasValue || string.IsNullOrWhiteSpace(_currentActor.Username))
            {
                return;
            }
            int removed = _outbox.RemoveAll(o =>
                o.OrderId == orderId.Value &&
                string.Equals(o.SyncState, OfflineOutboxItem.SyncStateConflict, StringComparison.Ordinal));
            if (removed > 0)
            {
                _urgentAlertOrderIds.Remove(orderId.Value);
                _configStore.SaveOfflineOutbox(_currentActor.Username, _outbox);
                ReapplyOutboxOverlays();
                NotifyOutboxProperties();
                StatusMessage = string.Empty;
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

        private void EnqueueOfflineComplete(OrderRecord order)
        {
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var item = new OfflineOutboxItem
            {
                ClientOpId = "op-" + Guid.NewGuid().ToString("N"),
                Username = _currentActor.Username,
                OrderId = order.Id,
                OrderCode = order.Code,
                ExpectedRevision = order.Revision,
                ExpectedFileVersion = order.FileVersion,
                ClientCompletedAtMs = nowMs,
                QueuedAtMs = nowMs,
                RetryCount = 0,
                SyncState = OfflineOutboxItem.SyncStatePending,
                LastError = null,
            };
            _outbox.Add(item);
            if (!string.IsNullOrWhiteSpace(_currentActor.Username))
            {
                _configStore.SaveOfflineOutbox(_currentActor.Username, _outbox);
            }
            ReapplyOutboxOverlays();
            StatusMessage = _loc.Get(LocalizationKeys.MsgOfflineCompleteQueued);
        }

        private async Task FlushOutboxPassAsync(CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_currentActor.Username))
            {
                return;
            }

            List<OfflineOutboxItem> pending = _outbox
                .Where(o => string.Equals(o.SyncState, OfflineOutboxItem.SyncStatePending, StringComparison.Ordinal))
                .OrderBy(o => o.QueuedAtMs)
                .ToList();
            if (pending.Count == 0)
            {
                return;
            }

            int synced = 0;
            int conflicts = 0;
            bool hitTransient = false;

            foreach (OfflineOutboxItem item in pending)
            {
                try
                {
                    OrderDetailResponse updated = await _apiClient.CompleteOrderOfflineAsync(
                        item.OrderId,
                        item.ExpectedRevision,
                        item.ClientOpId,
                        item.ExpectedFileVersion,
                        item.ClientCompletedAtMs,
                        ct);
                    _outbox.Remove(item);
                    _urgentAlertOrderIds.Remove(item.OrderId);
                    _cachedDetails[item.OrderId] = updated;
                    if (Detail.OrderId == item.OrderId)
                    {
                        Detail.LoadDetail(updated);
                    }
                    _configStore.SaveOfflineOutbox(_currentActor.Username, _outbox);
                    IsOfflineMode = false;
                    synced++;
                }
                catch (Exception ex) when (ApiClient.IsTransientNetworkOrGatewayError(ex))
                {
                    item.RetryCount++;
                    item.LastError = ViewModelHelpers.TranslateException(ex, _loc, _configStore.LoadConfig().ServerBaseUrl);
                    _configStore.SaveOfflineOutbox(_currentActor.Username, _outbox);
                    IsOfflineMode = true;
                    hitTransient = true;
                    break;
                }
                catch (ApiException apiEx) when (apiEx.StatusCode == HttpStatusCode.Unauthorized)
                {
                    _configStore.ClearPersistedSession(_currentActor.Username);
                    StatusMessage = ViewModelHelpers.TranslateException(apiEx, _loc);
                    break;
                }
                catch (ApiException apiEx) when ((int)apiEx.StatusCode == 426)
                {
                    StatusMessage = ViewModelHelpers.TranslateException(apiEx, _loc);
                    break;
                }
                catch (ApiException apiEx) when (
                    apiEx.StatusCode == HttpStatusCode.Conflict ||
                    apiEx.StatusCode == HttpStatusCode.Forbidden ||
                    apiEx.StatusCode == HttpStatusCode.NotFound ||
                    (int)apiEx.StatusCode == 422)
                {
                    item.SyncState = OfflineOutboxItem.SyncStateConflict;
                    item.LastError = ViewModelHelpers.TranslateException(apiEx, _loc);
                    _urgentAlertOrderIds.Add(item.OrderId);
                    _configStore.SaveOfflineOutbox(_currentActor.Username, _outbox);
                    IsOfflineMode = false;
                    conflicts++;
                    UrgentAlertArrived?.Invoke(this, _loc.Get(LocalizationKeys.AlertKindKey("offline_conflict")));
                }
                catch (Exception ex)
                {
                    _configStore.LogError($"Outbox sync error for order {item.OrderId}: {ex}");
                    StatusMessage = ViewModelHelpers.TranslateException(ex, _loc, _configStore.LoadConfig().ServerBaseUrl);
                    break;
                }
            }

            ReapplyOutboxOverlays();
            NotifyOutboxProperties();

            if (!hitTransient && (synced > 0 || conflicts > 0))
            {
                await RefreshQueueAsync(ct);
            }

            if (conflicts > 0)
            {
                StatusMessage = _loc.Format(LocalizationKeys.MsgOfflineConflictDetected, conflicts);
            }
            else if (synced > 0)
            {
                StatusMessage = _loc.Format(LocalizationKeys.MsgOfflineSynced, synced);
            }
        }

        private void RebuildOrdersFromItems(IReadOnlyList<OrderListItemResponse> items)
        {
            long? prevSelectedId = Detail.OrderId ?? SelectedOrder?.Id;
            Orders.Clear();
            foreach (OrderListItemResponse item in items)
            {
                OfflineOutboxItem? queued = _outbox.FirstOrDefault(o => o.OrderId == item.Id);
                string? statusOverride = null;
                bool isConflict = false;
                if (queued is not null)
                {
                    if (string.Equals(queued.SyncState, OfflineOutboxItem.SyncStateConflict, StringComparison.Ordinal))
                    {
                        statusOverride = _loc.Get(LocalizationKeys.StatusOfflineConflict);
                        isConflict = true;
                    }
                    else if (string.Equals(queued.SyncState, OfflineOutboxItem.SyncStatePending, StringComparison.Ordinal))
                    {
                        statusOverride = _loc.Get(LocalizationKeys.StatusPendingSync);
                    }
                }
                bool highlighted = _urgentAlertOrderIds.Contains(item.Id);
                Orders.Add(new OrderRowItem(item, _loc, highlighted, statusOverride, isConflict));
            }

            if (prevSelectedId.HasValue)
            {
                SelectedOrder = Orders.FirstOrDefault(o => o.Id == prevSelectedId.Value);
            }
        }

        private void ReapplyOutboxOverlays()
        {
            RebuildOrdersFromItems(Orders.Select(o => o.Source).ToList());
        }

        private void NotifyOutboxProperties()
        {
            OnPropertyChanged(nameof(PendingOutboxCount));
            OnPropertyChanged(nameof(ConflictOutboxCount));
            OnPropertyChanged(nameof(HasPendingOrConflictOutbox));
            OnPropertyChanged(nameof(HasOutboxConflicts));
            OnPropertyChanged(nameof(ShowOfflineOrOutboxBanner));
            OnPropertyChanged(nameof(HasPendingSyncForLogout));
            OnPropertyChanged(nameof(OutboxSummaryText));
            OnPropertyChanged(nameof(OfflineBannerText));
            OnPropertyChanged(nameof(CanDismissSelectedConflict));
            OnPropertyChanged(nameof(SelectedConflictMessage));
        }
    }
}
