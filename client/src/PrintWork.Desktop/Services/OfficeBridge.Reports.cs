using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;

namespace PrintWork.Desktop.Services
{
    /// <summary>Monthly reports, the archive capability gate and offline help (spec item 14).</summary>
    internal sealed partial class OfficeBridge
    {
        private const string ArchivePrefix = "/local/api/archives/";
        private const string HelpPath = "/local/api/help";
        private readonly LiveReportExportService _reports;
        /// <summary>Month the page last opened in this session; its open events and reconnects refresh it.</summary>
        private volatile string? _reportMonth;
        /// <summary>Closed versions of the last list, the only IDs a page may save.</summary>
        private volatile Dictionary<long, MonthlyReportRecord> _closedReports = new();

        /// <summary>Synthetic archives of --qa --mock; null keeps the whole group closed.</summary>
        public Func<ActorInfo, object>? QaArchives { get; set; }

        private void AddReportRoutes()
        {
            _routes["GET reports/monthly"] = MonthlyAsync;
            _routes["POST reports/monthly/{month}/finalize"] = FinalizeAsync;
            _routes["POST reports/monthly/{id}/xlsx"] = SaveClosedReportAsync;
            _routes["POST reports/monthly/live/export"] = SaveLiveReportAsync;
        }

        private static bool IsMonth(string value) =>
            value.Length == 7 && DateTime.TryParseExact(value, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

        private async Task<LocalResponse> MonthlyAsync(Call c)
        {
            string month = Query(c.Request, "year_month");
            if (!IsMonth(month))
            {
                throw new BridgeException(400, "validation_failed");
            }
            LiveReportSnapshot snap = await _reports.LoadAsync(month, c.Actor.RoleCode, c.Ct).ConfigureAwait(false) ??
                throw new BridgeException(409, "stale_view");
            RequireCurrent(c);
            _reportMonth = month;
            _closedReports = snap.Reports.ToDictionary(r => r.Id);
            bool current = ReferenceEquals(_reports.Current, snap);
            if (!current)
            {
                // Orders changed during every try: the page shows these rows, cannot export them and reads again.
                RefreshSoon("reports");
            }
            static object Buckets(IEnumerable<ChartBucket> buckets) => buckets.Select(b => new { name = b.Label, area_m2 = b.AreaM2, orders = b.OrderCount }).ToList();
            return LocalResponse.Json(200, new
            {
                load_id = current ? snap.LoadId : null,
                year_month = snap.YearMonth,
                reconciliation = JsonNamingPolicy.SnakeCaseLower.ConvertName(snap.ReconciliationState.ToString()),
                live_total_orders = snap.LiveTotalOrders,
                live_total_area_mm2 = snap.LiveTotalAreaMm2,
                live_items = ServerJson(snap.Items),
                reports = ServerJson(snap.Reports.OrderByDescending(r => r.RevisionNo)),
                performer_area = Buckets(LiveReportExportService.BuildOperatorAreaStats(snap.Items)),
                printer_area = Buckets(LiveReportExportService.BuildPrinterAreaStats(snap.Items)),
            });
        }

        /// <summary>Server field names; a field the server withheld (zones for a coordinator) stays absent.</summary>
        private static JsonNode ServerJson<T>(T value) => JsonSerializer.SerializeToNode(value, ApiClient.JsonOptions)!;

        private async Task<LocalResponse> FinalizeAsync(Call c)
        {
            string month = c.Request.Path.Split('/')[5];
            RequireCurrent(c);
            MonthlyReportDetail closed;
            try
            {
                closed = await _api.FinalizeMonthlyReportAsync(month, c.Ct).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                throw new BridgeException(502, "server_unreachable"); // the month may be closed: unknown to the page, not refused
            }
            DropReport();
            return LocalResponse.Json(201, ServerJson(closed));
        }

        /// <summary>Every row of the closed version, built by the server with the chosen columns and sort. The list is read again before the file appears, so a wrong ID never publishes.</summary>
        private async Task<LocalResponse> SaveClosedReportAsync(Call c)
        {
            if (!_closedReports.TryGetValue(c.Id, out MonthlyReportRecord? report))
            {
                throw new BridgeException(404, "not_found");
            }
            MonthlyXlsxRequest request = c.Request.Body.Length == 0 ? new MonthlyXlsxRequest() : Read<MonthlyXlsxRequest>(c.Request);
            // The server checks keys and sort, but it is asked only after the save dialog.
            if (request.Columns is not null && LiveReportExportService.RequiredColumns.Except(request.Columns).Any())
            {
                throw new BridgeException(400, "validation_failed");
            }
            request.Labels = LocalizationKeys.BuildExportLabels(_loc);
            MeResponse me = await RequireServerOfficeAsync(c.Ct).ConfigureAwait(false);
            return await SaveFileAsync(FormattableString.Invariant($"printwork-report-{report.YearMonth}-r{report.RevisionNo}.xlsx"), () => RequireCurrent(c),
                temp => _api.ExportMonthlyXlsxToFileAsync(report.Id, request, temp, c.Ct),
                async () =>
                {
                    MonthlyReportsView list = await _api.GetMonthlyReportsAsync(report.YearMonth, c.Ct).ConfigureAwait(false);
                    if (!list.Reports.Any(r => r.Id == report.Id && r.RevisionNo == report.RevisionNo))
                    {
                        throw new BridgeException(404, "not_found");
                    }
                    await RequireSameRoleAsync(c, me.RoleCode).ConfigureAwait(false);
                }).ConfigureAwait(false);
        }

        private async Task<LocalResponse> SaveLiveReportAsync(Call c)
        {
            LiveExportRequest body = Read<LiveExportRequest>(c.Request, "format", "load_id", "scope", "order_ids", "selected_ids");
            bool selection = body.Scope == "selection";
            if (body.Format is not ("csv" or "xlsx") || body.OrderIds.Count == 0 || !(selection || body.Scope == "filtered") ||
                selection != (body.SelectedIds.Count != 0))
            {
                throw new BridgeException(400, "validation_failed");
            }
            MeResponse me = await RequireServerOfficeAsync(c.Ct).ConfigureAwait(false);
            RequireZoneRight(me, body.Columns);
            LiveReportSnapshot snap = _reports.GetValidSnapshot(body.LoadId, me.RoleCode);
            FilteredExportDocument document = _reports.BuildDocument(new LiveReportExportRequest
            {
                Format = body.Format,
                LoadId = body.LoadId,
                Scope = selection ? "selected" : "filtered",
                OrderIds = body.OrderIds,
                SelectedIds = body.SelectedIds,
                Columns = body.Columns,
            }, me.RoleCode, _loc, me.DisplayName);
            return await SaveFileAsync($"printwork-report-{snap.YearMonth}.{body.Format}", () => _reports.GetValidSnapshot(body.LoadId, me.RoleCode),
                temp =>
                {
                    if (body.Format == "csv")
                    {
                        ClientCsvExporter.Export(document, temp);
                    }
                    else
                    {
                        ClientXlsxExporter.Export(document, temp);
                    }
                    return Task.CompletedTask;
                },
                async () =>
                {
                    await RequireSameRoleAsync(c, me.RoleCode).ConfigureAwait(false);
                    _reports.GetValidSnapshot(body.LoadId, me.RoleCode);
                }).ConfigureAwait(false);
        }

        /// <summary>The open month changed: its load_id dies and the page reads it again.</summary>
        private void DropReport()
        {
            _reports.Invalidate();
            if (_reportMonth is not null)
            {
                RefreshSoon("reports");
            }
        }

        /// <summary>An event about orders outside the open month leaves the report, and a save dialog on it, alone.</summary>
        private async Task CheckReportAsync(List<long> ids)
        {
            if (_reports.Current is not LiveReportSnapshot snap)
            {
                return;
            }
            bool changed = ids.Intersect(snap.Items.Select(i => i.OrderId)).Any();
            foreach (long id in changed ? new List<long>() : ids)
            {
                OrderListItemResponse? order = Tables.Select(t => t.Store.Current?.Items.FirstOrDefault(o => o.Id == id)).FirstOrDefault(o => o is not null) ??
                    (await _all.Store.ReadOrderAsync(id).ConfigureAwait(false)).Value;
                if (order is { Status: "done", DoneAt: long done } && DateTimeOffset.FromUnixTimeMilliseconds(done).ToOffset(FilterValueHelper.VietnamOffset)
                    .ToString("yyyy-MM", CultureInfo.InvariantCulture) == snap.YearMonth)
                {
                    changed = true;
                    break;
                }
            }
            if (changed && ReferenceEquals(_reports.Current, snap))
            {
                DropReport();
            }
        }

        // ---- archives and help ---------------------------------------------------------------------------------------

        private LocalResponse Archives(string key, ActorInfo actor) => key switch
        {
            "GET archives/capabilities" => LocalResponse.Json(200, new { supported = QaArchives is not null }),
            "GET archives/mock" when QaArchives is not null => LocalResponse.Json(200, QaArchives(actor)),
            _ => LocalResponse.Error(404, "not_found"),
        };

        /// <summary>Embedded chapters of the caller's role. Before sign-in only the chapters of the login and settings screens are readable.</summary>
        private LocalResponse Help(LocalRequest r)
        {
            string screen = Query(r, "screen");
            r.Query.TryGetValue("role", out string? role);
            ActorInfo? actor = CurrentActor();
            if (actor is null && screen is not ("login" or "settings"))
            {
                throw new BridgeException(401, "session_expired");
            }
            if (actor is not null && !string.IsNullOrEmpty(role) && role != actor.RoleCode)
            {
                throw new BridgeException(403, "forbidden_role");
            }
            HelpContentService help = EmbeddedHelpLoader.Load().WithoutWpfOnly();
            List<HelpChapter> chapters = help.Chapters.Where(ch => actor is null ? ch.Screens.Contains(screen) : ch.Roles.Contains(actor.RoleCode)).ToList();
            string initial = help.ResolveInitialChapterId(screen, actor?.RoleCode);
            return LocalResponse.Json(200, new
            {
                // A screen of another role opens at the first chapter this one may read.
                initial_chapter_id = chapters.Any(ch => ch.Id == initial) ? initial : chapters.FirstOrDefault()?.Id,
                chapters = chapters.Select(ch => new { id = ch.Id, title = ch.Title, screens = ch.Screens, sections = ch.Sections }).ToList(),
            });
        }

        private sealed class LiveExportRequest
        {
            [JsonPropertyName("format")]
            public string Format { get; set; } = string.Empty;

            [JsonPropertyName("load_id")]
            public string LoadId { get; set; } = string.Empty;

            [JsonPropertyName("scope")]
            public string Scope { get; set; } = string.Empty;

            [JsonPropertyName("order_ids")]
            public List<long> OrderIds { get; set; } = new();

            [JsonPropertyName("selected_ids")]
            public List<long> SelectedIds { get; set; } = new();

            [JsonPropertyName("columns")]
            public List<string>? Columns { get; set; }
        }
    }
}
