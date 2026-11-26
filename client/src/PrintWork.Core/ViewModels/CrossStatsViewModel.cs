using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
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
            decimal sharePct)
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

        private static readonly Regex YearMonthRegex = new(
            @"^[0-9]{4}-(0[1-9]|1[0-2])$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private readonly ApiClient _apiClient;
        private readonly CatalogStore _catalogStore;
        private readonly LocalConfigStore _configStore;
        private readonly ILocalizationProvider _loc;
        private readonly Func<DateTimeOffset> _clock;

        private readonly List<OrderListItemResponse> _loadedOrders = new();

        private CancellationTokenSource? _activeCts;
        private long _runGeneration;
        private string? _activeMonth;
        private string? _nextCursor;
        private int _batchTarget = DefaultBatchSize;

        private string _selectedYearMonth;
        private CrossStatsSortDirection _sortDirection = CrossStatsSortDirection.Top;
        private CrossStatsRankMetric _rankMetric = CrossStatsRankMetric.Orders;
        private bool _isStage1Loading;
        private int _sampleTotalOrders;
        private long _sampleTotalAreaMm2;
        private bool _isSampleTruncated;
        private string _statusMessage = string.Empty;

        public CrossStatsViewModel(
            ApiClient apiClient,
            CatalogStore catalogStore,
            LocalConfigStore configStore,
            ILocalizationProvider loc,
            Func<DateTimeOffset>? clock = null)
        {
            _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
            _catalogStore = catalogStore ?? throw new ArgumentNullException(nameof(catalogStore));
            _configStore = configStore ?? throw new ArgumentNullException(nameof(configStore));
            _loc = loc ?? throw new ArgumentNullException(nameof(loc));
            _clock = clock ?? (() => DateTimeOffset.UtcNow);

            _selectedYearMonth = _clock().ToOffset(FilterValueHelper.VietnamOffset).ToString("yyyy-MM", CultureInfo.InvariantCulture);
            FilterEngine = CreateFilterEngine(_clock);
        }

        public TableFilterEngine<CrossStatsRowItem> FilterEngine { get; }
        public ObservableCollection<CrossStatsRowItem> Rows { get; } = new();
        public ObservableCollection<ZeroUsageCatalogItem> ZeroUsageItems { get; } = new();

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
                }
            }
        }

        public bool IsBusy => _isStage1Loading;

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

        public bool IsZeroUsageLocked => _isSampleTruncated;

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
            _nextCursor = null;
            _batchTarget = DefaultBatchSize;
            StatusMessage = string.Empty;

            try
            {
                await FetchBatchAsync(targetMonth, gen, linked.Token);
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
                await FetchBatchAsync(_activeMonth!, gen, linked.Token);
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

            var ppOrderMap = new Dictionary<long, (long SortOrder, string Name)>();
            foreach (SimpleCatalogRecord pp in _catalogStore.PostProcesses)
            {
                ppOrderMap[pp.Id] = (pp.SortOrder, pp.Name);
            }

            var buckets = new Dictionary<string, (string Printer, string Material, string PostProcesses, int Count, long AreaMm2)>(StringComparer.Ordinal);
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

                IReadOnlyList<long> ppIds = (IReadOnlyList<long>?)o.PostProcessIds ?? Array.Empty<long>();
                foreach (long ppId in ppIds)
                {
                    usedPostProcesses.Add(ppId);
                }
                string ppLabel = BuildCanonicalPostProcessLabel(ppIds, ppOrderMap, noPpLabel);

                string key = $"{printerName}\u001F{materialName}\u001F{ppLabel}";
                long area = o.AreaMm2 ?? 0;
                if (buckets.TryGetValue(key, out (string Printer, string Material, string PostProcesses, int Count, long AreaMm2) existing))
                {
                    buckets[key] = (existing.Printer, existing.Material, existing.PostProcesses, existing.Count + 1, existing.AreaMm2 + area);
                }
                else
                {
                    buckets[key] = (printerName, materialName, ppLabel, 1, area);
                }
            }

            var validBuckets = buckets.Values.ToList();
            if (SortDirection == CrossStatsSortDirection.Bottom)
            {
                validBuckets = validBuckets.Where(b => b.Count >= 1).ToList();
            }

            IOrderedEnumerable<(string Printer, string Material, string PostProcesses, int Count, long AreaMm2)> ordered;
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
            foreach ((string Printer, string Material, string PostProcesses, int Count, long AreaMm2) item in ordered)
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
                    sharePct));
                rank++;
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
            string truncatedNote = IsSampleTruncated
                ? TruncatedWarningText.Trim()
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

        private async Task FetchBatchAsync(string targetMonth, long runGeneration, CancellationToken ct)
        {
            IsStage1Loading = true;
            var sw = Stopwatch.StartNew();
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
                RebuildAggregates();
                sw.Stop();
                _configStore.LogInfo(
                    $"CrossStats month={SelectedYearMonth} total={_loadedOrders.Count} truncated={IsSampleTruncated} elapsed_ms={sw.ElapsedMilliseconds}");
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

            string ppCat = _loc.Get(LocalizationKeys.AdminSubTabPostProcesses);
            foreach (SimpleCatalogRecord pp in _catalogStore.PostProcesses)
            {
                if (pp.Active && !usedPostProcesses.Contains(pp.Id))
                {
                    ZeroUsageItems.Add(new ZeroUsageCatalogItem(ppCat, "post-processes", pp.Id, pp.Name));
                }
            }
        }

        private static string BuildCanonicalPostProcessLabel(
            IReadOnlyList<long> postProcessIds,
            IReadOnlyDictionary<long, (long SortOrder, string Name)> ppMap,
            string noPostProcessLabel)
        {
            if (postProcessIds is null || postProcessIds.Count == 0)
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
