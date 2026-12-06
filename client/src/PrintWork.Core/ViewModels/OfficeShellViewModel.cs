using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;

namespace PrintWork.Core.ViewModels
{
    public sealed class OfficeShellViewModel : ObservableObject
    {
        public const int DefaultPageLimit = 200;
        public const int MaxBatchDraftFiles = 100;
        public const int RemoveDropzoneChunkSize = 100;

        private readonly ApiClient _apiClient;
        private readonly LocalConfigStore _configStore;
        private readonly ILocalSmbProbe _smbProbe;
        private readonly ILocalizationProvider _loc;
        private readonly CatalogStore _catalogStore;
        private readonly Func<DateTimeOffset> _clock;

        private readonly HashSet<long> _conflictAlertOrderIds = new();
        private readonly Dictionary<long, StagedOrderSnapshot> _stagedSelections = new();
        private readonly Dictionary<long, OrderRowItem> _stagedRows = new();
        private readonly HashSet<string> _seenAlertKeys = new(StringComparer.Ordinal);
        private long? _alertHighWaterEventId;
        private bool _isSubmittingBatch;
        private List<DuplicatePendingBatch> _pendingDuplicateBatches = new();
        private ActorInfo _currentActor = new();
        private string? _nextCursor;
        private OrderListQuery _appliedOrderFilters = new() { Scope = "all", Limit = DefaultPageLimit };
        private int _filterRequestVersion;
        private int _selectionVersion;
        private OrderRowItem? _selectedOrder;
        private MonthlyReportDisplayItem? _selectedReport;
        private PrinterFilterChoice? _selectedFilterPrinter;
        private LiveConnectionState _connectionState = LiveConnectionState.Disconnected;

        private bool _isDropzoneOpen;
        private bool _isFiltersOpen;
        private bool _isDetailOpen = true;
        private double _dropzoneWidth = 260.0;
        private DropzoneViewMode _dropzoneViewMode = DropzoneViewMode.Details;
        private double _detailWidth = 355.0;
        private bool _showHorizontalGridLines = true;
        private bool _showVerticalGridLines = true;
        private RowAlternationMode _rowAlternationMode = RowAlternationMode.None;
        private int _frozenColumnCount = 2;
        private bool _isBusy;
        private string _statusMessage = string.Empty;

        private bool _scopeMineOnly;
        private string _filterMonth = string.Empty;
        private string _filterStatus = string.Empty;
        private long? _filterPrinterId;
        private string _filterAssignee = string.Empty;
        private string _filterPerformer = string.Empty;
        private string _filterQuery = string.Empty;
        private string _clientQuickSearchText = string.Empty;
        private string _quickStatusFilter = string.Empty;
        private bool _hasPendingRemoteUpdates;
        private string? _hiddenCreatedOrderCode;

        private string _reportYearMonth;
        private long _liveTotalOrders;
        private string _liveTotalAreaM2Text = "0.00";
        private bool _hasAnyPostFinalizeDivergence;

        public OfficeShellViewModel(
            ApiClient apiClient,
            LocalConfigStore configStore,
            ILocalSmbProbe smbProbe,
            ILocalizationProvider loc,
            CatalogStore? catalogStore = null,
            Func<DateTimeOffset>? clock = null)
        {
            _apiClient = apiClient;
            _configStore = configStore;
            _smbProbe = smbProbe;
            _loc = loc;
            _catalogStore = catalogStore ?? new CatalogStore();
            _clock = clock ?? (() => DateTimeOffset.UtcNow);

            Detail = new OrderDetailViewModel(loc, _clock);
            Admin = new AdminCatalogViewModel(apiClient, loc, _catalogStore, _clock);
            CrossStats = new CrossStatsViewModel(apiClient, _catalogStore, loc, _clock);
            NewOrderRow = new InlineNewOrderViewModel(_catalogStore, configStore, loc, _clock);

            OrdersFilterEngine = CreateOrdersFilterEngine(_loc, _clock);
            LiveReportFilterEngine = CreateLiveReportFilterEngine(_clock);
            MonthlyReportFilterEngine = CreateMonthlyReportFilterEngine(_clock);

            OrdersFilterEngine.FiltersChanged += (_, _) =>
            {
                NotifyHiddenAlertState();
                OnPropertyChanged(nameof(HiddenStagedCount));
            };
            Orders.CollectionChanged += OnOrdersCollectionChanged;

            _catalogStore.CatalogsChanged += (_, _) => SyncCatalogCollectionsFromStore();
            Admin.CatalogsUpdated += (_, _) => SyncCatalogCollectionsFromStore();

            _reportYearMonth = _clock().ToOffset(TimeSpan.FromHours(7)).ToString("yyyy-MM", CultureInfo.InvariantCulture);

            UiPreferences prefs = _configStore.LoadUiPreferences();
            _isDropzoneOpen = prefs.DropzonePanelOpen;
            _isFiltersOpen = prefs.FiltersPanelOpen;
            _isDetailOpen = prefs.DetailPanelOpen;
            _dropzoneWidth = prefs.DropzonePanelWidth;
            _dropzoneViewMode = prefs.DropzoneViewMode;
            _detailWidth = prefs.DetailPanelWidth;
            _showHorizontalGridLines = prefs.ShowHorizontalGridLines;
            _showVerticalGridLines = prefs.ShowVerticalGridLines;
            _rowAlternationMode = prefs.RowAlternationMode;
            _frozenColumnCount = Math.Max(0, Math.Min(3, prefs.FrozenColumnCount));

            StatusChoices.Add(new LocalizedChoice(string.Empty, loc.Get(LocalizationKeys.FilterAllStatuses)));
            foreach (string st in ServerCodes.OrderStatuses)
            {
                StatusChoices.Add(new LocalizedChoice(st, loc.Get(LocalizationKeys.OrderStatusKey(st))));
            }
            var allPrinters = new PrinterFilterChoice(null, loc.Get(LocalizationKeys.FilterAllPrinters));
            FilterPrinterChoices.Add(allPrinters);
            _selectedFilterPrinter = allPrinters;
        }

        public event EventHandler<string>? UrgentAlertArrived;
        public event EventHandler? MonthlyReportDataUpdated;
        /// <summary>Raised around in-place SSE row merges so the grid can keep its multi-selection.</summary>
        public event EventHandler? OrdersMergeStarting;
        public event EventHandler? OrdersMerged;

        public IReadOnlyCollection<long> ConflictAlertOrderIds => _conflictAlertOrderIds;

        private Dictionary<long, string> BuildPostProcessNameMap()
        {
            var map = new Dictionary<long, string>();
            foreach (SimpleCatalogRecord pp in _catalogStore.PostProcesses)
            {
                if (!string.IsNullOrWhiteSpace(pp.Name))
                {
                    map[pp.Id] = pp.Name;
                }
            }
            return map;
        }

        public CatalogStore CatalogStore => _catalogStore;
        public OrderDetailViewModel Detail { get; }
        public AdminCatalogViewModel Admin { get; }
        public CrossStatsViewModel CrossStats { get; }
        public InlineNewOrderViewModel NewOrderRow { get; }
        public TableFilterEngine<OrderRowItem> OrdersFilterEngine { get; }
        public TableFilterEngine<ReportSnapshotDisplayItem> LiveReportFilterEngine { get; }
        public TableFilterEngine<MonthlyReportDisplayItem> MonthlyReportFilterEngine { get; }

        public ObservableCollection<DropzoneRowItem> DropzoneFiles { get; } = new();
        public ObservableCollection<OrderRowItem> Orders { get; } = new();
        public ObservableCollection<PrinterRecord> Printers { get; } = new();
        public ObservableCollection<SimpleCatalogRecord> Materials { get; } = new();
        public ObservableCollection<SimpleCatalogRecord> PostProcesses { get; } = new();
        public ObservableCollection<LocalizedChoice> StatusChoices { get; } = new();
        public ObservableCollection<PrinterFilterChoice> FilterPrinterChoices { get; } = new();
        public ObservableCollection<MonthlyReportDisplayItem> MonthlyReports { get; } = new();
        public ObservableCollection<ReportSnapshotDisplayItem> LiveReportItems { get; } = new();

        public ActorInfo CurrentActor => _currentActor;
        public bool IsManager => string.Equals(_currentActor.RoleCode, "manager", StringComparison.Ordinal);
        public string RoleLabel => _loc.Get(LocalizationKeys.RoleKey(_currentActor.RoleCode));
        private string _headerTitleKey = LocalizationKeys.TabOrders;
        private bool _streamWasReady;
        private bool _deploymentMismatch;
        public string HeaderTitle => _loc.Get(_headerTitleKey);

        public void SetActiveWorkspaceTab(int tabIndex)
        {
            string key = tabIndex switch
            {
                1 => LocalizationKeys.TabCalendar,
                2 => LocalizationKeys.TabReports,
                3 => LocalizationKeys.TabAdmin,
                _ => LocalizationKeys.TabOrders,
            };
            if (SetProperty(ref _headerTitleKey, key))
            {
                OnPropertyChanged(nameof(HeaderTitle));
            }
        }

        public void OnDeploymentMismatch()
        {
            _deploymentMismatch = true;
            StatusMessage = _loc.Get(LocalizationKeys.ErrorDeploymentMismatch);
        }
        public bool HasMoreOrders => !string.IsNullOrWhiteSpace(_nextCursor);

        // Locked invariant: the main orders DataGrid can never be collapsed or hidden.
        public bool IsMainGridVisible => true;

        public bool IsDropzoneOpen
        {
            get => _isDropzoneOpen;
            set
            {
                if (SetProperty(ref _isDropzoneOpen, value))
                {
                    PersistUiPreferences();
                }
            }
        }

        public bool IsFiltersOpen
        {
            get => _isFiltersOpen;
            set
            {
                if (SetProperty(ref _isFiltersOpen, value))
                {
                    PersistUiPreferences();
                }
            }
        }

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

        public double DropzoneWidth
        {
            get => _dropzoneWidth;
            set => SetProperty(ref _dropzoneWidth, Math.Max(180.0, value));
        }

