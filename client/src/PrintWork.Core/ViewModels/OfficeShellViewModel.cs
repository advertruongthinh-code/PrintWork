using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;

namespace PrintWork.Core.ViewModels
{
    public sealed class OfficeShellViewModel : ObservableObject
    {
        private readonly ApiClient _apiClient;
        private readonly LocalConfigStore _configStore;
        private readonly ILocalSmbProbe _smbProbe;
        private readonly ILocalizationProvider _loc;

        private readonly Dictionary<long, List<long>> _printerMatrix = new();
        private readonly HashSet<long> _conflictAlertOrderIds = new();
        private ActorInfo _currentActor = new();
        private string? _nextCursor;
        private OrderRowItem? _selectedOrder;
        private MonthlyReportDisplayItem? _selectedReport;
        private PrinterFilterChoice? _selectedFilterPrinter;
        private LiveConnectionState _connectionState = LiveConnectionState.Disconnected;

        private bool _isDropzoneOpen = true;
        private bool _isFiltersOpen = true;
        private bool _isDetailOpen = true;
        private double _dropzoneWidth = 260.0;
        private double _detailWidth = 360.0;
        private bool _isBusy;
        private string _statusMessage = string.Empty;

        private bool _scopeMineOnly;
        private string _filterMonth = string.Empty;
        private string _filterStatus = string.Empty;
        private long? _filterPrinterId;
        private string _filterAssignee = string.Empty;
        private string _filterPerformer = string.Empty;
        private string _filterQuery = string.Empty;

        private string _reportYearMonth;
        private long _liveTotalOrders;
        private string _liveTotalAreaM2Text = "0.00";
        private bool _hasAnyPostFinalizeDivergence;

        public OfficeShellViewModel(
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
            Admin = new AdminCatalogViewModel(apiClient, loc);
            Admin.CatalogsUpdated += async (_, _) =>
            {
                try
                {
                    await LoadCatalogsAsync();
                }
                catch (Exception ex)
                {
                    StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
                }
            };

            _reportYearMonth = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).ToString("yyyy-MM", CultureInfo.InvariantCulture);

            UiPreferences prefs = _configStore.LoadUiPreferences();
            _isDropzoneOpen = prefs.DropzonePanelOpen;
            _isFiltersOpen = prefs.FiltersPanelOpen;
            _isDetailOpen = prefs.DetailPanelOpen;
            _dropzoneWidth = prefs.DropzonePanelWidth;
            _detailWidth = prefs.DetailPanelWidth;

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

        public IReadOnlyCollection<long> ConflictAlertOrderIds => _conflictAlertOrderIds;

        public OrderDetailViewModel Detail { get; }
        public AdminCatalogViewModel Admin { get; }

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
        public string RoleLabel => _loc.Get(LocalizationKeys.RoleKey(_currentActor.RoleCode));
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

        public MonthlyReportDisplayItem? SelectedReport
        {
            get => _selectedReport;
            set => SetProperty(ref _selectedReport, value);
        }

        public bool ScopeMineOnly
        {
            get => _scopeMineOnly;
            set => SetProperty(ref _scopeMineOnly, value);
        }

        public string FilterMonth
        {
            get => _filterMonth;
            set => SetProperty(ref _filterMonth, value);
        }

        public string FilterStatus
        {
            get => _filterStatus;
            set => SetProperty(ref _filterStatus, value);
        }

        public long? FilterPrinterId
        {
            get => _filterPrinterId;
            set => SetProperty(ref _filterPrinterId, value);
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
            set => SetProperty(ref _filterAssignee, value);
        }

        public string FilterPerformer
        {
            get => _filterPerformer;
            set => SetProperty(ref _filterPerformer, value);
        }

