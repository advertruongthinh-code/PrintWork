using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;

namespace PrintWork.Core.ViewModels
{
    public sealed class WorkshopShellViewModel : ObservableObject
    {
        private readonly ApiClient _apiClient;
        private readonly LocalConfigStore _configStore;
        private readonly ILocalSmbProbe _smbProbe;
        private const long WorkshopFileCheckLifetimeMs = 60_000;
        private readonly Dictionary<long, (int Version, string? Path, string NasState, long? NasCheckedAt,
            long CheckedAt, LocalSmbCheckResult Result)> _kanbanFileChecks = new();
        private int _detailRequest;
        private readonly ILocalizationProvider _loc;
        private readonly Func<DateTimeOffset> _clock;
        private readonly Guid? _deploymentId;
        private readonly long? _sessionId;

        private readonly HashSet<long> _urgentAlertOrderIds = new();
        private readonly Dictionary<long, StagedOrderSnapshot> _stagedSelections = new();
        private readonly HashSet<string> _seenAlertKeys = new(StringComparer.Ordinal);
        private long? _alertHighWaterEventId;
        private bool _isSubmittingBatch;
        private readonly Dictionary<long, List<long>> _printerMatrix = new();
        private Dictionary<long, string> _postProcessNames = new();
        private List<OfflineOutboxItem> _outbox = new();
        private Dictionary<long, OrderDetailResponse> _cachedDetails = new();
        private ActorInfo _currentActor = new();
        private OrderRowItem? _selectedOrder;
        private LiveConnectionState _connectionState = LiveConnectionState.Disconnected;

        private bool _isDetailOpen = true;
        private double _detailWidth = 360.0;
        private WorkshopViewMode _workshopViewMode = WorkshopViewMode.Cards;
        private bool _showHorizontalGridLines = true;
        private bool _showVerticalGridLines = true;
        private RowAlternationMode _rowAlternationMode = RowAlternationMode.None;
        private string? _sortColumnKey;
        private bool _sortDescending;
        private bool _isBusy;
        private bool _isOfflineMode;
        private string _statusMessage = string.Empty;
        private string _quickSearchText = string.Empty;
        private string _quickStatusFilter = string.Empty;
        private int _outboxSyncRunning;
        private int _outboxResyncRequested;
        private bool _hasLegacyOutbox;
        private bool _deploymentMismatch;
        private bool _isWaitingWorkshopRoute;
        private bool _streamWasReady;

        public WorkshopShellViewModel(
            ApiClient apiClient,
            LocalConfigStore configStore,
            ILocalSmbProbe smbProbe,
            ILocalizationProvider loc,
            Func<DateTimeOffset>? clock = null,
            Guid? deploymentId = null)
        {
            _apiClient = apiClient;
            _configStore = configStore;
            _smbProbe = smbProbe;
            _loc = loc;
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _deploymentId = deploymentId ?? apiClient.SessionDeploymentId;
            _sessionId = apiClient.SessionId;

            Detail = new OrderDetailViewModel(loc);
            OrdersFilterEngine = CreateOrdersFilterEngine(loc, _clock);
            OrdersFilterEngine.FiltersChanged += (_, _) => NotifyHiddenUrgentAlerts();

            UiPreferences prefs = _configStore.LoadUiPreferences();
            _isDetailOpen = prefs.DetailPanelOpen;
            _detailWidth = prefs.DetailPanelWidth;
            _workshopViewMode = prefs.WorkshopViewMode;
            _showHorizontalGridLines = prefs.ShowHorizontalGridLines;
            _showVerticalGridLines = prefs.ShowVerticalGridLines;
            _rowAlternationMode = prefs.RowAlternationMode;
            DismissConflictCommand = new RelayCommand(DismissSelectedConflict);
        }

        public event EventHandler<string>? UrgentAlertArrived;

        public IRelayCommand DismissConflictCommand { get; }
        public OrderDetailViewModel Detail { get; }
        public TableFilterEngine<OrderRowItem> OrdersFilterEngine { get; }
        public ObservableCollection<OrderRowItem> Orders { get; } = new();

        public event EventHandler? KanbanFileStatesChanged;

        public void ShowKanbanStatus(string message) => StatusMessage = message;

        public WorkshopKanbanLane[] ProjectKanban(UiPreferences preferences) =>
            WorkshopKanbanProjector.Build(Orders.Where(OrdersFilterEngine.Matches), preferences, _clock(), GetKanbanFileCheck);

        public IReadOnlyList<string> ActivePrinterNames { get; private set; } = Array.Empty<string>();

        public IReadOnlyList<OrderRowItem> ProjectCalendarOrders()
        {
            OrderRowItem[] published = Orders.Where(order => !order.IsDraft).ToArray();
            foreach (OrderRowItem order in published)
            {
                order.SetWorkshopReadiness(_loc, WorkshopKanbanProjector.GetLane(order, GetKanbanFileCheck(order)) == WorkshopKanbanProjector.Ready);
            }
            return published;
        }

        public LocalSmbCheckResult? GetKanbanFileCheck(OrderRowItem row)
        {
            DualNasStatus nas = row.Source.NasStatus;
            long now = _clock().ToUnixTimeMilliseconds();
            return _kanbanFileChecks.TryGetValue(row.Id, out var check) &&
                check.Version == row.FileVersion && string.Equals(check.Path, row.FileRelPath, StringComparison.Ordinal) &&
                check.NasState == nas.Ds918 && check.NasCheckedAt == nas.Ds918CheckedAt &&
                check.CheckedAt <= now && now - check.CheckedAt <= WorkshopFileCheckLifetimeMs
                ? check.Result : (LocalSmbCheckResult?)null;
        }

        public ActorInfo CurrentActor => _currentActor;
        public string RoleLabel => _loc.Get(LocalizationKeys.RoleKey(_currentActor.RoleCode));
        public string HeaderTitle =>
            $"{_loc.Get(LocalizationKeys.TabOrders)} — {_loc.Get(IsCardView ? LocalizationKeys.WorkshopViewCards : LocalizationKeys.WorkshopViewTable)}";

