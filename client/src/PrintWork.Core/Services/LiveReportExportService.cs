using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.ViewModels;

namespace PrintWork.Core.Services
{
    public enum ReportReconciliationState
    {
        NotFinalized,
        Matched,
        HasDivergence,
    }

    public sealed class LiveReportSnapshot
    {
        internal LiveReportSnapshot(
            string loadId,
            string yearMonth,
            Guid? deploymentId,
            long? sessionId,
            string roleCode,
            long liveTotalOrders,
            long liveTotalAreaMm2,
            IReadOnlyList<ReportSnapshotItem> items,
            IReadOnlyList<MonthlyReportRecord> reports,
            ReportReconciliationState reconciliationState)
        {
            LoadId = loadId;
            YearMonth = yearMonth;
            DeploymentId = deploymentId;
            SessionId = sessionId;
            RoleCode = roleCode;
            IncludeZone = string.Equals(roleCode, "manager", StringComparison.OrdinalIgnoreCase);
            LiveTotalOrders = liveTotalOrders;
            LiveTotalAreaMm2 = liveTotalAreaMm2;
            Items = items;
            Reports = reports;
            ReconciliationState = reconciliationState;
        }

        public string LoadId { get; }
        public string YearMonth { get; }
        public Guid? DeploymentId { get; }
        public long? SessionId { get; }
        public string RoleCode { get; }
        public bool IncludeZone { get; }
        public long LiveTotalOrders { get; }
        public long LiveTotalAreaMm2 { get; }
        public IReadOnlyList<ReportSnapshotItem> Items { get; }
        public IReadOnlyList<MonthlyReportRecord> Reports { get; }
        public ReportReconciliationState ReconciliationState { get; }
    }

    public sealed class LiveReportExportRequest
    {
        public string Format { get; set; } = string.Empty;
        public string LoadId { get; set; } = string.Empty;
        public string? Scope { get; set; }
        public IReadOnlyList<long> OrderIds { get; set; } = Array.Empty<long>();
        public IReadOnlyList<long>? SelectedIds { get; set; }
        public string? ClientFilterSummary { get; set; }
    }

    // Manages immutable monthly live-report snapshots bound to load_id, session and role,
    // plus shared CSV/XLSX document construction and chart aggregation for Web v2 and WPF.
    public sealed class LiveReportExportService
    {
        private readonly ApiClient _api;
        private readonly Func<DateTimeOffset> _clock;
        private readonly object _lock = new();
        private long _generation;
        private LiveReportSnapshot? _current;

        public LiveReportExportService(ApiClient api, Func<DateTimeOffset>? clock = null)
        {
            _api = api ?? throw new ArgumentNullException(nameof(api));
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
        }

        public LiveReportSnapshot? Current
        {
            get { lock (_lock) { return _current; } }
        }

        // Owner decision 2026-12-25: Web reconciliation follows only the highest revision_no, not older revisions.
        public static ReportReconciliationState EvaluateReconciliation(IReadOnlyList<MonthlyReportRecord>? reports)
        {
            if (reports is null || reports.Count == 0)
            {
                return ReportReconciliationState.NotFinalized;
            }

            MonthlyReportRecord latest = reports[0];
            for (int i = 1; i < reports.Count; i++)
            {
                if (reports[i].RevisionNo > latest.RevisionNo)
                {
                    latest = reports[i];
                }
            }

            return latest.HasPostFinalizeChanges
                ? ReportReconciliationState.HasDivergence
                : ReportReconciliationState.Matched;
        }