        public string FilterQuery
        {
            get => _filterQuery;
            set => SetProperty(ref _filterQuery, value);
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

        public void SetActor(ActorInfo actor)
        {
            _currentActor = actor;
            Detail.SetRole(actor.RoleCode);
            Admin.SetRole(actor.RoleCode);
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
            prefs.DropzonePanelOpen = IsDropzoneOpen;
            prefs.DropzonePanelWidth = DropzoneWidth;
            prefs.FiltersPanelOpen = IsFiltersOpen;
            prefs.DetailPanelOpen = IsDetailOpen;
            prefs.DetailPanelWidth = DetailWidth;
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
            if (string.Equals(actor.RoleCode, "manager", StringComparison.Ordinal))
            {
                await Task.WhenAll(
                    RefreshAllOrdersTabAsync(ct),
                    LoadMonthlyReportsAsync(ct),
                    Admin.LoadAdminDataAsync(ct));
            }
            else
            {
                await Task.WhenAll(
                    RefreshAllOrdersTabAsync(ct),
                    LoadMonthlyReportsAsync(ct));
            }
        }

        public async Task LoadCatalogsAsync(CancellationToken ct = default)
        {
            Task<List<PrinterRecord>> printersTask = _apiClient.ListPrintersAsync(ct);
            Task<List<SimpleCatalogRecord>> materialsTask = _apiClient.ListMaterialsAsync(ct);
            Task<List<SimpleCatalogRecord>> postProcessesTask = _apiClient.ListPostProcessesAsync(ct);
            await Task.WhenAll(printersTask, materialsTask, postProcessesTask);

            List<PrinterRecord> printers = await printersTask;
            List<SimpleCatalogRecord> materials = await materialsTask;
            List<SimpleCatalogRecord> postProcesses = await postProcessesTask;

            Task<KeyValuePair<long, List<long>>>[] matrixTasks = printers
                .Select(async p => new KeyValuePair<long, List<long>>(p.Id, await _apiClient.GetPrinterMaterialsAsync(p.Id, ct)))
                .ToArray();
            KeyValuePair<long, List<long>>[] matrixPairs = await Task.WhenAll(matrixTasks);

            _printerMatrix.Clear();
            foreach (KeyValuePair<long, List<long>> pair in matrixPairs)
            {
                _printerMatrix[pair.Key] = pair.Value;
            }

            Printers.Clear();
            FilterPrinterChoices.Clear();
            var allPrinters = new PrinterFilterChoice(null, _loc.Get(LocalizationKeys.FilterAllPrinters));
            FilterPrinterChoices.Add(allPrinters);
            foreach (PrinterRecord p in printers)
            {
                Printers.Add(p);
                FilterPrinterChoices.Add(new PrinterFilterChoice(p.Id, p.Name));
            }
            SelectedFilterPrinter = FilterPrinterChoices.FirstOrDefault(c => c.Id == FilterPrinterId) ?? allPrinters;
            Materials.Clear();
            foreach (SimpleCatalogRecord m in materials)
            {
                Materials.Add(m);
            }
            PostProcesses.Clear();
            foreach (SimpleCatalogRecord pp in postProcesses)
            {
                PostProcesses.Add(pp);
            }

            Detail.UpdateCatalogs(printers, materials, postProcesses, _printerMatrix);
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
            if (relPaths.Count == 0)
            {
                StatusMessage = _loc.Get(LocalizationKeys.MsgDropzoneNothingSelected);
                return false;
            }
            IsBusy = true;
            try
            {
                RemoveDropzoneFilesResponse resp = await _apiClient.RemoveDropzoneFilesAsync(relPaths, ct);
                ApplyDropzoneItems(resp.Items);
                StatusMessage = _loc.Format(
                    LocalizationKeys.MsgDropzoneRemovedSummary,
                    resp.Removed.Count,
                    resp.SkippedAttached.Count);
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
        }

        public OrderListQuery BuildOrderFilterQuery(string? cursor = null)
        {
            return new OrderListQuery
            {
                Limit = 50,
                Cursor = cursor,
                Scope = ScopeMineOnly ? "mine" : "all",
                Month = string.IsNullOrWhiteSpace(FilterMonth) ? null : FilterMonth.Trim(),
                Status = string.IsNullOrWhiteSpace(FilterStatus) ? null : FilterStatus.Trim(),
                PrinterId = FilterPrinterId,
                Assignee = string.IsNullOrWhiteSpace(FilterAssignee) ? null : FilterAssignee.Trim(),
                Performer = string.IsNullOrWhiteSpace(FilterPerformer) ? null : FilterPerformer.Trim(),
                Q = string.IsNullOrWhiteSpace(FilterQuery) ? null : FilterQuery.Trim(),
            };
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

        public async Task LoadOrdersAsync(bool resetCursor, CancellationToken ct = default)
        {
            long? prevId = Detail.OrderId;
            OrderListQuery query = BuildOrderFilterQuery(resetCursor ? null : _nextCursor);
            OrderListResponse page = await _apiClient.ListOrdersAsync(query, ct);
            if (resetCursor)
            {
                Orders.Clear();
            }

            foreach (OrderListItemResponse item in page.Items)
            {
                Orders.Add(new OrderRowItem(item, _loc, isAlertHighlighted: _conflictAlertOrderIds.Contains(item.Id)));
            }
            _nextCursor = page.NextCursor;
            OnPropertyChanged(nameof(HasMoreOrders));

            if (prevId.HasValue)
            {
                OrderRowItem? match = Orders.FirstOrDefault(o => o.Id == prevId.Value);
                if (match is not null)
                {
                    SelectedOrder = match;
                }
            }
        }

        public async Task SelectOrderAsync(OrderRowItem? row, CancellationToken ct = default)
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
                _conflictAlertOrderIds.Remove(row.Id);
                Detail.LoadDetail(detail);
            }
            catch (Exception ex)
            {
                StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
            }
        }

        public async Task<bool> CreateBatchDraftsFromDropzoneAsync(
            IReadOnlyList<string> relPaths,
            DraftInput? common = null,
            CancellationToken ct = default)
        {
            if (relPaths.Count == 0)
            {
                return false;
            }
            IsBusy = true;
            try
            {
                BatchDraftResponse created = await _apiClient.CreateBatchDraftAsync(
                    new BatchDraftRequest
                    {
                        DropzoneRelPaths = new List<string>(relPaths),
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
                    LiveReportItems.Add(new ReportSnapshotDisplayItem(item));
                }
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

        public async Task HandleServerEventAsync(ServerEventMessage ev, CancellationToken ct = default)
        {
            if (string.Equals(ev.Type, "orders_changed", StringComparison.Ordinal) ||
                string.Equals(ev.Type, "order_urgent_alert", StringComparison.Ordinal))
            {
                if (string.Equals(ev.Type, "order_urgent_alert", StringComparison.Ordinal) &&
                    string.Equals(ev.AlertKind, "offline_conflict", StringComparison.Ordinal))
                {
                    if (ev.OrderId.HasValue)
                    {
                        _conflictAlertOrderIds.Add(ev.OrderId.Value);
                    }
                    string msg = _loc.Get(LocalizationKeys.AlertKindKey("offline_conflict"));
                    StatusMessage = msg;
                    UrgentAlertArrived?.Invoke(this, msg);
                }

                await Task.WhenAll(
                    LoadOrdersAsync(resetCursor: true, ct),
                    LoadDropzoneAsync(ct));
                if (ev.OrderId.HasValue && Detail.OrderId == ev.OrderId.Value && !Detail.IsDirty)
                {
                    OrderDetailResponse refreshed = await _apiClient.GetOrderDetailAsync(ev.OrderId.Value, ct);
                    Detail.LoadDetail(refreshed);
                }
            }
        }
    }
}