        public WorkshopViewMode WorkshopViewMode
        {
            get => _workshopViewMode;
            set
            {
                if (SetProperty(ref _workshopViewMode, value))
                {
                    OnPropertyChanged(nameof(IsCardView));
                    OnPropertyChanged(nameof(IsTableView));
                    OnPropertyChanged(nameof(HeaderTitle));
                    PersistUiPreferences();
                }
            }
        }

        public bool IsCardView
        {
            get => _workshopViewMode == WorkshopViewMode.Cards;
            set
            {
                if (value)
                {
                    WorkshopViewMode = WorkshopViewMode.Cards;
                }
            }
        }

        public bool IsTableView
        {
            get => _workshopViewMode == WorkshopViewMode.Table;
            set
            {
                if (value)
                {
                    WorkshopViewMode = WorkshopViewMode.Table;
                }
            }
        }

        public bool ShowHorizontalGridLines => _showHorizontalGridLines;
        public bool ShowVerticalGridLines => _showVerticalGridLines;
        public RowAlternationMode RowAlternationMode => _rowAlternationMode;
        public string? SortColumnKey => _sortColumnKey;
        public bool SortDescending => _sortDescending;

        public void SetSortCriteria(string? columnKey, bool descending)
        {
            string? normalized = string.IsNullOrWhiteSpace(columnKey) ? null : columnKey!.Trim();
            bool changed = !string.Equals(_sortColumnKey, normalized, StringComparison.Ordinal) ||
                _sortDescending != descending;
            _sortColumnKey = normalized;
            _sortDescending = descending;
            if (changed)
            {
                OnPropertyChanged(nameof(SortColumnKey));
                OnPropertyChanged(nameof(SortDescending));
            }
        }

        public IReadOnlyList<OrderRowItem> GetFilteredAndSortedOrders()
        {
            var filtered = new List<OrderRowItem>(Orders.Count);
            foreach (OrderRowItem row in Orders)
            {
                if (OrdersFilterEngine.Matches(row))
                {
                    filtered.Add(row);
                }
            }
            if (string.IsNullOrWhiteSpace(_sortColumnKey))
            {
                return filtered;
            }
            filtered.Sort((a, b) =>
            {
                int cmp = CompareByColumn(a, b, _sortColumnKey!);
                return _sortDescending ? -cmp : cmp;
            });
            return filtered;
        }

        private static int CompareByColumn(OrderRowItem a, OrderRowItem b, string key)
        {
            return key switch
            {
                "Code" => string.Compare(a.Code, b.Code, StringComparison.OrdinalIgnoreCase),
                "FileVersion" => a.FileVersion.CompareTo(b.FileVersion),
                "Ds918" => string.Compare(a.Ds918Text, b.Ds918Text, StringComparison.CurrentCultureIgnoreCase),
                "Status" => string.Compare(a.StatusText, b.StatusText, StringComparison.CurrentCultureIgnoreCase),
                "Customer" => string.Compare(a.CustomerName, b.CustomerName, StringComparison.CurrentCultureIgnoreCase),
                "Printer" => string.Compare(a.PrinterDisplay, b.PrinterDisplay, StringComparison.CurrentCultureIgnoreCase),
                "Material" => string.Compare(a.MaterialDisplay, b.MaterialDisplay, StringComparison.CurrentCultureIgnoreCase),
                "Dimensions" => string.Compare(a.DimensionsText, b.DimensionsText, StringComparison.CurrentCultureIgnoreCase),
                "Quantity" => a.Quantity.CompareTo(b.Quantity),
                "AreaM2" => a.AreaMm2.CompareTo(b.AreaMm2),
                "Ds923" => string.Compare(a.Ds923Text, b.Ds923Text, StringComparison.CurrentCultureIgnoreCase),
                "SeenAt" => Nullable.Compare(a.SeenAtUtc, b.SeenAtUtc),
                "UpdatedAt" => Nullable.Compare(a.UpdatedAtUtc, b.UpdatedAtUtc),
                _ => 0,
            };
        }
        public bool HasLegacyOutbox => _hasLegacyOutbox;
        private bool HasCurrentSession => !_sessionId.HasValue ||
            (_apiClient.SessionId == _sessionId && _apiClient.SessionDeploymentId == _deploymentId);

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

        public bool IsWaitingWorkshopRoute
        {
            get => _isWaitingWorkshopRoute;
            private set => SetProperty(ref _isWaitingWorkshopRoute, value);
        }

        public string StatusMessage
        {
            get => _statusMessage;
            private set => SetProperty(ref _statusMessage, value);
        }

        public string QuickSearchText
        {
            get => _quickSearchText;
            set
            {
                string next = value ?? string.Empty;
                if (SetProperty(ref _quickSearchText, next))
                {
                    OrdersFilterEngine.QuickSearchText = next;
                }
            }
        }

        public string QuickStatusFilter
        {
            get => _quickStatusFilter;
            set
            {
                string next = value ?? string.Empty;
                if (SetProperty(ref _quickStatusFilter, next))
                {
                    OrdersFilterEngine.QuickStatusFilter = next;
                }
            }
        }

        public int KpiPendingOrders => Orders.Count(o => o.IsPending);
        public int KpiUrgentAlertOrders => Orders.Count(o => o.IsAlertHighlighted);
        public int KpiDoneOrders => Orders.Count(o => o.IsDone);

        public int HiddenUrgentAlertCount => Orders.Count(o => o.IsAlertHighlighted && !OrdersFilterEngine.Matches(o));
        public bool HasHiddenUrgentAlerts => HiddenUrgentAlertCount > 0;
        public string HiddenUrgentAlertBannerText => HasHiddenUrgentAlerts
            ? _loc.Format(LocalizationKeys.HiddenAlertBannerFormat, HiddenUrgentAlertCount)
            : string.Empty;

