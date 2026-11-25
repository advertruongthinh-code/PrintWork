using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;

namespace PrintWork.Core.ViewModels
{
    public enum CrossStatsSortDirection
    {
        Top = 0,
        Bottom = 1,
    }

    public enum CrossStatsRankMetric
    {
        Orders = 0,
        AreaM2 = 1,
    }

    public sealed class CrossStatsRowItem
    {
        public CrossStatsRowItem(
            string rankText,
            int? rankOrder,
            string printerName,
            string materialName,
            string postProcessesText,
            int orderCount,
            long totalAreaMm2,
            decimal sharePct,
            bool isIncompletePostProcess)
        {
            RankText = rankText;
            RankOrder = rankOrder;
            PrinterName = printerName;
            MaterialName = materialName;
            PostProcessesText = postProcessesText;
            OrderCount = orderCount;
            TotalAreaMm2 = totalAreaMm2;
            TotalAreaM2 = totalAreaMm2 / 1_000_000m;
            TotalAreaM2Text = TotalAreaM2.ToString("0.00", CultureInfo.InvariantCulture);
            SharePct = sharePct;
            SharePctText = sharePct.ToString("0.00", CultureInfo.InvariantCulture) + "%";
            IsIncompletePostProcess = isIncompletePostProcess;
        }

        public string RankText { get; }
        public int? RankOrder { get; }
        public string PrinterName { get; }
        public string MaterialName { get; }
        public string PostProcessesText { get; }
        public int OrderCount { get; }
        public long TotalAreaMm2 { get; }
        public decimal TotalAreaM2 { get; }
        public string TotalAreaM2Text { get; }
        public decimal SharePct { get; }
        public string SharePctText { get; }
        public bool IsIncompletePostProcess { get; }
    }

    public sealed class ZeroUsageCatalogItem
    {
        public ZeroUsageCatalogItem(string categoryLabel, string catalogKind, long itemId, string itemName)
        {
            CategoryLabel = categoryLabel;
            CatalogKind = catalogKind;
            ItemId = itemId;
            ItemName = itemName;
        }

        public string CategoryLabel { get; }
        public string CatalogKind { get; }
        public long ItemId { get; }
        public string ItemName { get; }
    }

    public sealed class CrossStatsViewModel : ObservableObject
    {
        public const int DefaultBatchSize = 500;
        public const int AutoStage2Threshold = 50;
        public const int MaxConcurrency = 4;