        public LiveReportSnapshot Capture(MonthlyReportsView view, string roleCode)
        {
            if (view is null)
            {
                throw new ArgumentNullException(nameof(view));
            }
            if (string.IsNullOrWhiteSpace(roleCode))
            {
                throw new ArgumentException("Role code is required.", nameof(roleCode));
            }

            string normalizedRole = roleCode.Trim();
            string yearMonth = (view.YearMonth ?? string.Empty).Trim();
            Guid? deployment = _api.SessionDeploymentId;
            long? session = _api.SessionId;

            lock (_lock)
            {
                long generation = ++_generation;
                LiveReportSnapshot snapshot = CreateSnapshot(generation, yearMonth, deployment, session, normalizedRole, view);
                _current = snapshot;
                return snapshot;
            }
        }

        // Clears Current immediately so switching months or reloading cannot export the prior snapshot while in flight.
        // Returns null when superseded by a newer load, Invalidate(), or a session/deployment change.
        public async Task<LiveReportSnapshot?> LoadAsync(string yearMonth, string roleCode, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(roleCode))
            {
                throw new ArgumentException("Role code is required.", nameof(roleCode));
            }

            string requestedMonth = (yearMonth ?? string.Empty).Trim();
            string normalizedRole = roleCode.Trim();
            long generation;
            lock (_lock)
            {
                generation = ++_generation;
                _current = null;
            }

            Guid? deployment = _api.SessionDeploymentId;
            long? session = _api.SessionId;
            MonthlyReportsView view;
            try
            {
                view = await _api.GetMonthlyReportsAsync(requestedMonth, ct).ConfigureAwait(false);
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized || ex.StatusCode == HttpStatusCode.Forbidden)
            {
                Invalidate();
                throw;
            }

            if (_api.SessionDeploymentId != deployment || _api.SessionId != session)
            {
                Invalidate();
                return null;
            }

            string resolvedMonth = !string.IsNullOrWhiteSpace(view.YearMonth) ? view.YearMonth.Trim() : requestedMonth;
            LiveReportSnapshot snapshot = CreateSnapshot(generation, resolvedMonth, deployment, session, normalizedRole, view);
            lock (_lock)
            {
                if (generation != _generation)
                {
                    return null;
                }
                if (_api.SessionDeploymentId != deployment || _api.SessionId != session)
                {
                    _generation++;
                    _current = null;
                    return null;
                }
                _current = snapshot;
                return snapshot;
            }
        }

        public void Invalidate()
        {
            lock (_lock)
            {
                _generation++;
                _current = null;
            }
        }