        public void RevealHiddenUrgentAlerts()
        {
            OrdersFilterEngine.ClearAllClientFilters();
            _quickSearchText = string.Empty;
            OnPropertyChanged(nameof(QuickSearchText));
            QuickStatusFilter = "alert";

            OrderRowItem? firstUrgent = Orders.FirstOrDefault(o => o.IsAlertHighlighted);
            if (firstUrgent is not null)
            {
                SelectedOrder = firstUrgent;
            }
        }

        public string KpiTotalAreaM2Text
        {
            get
            {
                long sumMm2 = 0;
                foreach (OrderRowItem row in Orders)
                {
                    sumMm2 += row.AreaMm2;
                }
                return (sumMm2 / 1_000_000.0).ToString("0.00", CultureInfo.InvariantCulture);
            }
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
            prefs.WorkshopViewMode = WorkshopViewMode;
            _configStore.SaveUiPreferences(prefs);
        }

        public async Task InitializeAsync(ActorInfo actor, CancellationToken ct = default)
        {
            SetActor(actor);
            _hasLegacyOutbox = _configStore.HasLegacyOfflineOutbox(actor.Username);
            OnPropertyChanged(nameof(HasLegacyOutbox));
            _outbox = _deploymentId is Guid deploymentId
                ? _configStore.LoadOfflineOutbox(deploymentId, actor.Username)
                : new List<OfflineOutboxItem>();
            OrdersCacheSnapshot cachedOrders = LoadOrdersCache();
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
                if (ct.IsCancellationRequested || !HasCurrentSession)
                {
                    return;
                }
                _configStore.SaveCatalogsCache(new CatalogCacheSnapshot
                {
                    CachedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Printers = printers,
                    Materials = materials,
                    PostProcesses = postProcesses,
                });
                IsWaitingWorkshopRoute = false;
            }
            catch (ApiException ex) when (ApiClient.IsNetworkZoneForbidden(ex))
            {
                OnNetworkZoneRejected();
                CatalogCacheSnapshot cachedCats = _configStore.LoadCatalogsCache();
                printers = cachedCats.Printers;
                materials = cachedCats.Materials;
                postProcesses = cachedCats.PostProcesses;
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

            var ppMap = new Dictionary<long, string>();
            foreach (SimpleCatalogRecord pp in postProcesses)
            {
                if (!string.IsNullOrWhiteSpace(pp.Name))
                {
                    ppMap[pp.Id] = pp.Name;
                }
            }
            _postProcessNames = ppMap;
            ActivePrinterNames = printers.Where(printer => printer.Active).OrderBy(printer => printer.SortOrder)
                .Select(printer => printer.Name).ToArray();
            Detail.UpdateCatalogs(printers, materials, postProcesses, _printerMatrix);
            await RefreshQueueAsync(ct);
            if (!IsOfflineMode && PendingOutboxCount > 0)
            {
                await FlushOutboxAsync(ct);
            }
        }