        public DropzoneViewMode DropzoneViewMode
        {
            get => _dropzoneViewMode;
            set
            {
                if (SetProperty(ref _dropzoneViewMode, value))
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

        public bool ShowHorizontalGridLines
        {
            get => _showHorizontalGridLines;
            set
            {
                if (SetProperty(ref _showHorizontalGridLines, value))
                {
                    PersistUiPreferences();
                }
            }
        }

        public bool ShowVerticalGridLines
        {
            get => _showVerticalGridLines;
            set
            {
                if (SetProperty(ref _showVerticalGridLines, value))
                {
                    PersistUiPreferences();
                }
            }
        }

        public RowAlternationMode RowAlternationMode
        {
            get => _rowAlternationMode;
            set
            {
                if (SetProperty(ref _rowAlternationMode, value))
                {
                    OnPropertyChanged(nameof(IsZebraRows));
                    PersistUiPreferences();
                }
            }
        }

        public bool IsZebraRows
        {
            get => _rowAlternationMode == RowAlternationMode.Zebra;
            set => RowAlternationMode = value ? RowAlternationMode.Zebra : RowAlternationMode.None;
        }

        public int FrozenColumnCount
        {
            get => _frozenColumnCount;
            set
            {
                int clamped = Math.Max(0, Math.Min(3, value));
                if (SetProperty(ref _frozenColumnCount, clamped))
                {
                    PersistUiPreferences();
                }
            }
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

        public MonthlyReportDisplayItem? SelectedReport
        {
            get => _selectedReport;
            set => SetProperty(ref _selectedReport, value);
        }

        public bool ScopeMineOnly
        {
            get => _scopeMineOnly;
            set
            {
                if (SetProperty(ref _scopeMineOnly, value))
                {
                    NotifyAdvancedFilterCount();
                }
            }
        }

        public string FilterMonth
        {
            get => _filterMonth;
            set
            {
                if (SetProperty(ref _filterMonth, value))
                {
                    NotifyAdvancedFilterCount();
                }
            }
        }

        public string FilterStatus
        {
            get => _filterStatus;
            set
            {
                if (SetProperty(ref _filterStatus, value))
                {
                    NotifyAdvancedFilterCount();
                }
            }
        }

        public long? FilterPrinterId
        {
            get => _filterPrinterId;
            set
            {
                if (SetProperty(ref _filterPrinterId, value))
                {
                    NotifyAdvancedFilterCount();
                }
            }
        }

        public PrinterFilterChoice? SelectedFilterPrinter
        {
            get => _selectedFilterPrinter;
            set
            {
                if (SetProperty(ref _selectedFilterPrinter, value))
                {
                    FilterPrinterId = value?.Id;
                }
            }
        }

        public string FilterAssignee
        {
            get => _filterAssignee;
            set
            {
                if (SetProperty(ref _filterAssignee, value))
                {
                    NotifyAdvancedFilterCount();
                }
            }
        }

        public string FilterPerformer
        {
            get => _filterPerformer;
            set
            {
                if (SetProperty(ref _filterPerformer, value))
                {
                    NotifyAdvancedFilterCount();
                }
            }
        }

        public string FilterQuery
        {
            get => _filterQuery;
            set => SetProperty(ref _filterQuery, value);
        }

        public string ClientQuickSearchText
        {
            get => _clientQuickSearchText;
            set
            {
                string next = value ?? string.Empty;
                if (SetProperty(ref _clientQuickSearchText, next))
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

        public bool HasPendingRemoteUpdates
        {
            get => _hasPendingRemoteUpdates;
            private set => SetProperty(ref _hasPendingRemoteUpdates, value);
        }

        public string? HiddenCreatedOrderCode
        {
            get => _hiddenCreatedOrderCode;
            private set
            {
                if (SetProperty(ref _hiddenCreatedOrderCode, value))
                {
                    OnPropertyChanged(nameof(HasHiddenCreatedOrder));
                    OnPropertyChanged(nameof(HiddenCreatedOrderBannerText));
                }
            }
        }

        public bool HasHiddenCreatedOrder => !string.IsNullOrWhiteSpace(_hiddenCreatedOrderCode);
        public string HiddenCreatedOrderBannerText => HasHiddenCreatedOrder
            ? _loc.Format(LocalizationKeys.NewRecordHiddenCreatedBanner, _hiddenCreatedOrderCode!)
            : string.Empty;

        public int HiddenAlertCount => Orders.Count(o => o.IsAlertHighlighted && !OrdersFilterEngine.Matches(o));
        public bool HasHiddenAlerts => HiddenAlertCount > 0;
        public string HiddenAlertBannerText => HasHiddenAlerts
            ? _loc.Format(LocalizationKeys.HiddenAlertBannerFormat, HiddenAlertCount)
            : string.Empty;

        public int ActiveAdvancedFilterCount
        {
            get
            {
                int count = 0;
                if (ScopeMineOnly)
                {
                    count++;
                }
                if (!string.IsNullOrWhiteSpace(FilterMonth))
                {
                    count++;
                }
                if (!string.IsNullOrWhiteSpace(FilterStatus))
                {
                    count++;
                }
                if (FilterPrinterId.HasValue)
                {
                    count++;
                }
                if (!string.IsNullOrWhiteSpace(FilterAssignee))
                {
                    count++;
                }
                if (!string.IsNullOrWhiteSpace(FilterPerformer))
                {
                    count++;
                }
                return count;
            }
        }

        public bool HasActiveAdvancedFilters => ActiveAdvancedFilterCount > 0;

        private void NotifyAdvancedFilterCount()
        {
            OnPropertyChanged(nameof(ActiveAdvancedFilterCount));
            OnPropertyChanged(nameof(HasActiveAdvancedFilters));
        }

        public string ReportYearMonth
        {
            get => _reportYearMonth;
            set => SetProperty(ref _reportYearMonth, value);
        }

        public long LiveTotalOrders
        {
            get => _liveTotalOrders;
            private set => SetProperty(ref _liveTotalOrders, value);
        }

        public string LiveTotalAreaM2Text
        {
            get => _liveTotalAreaM2Text;
            private set => SetProperty(ref _liveTotalAreaM2Text, value);
        }

        public bool HasAnyPostFinalizeDivergence
        {
            get => _hasAnyPostFinalizeDivergence;
            private set => SetProperty(ref _hasAnyPostFinalizeDivergence, value);
        }

        public int KpiTotalOrders => Orders.Count;
        public int KpiPendingOrders => Orders.Count(o => o.IsPending || o.IsDraft);
        public int KpiAlertOrders => Orders.Count(o => o.IsAlertHighlighted);
        public bool HasAlertOrders => KpiAlertOrders > 0;
        public int KpiDoneOrders => Orders.Count(o => o.IsDone);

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

        public bool HasDropzoneFiles => DropzoneFiles.Count > 0;
        public int DropzoneReadyCount => DropzoneFiles.Count(d => d.IsSelectableForDraft);
        public bool HasDropzoneReadyFiles => DropzoneReadyCount > 0;

        public string KpiDropzoneReadySummary
        {
            get
            {
                return _loc.Format(LocalizationKeys.DropzoneReadyCountFormat, DropzoneReadyCount);
            }
        }

        public bool HasLiveReportItems => LiveReportItems.Count > 0;

        public string LatestReportSummaryText => MonthlyReports.Count > 0
            ? $"{MonthlyReports[0].RevisionText} - {MonthlyReports[0].CreatedAtText}"
            : _loc.Get(LocalizationKeys.KpiNoSnapshot);

        public string DivergenceSummaryText => HasAnyPostFinalizeDivergence
            ? _loc.Get(LocalizationKeys.KpiHasDivergence)
            : _loc.Get(LocalizationKeys.KpiSyncedOk);

        public string DivergenceTone => HasAnyPostFinalizeDivergence ? "conflict" : "done";

        public IReadOnlyList<ChartBucket> BuildOperatorAreaStats()
        {
            return LiveReportItems
                .GroupBy(i => string.IsNullOrWhiteSpace(i.PerformerDisplay) ? "-" : i.PerformerDisplay.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => new ChartBucket(g.Key, g.Sum(x => x.AreaMm2) / 1_000_000.0, g.Count()))
                .OrderByDescending(b => b.AreaM2)
                .ToList();
        }

        public IReadOnlyList<ChartBucket> BuildPrinterAreaStats()
        {
            return LiveReportItems
                .GroupBy(i => string.IsNullOrWhiteSpace(i.PrinterName) ? "-" : i.PrinterName.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => new ChartBucket(g.Key, g.Sum(x => x.AreaMm2) / 1_000_000.0, g.Count()))
                .OrderByDescending(b => b.AreaM2)
                .ToList();
        }

        private void NotifyOrderKpis()
        {
            OnPropertyChanged(nameof(KpiTotalOrders));
            OnPropertyChanged(nameof(KpiPendingOrders));
            OnPropertyChanged(nameof(KpiAlertOrders));
            OnPropertyChanged(nameof(HasAlertOrders));
            OnPropertyChanged(nameof(KpiDoneOrders));
            OnPropertyChanged(nameof(KpiTotalAreaM2Text));
        }

        private void NotifyDropzoneKpis()
        {
            OnPropertyChanged(nameof(HasDropzoneFiles));
            OnPropertyChanged(nameof(DropzoneReadyCount));
            OnPropertyChanged(nameof(HasDropzoneReadyFiles));
            OnPropertyChanged(nameof(KpiDropzoneReadySummary));
        }

        public void SetActor(ActorInfo actor)
        {
            _currentActor = actor;
            Detail.SetRole(actor.RoleCode);
            Admin.SetRole(actor.RoleCode);
            OnPropertyChanged(nameof(CurrentActor));
            OnPropertyChanged(nameof(IsManager));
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
            prefs.DropzonePanelOpen = IsDropzoneOpen;
            prefs.DropzonePanelWidth = DropzoneWidth;
            prefs.DropzoneViewMode = DropzoneViewMode;
            prefs.FiltersPanelOpen = IsFiltersOpen;
            prefs.DetailPanelOpen = IsDetailOpen;
            prefs.DetailPanelWidth = DetailWidth;
            prefs.ShowHorizontalGridLines = ShowHorizontalGridLines;
            prefs.ShowVerticalGridLines = ShowVerticalGridLines;
            prefs.RowAlternationMode = RowAlternationMode;
            prefs.FrozenColumnCount = FrozenColumnCount;
            _configStore.SaveUiPreferences(prefs);
        }

        public void SetStatusMessage(string message)
        {
            StatusMessage = message;
        }

        public async Task InitializeAsync(ActorInfo actor, CancellationToken ct = default)
        {
            SetActor(actor);
            await LoadCatalogsAsync(ct);
            Admin.SyncFromCatalogStore();
            if (string.Equals(actor.RoleCode, "manager", StringComparison.Ordinal))
            {
                await Task.WhenAll(
                    RefreshAllOrdersTabAsync(ct),
                    LoadMonthlyReportsAsync(ct),
                    Admin.LoadManagerOnlyPanelsAsync(ct));
            }
            else
            {
                await Task.WhenAll(
                    RefreshAllOrdersTabAsync(ct),
                    LoadMonthlyReportsAsync(ct));
            }
            await ReconcilePendingDuplicateBatchesAsync(ct);
        }

        public async Task LoadCatalogsAsync(CancellationToken ct = default)
        {
            await _catalogStore.RefreshAsync(_apiClient, ct);
        }

        private void SyncCatalogCollectionsFromStore()
        {
            Printers.Clear();
            FilterPrinterChoices.Clear();
            var allPrinters = new PrinterFilterChoice(null, _loc.Get(LocalizationKeys.FilterAllPrinters));
            FilterPrinterChoices.Add(allPrinters);
            foreach (PrinterRecord p in _catalogStore.Printers)
            {
                Printers.Add(p);
                FilterPrinterChoices.Add(new PrinterFilterChoice(p.Id, p.Name));
            }
            SelectedFilterPrinter = FilterPrinterChoices.FirstOrDefault(c => c.Id == FilterPrinterId) ?? allPrinters;

            Materials.Clear();
            foreach (SimpleCatalogRecord m in _catalogStore.Materials)
            {
                Materials.Add(m);
            }

            PostProcesses.Clear();
            foreach (SimpleCatalogRecord pp in _catalogStore.PostProcesses)
            {
                PostProcesses.Add(pp);
            }

            Detail.UpdateCatalogs(
                _catalogStore.Printers,
                _catalogStore.Materials,
                _catalogStore.PostProcesses,
                _catalogStore.ToMutablePrinterMaterialsDictionary());
        }

        public async Task RefreshAllOrdersTabAsync(CancellationToken ct = default)
        {
            IsBusy = true;
            try
            {
                await Task.WhenAll(
                    LoadDropzoneAsync(ct),
                    LoadOrdersAsync(resetCursor: true, ct));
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

        public async Task LoadDropzoneAsync(CancellationToken ct = default)
        {
            DropzoneFilesResponse dz = await _apiClient.GetDropzoneFilesAsync(ct);
            ApplyDropzoneItems(dz.Items);
        }

        public async Task<bool> StageDropzoneLocalPathsAsync(
            IEnumerable<string> localOrUncPaths,
            Func<string, string?>? mappedDriveResolver = null,
            Func<string, bool>? isDirectoryCheck = null,
            CancellationToken ct = default)
        {
            List<string> rawList = localOrUncPaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToList();
            if (rawList.Count == 0)
            {
                return false;
            }

            ClientConfig cfg = _configStore.LoadConfig();
            IsBusy = true;
            try
            {
                (List<string> validRelPaths, int localRejected) = await Task.Run(() =>
                {
                    var dedup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var resolved = new List<string>();
                    int rejectedCount = 0;
                    foreach (string raw in rawList)
                    {
                        if (DropzonePathResolver.TryResolve(
                            raw,
                            cfg.OfficeDropzoneUncRoot,
                            out string relPath,
                            out _,
                            mappedDriveResolver,
                            isDirectoryCheck))
                        {
                            if (dedup.Add(relPath))
                            {
                                resolved.Add(relPath);
                            }
                        }
                        else
                        {
                            rejectedCount++;
                        }
                    }
                    return (resolved, rejectedCount);
                }, ct);

                if (validRelPaths.Count == 0)
                {
                    StatusMessage = _loc.Format(LocalizationKeys.MsgDropzoneAllRejected, localRejected);
                    return false;
                }

                StageDropzoneFilesResponse resp = await _apiClient.StageDropzoneFilesAsync(validRelPaths, ct);
                ApplyDropzoneItems(resp.Items);
                int totalRejected = localRejected + resp.Rejected.Count;
                StatusMessage = _loc.Format(
                    LocalizationKeys.MsgDropzoneStagedSummary,
                    resp.Added.Count,
                    resp.AlreadyPresent.Count,
                    totalRejected);
                return resp.Added.Count > 0 || resp.AlreadyPresent.Count > 0;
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

        public async Task<bool> RemoveDropzoneFilesAsync(IReadOnlyList<string> relPaths, CancellationToken ct = default)
        {
            List<string> uniquePaths = relPaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (uniquePaths.Count == 0)
            {
                StatusMessage = _loc.Get(LocalizationKeys.MsgDropzoneNothingSelected);
                return false;
            }
            IsBusy = true;
            try
            {
                int totalRemoved = 0;
                int totalSkipped = 0;
                List<DropzoneFileItem>? lastItems = null;

                for (int offset = 0; offset < uniquePaths.Count; offset += RemoveDropzoneChunkSize)
                {
                    int take = Math.Min(RemoveDropzoneChunkSize, uniquePaths.Count - offset);
                    List<string> chunk = uniquePaths.GetRange(offset, take);
                    RemoveDropzoneFilesResponse resp = await _apiClient.RemoveDropzoneFilesAsync(chunk, ct);
                    totalRemoved += resp.Removed.Count;
                    totalSkipped += resp.SkippedAttached.Count;
                    lastItems = resp.Items;
                }

                if (lastItems is not null)
                {
                    ApplyDropzoneItems(lastItems);
                }
                StatusMessage = _loc.Format(
                    LocalizationKeys.MsgDropzoneRemovedSummary,
                    totalRemoved,
                    totalSkipped);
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

        private void ApplyDropzoneItems(IEnumerable<DropzoneFileItem> items)
        {
            DropzoneFiles.Clear();
            foreach (DropzoneFileItem item in items)
            {
                DropzoneFiles.Add(new DropzoneRowItem(item, _loc));
            }
            NotifyDropzoneKpis();
        }

        public OrderListQuery BuildOrderFilterQuery(string? cursor = null)
            => new()
            {
                Limit = DefaultPageLimit, Cursor = cursor, Scope = _appliedOrderFilters.Scope,
                Month = _appliedOrderFilters.Month, Status = _appliedOrderFilters.Status,
                PrinterId = _appliedOrderFilters.PrinterId, Assignee = _appliedOrderFilters.Assignee,
                Performer = _appliedOrderFilters.Performer, Q = _appliedOrderFilters.Q,
            };

        public Task ApplyServerFiltersAsync(CancellationToken ct = default)
        {
            var query = new OrderListQuery
            {
                Limit = DefaultPageLimit,
                Scope = ScopeMineOnly ? "mine" : "all",
                Month = string.IsNullOrWhiteSpace(FilterMonth) ? null : FilterMonth.Trim(),
                Status = string.IsNullOrWhiteSpace(FilterStatus) ? null : FilterStatus.Trim(),
                PrinterId = FilterPrinterId,
                Assignee = string.IsNullOrWhiteSpace(FilterAssignee) ? null : FilterAssignee.Trim(),
                Performer = string.IsNullOrWhiteSpace(FilterPerformer) ? null : FilterPerformer.Trim(),
                Q = string.IsNullOrWhiteSpace(FilterQuery) ? null : FilterQuery.Trim(),
            };
            ++_filterRequestVersion;
            return LoadOrderPageAsync(query, true, ct, applyFilters: true);
        }

        public void ClearFilters()
        {
            ScopeMineOnly = false;
            FilterMonth = string.Empty;
            FilterStatus = string.Empty;
            FilterPrinterId = null;
            SelectedFilterPrinter = FilterPrinterChoices.FirstOrDefault();
            FilterAssignee = string.Empty;
            FilterPerformer = string.Empty;
            FilterQuery = string.Empty;
        }

        public void ClearAllClientFilters()
        {
            ClientQuickSearchText = string.Empty;
            QuickStatusFilter = string.Empty;
            OrdersFilterEngine.ClearAllClientFilters();
            HiddenCreatedOrderCode = null;
        }

        public void RevealHiddenAlerts()
        {
            ClearAllClientFilters();
            QuickStatusFilter = "alert";

            OrderRowItem? firstAlert = Orders.FirstOrDefault(o => o.IsAlertHighlighted);
            if (firstAlert is not null)
            {
                SelectedOrder = firstAlert;
            }
        }

        public void RevealCreatedOrder()
        {
            string? targetCode = HiddenCreatedOrderCode;
            ClearAllClientFilters();
            if (!string.IsNullOrWhiteSpace(targetCode))
            {
                OrderRowItem? match = Orders.FirstOrDefault(o => string.Equals(o.Code, targetCode, StringComparison.Ordinal));
                if (match is not null)
                {
                    SelectedOrder = match;
                }
            }
        }

        public Task LoadOrdersAsync(bool resetCursor, CancellationToken ct = default)
            => LoadOrdersInternalAsync(resetCursor, ct);

        private async Task LoadOrdersInternalAsync(bool resetCursor, CancellationToken ct)
        {
            await LoadOrderPageAsync(BuildOrderFilterQuery(resetCursor ? null : _nextCursor), resetCursor, ct);
            if (resetCursor && string.Equals(_headerTitleKey, LocalizationKeys.TabCalendar, StringComparison.Ordinal) && HasMoreOrders)
            {
                await EnsureAllOrderPagesLoadedAsync(ct);
            }
        }

        public async Task EnsureAllOrderPagesLoadedAsync(CancellationToken ct = default)
        {
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);
            while (!string.IsNullOrWhiteSpace(_nextCursor) && !ct.IsCancellationRequested)
            {
                string cursor = _nextCursor!;
                if (!seenCursors.Add(cursor))
                {
                    break;
                }
                int beforeCount = Orders.Count;
                await LoadOrderPageAsync(BuildOrderFilterQuery(cursor), resetCursor: false, ct);
                if (string.Equals(_nextCursor, cursor, StringComparison.Ordinal) || Orders.Count == beforeCount && !HasMoreOrders)
                {
                    break;
                }
            }
        }

        private async Task LoadOrderPageAsync(OrderListQuery query, bool resetCursor, CancellationToken ct, bool applyFilters = false)
        {
            long? prevId = Detail.OrderId ?? SelectedOrder?.Id;
            OrderListQuery startedWith = _appliedOrderFilters;
            int version = _filterRequestVersion;
            try
            {
                OrderListResponse page = await _apiClient.ListOrdersAsync(query, ct);
                if (version != _filterRequestVersion || !ReferenceEquals(startedWith, _appliedOrderFilters))
                {
                    return;
                }
                if (applyFilters)
                {
                    _appliedOrderFilters = query;
                }
                if (resetCursor)
                {
                    Orders.Clear();
                    HasPendingRemoteUpdates = false;
                }

                IReadOnlyDictionary<long, string> ppNames = BuildPostProcessNameMap();
                var existingIds = resetCursor ? null : new HashSet<long>(Orders.Select(o => o.Id));
                foreach (OrderListItemResponse item in page.Items)
                {
                    if (existingIds is not null && !existingIds.Add(item.Id))
                    {
                        continue;
                    }
                    Orders.Add(new OrderRowItem(
                        item,
                        _loc,
                        isAlertHighlighted: _conflictAlertOrderIds.Contains(item.Id),
                        postProcessNames: ppNames)
                    {
                        IsStaged = _stagedSelections.ContainsKey(item.Id),
                    });
                }
                _nextCursor = page.NextCursor;
                OnPropertyChanged(nameof(HasMoreOrders));
                NotifyOrderKpis();
                NotifyHiddenAlertState();

                if (prevId.HasValue)
                {
                    OrderRowItem? match = Orders.FirstOrDefault(o => o.Id == prevId.Value);
                    if (match is not null)
                    {
                        SelectedOrder = match;
                    }
                }
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc, _configStore.LoadConfig().ServerBaseUrl);
            }
        }

        public void UpdateDisplayUnits(string dimUnit, string areaUnit)
        {
            Detail.SetDisplayUnits(dimUnit, areaUnit);
            OnPropertyChanged(nameof(StagedAreaText));
        }

        public bool BeginCreateOrder()
        {
            if (HasUnsavedInspectorChanges)
            {
                NotifyUnsavedInspectorBlocksSelection();
                return false;
            }
            if (IsBusy || string.Equals(_currentActor.RoleCode, "operator", StringComparison.Ordinal))
            {
                return false;
            }
            _selectionVersion++;
            ClearStagedSelections();
            Detail.BeginCreate();
            SelectedOrder = null;
            IsDetailOpen = true;
            StatusMessage = string.Empty;
            return true;
        }

        public void DiscardInspectorChanges()
            => Detail.LoadDetail(Detail.CurrentDetail);

        private bool HasUnsavedInspectorChanges => Detail.IsDirty || Detail.IsCompletionEditDirty;

        public async Task<bool> SaveNewOrderAsync(CancellationToken ct = default)
        {
            if (IsBusy || !Detail.IsCreating)
            {
                return false;
            }

            CreateManualOrderRequest? request = Detail.BuildCreateRequest(out string? validationError);
            if (request is null)
            {
                StatusMessage = validationError ?? _loc.Get(LocalizationKeys.MsgInvalidNumber);
                return false;
            }

            IsBusy = true;
            try
            {
                OrderDetailResponse created = await _apiClient.CreateManualOrderAsync(request, ct);
                Detail.LoadDetail(created);
                await LoadOrdersAsync(resetCursor: true, ct);
                SelectedOrder = Orders.FirstOrDefault(row => row.Id == created.Order.Id);
                HiddenCreatedOrderCode = SelectedOrder is not null && OrdersFilterEngine.Matches(SelectedOrder) ? null : created.Order.Code;
                IsDetailOpen = true;
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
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

        public void NotifyUnsavedInspectorBlocksSelection()
            => StatusMessage = _loc.Get(LocalizationKeys.InspectorUnsavedBlocksSelection);

        public async Task SelectOrderAsync(OrderRowItem? row, CancellationToken ct = default)
        {
            if (HasUnsavedInspectorChanges && row?.Id != Detail.OrderId)
            {
                NotifyUnsavedInspectorBlocksSelection();
                return;
            }
            if (Detail.IsBatchEdit || HasUnsavedInspectorChanges || (Detail.IsCreating && row is null))
            {
                return;
            }
            int version = ++_selectionVersion;
            SelectedOrder = row;
            if (row?.Id != Detail.OrderId)
            {
                Detail.LoadDetail(null);
            }
            if (row is null)
            {
                return;
            }

            try
            {
                StatusMessage = string.Empty;
                OrderDetailResponse detail = await _apiClient.GetOrderDetailAsync(row.Id, ct);
                if (version == _selectionVersion && !HasUnsavedInspectorChanges)
                {
                    _conflictAlertOrderIds.Remove(row.Id);
                    Detail.LoadDetail(detail);
                }
            }
            catch (Exception ex)
            {
                if (version == _selectionVersion)
                {
                    StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
                }
            }
        }

        public async Task<OrderDetailResponse?> SubmitInlineNewOrderAsync(CancellationToken ct = default)
        {
            OrderDetailResponse? created = await NewOrderRow.SubmitAsync(async (req, token) =>
            {
                OrderDetailResponse res = await _apiClient.CreateManualOrderAsync(req, token);
                return res;
            }, ct);

            if (created is not null)
            {
                await LoadOrdersAsync(resetCursor: true, ct);
                OrderRowItem? createdRow = Orders.FirstOrDefault(o => o.Id == created.Order.Id);
                if (createdRow is not null)
                {
                    SelectedOrder = createdRow;
                    HiddenCreatedOrderCode = OrdersFilterEngine.Matches(createdRow) ? null : created.Order.Code;
                }
                Detail.LoadDetail(created);
                IsDetailOpen = true;
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
            }
            return created;
        }

        public Task RefreshPendingUpdatesAsync(CancellationToken ct = default)
        {
            HasPendingRemoteUpdates = false;
            return RefreshAllOrdersTabAsync(ct);
        }

        public async Task<bool> CreateBatchDraftsFromDropzoneAsync(
            IReadOnlyList<string> relPaths,
            DraftInput? common = null,
            CancellationToken ct = default)
        {
            List<string> uniquePaths = relPaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (uniquePaths.Count == 0)
            {
                return false;
            }
            if (uniquePaths.Count > MaxBatchDraftFiles)
            {
                StatusMessage = _loc.Format(LocalizationKeys.DropzoneBatchLimitExceeded, uniquePaths.Count);
                return false;
            }
            IsBusy = true;
            try
            {
                BatchDraftResponse created = await _apiClient.CreateBatchDraftAsync(
                    new BatchDraftRequest
                    {
                        DropzoneRelPaths = uniquePaths,
                        Common = common ?? new DraftInput(),
                    },
                    ct);

                await RefreshAllOrdersTabAsync(ct);
                if (created.Items.Count > 0)
                {
                    Detail.LoadDetail(created.Items[0]);
                }
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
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

        public async Task<bool> CreateManualOrderAsync(CreateManualOrderRequest request, CancellationToken ct = default)
        {
            IsBusy = true;
            try
            {
                OrderDetailResponse created = await _apiClient.CreateManualOrderAsync(request, ct);
                await LoadOrdersAsync(resetCursor: true, ct);
                Detail.LoadDetail(created);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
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

        public async Task<bool> SaveSelectedOrderPatchAsync(string? reasonCode, string? reasonText, CancellationToken ct = default)
        {
            if (Detail.OrderId is null)
            {
                return false;
            }
            OrderPatchRequest? req = Detail.BuildPatchRequest(reasonCode, reasonText, out string? validationError);
            if (req is null)
            {
                StatusMessage = validationError ?? _loc.Get(LocalizationKeys.MsgInvalidNumber);
                return false;
            }

            IsBusy = true;
            try
            {
                OrderDetailResponse updated = await _apiClient.PatchOrderAsync(Detail.OrderId.Value, req, ct);
                Detail.LoadDetail(updated);
                await LoadOrdersAsync(resetCursor: true, ct);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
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

        public async Task<bool> PublishSelectedOrderAsync(CancellationToken ct = default)
        {
            if (Detail.CurrentDetail is null)
            {
                return false;
            }
            IsBusy = true;
            try
            {
                OrderDetailResponse updated = await _apiClient.PublishOrderAsync(
                    Detail.CurrentDetail.Order.Id,
                    Detail.CurrentDetail.Order.Revision,
                    ct);
                Detail.LoadDetail(updated);
                await RefreshAllOrdersTabAsync(ct);
                StatusMessage = _loc.Get(LocalizationKeys.MsgPublished);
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

        public async Task<bool> DuplicateSelectedOrderAsync(CancellationToken ct = default)
        {
            if (Detail.CurrentDetail is null)
            {
                return false;
            }
            IsBusy = true;
            try
            {
                OrderDetailResponse created = await _apiClient.DuplicateOrderAsync(Detail.CurrentDetail.Order.Id, ct);
                await LoadOrdersAsync(resetCursor: true, ct);
                Detail.LoadDetail(created);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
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

        public async Task<bool> ReplaceFileAsync(
            string dropzoneRelPath,
            string? reasonCode,
            string? reasonText,
            CancellationToken ct = default)
        {
            if (Detail.CurrentDetail is null)
            {
                return false;
            }
            IsBusy = true;
            try
            {
                OrderDetailResponse updated = await _apiClient.ReplaceFileAsync(
                    Detail.CurrentDetail.Order.Id,
                    new ReplaceFileRequest
                    {
                        ExpectedRevision = Detail.CurrentDetail.Order.Revision,
                        DropzoneRelPath = dropzoneRelPath,
                        ReasonCode = reasonCode,
                        ReasonText = reasonText,
                    },
                    ct);
                Detail.LoadDetail(updated);
                await RefreshAllOrdersTabAsync(ct);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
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

        public async Task<bool> ChangePrinterAsync(
            long newPrinterId,
            string? reasonCode,
            string? reasonText,
            CancellationToken ct = default)
        {
            if (Detail.CurrentDetail is null)
            {
                return false;
            }
            IsBusy = true;
            try
            {
                OrderDetailResponse updated = await _apiClient.ChangePrinterAsync(
                    Detail.CurrentDetail.Order.Id,
                    new ChangePrinterRequest
                    {
                        ExpectedRevision = Detail.CurrentDetail.Order.Revision,
                        PrinterId = newPrinterId,
                        ReasonCode = reasonCode,
                        ReasonText = reasonText,
                    },
                    ct);
                Detail.LoadDetail(updated);
                await LoadOrdersAsync(resetCursor: true, ct);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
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

        public async Task<bool> CompleteSelectedOrderAsync(string? reasonCode, string? reasonText, CancellationToken ct = default)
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
                    reasonCode,
                    reasonText,
                    ct);
                Detail.LoadDetail(updated);
                await LoadOrdersAsync(resetCursor: true, ct);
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

        public async Task<bool> SaveSelectedCompletionTimeAsync(CancellationToken ct = default)
        {
            if (IsBusy || !Detail.HasCompletionEdit || Detail.CurrentDetail?.Order is not OrderRecord order ||
                Detail.CompletionEditSeconds is not long seconds || SelectedOrder?.Id != order.Id)
            {
                return false;
            }

            string? reason = Detail.RequiresCompletionEditReason ? Detail.CompletionEditReason.Trim() : null;
            if (reason is not null && string.IsNullOrWhiteSpace(reason))
            {
                StatusMessage = _loc.Get(LocalizationKeys.DetailDoneAtReasonRequired);
                return false;
            }
            if (!Detail.IsCompletionEditInRange(seconds))
            {
                StatusMessage = _loc.Get(LocalizationKeys.DetailDoneAtOutOfRange);
                return false;
            }

            int selectionVersion = _selectionVersion;
            IsBusy = true;
            try
            {
                OrderDetailResponse updated = await _apiClient.EditDoneAtAsync(order.Id, order.Revision, seconds * 1000, reason, ct);
                if (selectionVersion == _selectionVersion && Detail.CurrentDetail?.Order is OrderRecord current &&
                    current.Id == order.Id && current.Revision <= updated.Order.Revision)
                {
                    Detail.LoadDetail(updated);
                    await LoadOrdersAsync(resetCursor: true, ct);
                }
                if (selectionVersion == _selectionVersion)
                {
                    StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
                }
                return true;
            }
            catch (Exception ex)
            {
                if (selectionVersion == _selectionVersion)
                {
                    StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
                }
                return false;
            }
            finally
            {
                IsBusy = false;
            }
        }

        public async Task<bool> ReopenSelectedOrderAsync(string? reasonCode, string? reasonText, CancellationToken ct = default)
        {
            if (Detail.CurrentDetail is null)
            {
                return false;
            }
            IsBusy = true;
            try
            {
                OrderDetailResponse updated = await _apiClient.ReopenOrderAsync(
                    Detail.CurrentDetail.Order.Id,
                    new RevisionReasonRequest
                    {
                        ExpectedRevision = Detail.CurrentDetail.Order.Revision,
                        ReasonCode = reasonCode,
                        ReasonText = reasonText,
                    },
                    ct);
                Detail.LoadDetail(updated);
                await LoadOrdersAsync(resetCursor: true, ct);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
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

        public async Task<bool> CancelSelectedOrderAsync(string? reasonCode, string? reasonText, CancellationToken ct = default)
        {
            if (Detail.CurrentDetail is null)
            {
                return false;
            }
            IsBusy = true;
            try
            {
                OrderDetailResponse updated = await _apiClient.CancelOrderAsync(
                    Detail.CurrentDetail.Order.Id,
                    new RevisionReasonRequest
                    {
                        ExpectedRevision = Detail.CurrentDetail.Order.Revision,
                        ReasonCode = reasonCode,
                        ReasonText = reasonText,
                    },
                    ct);
                Detail.LoadDetail(updated);
                await LoadOrdersAsync(resetCursor: true, ct);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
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

        public async Task<bool> SoftDeleteSelectedOrderAsync(string? reasonCode, string? reasonText, CancellationToken ct = default)
        {
            if (Detail.CurrentDetail is null)
            {
                return false;
            }
            IsBusy = true;
            try
            {
                await _apiClient.SoftDeleteOrderAsync(
                    Detail.CurrentDetail.Order.Id,
                    new RevisionReasonRequest
                    {
                        ExpectedRevision = Detail.CurrentDetail.Order.Revision,
                        ReasonCode = reasonCode,
                        ReasonText = reasonText,
                    },
                    ct);
                Detail.LoadDetail(null);
                SelectedOrder = null;
                await LoadOrdersAsync(resetCursor: true, ct);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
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

        public async Task<bool> DeleteSelectedDraftOrderAsync(CancellationToken ct = default)
        {
            if (Detail.CurrentDetail is null)
            {
                return false;
            }
            IsBusy = true;
            try
            {
                long id = Detail.CurrentDetail.Order.Id;
                long rev = Detail.CurrentDetail.Order.Revision;
                await _apiClient.DeleteDraftOrderAsync(id, rev, ct);
                _conflictAlertOrderIds.Remove(id);
                Detail.LoadDetail(null);
                SelectedOrder = null;
                await RefreshAllOrdersTabAsync(ct);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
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

        public async Task LoadMonthlyReportsAsync(CancellationToken ct = default)
        {
            try
            {
                MonthlyReportsView view = await _apiClient.GetMonthlyReportsAsync(ReportYearMonth, ct);
                LiveTotalOrders = view.LiveTotalOrders;
                LiveTotalAreaM2Text = (view.LiveTotalAreaMm2 / 1_000_000.0).ToString("0.00", CultureInfo.InvariantCulture);

                MonthlyReports.Clear();
                bool anyDiv = false;
                foreach (MonthlyReportRecord r in view.Reports)
                {
                    MonthlyReports.Add(new MonthlyReportDisplayItem(r, _loc));
                    if (r.HasPostFinalizeChanges)
                    {
                        anyDiv = true;
                    }
                }
                HasAnyPostFinalizeDivergence = anyDiv;
                SelectedReport = MonthlyReports.Count > 0 ? MonthlyReports[0] : null;

                LiveReportItems.Clear();
                foreach (ReportSnapshotItem item in view.LiveItems)
                {
                    LiveReportItems.Add(new ReportSnapshotDisplayItem(item, _loc));
                }
                OnPropertyChanged(nameof(HasLiveReportItems));
                OnPropertyChanged(nameof(LatestReportSummaryText));
                OnPropertyChanged(nameof(DivergenceSummaryText));
                OnPropertyChanged(nameof(DivergenceTone));
                MonthlyReportDataUpdated?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
        }

        public async Task FinalizeMonthlyReportAsync(CancellationToken ct = default)
        {
            IsBusy = true;
            try
            {
                await _apiClient.FinalizeMonthlyReportAsync(ReportYearMonth.Trim(), ct);
                await LoadMonthlyReportsAsync(ct);
                StatusMessage = _loc.Get(LocalizationKeys.MsgSaved);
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

        public async Task<bool> ExportMonthlyXlsxAsync(long reportId, string destinationPath, CancellationToken ct = default)
        {
            IsBusy = true;
            try
            {
                var req = new ExportXlsxRequest
                {
                    Filters = new OrderListQuery(),
                    Labels = LocalizationKeys.BuildExportLabels(_loc),
                };
                await _apiClient.ExportMonthlyXlsxToFileAsync(reportId, req, destinationPath, ct);
                StatusMessage = _loc.Get(LocalizationKeys.MsgExportSuccess);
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

        public async Task<bool> ExportFilteredXlsxAsync(string destinationPath, CancellationToken ct = default)
        {
            IsBusy = true;
            try
            {
                var req = new ExportXlsxRequest
                {
                    Filters = BuildOrderFilterQuery(),
                    Labels = LocalizationKeys.BuildExportLabels(_loc),
                };
                await _apiClient.ExportFilteredXlsxToFileAsync(req, destinationPath, ct);
                StatusMessage = _loc.Get(LocalizationKeys.MsgExportSuccess);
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

        public void ExportFilteredOrdersToXlsx(
            string destinationPath,
            IEnumerable<OrderRowItem>? visibleRows = null,
            IEnumerable<OrderRowItem>? selectedRows = null)
        {
            IEnumerable<OrderRowItem> filteredRows = visibleRows ?? Orders.Where(OrdersFilterEngine.Matches);
            List<OrderRowItem> exportRows = ClientXlsxExporter.ResolveContextualRows(selectedRows, filteredRows).ToList();
            decimal totalArea = 0m;
            foreach (OrderRowItem row in exportRows)
            {
                totalArea += row.AreaM2 ?? 0m;
            }

            DateTimeOffset vnNow = _clock().ToOffset(FilterValueHelper.VietnamOffset);
            FilteredExportColumn[] columns = BuildOrderExportColumns();
            var rows = new List<IReadOnlyList<FilteredExportCell>>(exportRows.Count);
            foreach (OrderRowItem r in exportRows)
            {
                rows.Add(BuildOrderExportRow(r));
            }

            string serverSummary = BuildServerFilterSummary();
            IReadOnlyList<FilterChipSummary> chips = OrdersFilterEngine.BuildActiveChips(_loc);
            string clientSummary = BuildClientFilterSummary(ClientQuickSearchText, QuickStatusFilter, chips);
            string truncatedNote = HasMoreOrders ? _loc.Get(LocalizationKeys.ExportMetaHasMoreOrders) : "-";

            var doc = new FilteredExportDocument
            {
                Columns = columns,
                Rows = rows,
                MetadataRows = new[]
                {
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaExportedBy), _currentActor.DisplayName),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaExportedAt), vnNow.ToString("dd/MM/yyyy hh:mm tt", CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaSourceTable), _loc.Get(LocalizationKeys.TabOrders)),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaServerFilters), serverSummary),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaClientFilters), clientSummary),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaRowScope), $"{exportRows.Count} / {Orders.Count}"),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaTotalAreaM2), totalArea.ToString("0.00", CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaTruncatedNote), truncatedNote),
                },
            };

            ClientXlsxExporter.Export(doc, destinationPath);
            StatusMessage = _loc.Get(LocalizationKeys.MsgExportSuccess);
        }

        private FilteredExportColumn[] BuildOrderExportColumns()
        {
            var list = new List<FilteredExportColumn>
            {
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColCode)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColStatus)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColFileVersion)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColReceivedDate)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColExpectedDelivery)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColCustomer)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColPrinter)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColMaterial)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColPerformer)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColAreaM2), isNumeric: true),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColDs918)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColDs923)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColSeenAt)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColAssignee)),
            };
            if (IsManager)
            {
                list.Add(new FilteredExportColumn(_loc.Get(LocalizationKeys.ColLastNetworkZone)));
            }
            return list.ToArray();
        }

        private IReadOnlyList<FilteredExportCell> BuildOrderExportRow(OrderRowItem r)
        {
            var cells = new List<FilteredExportCell>
            {
                FilteredExportCell.Text(r.Code),
                FilteredExportCell.Text(r.StatusText),
                FilteredExportCell.Text(r.FileVersionBadge),
                FilteredExportCell.Text(r.ReceivedDateText),
                FilteredExportCell.Text(ClientXlsxExporter.FormatExpectedDelivery12h(r.ExpectedDeliveryAt)),
                FilteredExportCell.Text(r.CustomerName),
                FilteredExportCell.Text(r.PrinterDisplay),
                FilteredExportCell.Text(r.MaterialDisplay),
                FilteredExportCell.Text(r.PerformerDisplay),
                FilteredExportCell.Number(r.AreaM2),
                FilteredExportCell.Text(r.Ds918Text),
                FilteredExportCell.Text(r.Ds923Text),
                FilteredExportCell.Text(r.SeenAtText),
                FilteredExportCell.Text(r.AssigneeDisplay),
            };
            if (IsManager)
            {
                cells.Add(FilteredExportCell.Text(r.LastNetworkZoneLabel));
            }
            return cells.ToArray();
        }

        public void ExportFilteredLiveReportToXlsx(string destinationPath, IEnumerable<ReportSnapshotDisplayItem>? visibleRows = null)
        {
            ClientXlsxExporter.Export(BuildLiveReportExport(visibleRows), destinationPath);
            StatusMessage = _loc.Get(LocalizationKeys.MsgExportSuccess);
        }

        public void ExportFilteredLiveReportToCsv(string destinationPath, IEnumerable<ReportSnapshotDisplayItem>? visibleRows = null)
        {
            ClientCsvExporter.Export(BuildLiveReportExport(visibleRows), destinationPath);
            StatusMessage = _loc.Get(LocalizationKeys.MsgExportSuccess);
        }

        private FilteredExportDocument BuildLiveReportExport(IEnumerable<ReportSnapshotDisplayItem>? visibleRows)
        {
            List<ReportSnapshotDisplayItem> exportRows = (visibleRows ?? LiveReportItems.Where(LiveReportFilterEngine.Matches)).ToList();
            decimal totalArea = exportRows.Sum(r => r.AreaM2Decimal);
            DateTimeOffset vnNow = _clock().ToOffset(FilterValueHelper.VietnamOffset);

            var columnList = new List<FilteredExportColumn>
            {
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColCode)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColDoneAt)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColPerformer)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColPrinter)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColCustomer)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColMaterial)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColDimensions)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColQuantity), isNumeric: true),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColAreaM2), isNumeric: true),
            };
            if (IsManager)
            {
                columnList.Add(new FilteredExportColumn(_loc.Get(LocalizationKeys.ColLastNetworkZone)));
            }
            FilteredExportColumn[] columns = columnList.ToArray();

            var rows = new List<IReadOnlyList<FilteredExportCell>>(exportRows.Count);
            foreach (ReportSnapshotDisplayItem r in exportRows)
            {
                var cells = new List<FilteredExportCell>
                {
                    FilteredExportCell.Text(r.OrderCode),
                    FilteredExportCell.Text(r.DoneAtText),
                    FilteredExportCell.Text(r.PerformerDisplay),
                    FilteredExportCell.Text(r.PrinterName),
                    FilteredExportCell.Text(r.CustomerName),
                    FilteredExportCell.Text(r.MaterialName),
                    FilteredExportCell.Text(r.DimensionsText),
                    FilteredExportCell.Number(r.Quantity, isInteger: true),
                    FilteredExportCell.Number(r.AreaM2Decimal),
                };
                if (IsManager)
                {
                    cells.Add(FilteredExportCell.Text(r.LastNetworkZoneLabel));
                }
                rows.Add(cells.ToArray());
            }

            IReadOnlyList<FilterChipSummary> chips = LiveReportFilterEngine.BuildActiveChips(_loc);
            string clientSummary = BuildClientFilterSummary(LiveReportFilterEngine.QuickSearchText, LiveReportFilterEngine.QuickStatusFilter, chips);

            return new FilteredExportDocument
            {
                Columns = columns,
                Rows = rows,
                MetadataRows = new[]
                {
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaExportedBy), _currentActor.DisplayName),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaExportedAt), vnNow.ToString("dd/MM/yyyy hh:mm tt", CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaSourceTable), _loc.Get(LocalizationKeys.TabReports)),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaServerFilters), $"year_month={ReportYearMonth}"),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaClientFilters), clientSummary),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaRowScope), $"{exportRows.Count} / {LiveReportItems.Count}"),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaTotalAreaM2), totalArea.ToString("0.00", CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaTruncatedNote), "-"),
                },
            };
        }

        public async Task HandleServerEventAsync(ServerEventMessage ev, CancellationToken ct = default)
        {
            if (string.Equals(ev.Type, "stream_ready", StringComparison.Ordinal))
            {
                bool hasGap = _streamWasReady || _deploymentMismatch;
                await _apiClient.GetMeAsync(ct);
                _streamWasReady = true;
                _deploymentMismatch = false;
                await RefreshAllOrdersTabAsync(ct);
                await ReconcilePendingDuplicateBatchesAsync(ct);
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
                if (hasGap && string.IsNullOrEmpty(StatusMessage))
                {
                    StatusMessage = _loc.Get(LocalizationKeys.ConnCheckOrdersAfterGap);
                }
                return;
            }
            if (string.Equals(ev.Type, "order_deleted", StringComparison.Ordinal))
            {
                var deletedIds = new HashSet<long>();
                if (ev.OrderId.HasValue)
                {
                    deletedIds.Add(ev.OrderId.Value);
                }
                if (ev.OrderIds is not null)
                {
                    foreach (long id in ev.OrderIds)
                    {
                        deletedIds.Add(id);
                    }
                }
                if (deletedIds.Count > 0)
                {
                    bool stagedChanged = false;
                    foreach (long deletedId in deletedIds)
                    {
                        _conflictAlertOrderIds.Remove(deletedId);
                        stagedChanged |= _stagedSelections.Remove(deletedId);
                    }
                    for (int i = Orders.Count - 1; i >= 0; i--)
                    {
                        if (deletedIds.Contains(Orders[i].Id))
                        {
                            Orders.RemoveAt(i);
                        }
                    }
                    if (Detail.OrderId is long detId && deletedIds.Contains(detId) ||
                        SelectedOrder is OrderRowItem sel && deletedIds.Contains(sel.Id))
                    {
                        Detail.LoadDetail(null);
                        SelectedOrder = null;
                    }
                    NotifyOrderKpis();
                    NotifyHiddenAlertState();
                    if (stagedChanged)
                    {
                        NotifyStagingChanged();
                    }
                }
                await LoadDropzoneAsync(ct);
                return;
            }
            if (string.Equals(ev.Type, "orders_changed", StringComparison.Ordinal) ||
                string.Equals(ev.Type, "order_urgent_alert", StringComparison.Ordinal))
            {
                if (string.Equals(ev.Type, "order_urgent_alert", StringComparison.Ordinal))
                {
                    if (ev.EventId.HasValue)
                    {
                        _seenAlertKeys.Add($"{ev.EventId.Value}:{ev.AlertKind ?? string.Empty}");
                    }
                    if (string.Equals(ev.AlertKind, "offline_conflict", StringComparison.Ordinal))
                    {
                        if (ev.OrderId.HasValue)
                        {
                            _conflictAlertOrderIds.Add(ev.OrderId.Value);
                        }
                        string msg = _loc.Get(LocalizationKeys.AlertKindKey("offline_conflict"));
                        StatusMessage = msg;
                        UrgentAlertArrived?.Invoke(this, msg);
                    }
                }

                if (Orders.Count > DefaultPageLimit)
                {
                    HasPendingRemoteUpdates = true;
                    await LoadDropzoneAsync(ct);
                }
                else
                {
                    await Task.WhenAll(
                        MergeFirstPageOrdersInPlaceAsync(ct),
                        LoadDropzoneAsync(ct));
                }

                if (ev.OrderId.HasValue && Detail.OrderId == ev.OrderId.Value && !HasUnsavedInspectorChanges)
                {
                    OrderDetailResponse refreshed = await _apiClient.GetOrderDetailAsync(ev.OrderId.Value, ct);
                    if (Detail.OrderId == ev.OrderId.Value && !HasUnsavedInspectorChanges)
                    {
                        Detail.LoadDetail(refreshed);
                    }
                }
            }
        }

        private async Task MergeFirstPageOrdersInPlaceAsync(CancellationToken ct)
        {
            long? selectedId = SelectedOrder?.Id ?? Detail.OrderId;
            OrderListQuery startedWith = _appliedOrderFilters;
            OrderListQuery query = BuildOrderFilterQuery(cursor: null);
            OrderListResponse page = await _apiClient.ListOrdersAsync(query, ct);
            if (!ReferenceEquals(startedWith, _appliedOrderFilters))
            {
                return;
            }

            var incomingIds = new HashSet<long>(page.Items.Select(i => i.Id));
            for (int i = Orders.Count - 1; i >= 0; i--)
            {
                if (!incomingIds.Contains(Orders[i].Id))
                {
                    Orders.RemoveAt(i);
                }
            }

            IReadOnlyDictionary<long, string> ppNames = BuildPostProcessNameMap();
            OrdersMergeStarting?.Invoke(this, EventArgs.Empty);
            try
            {
            for (int targetIdx = 0; targetIdx < page.Items.Count; targetIdx++)
            {
                OrderListItemResponse item = page.Items[targetIdx];
                bool isAlert = _conflictAlertOrderIds.Contains(item.Id);
                int existingIdx = -1;
                for (int j = 0; j < Orders.Count; j++)
                {
                    if (Orders[j].Id == item.Id)
                    {
                        existingIdx = j;
                        break;
                    }
                }
                if (existingIdx >= 0 && Orders[existingIdx].IsUnchangedBy(item, isAlert))
                {
                    // Keep the same row instance so DataGrid multi-selection survives SSE refreshes.
                    if (existingIdx != targetIdx)
                    {
                        Orders.Move(existingIdx, targetIdx);
                    }
                    continue;
                }
                var updatedRow = new OrderRowItem(item, _loc, isAlertHighlighted: isAlert, postProcessNames: ppNames)
                {
                    IsStaged = _stagedSelections.ContainsKey(item.Id),
                };

                int currentIdx = -1;
                for (int j = 0; j < Orders.Count; j++)
                {
                    if (Orders[j].Id == item.Id)
                    {
                        currentIdx = j;
                        break;
                    }
                }

                if (currentIdx >= 0)
                {
                    Orders[currentIdx] = updatedRow;
                    if (currentIdx != targetIdx)
                    {
                        Orders.Move(currentIdx, targetIdx);
                    }
                }
                else
                {
                    Orders.Insert(Math.Min(targetIdx, Orders.Count), updatedRow);
                }
            }
            }
            finally
            {
                OrdersMerged?.Invoke(this, EventArgs.Empty);
            }

            _nextCursor = page.NextCursor;
            HasPendingRemoteUpdates = false;
            OnPropertyChanged(nameof(HasMoreOrders));
            NotifyOrderKpis();
            NotifyHiddenAlertState();
            NotifyStagingChanged();

            if (selectedId.HasValue)
            {
                SelectedOrder = Orders.FirstOrDefault(o => o.Id == selectedId.Value);
            }
        }

        public int StagedCount => _stagedSelections.Count;
        public decimal StagedAreaM2 => _stagedRows.Values.Sum(row => row.AreaM2 ?? 0m);
        public string StagedAreaText
        {
            get
            {
                bool cm2 = string.Equals(Detail.AreaUnit, "cm2", StringComparison.OrdinalIgnoreCase);
                decimal value = cm2 ? StagedAreaM2 * 10_000m : StagedAreaM2;
                return value.ToString("N2", CultureInfo.InvariantCulture) + (cm2 ? " cm\u00B2" : " m\u00B2");
            }
        }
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

        public IReadOnlyList<DuplicatePendingBatch> PendingDuplicateBatches => _pendingDuplicateBatches;
        public bool HasPendingDuplicateBatches => _pendingDuplicateBatches.Count > 0;
        public bool HasUncertainDuplicateBatches => _pendingDuplicateBatches.Any(b =>
            string.Equals(b.Status, DuplicatePendingBatch.StatusUncertain, StringComparison.Ordinal));

        public bool SetInspectorSelection(IReadOnlyCollection<OrderRowItem> selectedRows)
        {
            if (HasUnsavedInspectorChanges && (selectedRows.Count != 1 || selectedRows.First().Id != Detail.OrderId))
            {
                NotifyUnsavedInspectorBlocksSelection();
                return false;
            }

            if (selectedRows.Count < 2)
            {
                ClearStagedSelections();
                return true;
            }

            _selectionVersion++;
            var selectedIds = new HashSet<long>(selectedRows.Select(row => row.Id));
            foreach (long id in _stagedSelections.Keys.Where(id => !selectedIds.Contains(id)).ToList())
            {
                _stagedSelections.Remove(id);
            }
            foreach (OrderRowItem row in selectedRows)
            {
                _stagedRows[row.Id] = row;
                if (!_stagedSelections.ContainsKey(row.Id))
                {
                    CaptureStagedOrder(row);
                }
            }
            SyncRowStagedFlags();
            NotifyStagingChanged();
            IsDetailOpen = true;
            return true;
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
                CaptureStagedOrder(row);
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
                CaptureStagedOrder(row);
                row.IsStaged = true;
            }
            NotifyStagingChanged();
        }

        private void CaptureStagedOrder(OrderRowItem row)
        {
            _stagedRows[row.Id] = row;
            _stagedSelections[row.Id] = new StagedOrderSnapshot
            {
                OrderId = row.Id,
                OrderCode = row.Code,
                CheckedRevision = row.Revision,
                CheckedFileVersion = row.FileVersion,
                CheckedManualGeneration = row.Source.FileGeneration,
            };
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

        public List<OrderRowItem> GetStagedOrderRows()
            => _stagedRows.Values.ToList();

        public async Task<List<OrderRowItem>?> RefreshConfirmedBatchRowsAsync(
            IReadOnlyList<StagedOrderSnapshot> confirmed, CancellationToken ct = default)
        {
            var loaded = Orders.ToDictionary(row => row.Id);
            var rows = new List<OrderRowItem>();
            int removed = 0;
            try
            {
                foreach (StagedOrderSnapshot snapshot in confirmed)
                {
                    if (!_stagedRows.ContainsKey(snapshot.OrderId))
                    {
                        continue;
                    }
                    if (loaded.TryGetValue(snapshot.OrderId, out OrderRowItem active))
                    {
                        rows.Add(active);
                        continue;
                    }

                    try
                    {
                        OrderDetailResponse detail = await _apiClient.GetOrderDetailAsync(snapshot.OrderId, ct);
                        OrderRecord current = detail.Order;
                        rows.Add(new OrderRowItem(new OrderListItemResponse
                        {
                            Id = current.Id,
                            Code = current.Code,
                            CustomerName = current.CustomerName,
                            Status = current.Status,
                            PublishedAt = current.PublishedAt,
                            PathSourceType = current.PathSourceType,
                            FileVersion = current.FileVersion,
                            FileGeneration = detail.FileGeneration,
                            Revision = current.Revision,
                        }, _loc, false));
                    }
                    catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound ||
                        ex.StatusCode == HttpStatusCode.Forbidden)
                    {
                        UnstageOrder(snapshot.OrderId);
                        removed++;
                    }
                }
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc, _configStore.LoadConfig().ServerBaseUrl);
                return null;
            }
            if (removed > 0)
            {
                StatusMessage = _loc.Format(LocalizationKeys.MsgStagedMissingPrunedFormat, removed);
            }
            return rows;
        }

        public void ExportSelectedOrdersToXlsx(string destinationPath)
        {
            List<OrderRowItem> selectedRows = GetStagedOrderRows();
            if (selectedRows.Count == 0)
            {
                return;
            }

            decimal totalArea = 0m;
            foreach (OrderRowItem row in selectedRows)
            {
                totalArea += row.AreaM2 ?? 0m;
            }

            DateTimeOffset vnNow = _clock().ToOffset(FilterValueHelper.VietnamOffset);
            FilteredExportColumn[] columns = BuildOrderExportColumns();
            var rows = new List<IReadOnlyList<FilteredExportCell>>(selectedRows.Count);
            foreach (OrderRowItem r in selectedRows)
            {
                rows.Add(BuildOrderExportRow(r));
            }

            string rowScope = string.Format(
                CultureInfo.InvariantCulture,
                _loc.Get(LocalizationKeys.ExportMetaRowScopeManualFormat),
                selectedRows.Count);
            var doc = new FilteredExportDocument
            {
                Columns = columns,
                Rows = rows,
                MetadataRows = new[]
                {
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaExportedBy), _currentActor.DisplayName),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaExportedAt), vnNow.ToString("dd/MM/yyyy hh:mm tt", CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaSourceTable), _loc.Get(LocalizationKeys.TabOrders)),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaServerFilters), BuildServerFilterSummary()),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaClientFilters), "-"),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaRowScope), rowScope),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaTotalAreaM2), totalArea.ToString("0.00", CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaTruncatedNote), "-"),
                },
            };
            ClientXlsxExporter.Export(doc, destinationPath);
            StatusMessage = _loc.Get(LocalizationKeys.MsgExportSuccess);
        }

        public (List<string> Paths, int SkippedWithoutFile) BuildSelectedSmbPaths()
        {
            ClientConfig cfg = _configStore.LoadConfig();
            var paths = new List<string>();
            int skipped = 0;
            foreach (OrderRowItem row in GetStagedOrderRows())
            {
                string? relPath;
                string root;
                if (row.IsDraft)
                {
                    if (string.Equals(row.PathSourceType, "dropzone", StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(row.Source.DropzoneRelPath))
                    {
                        relPath = row.Source.DropzoneRelPath;
                        root = cfg.OfficeDropzoneUncRoot;
                    }
                    else if (!string.IsNullOrWhiteSpace(row.FileRelPath))
                    {
                        relPath = row.FileRelPath;
                        root = cfg.WorkshopUncRoot;
                    }
                    else
                    {
                        skipped++;
                        continue;
                    }
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(row.FileRelPath))
                    {
                        skipped++;
                        continue;
                    }
                    relPath = row.FileRelPath;
                    root = cfg.WorkshopUncRoot;
                }

                string? unc = LocalSmbProbe.BuildUncPathUnderRoot(root, relPath!);
                if (!string.IsNullOrWhiteSpace(unc))
                {
                    paths.Add(unc!);
                }
                else
                {
                    skipped++;
                }
            }
            StatusMessage = skipped > 0
                ? string.Format(CultureInfo.InvariantCulture, _loc.Get(LocalizationKeys.MsgBatchSmbSkippedFormat), paths.Count, skipped)
                : string.Format(CultureInfo.InvariantCulture, _loc.Get(LocalizationKeys.MsgBatchSmbCopiedFormat), paths.Count);
            return (paths, skipped);
        }

        public async Task<BatchActionReport> BatchPublishStagedOrdersAsync(
            IReadOnlyList<StagedOrderSnapshot>? snapshots = null,
            CancellationToken ct = default)
        {
            return await ExecuteChunkedBatchAsync(
                snapshots ?? _stagedSelections.Values.ToList(),
                chunkSize: 20,
                async (chunk, token) =>
                {
                    var req = new BatchRevisionItemsRequest
                    {
                        Items = chunk.Select(s => new BatchRevisionItem
                        {
                            Id = s.OrderId,
                            ExpectedRevision = s.CheckedRevision,
                        }).ToList(),
                    };
                    return await _apiClient.BatchPublishOrdersAsync(req, token);
                },
                ct);
        }

        public Task<BatchActionReport> BatchCompleteStagedOrdersAsync(
            IReadOnlyList<StagedOrderSnapshot>? snapshots = null,
            string? reasonCode = null,
            string? reasonText = null,
            CancellationToken ct = default)
        {
            return ExecuteChunkedBatchAsync(
                snapshots ?? _stagedSelections.Values.ToList(),
                chunkSize: 50,
                async (chunk, token) =>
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
                    return await _apiClient.BatchCompleteOrdersAsync(req, token);
                },
                ct);
        }

        public Task<BatchActionReport> BatchReopenStagedOrdersAsync(
            IReadOnlyList<StagedOrderSnapshot>? snapshots = null,
            string? reasonCode = null,
            string? reasonText = null,
            CancellationToken ct = default)
            => ExecuteRevisionBatchAsync(snapshots, reasonCode, reasonText, (req, token) => _apiClient.BatchReopenOrdersAsync(req, token), ct);

        public Task<BatchActionReport> BatchCancelStagedOrdersAsync(
            IReadOnlyList<StagedOrderSnapshot>? snapshots = null,
            string? reasonCode = null,
            string? reasonText = null,
            CancellationToken ct = default)
            => ExecuteRevisionBatchAsync(snapshots, reasonCode, reasonText, (req, token) => _apiClient.BatchCancelOrdersAsync(req, token), ct);

        public Task<BatchActionReport> BatchDeleteDraftStagedOrdersAsync(
            IReadOnlyList<StagedOrderSnapshot>? snapshots = null,
            CancellationToken ct = default)
            => ExecuteRevisionBatchAsync(snapshots, null, null, (req, token) => _apiClient.BatchDeleteDraftOrdersAsync(req, token), ct);

        public Task<BatchActionReport> BatchSoftDeleteStagedOrdersAsync(
            IReadOnlyList<StagedOrderSnapshot>? snapshots = null,
            string? reasonCode = null,
            string? reasonText = null,
            CancellationToken ct = default)
            => ExecuteRevisionBatchAsync(snapshots, reasonCode, reasonText, (req, token) => _apiClient.BatchSoftDeleteOrdersAsync(req, token), ct);

        public Task<BatchActionReport> BatchChangePrinterStagedOrdersAsync(
            long printerId,
            IReadOnlyList<StagedOrderSnapshot>? snapshots = null,
            string? reasonCode = null,
            string? reasonText = null,
            CancellationToken ct = default)
        {
            return ExecuteChunkedBatchAsync(
                snapshots ?? _stagedSelections.Values.ToList(),
                chunkSize: 50,
                async (chunk, token) =>
                {
                    var req = new BatchChangePrinterRequest
                    {
                        PrinterId = printerId,
                        ReasonCode = reasonCode,
                        ReasonText = reasonText,
                        Items = chunk.Select(s => new BatchRevisionItem
                        {
                            Id = s.OrderId,
                            ExpectedRevision = s.CheckedRevision,
                        }).ToList(),
                    };
                    return await _apiClient.BatchChangePrinterOrdersAsync(req, token);
                },
                ct);
        }

        public Task<BatchActionReport> BatchPatchFieldsStagedOrdersAsync(
            BatchPatchFieldsRequest template,
            IReadOnlyList<StagedOrderSnapshot>? snapshots = null,
            CancellationToken ct = default)
        {
            return ExecuteChunkedBatchAsync(
                snapshots ?? _stagedSelections.Values.ToList(),
                chunkSize: 50,
                async (chunk, token) =>
                {
                    var req = new BatchPatchFieldsRequest
                    {
                        DraftOnly = template.DraftOnly,
                        CustomerName = template.CustomerName,
                        PerformerUsername = template.PerformerUsername,
                        PerformerDisplayName = template.PerformerDisplayName,
                        ReceivedDate = template.ReceivedDate,
                        ExpectedDeliveryChange = template.ExpectedDeliveryChange,
                        PrinterId = template.PrinterId,
                        MaterialId = template.MaterialId,
                        PostProcessIds = template.PostProcessIds,
                        PostProcessMode = template.PostProcessMode,
                        Notes = template.Notes,
                        NotesMode = template.NotesMode,
                        ReasonCode = template.ReasonCode,
                        ReasonText = template.ReasonText,
                        Items = chunk.Select(s => new BatchRevisionItem
                        {
                            Id = s.OrderId,
                            ExpectedRevision = s.CheckedRevision,
                        }).ToList(),
                    };
                    return await _apiClient.BatchPatchOrderFieldsAsync(req, token);
                },
                ct);
        }

        public async Task<BatchActionReport> BatchDuplicateStagedOrdersAsync(
            string? receivedDate,
            IReadOnlyList<StagedOrderSnapshot>? snapshots = null,
            CancellationToken ct = default)
        {
            List<StagedOrderSnapshot> list = (snapshots ?? _stagedSelections.Values.ToList()).ToList();
            var report = new BatchActionReport();
            if (list.Count == 0 || IsSubmittingBatch)
            {
                return report;
            }
            if (_apiClient.SessionDeploymentId is not Guid deploymentId || string.IsNullOrWhiteSpace(_currentActor.Username))
            {
                return report;
            }

            IsSubmittingBatch = true;
            try
            {
                var createdChunks = new List<DuplicatePendingBatch>();
                long nowMs = _clock().ToUnixTimeMilliseconds();
                for (int offset = 0; offset < list.Count; offset += 50)
                {
                    List<StagedOrderSnapshot> chunk = list.GetRange(offset, Math.Min(50, list.Count - offset));
                    string batchOpId = Guid.NewGuid().ToString("D");
                    var req = new BatchDuplicateItemsRequest
                    {
                        BatchOpId = batchOpId,
                        ReceivedDate = receivedDate,
                        Items = chunk.Select(s => new BatchDuplicateItem
                        {
                            Id = s.OrderId,
                            ExpectedRevision = s.CheckedRevision,
                            ClientOpId = Guid.NewGuid().ToString("D"),
                        }).ToList(),
                    };
                    byte[] rawUtf8 = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(req, ApiClient.JsonOptions);
                    createdChunks.Add(new DuplicatePendingBatch
                    {
                        BatchOpId = batchOpId,
                        CreatedAtMs = nowMs,
                        PayloadUtf8Base64 = Convert.ToBase64String(rawUtf8),
                        SourceOrderIds = chunk.Select(s => s.OrderId).ToList(),
                        Status = DuplicatePendingBatch.StatusPending,
                    });
                }

                // Persist atomically + flush to disk BEFORE sending the first HTTP request.
                List<DuplicatePendingBatch> allPending = _configStore.LoadPendingDuplicateBatches(deploymentId, _currentActor.Username);
                allPending.AddRange(createdChunks);
                _configStore.SavePendingDuplicateBatches(deploymentId, _currentActor.Username, allPending);
                _pendingDuplicateBatches = allPending;
                NotifyPendingDuplicateChanged();

                foreach (DuplicatePendingBatch pending in createdChunks)
                {
                    BatchOrderResponse? resp = await SendPendingDuplicateBatchAsync(deploymentId, pending, ct);
                    if (resp is not null)
                    {
                        report.Succeeded.AddRange(resp.Succeeded);
                        report.Failed.AddRange(resp.Failed);
                        foreach (BatchOrderSucceeded ok in resp.Succeeded)
                        {
                            if (ok.SourceId.HasValue)
                            {
                                _stagedSelections.Remove(ok.SourceId.Value);
                            }
                        }
                    }
                }

                SyncRowStagedFlags();
                NotifyStagingChanged();
                await RefreshAllOrdersTabAsync(ct);
                report.SummaryText = string.Format(
                    CultureInfo.InvariantCulture,
                    _loc.Get(LocalizationKeys.MsgBatchSummaryFormat),
                    report.Succeeded.Count,
                    report.Failed.Count);
                StatusMessage = report.SummaryText;
                return report;
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
                return report;
            }
            finally
            {
                IsSubmittingBatch = false;
            }
        }

        public async Task ReconcilePendingDuplicateBatchesAsync(CancellationToken ct = default)
        {
            if (_apiClient.SessionDeploymentId is not Guid deploymentId || string.IsNullOrWhiteSpace(_currentActor.Username))
            {
                return;
            }
            List<DuplicatePendingBatch> loaded = _configStore.LoadPendingDuplicateBatches(deploymentId, _currentActor.Username);
            _pendingDuplicateBatches = loaded;
            NotifyPendingDuplicateChanged();

            List<DuplicatePendingBatch> pendingOnly = loaded
                .Where(b => string.Equals(b.Status, DuplicatePendingBatch.StatusPending, StringComparison.Ordinal))
                .ToList();
            if (pendingOnly.Count == 0)
            {
                return;
            }

            StatusMessage = _loc.Get(LocalizationKeys.MsgDuplicatePendingChecking);
            bool anyResolved = false;
            foreach (DuplicatePendingBatch batch in pendingOnly)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }
                BatchOrderResponse? resp = await SendPendingDuplicateBatchAsync(deploymentId, batch, ct);
                if (resp is not null)
                {
                    anyResolved = true;
                    foreach (BatchOrderSucceeded ok in resp.Succeeded)
                    {
                        if (ok.SourceId.HasValue)
                        {
                            _stagedSelections.Remove(ok.SourceId.Value);
                        }
                    }
                }
            }
            if (anyResolved)
            {
                SyncRowStagedFlags();
                NotifyStagingChanged();
                await RefreshAllOrdersTabAsync(ct);
            }
        }

        public void AcknowledgeUncertainDuplicateBatch(string batchOpId)
        {
            if (_apiClient.SessionDeploymentId is not Guid deploymentId || string.IsNullOrWhiteSpace(_currentActor.Username))
            {
                return;
            }
            List<DuplicatePendingBatch> current = _configStore.LoadPendingDuplicateBatches(deploymentId, _currentActor.Username);
            if (current.RemoveAll(b => string.Equals(b.BatchOpId, batchOpId, StringComparison.Ordinal)) > 0)
            {
                _configStore.SavePendingDuplicateBatches(deploymentId, _currentActor.Username, current);
                _pendingDuplicateBatches = current;
                NotifyPendingDuplicateChanged();
            }
        }

        private async Task<BatchOrderResponse?> SendPendingDuplicateBatchAsync(
            Guid deploymentId,
            DuplicatePendingBatch batch,
            CancellationToken ct)
        {
            byte[] rawUtf8 = Convert.FromBase64String(batch.PayloadUtf8Base64);
            try
            {
                BatchOrderResponse resp = await _apiClient.BatchDuplicateOrdersRawAsync(rawUtf8, ct);
                RemovePendingDuplicateBatch(deploymentId, batch.BatchOpId);
                return resp;
            }
            catch (ApiException apiEx) when (
                apiEx.StatusCode == System.Net.HttpStatusCode.BadRequest ||
                (int)apiEx.StatusCode == 422)
            {
                RemovePendingDuplicateBatch(deploymentId, batch.BatchOpId);
                StatusMessage = ViewModelHelpers.TranslateException(apiEx, _loc);
                return null;
            }
            catch (ApiException apiEx) when (
                apiEx.StatusCode == System.Net.HttpStatusCode.Conflict &&
                (string.Equals(apiEx.ErrorCode, "batch_payload_mismatch", StringComparison.Ordinal) ||
                 string.Equals(apiEx.ErrorCode, "deployment_mismatch", StringComparison.Ordinal)))
            {
                List<DuplicatePendingBatch> current = _configStore.LoadPendingDuplicateBatches(deploymentId, _currentActor.Username);
                DuplicatePendingBatch? target = current.FirstOrDefault(b => string.Equals(b.BatchOpId, batch.BatchOpId, StringComparison.Ordinal));
                if (target is not null)
                {
                    target.Status = DuplicatePendingBatch.StatusUncertain;
                    target.LastError = ViewModelHelpers.TranslateException(apiEx, _loc);
                    _configStore.SavePendingDuplicateBatches(deploymentId, _currentActor.Username, current);
                    _pendingDuplicateBatches = current;
                    NotifyPendingDuplicateChanged();
                }
                StatusMessage = _loc.Get(LocalizationKeys.MsgDuplicatePendingUncertain);
                return null;
            }
            catch (Exception ex) when (ApiClient.IsTransientNetworkOrGatewayError(ex))
            {
                List<DuplicatePendingBatch> current = _configStore.LoadPendingDuplicateBatches(deploymentId, _currentActor.Username);
                DuplicatePendingBatch? target = current.FirstOrDefault(b => string.Equals(b.BatchOpId, batch.BatchOpId, StringComparison.Ordinal));
                if (target is not null)
                {
                    target.RetryCount++;
                    target.LastError = ViewModelHelpers.TranslateException(ex, _loc);
                    _configStore.SavePendingDuplicateBatches(deploymentId, _currentActor.Username, current);
                    _pendingDuplicateBatches = current;
                    NotifyPendingDuplicateChanged();
                }
                return null;
            }
        }

        private void RemovePendingDuplicateBatch(Guid deploymentId, string batchOpId)
        {
            List<DuplicatePendingBatch> current = _configStore.LoadPendingDuplicateBatches(deploymentId, _currentActor.Username);
            if (current.RemoveAll(b => string.Equals(b.BatchOpId, batchOpId, StringComparison.Ordinal)) > 0)
            {
                _configStore.SavePendingDuplicateBatches(deploymentId, _currentActor.Username, current);
                _pendingDuplicateBatches = current;
                NotifyPendingDuplicateChanged();
            }
        }

        private Task<BatchActionReport> ExecuteRevisionBatchAsync(
            IReadOnlyList<StagedOrderSnapshot>? snapshots,
            string? reasonCode,
            string? reasonText,
            Func<BatchRevisionItemsRequest, CancellationToken, Task<BatchOrderResponse>> sender,
            CancellationToken ct)
        {
            return ExecuteChunkedBatchAsync(
                snapshots ?? _stagedSelections.Values.ToList(),
                chunkSize: 50,
                (chunk, token) =>
                {
                    var req = new BatchRevisionItemsRequest
                    {
                        ReasonCode = reasonCode,
                        ReasonText = reasonText,
                        Items = chunk.Select(s => new BatchRevisionItem
                        {
                            Id = s.OrderId,
                            ExpectedRevision = s.CheckedRevision,
                        }).ToList(),
                    };
                    return sender(req, token);
                },
                ct);
        }

        private async Task<BatchActionReport> ExecuteChunkedBatchAsync(
            IReadOnlyList<StagedOrderSnapshot> snapshots,
            int chunkSize,
            Func<List<StagedOrderSnapshot>, CancellationToken, Task<BatchOrderResponse>> sender,
            CancellationToken ct)
        {
            var report = new BatchActionReport();
            if (snapshots.Count == 0 || IsSubmittingBatch)
            {
                return report;
            }
            IsSubmittingBatch = true;
            try
            {
                for (int offset = 0; offset < snapshots.Count; offset += chunkSize)
                {
                    int take = Math.Min(chunkSize, snapshots.Count - offset);
                    var chunk = new List<StagedOrderSnapshot>(take);
                    for (int i = 0; i < take; i++)
                    {
                        chunk.Add(snapshots[offset + i]);
                    }
                    BatchOrderResponse resp = await sender(chunk, ct);
                    report.Succeeded.AddRange(resp.Succeeded);
                    report.Failed.AddRange(resp.Failed);
                    if (resp.UnprocessedIds is not null)
                    {
                        report.UnprocessedIds.AddRange(resp.UnprocessedIds);
                    }
                    foreach (BatchOrderSucceeded ok in resp.Succeeded)
                    {
                        _stagedSelections.Remove(ok.Id);
                    }
                }
                SyncRowStagedFlags();
                NotifyStagingChanged();
                await RefreshAllOrdersTabAsync(ct);
                report.SummaryText = string.Format(
                    CultureInfo.InvariantCulture,
                    _loc.Get(LocalizationKeys.MsgBatchSummaryFormat),
                    report.Succeeded.Count,
                    report.Failed.Count);
                if (report.UnprocessedIds.Count > 0)
                {
                    report.SummaryText += " " + string.Format(
                        CultureInfo.InvariantCulture,
                        _loc.Get(LocalizationKeys.MsgBatchUnprocessedFormat),
                        report.UnprocessedIds.Count);
                }
                StatusMessage = report.SummaryText;
                return report;
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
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
                            if (_seenAlertKeys.Add(key) &&
                                string.Equals(ev.AlertKind, "offline_conflict", StringComparison.Ordinal))
                            {
                                _conflictAlertOrderIds.Add(ev.OrderId);
                                UrgentAlertArrived?.Invoke(this, _loc.Get(LocalizationKeys.AlertKindKey("offline_conflict")));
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

        private void SyncRowStagedFlags()
        {
            foreach (OrderRowItem row in Orders)
            {
                row.IsStaged = _stagedSelections.ContainsKey(row.Id);
            }
        }

        private void NotifyStagingChanged()
        {
            foreach (long id in _stagedRows.Keys.Where(id => !_stagedSelections.ContainsKey(id)).ToList())
            {
                _stagedRows.Remove(id);
            }
            if (!HasUnsavedInspectorChanges)
            {
                Detail.SetBatchEdit(StagedCount >= 2);
            }
            OnPropertyChanged(nameof(StagedCount));
            OnPropertyChanged(nameof(StagedAreaM2));
            OnPropertyChanged(nameof(StagedAreaText));
            OnPropertyChanged(nameof(HiddenStagedCount));
            OnPropertyChanged(nameof(HasStagedSelections));
        }

        private void NotifyPendingDuplicateChanged()
        {
            OnPropertyChanged(nameof(PendingDuplicateBatches));
            OnPropertyChanged(nameof(HasPendingDuplicateBatches));
            OnPropertyChanged(nameof(HasUncertainDuplicateBatches));
        }

        private void OnOrdersCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.NewItems is not null)
            {
                foreach (OrderRowItem row in e.NewItems)
                {
                    if (_stagedSelections.ContainsKey(row.Id))
                    {
                        _stagedRows[row.Id] = row;
                    }
                }
            }
            NotifyHiddenAlertState();
            OnPropertyChanged(nameof(HiddenStagedCount));
        }

        private void NotifyHiddenAlertState()
        {
            OnPropertyChanged(nameof(HiddenAlertCount));
            OnPropertyChanged(nameof(HasHiddenAlerts));
            OnPropertyChanged(nameof(HiddenAlertBannerText));
        }

        private string BuildServerFilterSummary()
        {
            var parts = new List<string> { $"scope={_appliedOrderFilters.Scope}" };
            if (!string.IsNullOrWhiteSpace(_appliedOrderFilters.Month))
            {
                parts.Add($"month={_appliedOrderFilters.Month}");
            }
            if (!string.IsNullOrWhiteSpace(_appliedOrderFilters.Status))
            {
                parts.Add($"status={_appliedOrderFilters.Status}");
            }
            if (_appliedOrderFilters.PrinterId.HasValue)
            {
                parts.Add($"printer_id={_appliedOrderFilters.PrinterId.Value}");
            }
            if (!string.IsNullOrWhiteSpace(_appliedOrderFilters.Assignee))
            {
                parts.Add($"assignee={_appliedOrderFilters.Assignee}");
            }
            if (!string.IsNullOrWhiteSpace(_appliedOrderFilters.Performer))
            {
                parts.Add($"performer={_appliedOrderFilters.Performer}");
            }
            if (!string.IsNullOrWhiteSpace(_appliedOrderFilters.Q))
            {
                parts.Add($"q={_appliedOrderFilters.Q}");
            }
            return string.Join(", ", parts);
        }

        private static string BuildClientFilterSummary(
            string quickSearch,
            string quickStatus,
            IReadOnlyList<FilterChipSummary> chips)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(quickSearch))
            {
                parts.Add($"search=\"{quickSearch.Trim()}\"");
            }
            if (!string.IsNullOrWhiteSpace(quickStatus))
            {
                parts.Add($"chip={quickStatus.Trim()}");
            }
            foreach (FilterChipSummary chip in chips)
            {
                parts.Add(chip.Label);
            }
            return parts.Count > 0 ? string.Join("; ", parts) : "-";
        }

        private static TableFilterEngine<OrderRowItem> CreateOrdersFilterEngine(
            ILocalizationProvider loc,
            Func<DateTimeOffset> clock)
        {
            var statusMap = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Draft"] = loc.Get(LocalizationKeys.StatusDraft),
                ["Pending"] = loc.Get(LocalizationKeys.OrderStatusKey("pending")),
                ["Done"] = loc.Get(LocalizationKeys.OrderStatusKey("done")),
                ["Cancelled"] = loc.Get(LocalizationKeys.OrderStatusKey("cancelled")),
                ["SyncingOffline"] = loc.Get(LocalizationKeys.StatusPendingSync),
                ["Conflict"] = loc.Get(LocalizationKeys.StatusOfflineConflict),
            };

            var descriptors = new ColumnFilterDescriptor<OrderRowItem>[]
            {
                new("Code", LocalizationKeys.ColCode, FilterColumnDataType.Text, o => o.Code),
                new("Status", LocalizationKeys.ColStatus, FilterColumnDataType.Enum, o => o.EffectiveStatus.ToString(), enumCodeToLabel: statusMap),
                new("FileVersion", LocalizationKeys.ColFileVersion, FilterColumnDataType.Text, o => o.FileVersionBadge),
                new("ReceivedDate", LocalizationKeys.ColReceivedDate, FilterColumnDataType.Date, o => o.ReceivedDate),
                new("Customer", LocalizationKeys.ColCustomer, FilterColumnDataType.Text, o => o.CustomerName),
                new("Printer", LocalizationKeys.ColPrinter, FilterColumnDataType.Text, o => o.PrinterDisplay),
                new("Material", LocalizationKeys.ColMaterial, FilterColumnDataType.Text, o => o.MaterialDisplay),
                new("PrinterMaterial", LocalizationKeys.ColPrinterMaterial, FilterColumnDataType.Text, o => o.PrinterMaterialDisplay),
                new("Performer", LocalizationKeys.ColPerformer, FilterColumnDataType.Text, o => o.PerformerDisplay),
                new("AreaM2", LocalizationKeys.ColAreaM2, FilterColumnDataType.Number, o => o.AreaM2),
                new("ExpectedDelivery", LocalizationKeys.ColExpectedDeliveryShort, FilterColumnDataType.Date,
                    o => o.ExpectedDeliveryAt is long seconds ? DateTimeOffset.FromUnixTimeSeconds(seconds) : (DateTimeOffset?)null,
                    displaySelector: o => o.ExpectedDeliveryText),
                new("Ds918", LocalizationKeys.ColDs918, FilterColumnDataType.Text, o => o.Ds918Text),
                new("Ds923", LocalizationKeys.ColDs923, FilterColumnDataType.Text, o => o.Ds923Text),
                new("SeenAt", LocalizationKeys.ColSeenAt, FilterColumnDataType.Date, o => o.SeenAtUtc),
                new("Assignee", LocalizationKeys.ColAssignee, FilterColumnDataType.Text, o => o.AssigneeDisplay),
            };

            return new TableFilterEngine<OrderRowItem>(
                descriptors,
                o => new[]
                {
                    o.Code,
                    o.CustomerName,
                    o.PrinterDisplay,
                    o.MaterialDisplay,
                    o.PerformerDisplay,
                    o.QuickSearchFilePath,
                },
                (row, chip) => chip switch
                {
                    "alert" => row.IsAlertHighlighted,
                    "draft" => row.EffectiveStatus == EffectiveOrderStatus.Draft,
                    "pending" => row.EffectiveStatus == EffectiveOrderStatus.Pending,
                    "done" => row.EffectiveStatus == EffectiveOrderStatus.Done,
                    "cancelled" => row.EffectiveStatus == EffectiveOrderStatus.Cancelled,
                    _ => true,
                },
                clock);
        }

        private static TableFilterEngine<ReportSnapshotDisplayItem> CreateLiveReportFilterEngine(Func<DateTimeOffset> clock)
        {
            var descriptors = new ColumnFilterDescriptor<ReportSnapshotDisplayItem>[]
            {
                new("OrderCode", LocalizationKeys.ColCode, FilterColumnDataType.Text, r => r.OrderCode),
                new("DoneAt", LocalizationKeys.ColDoneAt, FilterColumnDataType.Date, r => r.DoneAtMs),
                new("Performer", LocalizationKeys.ColPerformer, FilterColumnDataType.Text, r => r.PerformerDisplay),
                new("Printer", LocalizationKeys.ColPrinter, FilterColumnDataType.Text, r => r.PrinterName),
                new("Customer", LocalizationKeys.ColCustomer, FilterColumnDataType.Text, r => r.CustomerName),
                new("Material", LocalizationKeys.ColMaterial, FilterColumnDataType.Text, r => r.MaterialName),
                new("Dimensions", LocalizationKeys.ColDimensions, FilterColumnDataType.Text, r => r.DimensionsText),
                new("Quantity", LocalizationKeys.ColQuantity, FilterColumnDataType.Number, r => r.Quantity),
                new("AreaM2", LocalizationKeys.ColAreaM2, FilterColumnDataType.Number, r => r.AreaM2Decimal),
                new("LastNetworkZone", LocalizationKeys.ColLastNetworkZone, FilterColumnDataType.Text, r => r.LastNetworkZoneLabel),
            };

            return new TableFilterEngine<ReportSnapshotDisplayItem>(
                descriptors,
                r => new[] { r.OrderCode, r.PerformerDisplay, r.PrinterName, r.CustomerName, r.MaterialName },
                quickStatusMatcher: null,
                clock: clock);
        }

        private static TableFilterEngine<MonthlyReportDisplayItem> CreateMonthlyReportFilterEngine(Func<DateTimeOffset> clock)
        {
            var descriptors = new ColumnFilterDescriptor<MonthlyReportDisplayItem>[]
            {
                new("Revision", LocalizationKeys.ReportRevision, FilterColumnDataType.Number, r => r.RevisionNo),
                new("CreatedAt", LocalizationKeys.ReportCreatedAt, FilterColumnDataType.Date, r => r.CreatedAtMs),
                new("CreatedBy", LocalizationKeys.ReportCreatedBy, FilterColumnDataType.Text, r => r.CreatedByDisplay),
                new("TotalOrders", LocalizationKeys.ColOrderCount, FilterColumnDataType.Number, r => r.TotalOrders),
                new("TotalAreaM2", LocalizationKeys.ColAreaM2, FilterColumnDataType.Number, r => r.TotalAreaM2Decimal),
                new("Divergence", LocalizationKeys.KpiReconciliation, FilterColumnDataType.Text, r => r.DivergenceText),
                new("NetworkZone", LocalizationKeys.ColFinalizeNetworkZone, FilterColumnDataType.Text, r => r.NetworkZoneLabel),
            };

            return new TableFilterEngine<MonthlyReportDisplayItem>(
                descriptors,
                r => new[] { r.RevisionText, r.CreatedByDisplay, r.DivergenceText },
                quickStatusMatcher: null,
                clock: clock);
        }
    }
}