        public LiveReportSnapshot GetValidSnapshot(string? loadId, string? expectedRoleCode = null)
        {
            LiveReportSnapshot? snap = Current;
            if (snap is null ||
                string.IsNullOrEmpty(loadId) ||
                !string.Equals(snap.LoadId, loadId, StringComparison.Ordinal) ||
                _api.SessionDeploymentId != snap.DeploymentId ||
                _api.SessionId != snap.SessionId ||
                (expectedRoleCode is not null && !string.Equals(snap.RoleCode, expectedRoleCode.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                throw new OrderSnapshotException("stale_view");
            }
            return snap;
        }

        public static IReadOnlyList<ReportSnapshotItem> ResolveExportItems(
            LiveReportSnapshot snapshot,
            IReadOnlyList<long> orderIds,
            IReadOnlyList<long>? selectedIds = null,
            string? scope = null)
        {
            if (snapshot is null)
            {
                throw new ArgumentNullException(nameof(snapshot));
            }
            if (orderIds is null)
            {
                throw new OrderSnapshotException("invalid_export_request");
            }

            string? normalizedScope = string.IsNullOrWhiteSpace(scope) ? null : scope!.Trim().ToLowerInvariant();
            if (normalizedScope is not (null or "all" or "filtered" or "selected"))
            {
                throw new OrderSnapshotException("invalid_export_request");
            }

            var byId = new Dictionary<long, ReportSnapshotItem>(snapshot.Items.Count);
            foreach (ReportSnapshotItem item in snapshot.Items)
            {
                if (byId.ContainsKey(item.OrderId))
                {
                    throw new OrderSnapshotException("invalid_export_request");
                }
                byId[item.OrderId] = item;
            }

            var orderIdSet = new HashSet<long>();
            foreach (long id in orderIds)
            {
                if (!orderIdSet.Add(id) || !byId.ContainsKey(id))
                {
                    throw new OrderSnapshotException("invalid_export_request");
                }
            }

            HashSet<long>? selectedSet = null;
            if (selectedIds is not null)
            {
                selectedSet = new HashSet<long>();
                foreach (long id in selectedIds)
                {
                    if (!selectedSet.Add(id) || !orderIdSet.Contains(id))
                    {
                        throw new OrderSnapshotException("invalid_export_request");
                    }
                }
            }

            bool hasSelection = selectedSet is not null && selectedSet.Count > 0;
            if (normalizedScope == "selected" && !hasSelection)
            {
                throw new OrderSnapshotException("invalid_export_request");
            }

            if (hasSelection && normalizedScope is not ("all" or "filtered"))
            {
                return orderIds.Where(selectedSet!.Contains).Select(id => byId[id]).ToList();
            }

            return orderIds.Select(id => byId[id]).ToList();
        }

        public FilteredExportDocument BuildDocument(
            LiveReportExportRequest request,
            string roleCode,
            ILocalizationProvider loc,
            string exportedBy)
        {
            if (request is null)
            {
                throw new OrderSnapshotException("invalid_export_request");
            }
            if (loc is null)
            {
                throw new ArgumentNullException(nameof(loc));
            }

            LiveReportSnapshot snapshot = GetValidSnapshot(request.LoadId, roleCode);
            IReadOnlyList<ReportSnapshotItem> items = ResolveExportItems(
                snapshot,
                request.OrderIds,
                request.SelectedIds,
                request.Scope);

            return BuildDocument(
                items,
                snapshot.Items.Count,
                snapshot.YearMonth,
                snapshot.IncludeZone,
                loc,
                exportedBy,
                _clock(),
                request.ClientFilterSummary);
        }

        public static FilteredExportDocument BuildDocument(
            IReadOnlyList<ReportSnapshotItem> items,
            int totalMonthItems,
            string yearMonth,
            bool includeZone,
            ILocalizationProvider loc,
            string exportedBy,
            DateTimeOffset now,
            string? clientFilterSummary = null)
        {
            if (items is null)
            {
                throw new ArgumentNullException(nameof(items));
            }
            if (loc is null)
            {
                throw new ArgumentNullException(nameof(loc));
            }

            var columnList = new List<FilteredExportColumn>
            {
                new FilteredExportColumn(loc.Get(LocalizationKeys.ColCode)),
                new FilteredExportColumn(loc.Get(LocalizationKeys.ColDoneAt)),
                new FilteredExportColumn(loc.Get(LocalizationKeys.ColPerformer)),
                new FilteredExportColumn(loc.Get(LocalizationKeys.ColPrinter)),
                new FilteredExportColumn(loc.Get(LocalizationKeys.ColCustomer)),
                new FilteredExportColumn(loc.Get(LocalizationKeys.ColMaterial)),
                new FilteredExportColumn(loc.Get(LocalizationKeys.ColDimensions)),
                new FilteredExportColumn(loc.Get(LocalizationKeys.ColQuantity), isNumeric: true),
                new FilteredExportColumn(loc.Get(LocalizationKeys.ColAreaM2), isNumeric: true),
            };
            if (includeZone)
            {
                columnList.Add(new FilteredExportColumn(loc.Get(LocalizationKeys.ColLastNetworkZone)));
            }

            // Sum integer mm2 before dividing and rounding to 2 decimals.
            long totalMm2 = 0;
            var rows = new List<IReadOnlyList<FilteredExportCell>>(items.Count);
            foreach (ReportSnapshotItem item in items)
            {
                totalMm2 += item.AreaMm2;
                string dims = item.WidthMm > 0 && item.HeightMm > 0
                    ? $"{item.WidthMm} x {item.HeightMm} mm"
                    : "-";
                var cells = new List<FilteredExportCell>
                {
                    FilteredExportCell.Text(item.OrderCode),
                    FilteredExportCell.Text(ViewModelHelpers.FormatDoneAt(item.DoneAt)),
                    FilteredExportCell.Text(item.PerformerDisplayName),
                    FilteredExportCell.Text(item.PrinterName),
                    FilteredExportCell.Text(item.CustomerName),
                    FilteredExportCell.Text(item.MaterialName),
                    FilteredExportCell.Text(dims),
                    FilteredExportCell.Number(item.Quantity, isInteger: true),
                    FilteredExportCell.Number(item.AreaMm2 / 1_000_000m),
                };
                if (includeZone)
                {
                    cells.Add(FilteredExportCell.Text(loc.Get(LocalizationKeys.NetworkZoneKey(item.LastNetworkZone))));
                }
                rows.Add(cells.ToArray());
            }

            DateTimeOffset vnNow = now.ToOffset(FilterValueHelper.VietnamOffset);
            string clientFilters = string.IsNullOrWhiteSpace(clientFilterSummary) ? "-" : clientFilterSummary!;

            return new FilteredExportDocument
            {
                Columns = columnList.ToArray(),
                Rows = rows,
                MetadataRows = new[]
                {
                    new KeyValuePair<string, string>(loc.Get(LocalizationKeys.ExportMetaExportedBy), exportedBy),
                    new KeyValuePair<string, string>(loc.Get(LocalizationKeys.ExportMetaExportedAt), vnNow.ToString("dd/MM/yyyy hh:mm tt", CultureInfo.InvariantCulture)),
                    new KeyValuePair<string, string>(loc.Get(LocalizationKeys.ExportMetaSourceTable), loc.Get(LocalizationKeys.TabReports)),
                    new KeyValuePair<string, string>(loc.Get(LocalizationKeys.ExportMetaServerFilters), $"year_month={yearMonth}"),
                    new KeyValuePair<string, string>(loc.Get(LocalizationKeys.ExportMetaClientFilters), clientFilters),
                    new KeyValuePair<string, string>(loc.Get(LocalizationKeys.ExportMetaRowScope), $"{items.Count} / {totalMonthItems}"),
                    new KeyValuePair<string, string>(loc.Get(LocalizationKeys.ExportMetaTotalAreaM2), WebOrderProjector.FormatAreaM2(totalMm2)),
                    new KeyValuePair<string, string>(loc.Get(LocalizationKeys.ExportMetaTruncatedNote), "-"),
                },
            };
        }

        public void Export(
            LiveReportExportRequest request,
            string destinationPath,
            string roleCode,
            ILocalizationProvider loc,
            string exportedBy,
            Func<string, bool>? beforePublishCheck = null)
        {
            if (request is null)
            {
                throw new OrderSnapshotException("invalid_export_request");
            }
            if (string.IsNullOrWhiteSpace(destinationPath))
            {
                throw new ArgumentException("Destination path is required.", nameof(destinationPath));
            }
            if (loc is null)
            {
                throw new ArgumentNullException(nameof(loc));
            }

            string format = (request.Format ?? string.Empty).Trim().ToLowerInvariant();
            if (format is not ("csv" or "xlsx"))
            {
                throw new OrderSnapshotException("invalid_export_request");
            }

            FilteredExportDocument document = BuildDocument(request, roleCode, loc, exportedBy);

            // Re-validate before and after the publish hook so a concurrent reload or logout preserves the destination file.
            GetValidSnapshot(request.LoadId, roleCode);
            if (beforePublishCheck is not null && !beforePublishCheck(request.LoadId))
            {
                throw new OrderSnapshotException("stale_view");
            }
            GetValidSnapshot(request.LoadId, roleCode);

            if (format == "csv")
            {
                ClientCsvExporter.Export(document, destinationPath);
            }
            else
            {
                ClientXlsxExporter.Export(document, destinationPath);
            }
        }

        public static IReadOnlyList<ChartBucket> BuildOperatorAreaStats(IEnumerable<ReportSnapshotItem> items)
            => BuildAreaStats(items, i => i.PerformerDisplayName);

        public static IReadOnlyList<ChartBucket> BuildPrinterAreaStats(IEnumerable<ReportSnapshotItem> items)
            => BuildAreaStats(items, i => i.PrinterName);

        private static IReadOnlyList<ChartBucket> BuildAreaStats(
            IEnumerable<ReportSnapshotItem> items,
            Func<ReportSnapshotItem, string?> labelSelector)
        {
            if (items is null)
            {
                throw new ArgumentNullException(nameof(items));
            }

            return items
                .GroupBy(i =>
                {
                    string? raw = labelSelector(i);
                    return string.IsNullOrWhiteSpace(raw) ? "-" : raw!.Trim();
                }, StringComparer.OrdinalIgnoreCase)
                .Select(g =>
                {
                    long sumMm2 = 0;
                    int count = 0;
                    foreach (ReportSnapshotItem item in g)
                    {
                        sumMm2 += item.AreaMm2;
                        count++;
                    }
                    return new ChartBucket(g.Key, sumMm2 / 1_000_000.0, count);
                })
                .OrderByDescending(b => b.AreaM2)
                .ToList();
        }

        private static LiveReportSnapshot CreateSnapshot(
            long generation,
            string yearMonth,
            Guid? deploymentId,
            long? sessionId,
            string roleCode,
            MonthlyReportsView view)
        {
            IReadOnlyList<ReportSnapshotItem> items = Array.AsReadOnly(
                (view.LiveItems ?? new List<ReportSnapshotItem>()).Select(CloneItem).ToArray());
            IReadOnlyList<MonthlyReportRecord> reports = Array.AsReadOnly(
                (view.Reports ?? new List<MonthlyReportRecord>()).Select(CloneReport).ToArray());
            ReportReconciliationState reconciliation = EvaluateReconciliation(reports);

            return new LiveReportSnapshot(
                generation.ToString(CultureInfo.InvariantCulture),
                yearMonth,
                deploymentId,
                sessionId,
                roleCode,
                view.LiveTotalOrders,
                view.LiveTotalAreaMm2,
                items,
                reports,
                reconciliation);
        }

        private static ReportSnapshotItem CloneItem(ReportSnapshotItem src) => new()
        {
            OrderId = src.OrderId,
            OrderCode = src.OrderCode,
            CustomerName = src.CustomerName,
            AssigneeUsername = src.AssigneeUsername,
            AssigneeDisplayName = src.AssigneeDisplayName,
            PerformerUsername = src.PerformerUsername,
            PerformerDisplayName = src.PerformerDisplayName,
            PrinterCode = src.PrinterCode,
            PrinterName = src.PrinterName,
            MaterialName = src.MaterialName,
            WidthMm = src.WidthMm,
            HeightMm = src.HeightMm,
            Quantity = src.Quantity,
            AreaMm2 = src.AreaMm2,
            DoneAt = src.DoneAt,
            LastNetworkZone = src.LastNetworkZone,
        };

        private static MonthlyReportRecord CloneReport(MonthlyReportRecord src) => new()
        {
            Id = src.Id,
            YearMonth = src.YearMonth,
            RevisionNo = src.RevisionNo,
            CreatedByUsername = src.CreatedByUsername,
            CreatedByDisplayName = src.CreatedByDisplayName,
            TotalOrders = src.TotalOrders,
            TotalAreaMm2 = src.TotalAreaMm2,
            HasPostFinalizeChanges = src.HasPostFinalizeChanges,
            CreatedAt = src.CreatedAt,
            NetworkZone = src.NetworkZone,
        };
    }
}