        public async Task RefreshQueueAsync(CancellationToken ct = default)
        {
            if (_deploymentMismatch || ct.IsCancellationRequested || !HasCurrentSession)
            {
                return;
            }
            IsBusy = true;
            StatusMessage = string.Empty;
            try
            {
                if (IsWaitingWorkshopRoute)
                {
                    await _apiClient.RecoverFromNetworkZoneForbiddenAsync(null, ct);
                }

                var allItems = new List<OrderListItemResponse>();
                var seenIds = new HashSet<long>();
                var seenCursors = new HashSet<string>(StringComparer.Ordinal);
                string? cursor = null;
                while (true)
                {
                    OrderListResponse page = await _apiClient.ListOrdersAsync(new OrderListQuery
                    {
                        Limit = 200,
                        Cursor = cursor,
                    }, ct);
                    if (ct.IsCancellationRequested || !HasCurrentSession)
                    {
                        return;
                    }
                    foreach (OrderListItemResponse item in page.Items)
                    {
                        if (seenIds.Add(item.Id))
                        {
                            allItems.Add(item);
                        }
                    }
                    if (string.IsNullOrWhiteSpace(page.NextCursor) || !seenCursors.Add(page.NextCursor!))
                    {
                        break;
                    }
                    cursor = page.NextCursor;
                }

                IsOfflineMode = false;
                IsWaitingWorkshopRoute = false;
                if (_deploymentId is Guid deploymentId && !string.IsNullOrWhiteSpace(_currentActor.Username))
                {
                    _configStore.SaveOrdersCache(deploymentId, _currentActor.Username, new OrdersCacheSnapshot
                    {
                        CachedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Items = allItems,
                        CachedOrderDetails = _cachedDetails,
                    });
                }
                RebuildOrdersFromItems(allItems);
                var currentIds = new HashSet<long>(Orders.Select(row => row.Id));
                foreach (long id in _kanbanFileChecks.Keys.Where(id => !currentIds.Contains(id)).ToArray())
                {
                    _kanbanFileChecks.Remove(id);
                }
            }
            catch (ApiException ex) when (ApiClient.IsNetworkZoneForbidden(ex))
            {
                OnNetworkZoneRejected();
                if (Orders.Count == 0 && !string.IsNullOrWhiteSpace(_currentActor.Username))
                {
                    RebuildOrdersFromItems(LoadOrdersCache().Items);
                }
            }
            catch (Exception ex) when (ApiClient.IsTransientNetworkOrGatewayError(ex))
            {
                IsOfflineMode = true;
                if (Orders.Count == 0 && !string.IsNullOrWhiteSpace(_currentActor.Username))
                {
                    OrdersCacheSnapshot cached = LoadOrdersCache();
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
            if (ct.IsCancellationRequested || !HasCurrentSession)
            {
                return;
            }
            int request = ++_detailRequest;
            bool IsCurrent() => request == _detailRequest && !ct.IsCancellationRequested && HasCurrentSession;
            SelectedOrder = row;
            if (row?.Id != Detail.OrderId)
            {
                Detail.LoadDetail(null);
            }
            if (row is null)
            {
                NotifyOutboxProperties();
                return;
            }

            try
            {
                StatusMessage = string.Empty;
                OrderDetailResponse detail = await _apiClient.GetOrderDetailAsync(row.Id, ct);
                if (!IsCurrent())
                {
                    return;
                }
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

                if (!IsCurrent())
                {
                    return;
                }
                _cachedDetails[detail.Order.Id] = detail;
                if (_deploymentId is Guid deploymentId && !string.IsNullOrWhiteSpace(_currentActor.Username))
                {
                    _configStore.SaveOrdersCache(deploymentId, _currentActor.Username, new OrdersCacheSnapshot
                    {
                        CachedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Items = Orders.Select(o => o.Source).ToList(),
                        CachedOrderDetails = _cachedDetails,
                    });
                }
                Detail.LoadDetail(detail);
            }
            catch (ApiException ex) when (ApiClient.IsNetworkZoneForbidden(ex))
            {
                if (!IsCurrent())
                {
                    return;
                }
                OnNetworkZoneRejected();
                Detail.LoadDetail(BuildFallbackOrderDetail(row));
            }
            catch (Exception ex) when (ApiClient.IsTransientNetworkOrGatewayError(ex))
            {
                if (!IsCurrent())
                {
                    return;
                }
                IsOfflineMode = true;
                Detail.LoadDetail(BuildFallbackOrderDetail(row));
                StatusMessage = _loc.Get(LocalizationKeys.OfflineBannerTitle);
            }
            catch (Exception ex)
            {
                if (IsCurrent())
                {
                    Detail.LoadDetail(null);
                    StatusMessage = ViewModelHelpers.TranslateException(ex, _loc, _configStore.LoadConfig().ServerBaseUrl);
                }
                return;
            }
            finally
            {
                if (IsCurrent())
                {
                    NotifyOutboxProperties();
                }
            }

            OrderDetailResponse? displayed = Detail.CurrentDetail;
            string? fileRelPath = displayed?.Order.FileRelPath;
            if (IsCurrent() && displayed is not null && !string.IsNullOrWhiteSpace(fileRelPath))
            {
                try
                {
                    LocalSmbCheckResult smb = await _smbProbe.CheckFileExistsAsync(fileRelPath, null, ct);
                    if (IsCurrent() && ReferenceEquals(displayed, Detail.CurrentDetail))
                    {
                        Detail.SetLocalSmbResult(smb);
                        string? oldLane = WorkshopKanbanProjector.GetLane(row, GetKanbanFileCheck(row));
                        DualNasStatus nas = row.Source.NasStatus;
                        _kanbanFileChecks[row.Id] = (displayed.Order.FileVersion, fileRelPath, nas.Ds918,
                            nas.Ds918CheckedAt, _clock().ToUnixTimeMilliseconds(), smb);
                        if (oldLane != WorkshopKanbanProjector.GetLane(row, GetKanbanFileCheck(row)))
                        {
                            KanbanFileStatesChanged?.Invoke(this, EventArgs.Empty);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    _configStore.LogError($"SMB probe failed for '{fileRelPath}': {ex.Message}");
                }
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
            if (_deploymentMismatch)
            {
                StatusMessage = _loc.Get(LocalizationKeys.ErrorDeploymentMismatch);
                return false;
            }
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

            int selectedRequest = _detailRequest;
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
                        if (selectedRequest == _detailRequest && !ct.IsCancellationRequested && HasCurrentSession)
                        {
                            Detail.LoadDetail(updated);
                        }
                        await RefreshQueueAsync(ct);
                        StatusMessage = _loc.Get(LocalizationKeys.MsgCompleted);
                        return true;
                    }
                    catch (ApiException ex) when (ApiClient.IsNetworkZoneForbidden(ex))
                    {
                        bool queued = EnqueueOfflineComplete(current);
                        if (queued)
                        {
                            OnNetworkZoneRejected();
                        }
                        else
                        {
                            IsWaitingWorkshopRoute = true;
                        }
                        return queued;
                    }
                    catch (Exception ex) when (ApiClient.IsTransientNetworkOrGatewayError(ex))
                    {
                        IsOfflineMode = true;
                    }
                }

                return EnqueueOfflineComplete(current);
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
            if (!orderId.HasValue || _deploymentId is not Guid deploymentId || string.IsNullOrWhiteSpace(_currentActor.Username))
            {
                return;
            }
            int removed = _outbox.RemoveAll(o =>
                o.OrderId == orderId.Value &&
                string.Equals(o.SyncState, OfflineOutboxItem.SyncStateConflict, StringComparison.Ordinal));
            if (removed > 0)
            {
                _urgentAlertOrderIds.Remove(orderId.Value);
                _configStore.SaveOfflineOutbox(deploymentId, _currentActor.Username, _outbox);
                ReapplyOutboxOverlays();
                NotifyOutboxProperties();
                StatusMessage = string.Empty;
            }
        }

        public async Task HandleServerEventAsync(ServerEventMessage ev, CancellationToken ct = default)
        {
            if (string.Equals(ev.Type, "stream_ready", StringComparison.Ordinal))
            {
                bool hasGap = _streamWasReady || IsOfflineMode || _deploymentMismatch;
                await _apiClient.GetMeAsync(ct);
                _deploymentMismatch = false;
                IsWaitingWorkshopRoute = false;
                _streamWasReady = true;
                await FlushOutboxAndRefreshAsync(ct);
                if (ev.AlertThroughEventId is long through)
                {
                    if (_alertHighWaterEventId is null)
                    {
                        _alertHighWaterEventId = through;
                    }
                    else if (through > _alertHighWaterEventId.Value)
                    {
                        await CatchUpAlertsAsync(_alertHighWaterEventId.Value, through, ct);
                    }
                }
                if (hasGap && !IsOfflineMode && string.IsNullOrEmpty(StatusMessage) && !HasOutboxConflicts)
                {
                    StatusMessage = _loc.Get(LocalizationKeys.ConnCheckOrdersAfterGap);
                }
            }
            else if (string.Equals(ev.Type, "order_urgent_alert", StringComparison.Ordinal))
            {
                if (ev.EventId.HasValue)
                {
                    _seenAlertKeys.Add($"{ev.EventId.Value}:{ev.AlertKind ?? string.Empty}");
                }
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

        public void OnDeploymentMismatch()
        {
            _deploymentMismatch = true;
            StatusMessage = _loc.Get(LocalizationKeys.ErrorDeploymentMismatch);
        }

        public void OnNetworkZoneRejected()
        {
            IsWaitingWorkshopRoute = true;
            StatusMessage = _loc.Get(LocalizationKeys.ErrorNetworkZoneForbiddenWaiting);
        }

        private OrderDetailResponse BuildFallbackOrderDetail(OrderRowItem row)
        {
            if (!_cachedDetails.TryGetValue(row.Id, out OrderDetailResponse? fallback) || fallback is null)
            {
                fallback = new OrderDetailResponse
                {
                    Order = row.Source,
                    FileGeneration = row.Source.FileGeneration,
                    NasStatus = row.Source.NasStatus,
                    PostProcessIds = new List<long>(),
                    FileVersions = new List<OrderFileVersionRecord>(),
                    Events = new List<OrderEventRecord>(),
                };
            }
            if (fallback.FileGeneration is null &&
                fallback.Order.Revision == row.Revision && fallback.Order.FileVersion == row.FileVersion &&
                row.ThumbKey is not null && string.Equals(fallback.Order.ThumbKey, row.ThumbKey, StringComparison.Ordinal))
            {
                fallback.FileGeneration = row.Source.FileGeneration;
            }
            return fallback;
        }

        private void EnqueueOfflineBatchChunk(
            List<StagedOrderSnapshot> chunk,
            long confirmedAtMs,
            BatchActionReport report)
        {
            if (_deploymentId is Guid deploymentId && !string.IsNullOrWhiteSpace(_currentActor.Username))
            {
                var nextOutbox = new List<OfflineOutboxItem>(_outbox);
                foreach (StagedOrderSnapshot s in chunk)
                {
                    nextOutbox.Add(new OfflineOutboxItem
                    {
                        ClientOpId = "op-" + Guid.NewGuid().ToString("N"),
                        Username = _currentActor.Username,
                        OrderId = s.OrderId,
                        OrderCode = s.OrderCode,
                        ExpectedRevision = s.CheckedRevision,
                        ExpectedFileVersion = s.CheckedFileVersion,
                        ExpectedFileGeneration = s.CheckedManualGeneration,
                        ClientCompletedAtMs = confirmedAtMs,
                        QueuedAtMs = confirmedAtMs,
                        SyncState = OfflineOutboxItem.SyncStatePending,
                    });
                }
                _configStore.SaveOfflineOutbox(deploymentId, _currentActor.Username, nextOutbox);
                foreach (StagedOrderSnapshot s in chunk)
                {
                    _stagedSelections.Remove(s.OrderId);
                }
                _outbox = nextOutbox;
                ReapplyOutboxOverlays();
                NotifyOutboxProperties();
                StatusMessage = _loc.Get(LocalizationKeys.MsgOfflineCompleteQueued);
                return;
            }
            report.UnprocessedIds.AddRange(chunk.Select(s => s.OrderId));
        }

        private OrdersCacheSnapshot LoadOrdersCache() =>
            _deploymentId is Guid deploymentId && !string.IsNullOrWhiteSpace(_currentActor.Username)
                ? _configStore.LoadOrdersCache(deploymentId, _currentActor.Username)
                : new OrdersCacheSnapshot();

        private bool EnqueueOfflineComplete(OrderDetailResponse detail)
        {
            OrderRecord order = detail.Order;
            if (order.PathSourceType == "manual" && string.IsNullOrWhiteSpace(detail.FileGeneration))
            {
                StatusMessage = _loc.Get(LocalizationKeys.MsgManualFileGenerationUnavailable);
                return false;
            }
            if (_deploymentId is not Guid deploymentId || string.IsNullOrWhiteSpace(_currentActor.Username))
            {
                StatusMessage = _loc.Get(LocalizationKeys.OfflineDeploymentRequired);
                return false;
            }

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var item = new OfflineOutboxItem
            {
                ClientOpId = "op-" + Guid.NewGuid().ToString("N"),
                Username = _currentActor.Username,
                OrderId = order.Id,
                OrderCode = order.Code,
                ExpectedRevision = order.Revision,
                ExpectedFileVersion = order.FileVersion,
                ExpectedFileGeneration = detail.FileGeneration,
                ClientCompletedAtMs = nowMs,
                QueuedAtMs = nowMs,
                RetryCount = 0,
                SyncState = OfflineOutboxItem.SyncStatePending,
                LastError = null,
            };
            var pending = new List<OfflineOutboxItem>(_outbox) { item };
            _configStore.SaveOfflineOutbox(deploymentId, _currentActor.Username, pending);
            _outbox = pending;
            ReapplyOutboxOverlays();
            StatusMessage = _loc.Get(LocalizationKeys.MsgOfflineCompleteQueued);
            return true;
        }

        private async Task FlushOutboxPassAsync(CancellationToken ct)
        {
            if (_deploymentMismatch || !HasCurrentSession || _deploymentId is not Guid deploymentId ||
                string.IsNullOrWhiteSpace(_currentActor.Username))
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

            for (int offset = 0; offset < pending.Count; offset += 50)
            {
                if (_deploymentMismatch || ct.IsCancellationRequested)
                {
                    break;
                }
                List<OfflineOutboxItem> chunk = pending.GetRange(offset, Math.Min(50, pending.Count - offset));
                try
                {
                    var req = new BatchCompleteItemsRequest
                    {
                        Items = chunk.Select(item => new BatchCompleteItem
                        {
                            Id = item.OrderId,
                            ExpectedRevision = item.ExpectedRevision,
                            ExpectedFileVersion = item.ExpectedFileVersion,
                            ExpectedFileGeneration = item.ExpectedFileGeneration,
                            ClientOpId = item.ClientOpId,
                            ClientCompletedAtMs = item.ClientCompletedAtMs,
                        }).ToList(),
                    };
                    BatchOrderResponse resp = await _apiClient.BatchCompleteOrdersAsync(req, ct);
                    IsOfflineMode = false;

                    foreach (BatchOrderSucceeded ok in resp.Succeeded)
                    {
                        _outbox.RemoveAll(o => o.OrderId == ok.Id &&
                            (string.IsNullOrWhiteSpace(ok.ClientOpId) || string.Equals(o.ClientOpId, ok.ClientOpId, StringComparison.Ordinal)));
                        _urgentAlertOrderIds.Remove(ok.Id);
                        synced++;
                    }
                    foreach (BatchOrderFailed fail in resp.Failed)
                    {
                        OfflineOutboxItem? item = chunk.FirstOrDefault(o =>
                            o.OrderId == fail.Id &&
                            (string.IsNullOrWhiteSpace(fail.ClientOpId) || string.Equals(o.ClientOpId, fail.ClientOpId, StringComparison.Ordinal)));
                        if (item is null)
                        {
                            continue;
                        }
                        if (fail.StatusCode == 400 || fail.StatusCode == 409 || fail.StatusCode == 403 ||
                            fail.StatusCode == 404 || fail.StatusCode == 422)
                        {
                            item.SyncState = OfflineOutboxItem.SyncStateConflict;
                            item.LastError = string.IsNullOrWhiteSpace(fail.Message)
                                ? _loc.Get(LocalizationKeys.ErrorKey(fail.ErrorCode))
                                : fail.Message;
                            _urgentAlertOrderIds.Add(item.OrderId);
                            conflicts++;
                            UrgentAlertArrived?.Invoke(this, _loc.Get(LocalizationKeys.AlertKindKey("offline_conflict")));
                        }
                    }
                    _configStore.SaveOfflineOutbox(deploymentId, _currentActor.Username, _outbox);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ApiClient.IsTransientNetworkOrGatewayError(ex))
                {
                    string msg = ViewModelHelpers.TranslateException(ex, _loc, _configStore.LoadConfig().ServerBaseUrl);
                    foreach (OfflineOutboxItem item in chunk)
                    {
                        item.RetryCount++;
                        item.LastError = msg;
                    }
                    _configStore.SaveOfflineOutbox(deploymentId, _currentActor.Username, _outbox);
                    IsOfflineMode = true;
                    hitTransient = true;
                    break;
                }
                catch (ApiException apiEx) when (apiEx.StatusCode == HttpStatusCode.Unauthorized)
                {
                    StatusMessage = ViewModelHelpers.TranslateException(apiEx, _loc);
                    break;
                }
                catch (ApiException apiEx) when ((int)apiEx.StatusCode == 426)
                {
                    StatusMessage = ViewModelHelpers.TranslateException(apiEx, _loc);
                    break;
                }
                catch (ApiException apiEx) when (
                    apiEx.StatusCode == HttpStatusCode.Conflict && apiEx.ErrorCode == "deployment_mismatch")
                {
                    OnDeploymentMismatch();
                    break;
                }
                catch (ApiException apiEx) when (ApiClient.IsNetworkZoneForbidden(apiEx))
                {
                    OnNetworkZoneRejected();
                    break;
                }
                catch (Exception ex)
                {
                    _configStore.LogError($"Outbox batch sync error: {ex}");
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

            if (!_deploymentMismatch && conflicts > 0)
            {
                StatusMessage = _loc.Format(LocalizationKeys.MsgOfflineConflictDetected, conflicts);
            }
            else if (!_deploymentMismatch && synced > 0)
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
                Orders.Add(new OrderRowItem(item, _loc, highlighted, statusOverride, isConflict, _postProcessNames)
                {
                    IsStaged = _stagedSelections.ContainsKey(item.Id),
                });
            }

            if (prevSelectedId.HasValue)
            {
                SelectedOrder = Orders.FirstOrDefault(o => o.Id == prevSelectedId.Value);
            }
            OnPropertyChanged(nameof(KpiPendingOrders));
            OnPropertyChanged(nameof(KpiUrgentAlertOrders));
            OnPropertyChanged(nameof(KpiDoneOrders));
            OnPropertyChanged(nameof(KpiTotalAreaM2Text));
            NotifyHiddenUrgentAlerts();
            NotifyStagingChanged();
        }

        public int StagedCount => _stagedSelections.Count;
        public bool HasStagedSelections => _stagedSelections.Count > 0;
        public IReadOnlyCollection<StagedOrderSnapshot> StagedSnapshots => _stagedSelections.Values;

        public int HiddenStagedCount
        {
            get
            {
                if (_stagedSelections.Count == 0)
                {
                    return 0;
                }
                var visibleIds = new HashSet<long>(Orders.Where(OrdersFilterEngine.Matches).Select(o => o.Id));
                int hidden = 0;
                foreach (long id in _stagedSelections.Keys)
                {
                    if (!visibleIds.Contains(id))
                    {
                        hidden++;
                    }
                }
                return hidden;
            }
        }

        public bool IsSubmittingBatch
        {
            get => _isSubmittingBatch;
            private set => SetProperty(ref _isSubmittingBatch, value);
        }

        public void ToggleStageOrder(OrderRowItem? row, bool? forceStaged = null)
        {
            if (row is null)
            {
                return;
            }
            bool next = forceStaged ?? !_stagedSelections.ContainsKey(row.Id);
            if (next && !_stagedSelections.ContainsKey(row.Id))
            {
                _stagedSelections[row.Id] = new StagedOrderSnapshot
                {
                    OrderId = row.Id,
                    OrderCode = row.Code,
                    CheckedRevision = row.Revision,
                    CheckedFileVersion = row.FileVersion,
                    CheckedManualGeneration = row.Source.FileGeneration,
                };
            }
            else if (!next)
            {
                _stagedSelections.Remove(row.Id);
            }
            row.IsStaged = next;
            NotifyStagingChanged();
        }

        public void StageAllVisibleOrders()
        {
            foreach (OrderRowItem row in Orders.Where(OrdersFilterEngine.Matches))
            {
                if (_stagedSelections.ContainsKey(row.Id))
                {
                    continue;
                }
                _stagedSelections[row.Id] = new StagedOrderSnapshot
                {
                    OrderId = row.Id,
                    OrderCode = row.Code,
                    CheckedRevision = row.Revision,
                    CheckedFileVersion = row.FileVersion,
                    CheckedManualGeneration = row.Source.FileGeneration,
                };
                row.IsStaged = true;
            }
            NotifyStagingChanged();
        }

        public void UnstageOrder(long orderId)
        {
            if (!_stagedSelections.Remove(orderId))
            {
                return;
            }
            foreach (OrderRowItem row in Orders)
            {
                if (row.Id == orderId)
                {
                    row.IsStaged = false;
                }
            }
            NotifyStagingChanged();
        }

        public void ClearStagedSelections()
        {
            if (_stagedSelections.Count == 0)
            {
                return;
            }
            _stagedSelections.Clear();
            foreach (OrderRowItem row in Orders)
            {
                row.IsStaged = false;
            }
            NotifyStagingChanged();
        }

        public List<string> BuildSelectedSmbPaths()
        {
            ClientConfig cfg = _configStore.LoadConfig();
            var paths = new List<string>();
            foreach (OrderRowItem row in Orders)
            {
                if (_stagedSelections.ContainsKey(row.Id) && !string.IsNullOrWhiteSpace(row.FileRelPath))
                {
                    string? unc = LocalSmbProbe.BuildUncPathUnderRoot(cfg.WorkshopUncRoot, row.FileRelPath!);
                    if (!string.IsNullOrWhiteSpace(unc))
                    {
                        paths.Add(unc!);
                    }
                }
            }
            StatusMessage = string.Format(CultureInfo.InvariantCulture, _loc.Get(LocalizationKeys.MsgBatchSmbCopiedFormat), paths.Count);
            return paths;
        }

        public List<OrderRowItem> GetBatchCompletionRows()
        {
            var queued = new HashSet<long>(_outbox.Select(item => item.OrderId));
            return Orders.Where(row => row.IsStaged && !queued.Contains(row.Id) &&
                (row.PathSourceType != "manual" || !string.IsNullOrWhiteSpace(row.Source.FileGeneration))).ToList();
        }

        public async Task<IReadOnlyDictionary<long, string>> GetBatchFileStatesAsync(
            IReadOnlyCollection<OrderRowItem> rows, CancellationToken ct)
        {
            var states = new Dictionary<long, string>();
            var unknown = new List<OrderRowItem>();
            long now = _clock().ToUnixTimeMilliseconds();
            foreach (OrderRowItem row in rows)
            {
                DualNasStatus nas = row.Source.NasStatus;
                if (!IsOfflineMode && (nas.Ds918 == "ready" || nas.Ds918 == "syncing") &&
                    nas.Ds918CheckedAt is long checkedAt && checkedAt <= now &&
                    now - checkedAt <= WorkshopFileCheckLifetimeMs && checkedAt >= (row.Source.FilePublishedAt ?? 0))
                {
                    states[row.Id] = nas.Ds918;
                }
                else
                {
                    unknown.Add(row);
                }
            }
            var ready = new HashSet<string>(StringComparer.Ordinal);
            if (_smbProbe is LocalSmbProbe localProbe)
            {
                string[] paths = unknown.Select(row => row.FileRelPath).OfType<string>()
                    .Distinct(StringComparer.Ordinal).ToArray();
                ready.UnionWith(await localProbe.FindReadyWorkshopFilesAsync(paths, ct));
            }
            foreach (OrderRowItem row in unknown)
            {
                states[row.Id] = row.FileRelPath is string path && ready.Contains(path)
                    ? "ready" : "probe_unavailable";
            }
            return states;
        }

        public async Task<BatchActionReport> BatchCompleteStagedOrdersAsync(
            IReadOnlyList<StagedOrderSnapshot>? snapshots = null,
            string? reasonCode = null,
            string? reasonText = null,
            CancellationToken ct = default)
        {
            var report = new BatchActionReport();
            var queued = new HashSet<long>(_outbox.Select(item => item.OrderId));
            IReadOnlyList<StagedOrderSnapshot> requested = snapshots ?? _stagedSelections.Values.ToList();
            List<StagedOrderSnapshot> list = requested.Where(s => !queued.Contains(s.OrderId)).ToList();
            report.UnprocessedIds.AddRange(requested.Where(s => queued.Contains(s.OrderId)).Select(s => s.OrderId));
            long confirmedAtMs = _clock().ToUnixTimeMilliseconds();
            if (list.Count == 0 || IsSubmittingBatch)
            {
                return report;
            }
            IsSubmittingBatch = true;
            try
            {
                for (int offset = 0; offset < list.Count; offset += 50)
                {
                    List<StagedOrderSnapshot> chunk = list.GetRange(offset, Math.Min(50, list.Count - offset));
                    try
                    {
                        var req = new BatchCompleteItemsRequest
                        {
                            ReasonCode = reasonCode,
                            ReasonText = reasonText,
                            Items = chunk.Select(s => new BatchCompleteItem
                            {
                                Id = s.OrderId,
                                ExpectedRevision = s.CheckedRevision,
                                ExpectedFileVersion = s.CheckedFileVersion,
                                ExpectedFileGeneration = s.CheckedManualGeneration,
                            }).ToList(),
                        };
                        BatchOrderResponse resp = await _apiClient.BatchCompleteOrdersAsync(req, ct);
                        IsOfflineMode = false;
                        report.Succeeded.AddRange(resp.Succeeded);
                        report.Failed.AddRange(resp.Failed);
                        foreach (BatchOrderSucceeded ok in resp.Succeeded)
                        {
                            _stagedSelections.Remove(ok.Id);
                        }
                    }
                    catch (ApiException ex) when (ApiClient.IsNetworkZoneForbidden(ex))
                    {
                        EnqueueOfflineBatchChunk(chunk, confirmedAtMs, report);
                        OnNetworkZoneRejected();
                    }
                    catch (Exception ex) when (ApiClient.IsTransientNetworkOrGatewayError(ex))
                    {
                        IsOfflineMode = true;
                        EnqueueOfflineBatchChunk(chunk, confirmedAtMs, report);
                    }
                }

                NotifyStagingChanged();
                if (!IsOfflineMode && report.Succeeded.Count > 0)
                {
                    await RefreshQueueAsync(ct);
                }
                if (string.IsNullOrEmpty(StatusMessage) || report.Succeeded.Count > 0 || report.Failed.Count > 0)
                {
                    report.SummaryText = string.Format(
                        CultureInfo.InvariantCulture,
                        _loc.Get(LocalizationKeys.MsgBatchSummaryFormat),
                        report.Succeeded.Count,
                        report.Failed.Count);
                    StatusMessage = report.SummaryText;
                }
                return report;
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc, _configStore.LoadConfig().ServerBaseUrl);
                return report;
            }
            finally
            {
                IsSubmittingBatch = false;
            }
        }

        private async Task CatchUpAlertsAsync(long afterEventId, long throughEventId, CancellationToken ct)
        {
            try
            {
                long cursor = afterEventId;
                while (cursor < throughEventId && !ct.IsCancellationRequested)
                {
                    OrderListResponse page = await _apiClient.ListOrdersAsync(new OrderListQuery
                    {
                        Limit = 1,
                        AlertAfterEventId = cursor,
                        AlertThroughEventId = throughEventId,
                    }, ct);
                    if (page.AlertEvents is not null)
                    {
                        foreach (OrderAlertEventRecord ev in page.AlertEvents)
                        {
                            string key = $"{ev.EventId}:{ev.AlertKind}";
                            if (_seenAlertKeys.Add(key))
                            {
                                _urgentAlertOrderIds.Add(ev.OrderId);
                                string msg = string.IsNullOrWhiteSpace(ev.AlertKind)
                                    ? _loc.Get(LocalizationKeys.TrayUrgentTitle)
                                    : _loc.Get(LocalizationKeys.AlertKindKey(ev.AlertKind));
                                UrgentAlertArrived?.Invoke(this, msg);
                            }
                        }
                    }
                    if (page.AlertHasMore == true && page.AlertCursor is long next && next > cursor && next < throughEventId)
                    {
                        cursor = next;
                    }
                    else
                    {
                        _alertHighWaterEventId = throughEventId;
                        break;
                    }
                }
            }
            catch
            {
                // Preserve previous _alertHighWaterEventId if catch-up is interrupted.
            }
        }

        private void NotifyStagingChanged()
        {
            OnPropertyChanged(nameof(StagedCount));
            OnPropertyChanged(nameof(HiddenStagedCount));
            OnPropertyChanged(nameof(HasStagedSelections));
        }

        private void NotifyHiddenUrgentAlerts()
        {
            OnPropertyChanged(nameof(HiddenUrgentAlertCount));
            OnPropertyChanged(nameof(HasHiddenUrgentAlerts));
            OnPropertyChanged(nameof(HiddenUrgentAlertBannerText));
        }

        private static TableFilterEngine<OrderRowItem> CreateOrdersFilterEngine(
            ILocalizationProvider loc,
            Func<DateTimeOffset> clock)
        {
            var statusMap = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Pending"] = loc.Get(LocalizationKeys.OrderStatusKey("pending")),
                ["Done"] = loc.Get(LocalizationKeys.OrderStatusKey("done")),
                ["Cancelled"] = loc.Get(LocalizationKeys.OrderStatusKey("cancelled")),
                ["SyncingOffline"] = loc.Get(LocalizationKeys.StatusPendingSync),
                ["Conflict"] = loc.Get(LocalizationKeys.StatusOfflineConflict),
            };

            var descriptors = new ColumnFilterDescriptor<OrderRowItem>[]
            {
                new("Code", LocalizationKeys.ColCode, FilterColumnDataType.Text, o => o.Code),
                new("FileVersion", LocalizationKeys.ColFileVersion, FilterColumnDataType.Text, o => o.FileVersionBadge),
                new("Ds918", LocalizationKeys.ColDs918, FilterColumnDataType.Text, o => o.Ds918Text),
                new("Status", LocalizationKeys.ColStatus, FilterColumnDataType.Enum, o => o.EffectiveStatus.ToString(), enumCodeToLabel: statusMap),
                new("Customer", LocalizationKeys.ColCustomer, FilterColumnDataType.Text, o => o.CustomerName),
                new("Printer", LocalizationKeys.ColPrinter, FilterColumnDataType.Text, o => o.PrinterDisplay),
                new("Material", LocalizationKeys.ColMaterial, FilterColumnDataType.Text, o => o.MaterialDisplay),
                new("Dimensions", LocalizationKeys.ColDimensions, FilterColumnDataType.Text, o => o.DimensionsText),
                new("Quantity", LocalizationKeys.ColQuantity, FilterColumnDataType.Number, o => o.QuantityValue),
                new("AreaM2", LocalizationKeys.ColAreaM2, FilterColumnDataType.Number, o => o.AreaM2),
                new("Ds923", LocalizationKeys.ColDs923, FilterColumnDataType.Text, o => o.Ds923Text),
                new("SeenAt", LocalizationKeys.ColSeenAt, FilterColumnDataType.Date, o => o.SeenAtUtc),
                new("UpdatedAt", LocalizationKeys.ColUpdatedAt, FilterColumnDataType.Date, o => o.UpdatedAtUtc),
            };

            return new TableFilterEngine<OrderRowItem>(
                descriptors,
                o => new[]
                {
                    o.Code,
                    o.CustomerName,
                    o.PrinterDisplay,
                    o.MaterialDisplay,
                    o.QuickSearchFilePath,
                },
                (row, chip) => chip switch
                {
                    "alert" => row.IsAlertHighlighted,
                    "pending" => row.EffectiveStatus == EffectiveOrderStatus.Pending,
                    "done" => row.EffectiveStatus == EffectiveOrderStatus.Done,
                    "syncing" => row.EffectiveStatus == EffectiveOrderStatus.SyncingOffline,
                    "conflict" => row.EffectiveStatus == EffectiveOrderStatus.Conflict,
                    _ => true,
                },
                clock);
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