        private static readonly Regex YearMonthRegex = new(
            @"^[0-9]{4}-(0[1-9]|1[0-2])$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private readonly ApiClient _apiClient;
        private readonly CatalogStore _catalogStore;
        private readonly PostProcessIndexStore _indexStore;
        private readonly LocalConfigStore _configStore;
        private readonly ILocalizationProvider _loc;
        private readonly Func<DateTimeOffset> _clock;
        private readonly Func<int, CancellationToken, Task> _retryDelayAsync;
        private readonly Random _rng = new();

        private readonly List<OrderListItemResponse> _loadedOrders = new();
        private readonly HashSet<long> _failedOrderIds = new();
        private readonly List<OrderListItemResponse> _missingOrders = new();
        private readonly object _stateLock = new();

        private CancellationTokenSource? _activeCts;
        private long _runGeneration;
        private string? _activeMonth;
        private string? _nextCursor;
        private int _batchTarget = DefaultBatchSize;

        private string _selectedYearMonth;
        private CrossStatsSortDirection _sortDirection = CrossStatsSortDirection.Top;
        private CrossStatsRankMetric _rankMetric = CrossStatsRankMetric.Orders;
        private bool _isStage1Loading;
        private bool _isStage2Loading;
        private int _stage2CompletedCount;
        private int _stage2TotalCount;
        private int _sampleTotalOrders;
        private long _sampleTotalAreaMm2;
        private bool _isSampleTruncated;
        private int _failedOrderCount;
        private int _pendingMissingPostProcessCount;
        private bool _isPostProcessEnriched;
        private string _statusMessage = string.Empty;

        public CrossStatsViewModel(
            ApiClient apiClient,
            CatalogStore catalogStore,
            PostProcessIndexStore indexStore,
            LocalConfigStore configStore,
            ILocalizationProvider loc,
            Func<DateTimeOffset>? clock = null,
            Func<int, CancellationToken, Task>? retryDelayAsync = null)
        {
            _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
            _catalogStore = catalogStore ?? throw new ArgumentNullException(nameof(catalogStore));
            _indexStore = indexStore ?? throw new ArgumentNullException(nameof(indexStore));
            _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
            _loc = loc ?? throw new ArgumentNullException(nameof(loc));
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _retryDelayAsync = retryDelayAsync ?? ((ms, ct) => Task.Delay(ms, ct));

            _selectedYearMonth = _clock().ToOffset(FilterValueHelper.VietnamOffset).ToString("yyyy-MM", CultureInfo.InvariantCulture);
            FilterEngine = CreateFilterEngine(_clock);
        }

        public TableFilterEngine<CrossStatsRowItem> FilterEngine { get; }
        public ObservableCollection<CrossStatsRowItem> Rows { get; } = new();
        public ObservableCollection<ZeroUsageCatalogItem> ZeroUsageItems { get; } = new();
        public IReadOnlyCollection<long> FailedOrderIds => _failedOrderIds;

        public string SelectedYearMonth
        {
            get => _selectedYearMonth;
            set => SetProperty(ref _selectedYearMonth, value ?? string.Empty);
        }

        public CrossStatsSortDirection SortDirection
        {
            get => _sortDirection;
            set
            {
                if (SetProperty(ref _sortDirection, value))
                {
                    RebuildAggregates();
                }
            }
        }

        public CrossStatsRankMetric RankMetric
        {
            get => _rankMetric;
            set
            {
                if (SetProperty(ref _rankMetric, value))
                {
                    RebuildAggregates();
                }
            }
        }

        public bool IsStage1Loading
        {
            get => _isStage1Loading;
            private set
            {
                if (SetProperty(ref _isStage1Loading, value))
                {
                    OnPropertyChanged(nameof(CanLoadMore));
                    OnPropertyChanged(nameof(IsBusy));
                    OnPropertyChanged(nameof(NeedsManualStage2Trigger));
                }
            }
        }

        public bool IsStage2Loading
        {
            get => _isStage2Loading;
            private set
            {
                if (SetProperty(ref _isStage2Loading, value))
                {
                    OnPropertyChanged(nameof(IsBusy));
                    OnPropertyChanged(nameof(Stage2ProgressText));
                    OnPropertyChanged(nameof(NeedsManualStage2Trigger));
                }
            }
        }

        public bool IsBusy => _isStage1Loading || _isStage2Loading;

        public int Stage2CompletedCount
        {
            get => _stage2CompletedCount;
            private set
            {
                if (SetProperty(ref _stage2CompletedCount, value))
                {
                    OnPropertyChanged(nameof(Stage2ProgressText));
                }
            }
        }

        public int Stage2TotalCount
        {
            get => _stage2TotalCount;
            private set
            {
                if (SetProperty(ref _stage2TotalCount, value))
                {
                    OnPropertyChanged(nameof(Stage2ProgressText));
                }
            }
        }

        public string Stage2ProgressText => IsStage2Loading
            ? _loc.Format(LocalizationKeys.CrossStatsStage2Progress, Stage2CompletedCount, Stage2TotalCount)
            : string.Empty;

        public int SampleTotalOrders
        {
            get => _sampleTotalOrders;
            private set => SetProperty(ref _sampleTotalOrders, value);
        }

        public long SampleTotalAreaMm2
        {
            get => _sampleTotalAreaMm2;
            private set
            {
                if (SetProperty(ref _sampleTotalAreaMm2, value))
                {
                    OnPropertyChanged(nameof(SampleTotalAreaM2Text));
                }
            }
        }

        public string SampleTotalAreaM2Text => (_sampleTotalAreaMm2 / 1_000_000m).ToString("0.00", CultureInfo.InvariantCulture);

        public bool IsSampleTruncated
        {
            get => _isSampleTruncated;
            private set
            {
                if (SetProperty(ref _isSampleTruncated, value))
                {
                    OnPropertyChanged(nameof(CanLoadMore));
                    OnPropertyChanged(nameof(IsZeroUsageLocked));
                    OnPropertyChanged(nameof(TruncatedWarningText));
                }
            }
        }

        public bool CanLoadMore => _isSampleTruncated && !_isStage1Loading;

        public string TruncatedWarningText => IsSampleTruncated
            ? _loc.Format(LocalizationKeys.CrossStatsTruncatedWarning, SampleTotalOrders)
            : string.Empty;

        public int FailedOrderCount
        {
            get => _failedOrderCount;
            private set
            {
                if (SetProperty(ref _failedOrderCount, value))
                {
                    OnPropertyChanged(nameof(HasFailedOrders));
                    OnPropertyChanged(nameof(IsZeroUsageLocked));
                    OnPropertyChanged(nameof(NeedsManualStage2Trigger));
                }
            }
        }

        public bool HasFailedOrders => _failedOrderCount > 0;

        public int PendingMissingPostProcessCount
        {
            get => _pendingMissingPostProcessCount;
            private set
            {
                if (SetProperty(ref _pendingMissingPostProcessCount, value))
                {
                    OnPropertyChanged(nameof(NeedsManualStage2Trigger));
                }
            }
        }

        public bool NeedsManualStage2Trigger =>
            !_isStage1Loading && !_isStage2Loading && _pendingMissingPostProcessCount > _failedOrderCount;
        public bool IsZeroUsageLocked => _isSampleTruncated || _failedOrderCount > 0;

        public bool IsPostProcessEnriched
        {
            get => _isPostProcessEnriched;
            private set => SetProperty(ref _isPostProcessEnriched, value);
        }

        public string StatusMessage
        {
            get => _statusMessage;
            private set => SetProperty(ref _statusMessage, value);
        }

        public void CancelBackgroundWork()
        {
            Interlocked.Increment(ref _runGeneration);
            CancellationTokenSource? cts = Interlocked.Exchange(ref _activeCts, null);
            if (cts is not null)
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }

            IsStage1Loading = false;
            IsStage2Loading = false;
        }

        public async Task LoadStage1Async(string? yearMonth = null, CancellationToken ct = default)
        {
            string targetMonth = string.IsNullOrWhiteSpace(yearMonth)
                ? SelectedYearMonth.Trim()
                : yearMonth!.Trim();
            if (!YearMonthRegex.IsMatch(targetMonth))
            {
                StatusMessage = _loc.Get(LocalizationKeys.CrossStatsInvalidMonth);
                return;
            }
            SelectedYearMonth = targetMonth;

            CancelBackgroundWork();
            long gen = Interlocked.Increment(ref _runGeneration);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _activeCts = linked;

            _activeMonth = targetMonth;
            _loadedOrders.Clear();
            _failedOrderIds.Clear();
            _missingOrders.Clear();
            _nextCursor = null;
            _batchTarget = DefaultBatchSize;
            FailedOrderCount = 0;
            PendingMissingPostProcessCount = 0;
            IsPostProcessEnriched = false;
            StatusMessage = string.Empty;

            try
            {
                await FetchStage1BatchAsync(targetMonth, gen, linked.Token);
            }
            finally
            {
                Interlocked.CompareExchange(ref _activeCts, null, linked);
            }
        }

        public async Task LoadMoreStage1Async(CancellationToken ct = default)
        {
            if (IsStage1Loading || !CanLoadMore || string.IsNullOrWhiteSpace(_activeMonth))
            {
                return;
            }

            CancelBackgroundWork();
            long gen = Interlocked.Increment(ref _runGeneration);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _activeCts = linked;
            _batchTarget += DefaultBatchSize;

            try
            {
                await FetchStage1BatchAsync(_activeMonth!, gen, linked.Token);
            }
            finally
            {
                Interlocked.CompareExchange(ref _activeCts, null, linked);
            }
        }

        public async Task AnalyzePostProcessesAsync(CancellationToken ct = default)
        {
            if (IsBusy || _loadedOrders.Count == 0)
            {
                return;
            }

            RefreshCachePartition();
            if (_missingOrders.Count == 0)
            {
                IsPostProcessEnriched = true;
                PendingMissingPostProcessCount = 0;
                RebuildAggregates();
                return;
            }

            CancelBackgroundWork();
            long gen = Interlocked.Increment(ref _runGeneration);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _activeCts = linked;

            try
            {
                await RunStage2FetchAsync(_missingOrders.ToList(), resetFailed: true, gen, linked.Token);
            }
            finally
            {
                Interlocked.CompareExchange(ref _activeCts, null, linked);
            }
        }

        public async Task RetryFailedOrdersAsync(CancellationToken ct = default)
        {
            if (IsBusy || _failedOrderIds.Count == 0)
            {
                return;
            }

            List<OrderListItemResponse> failedTargets = _loadedOrders
                .Where(o => _failedOrderIds.Contains(o.Id))
                .ToList();
            if (failedTargets.Count == 0)
            {
                return;
            }

            CancelBackgroundWork();
            long gen = Interlocked.Increment(ref _runGeneration);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _activeCts = linked;

            try
            {
                await RunStage2FetchAsync(failedTargets, resetFailed: true, gen, linked.Token);
            }
            finally
            {
                Interlocked.CompareExchange(ref _activeCts, null, linked);
            }
        }

        public void RebuildAggregates()
        {
            SampleTotalOrders = _loadedOrders.Count;
            long totalMm2 = 0;
            foreach (OrderListItemResponse o in _loadedOrders)
            {
                totalMm2 += o.AreaMm2 ?? 0;
            }
            SampleTotalAreaMm2 = totalMm2;

            string unassignedLabel = _loc.Get(LocalizationKeys.CrossStatsLabelUnassigned);
            string noPpLabel = _loc.Get(LocalizationKeys.CrossStatsLabelNoPostProcess);
            string incompletePpLabel = _loc.Get(LocalizationKeys.CrossStatsLabelIncompletePostProcess);

            var ppOrderMap = new Dictionary<long, (long SortOrder, string Name)>();
            foreach (SimpleCatalogRecord pp in _catalogStore.PostProcesses)
            {
                ppOrderMap[pp.Id] = (pp.SortOrder, pp.Name);
            }

            var buckets = new Dictionary<string, (string Printer, string Material, string PostProcesses, int Count, long AreaMm2, bool IsIncomplete)>(StringComparer.Ordinal);
            var usedPrinters = new HashSet<long>();
            var usedMaterials = new HashSet<long>();
            var usedPostProcesses = new HashSet<long>();

            foreach (OrderListItemResponse o in _loadedOrders)
            {
                if (o.PrinterId.HasValue)
                {
                    usedPrinters.Add(o.PrinterId.Value);
                }
                if (o.MaterialId.HasValue)
                {
                    usedMaterials.Add(o.MaterialId.Value);
                }

                PrinterRecord? catalogPrinter = _catalogStore.FindPrinter(o.PrinterId);
                SimpleCatalogRecord? catalogMaterial = _catalogStore.FindMaterial(o.MaterialId);
                string printerName = catalogPrinter?.Name ?? (!string.IsNullOrWhiteSpace(o.PrinterName) ? o.PrinterName! : unassignedLabel);
                string materialName = catalogMaterial?.Name ?? (!string.IsNullOrWhiteSpace(o.MaterialName) ? o.MaterialName! : unassignedLabel);

                string ppLabel;
                bool isIncomplete = false;
                if (_failedOrderIds.Contains(o.Id))
                {
                    ppLabel = incompletePpLabel;
                    isIncomplete = true;
                }
                else if (_indexStore.TryGet(o.Id, o.Revision, o.DoneAt, out long[] ppIds) &&
                         (IsPostProcessEnriched || PendingMissingPostProcessCount == _failedOrderIds.Count))
                {
                    foreach (long ppId in ppIds)
                    {
                        usedPostProcesses.Add(ppId);
                    }
                    ppLabel = BuildCanonicalPostProcessLabel(ppIds, ppOrderMap, noPpLabel);
                }
                else
                {
                    ppLabel = noPpLabel;
                }

                string key = $"{printerName}\u001F{materialName}\u001F{ppLabel}\u001F{(isIncomplete ? "1" : "0")}";
                long area = o.AreaMm2 ?? 0;
                if (buckets.TryGetValue(key, out (string Printer, string Material, string PostProcesses, int Count, long AreaMm2, bool IsIncomplete) existing))
                {
                    buckets[key] = (existing.Printer, existing.Material, existing.PostProcesses, existing.Count + 1, existing.AreaMm2 + area, existing.IsIncomplete);
                }
                else
                {
                    buckets[key] = (printerName, materialName, ppLabel, 1, area, isIncomplete);
                }
            }

            var validBuckets = buckets.Values.Where(b => !b.IsIncomplete).ToList();
            if (SortDirection == CrossStatsSortDirection.Bottom)
            {
                validBuckets = validBuckets.Where(b => b.Count >= 1).ToList();
            }

            IOrderedEnumerable<(string Printer, string Material, string PostProcesses, int Count, long AreaMm2, bool IsIncomplete)> ordered;
            if (SortDirection == CrossStatsSortDirection.Top)
            {
                ordered = RankMetric == CrossStatsRankMetric.Orders
                    ? validBuckets
                        .OrderByDescending(b => b.Count)
                        .ThenByDescending(b => b.AreaMm2)
                        .ThenBy(b => b.Printer, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(b => b.Material, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(b => b.PostProcesses, StringComparer.OrdinalIgnoreCase)
                    : validBuckets
                        .OrderByDescending(b => b.AreaMm2)
                        .ThenByDescending(b => b.Count)
                        .ThenBy(b => b.Printer, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(b => b.Material, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(b => b.PostProcesses, StringComparer.OrdinalIgnoreCase);
            }
            else
            {
                ordered = RankMetric == CrossStatsRankMetric.Orders
                    ? validBuckets
                        .OrderBy(b => b.Count)
                        .ThenBy(b => b.AreaMm2)
                        .ThenBy(b => b.Printer, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(b => b.Material, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(b => b.PostProcesses, StringComparer.OrdinalIgnoreCase)
                    : validBuckets
                        .OrderBy(b => b.AreaMm2)
                        .ThenBy(b => b.Count)
                        .ThenBy(b => b.Printer, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(b => b.Material, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(b => b.PostProcesses, StringComparer.OrdinalIgnoreCase);
            }

            Rows.Clear();
            int rank = 1;
            foreach ((string Printer, string Material, string PostProcesses, int Count, long AreaMm2, bool IsIncomplete) item in ordered)
            {
                decimal sharePct = ComputeSharePct(item.Count, item.AreaMm2);
                Rows.Add(new CrossStatsRowItem(
                    rank.ToString(CultureInfo.InvariantCulture),
                    rank,
                    item.Printer,
                    item.Material,
                    item.PostProcesses,
                    item.Count,
                    item.AreaMm2,
                    sharePct,
                    isIncompletePostProcess: false));
                rank++;
            }

            // Pin incomplete post-process bucket to the bottom so sum invariants remain exact.
            foreach ((string Printer, string Material, string PostProcesses, int Count, long AreaMm2, bool IsIncomplete) failedBucket in buckets.Values
                .Where(b => b.IsIncomplete)
                .OrderBy(b => b.Printer, StringComparer.OrdinalIgnoreCase)
                .ThenBy(b => b.Material, StringComparer.OrdinalIgnoreCase))
            {
                decimal sharePct = ComputeSharePct(failedBucket.Count, failedBucket.AreaMm2);
                Rows.Add(new CrossStatsRowItem(
                    "-",
                    rankOrder: null,
                    failedBucket.Printer,
                    failedBucket.Material,
                    failedBucket.PostProcesses,
                    failedBucket.Count,
                    failedBucket.AreaMm2,
                    sharePct,
                    isIncompletePostProcess: true));
            }

            RebuildZeroUsage(usedPrinters, usedMaterials, usedPostProcesses);
        }

        public FilteredExportDocument BuildExportDocument(string exportedBy, IEnumerable<CrossStatsRowItem>? visibleRows = null)
        {
            List<CrossStatsRowItem> exportRows = (visibleRows ?? Rows).ToList();
            decimal totalExportArea = exportRows.Sum(r => r.TotalAreaM2);
            DateTimeOffset vnNow = _clock().ToOffset(FilterValueHelper.VietnamOffset);

            var columns = new[]
            {
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColRank)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColPrinter)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColMaterial)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColPostProcesses)),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColOrderCount), isNumeric: true),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColAreaM2), isNumeric: true),
                new FilteredExportColumn(_loc.Get(LocalizationKeys.ColSharePct), isNumeric: true),
            };

            var rows = new List<IReadOnlyList<FilteredExportCell>>(exportRows.Count);
            foreach (CrossStatsRowItem r in exportRows)
            {
                rows.Add(new[]
                {
                    FilteredExportCell.Text(r.RankText),
                    FilteredExportCell.Text(r.PrinterName),
                    FilteredExportCell.Text(r.MaterialName),
                    FilteredExportCell.Text(r.PostProcessesText),
                    FilteredExportCell.Number(r.OrderCount, isInteger: true),
                    FilteredExportCell.Number(r.TotalAreaM2),
                    FilteredExportCell.Number(r.SharePct),
                });
            }

            IReadOnlyList<FilterChipSummary> chips = FilterEngine.BuildActiveChips(_loc);
            string clientFilters = chips.Count > 0
                ? string.Join("; ", chips.Select(c => c.Label))
                : "-";
            string truncatedNote = IsSampleTruncated || FailedOrderCount > 0
                ? $"{TruncatedWarningText} (failed={FailedOrderCount})".Trim()
                : "-";

            return new FilteredExportDocument
            {
                Columns = columns,
                Rows = rows,
                MetadataRows = new[]
                {
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaExportedBy), exportedBy),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaExportedAt), vnNow.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaSourceTable), _loc.Get(LocalizationKeys.CrossStatsExportTitle)),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaServerFilters), $"month={SelectedYearMonth}, status=done"),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaClientFilters), clientFilters),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaRowScope), $"{exportRows.Count} / {Rows.Count}"),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaTotalAreaM2), totalExportArea.ToString("0.00", CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>(_loc.Get(LocalizationKeys.ExportMetaTruncatedNote), truncatedNote),
                },
            };
        }

        private async Task FetchStage1BatchAsync(string targetMonth, long runGeneration, CancellationToken ct)
        {
            IsStage1Loading = true;
            try
            {
                while (_loadedOrders.Count < _batchTarget)
                {
                    int remaining = _batchTarget - _loadedOrders.Count;
                    int limit = Math.Min(200, remaining);
                    OrderListResponse page = await _apiClient.ListOrdersAsync(new OrderListQuery
                    {
                        Scope = "all",
                        Status = "done",
                        Month = targetMonth,
                        Limit = limit,
                        Cursor = _nextCursor,
                    }, ct);

                    ct.ThrowIfCancellationRequested();
                    if (runGeneration != Interlocked.Read(ref _runGeneration))
                    {
                        return;
                    }

                    if (page.Items.Count > 0)
                    {
                        _loadedOrders.AddRange(page.Items);
                    }
                    _nextCursor = page.NextCursor;

                    if (string.IsNullOrWhiteSpace(_nextCursor) || page.Items.Count == 0)
                    {
                        break;
                    }
                }

                ct.ThrowIfCancellationRequested();
                if (runGeneration != Interlocked.Read(ref _runGeneration))
                {
                    return;
                }

                IsSampleTruncated = !string.IsNullOrWhiteSpace(_nextCursor);
                RefreshCachePartition();

                if (_missingOrders.Count == 0)
                {
                    IsPostProcessEnriched = true;
                    RebuildAggregates();
                }
                else if (_missingOrders.Count <= AutoStage2Threshold)
                {
                    IsPostProcessEnriched = false;
                    RebuildAggregates();
                    await RunStage2FetchAsync(_missingOrders.ToList(), resetFailed: false, runGeneration, ct);
                }
                else
                {
                    IsPostProcessEnriched = false;
                    RebuildAggregates();
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled cleanly on tab switch / month change / user action.
            }
            catch (Exception ex)
            {
                if (runGeneration == Interlocked.Read(ref _runGeneration))
                {
                    StatusMessage = ViewModelHelpers.TranslateException(ex, _loc);
                }
            }
            finally
            {
                if (runGeneration == Interlocked.Read(ref _runGeneration))
                {
                    IsStage1Loading = false;
                }
            }
        }

        private void RefreshCachePartition()
        {
            _missingOrders.Clear();
            foreach (OrderListItemResponse o in _loadedOrders)
            {
                if (!_indexStore.TryGet(o.Id, o.Revision, o.DoneAt, out _))
                {
                    _missingOrders.Add(o);
                }
            }
            PendingMissingPostProcessCount = _missingOrders.Count;
        }

        private async Task RunStage2FetchAsync(List<OrderListItemResponse> targets, bool resetFailed, long runGeneration, CancellationToken ct)
        {
            if (resetFailed)
            {
                lock (_stateLock)
                {
                    foreach (OrderListItemResponse t in targets)
                    {
                        _failedOrderIds.Remove(t.Id);
                    }
                }
            }

            IsStage2Loading = true;
            Stage2TotalCount = targets.Count;
            Stage2CompletedCount = 0;

            int cacheHits = Math.Max(0, _loadedOrders.Count - targets.Count);
            int fetchedOk = 0;
            int completed = 0;
            bool wasCancelled = false;
            var sw = Stopwatch.StartNew();

            using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var gate = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);

            try
            {
                ct.ThrowIfCancellationRequested();
                Task[] tasks = targets.Select(async order =>
                {
                    await gate.WaitAsync(batchCts.Token);
                    try
                    {
                        OrderDetailResponse detail = await FetchDetailWithSingleRetryAsync(order.Id, batchCts.Token);
                        long[] ppIds = detail.PostProcessIds?.ToArray() ?? Array.Empty<long>();
                        // Discard heavy Events and FileVersions immediately; store only IDs in micro-index.
                        _indexStore.SetBatchEntry(order.Id, order.Revision, order.DoneAt, ppIds);
                        Interlocked.Increment(ref fetchedOk);
                    }
                    catch (OperationCanceledException)
                    {
                        wasCancelled = true;
                        throw;
                    }
                    catch (ApiException apiEx) when (apiEx.StatusCode == HttpStatusCode.Unauthorized || (int)apiEx.StatusCode == 426)
                    {
                        if (runGeneration == Interlocked.Read(ref _runGeneration) && !batchCts.IsCancellationRequested)
                        {
                            lock (_stateLock)
                            {
                                StatusMessage = ViewModelHelpers.TranslateException(apiEx, _loc);
                            }
                        }
                        batchCts.Cancel();
                        throw;
                    }
                    catch (Exception)
                    {
                        if (runGeneration == Interlocked.Read(ref _runGeneration) && !batchCts.IsCancellationRequested)
                        {
                            lock (_stateLock)
                            {
                                _failedOrderIds.Add(order.Id);
                            }
                        }
                    }
                    finally
                    {
                        int done = Interlocked.Increment(ref completed);
                        if (runGeneration == Interlocked.Read(ref _runGeneration) && !batchCts.IsCancellationRequested)
                        {
                            Stage2CompletedCount = done;
                        }
                        gate.Release();
                    }
                }).ToArray();

                await Task.WhenAll(tasks);
            }
            catch (OperationCanceledException)
            {
                wasCancelled = true;
            }
            catch (Exception)
            {
                // Fatal auth/426 errors have already cancelled batchCts and populated StatusMessage.
            }
            finally
            {
                sw.Stop();
                _indexStore.Flush();
                int failedSnapshot;
                lock (_stateLock)
                {
                    failedSnapshot = _failedOrderIds.Count;
                }
                if (runGeneration == Interlocked.Read(ref _runGeneration))
                {
                    FailedOrderCount = failedSnapshot;
                    RefreshCachePartition();
                    IsPostProcessEnriched = _missingOrders.Count == 0 && failedSnapshot == 0;
                    RebuildAggregates();
                    IsStage2Loading = false;
                }

                _configStore.LogInfo(
                    $"CrossStats month={SelectedYearMonth} total={_loadedOrders.Count} cache_hits={cacheHits} fetched_ok={fetchedOk} failed={failedSnapshot} truncated={IsSampleTruncated} cancelled={wasCancelled} elapsed_ms={sw.ElapsedMilliseconds}");
            }
        }

        private async Task<OrderDetailResponse> FetchDetailWithSingleRetryAsync(long orderId, CancellationToken ct)
        {
            try
            {
                return await _apiClient.GetOrderDetailAsync(orderId, ct);
            }
            catch (Exception ex) when (ApiClient.IsTransientNetworkOrGatewayError(ex) && !ct.IsCancellationRequested)
            {
                int delayMs;
                lock (_rng)
                {
                    delayMs = _rng.Next(300, 701);
                }
                await _retryDelayAsync(delayMs, ct);
                return await _apiClient.GetOrderDetailAsync(orderId, ct);
            }
        }

        private decimal ComputeSharePct(int orderCount, long areaMm2)
        {
            if (RankMetric == CrossStatsRankMetric.AreaM2)
            {
                if (_sampleTotalAreaMm2 <= 0)
                {
                    return 0m;
                }
                return Math.Round((areaMm2 * 100m) / _sampleTotalAreaMm2, 2, MidpointRounding.AwayFromZero);
            }

            if (_sampleTotalOrders <= 0)
            {
                return 0m;
            }
            return Math.Round((orderCount * 100m) / _sampleTotalOrders, 2, MidpointRounding.AwayFromZero);
        }

        private void RebuildZeroUsage(HashSet<long> usedPrinters, HashSet<long> usedMaterials, HashSet<long> usedPostProcesses)
        {
            ZeroUsageItems.Clear();

            string printerCat = _loc.Get(LocalizationKeys.AdminSubTabPrinters);
            foreach (PrinterRecord p in _catalogStore.Printers)
            {
                if (p.Active && !usedPrinters.Contains(p.Id))
                {
                    ZeroUsageItems.Add(new ZeroUsageCatalogItem(printerCat, "printers", p.Id, p.Name));
                }
            }

            string materialCat = _loc.Get(LocalizationKeys.AdminSubTabMaterials);
            foreach (SimpleCatalogRecord m in _catalogStore.Materials)
            {
                if (m.Active && !usedMaterials.Contains(m.Id))
                {
                    ZeroUsageItems.Add(new ZeroUsageCatalogItem(materialCat, "materials", m.Id, m.Name));
                }
            }

            if (IsPostProcessEnriched)
            {
                string ppCat = _loc.Get(LocalizationKeys.AdminSubTabPostProcesses);
                foreach (SimpleCatalogRecord pp in _catalogStore.PostProcesses)
                {
                    if (pp.Active && !usedPostProcesses.Contains(pp.Id))
                    {
                        ZeroUsageItems.Add(new ZeroUsageCatalogItem(ppCat, "post-processes", pp.Id, pp.Name));
                    }
                }
            }
        }

        private static string BuildCanonicalPostProcessLabel(
            long[] postProcessIds,
            IReadOnlyDictionary<long, (long SortOrder, string Name)> ppMap,
            string noPostProcessLabel)
        {
            if (postProcessIds is null || postProcessIds.Length == 0)
            {
                return noPostProcessLabel;
            }

            List<string> orderedNames = postProcessIds
                .Distinct()
                .Select(id => ppMap.TryGetValue(id, out (long SortOrder, string Name) info)
                    ? (SortOrder: info.SortOrder, Id: id, Name: info.Name)
                    : (SortOrder: long.MaxValue, Id: id, Name: $"#{id}"))
                .OrderBy(x => x.SortOrder)
                .ThenBy(x => x.Id)
                .Select(x => x.Name)
                .ToList();

            return orderedNames.Count == 0 ? noPostProcessLabel : string.Join(", ", orderedNames);
        }

        private static TableFilterEngine<CrossStatsRowItem> CreateFilterEngine(Func<DateTimeOffset> clock)
        {
            var descriptors = new ColumnFilterDescriptor<CrossStatsRowItem>[]
            {
                new("Rank", LocalizationKeys.ColRank, FilterColumnDataType.Number, r => r.RankOrder),
                new("Printer", LocalizationKeys.ColPrinter, FilterColumnDataType.Text, r => r.PrinterName),
                new("Material", LocalizationKeys.ColMaterial, FilterColumnDataType.Text, r => r.MaterialName),
                new("PostProcesses", LocalizationKeys.ColPostProcesses, FilterColumnDataType.Text, r => r.PostProcessesText),
                new("OrderCount", LocalizationKeys.ColOrderCount, FilterColumnDataType.Number, r => r.OrderCount),
                new("TotalAreaM2", LocalizationKeys.ColAreaM2, FilterColumnDataType.Number, r => r.TotalAreaM2),
                new("SharePct", LocalizationKeys.ColSharePct, FilterColumnDataType.Number, r => r.SharePct),
            };
            return new TableFilterEngine<CrossStatsRowItem>(
                descriptors,
                r => new[] { r.PrinterName, r.MaterialName, r.PostProcessesText },
                quickStatusMatcher: null,
                clock: clock);
        }
    }
}
