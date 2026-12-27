using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class LiveReportExportServiceTests
    {
        private static readonly XNamespace NsMain = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private static readonly Guid DeploymentA = Guid.Parse("11111111-1111-1111-1111-111111111111");
        private static readonly Guid DeploymentB = Guid.Parse("22222222-2222-2222-2222-222222222222");
        private static readonly DateTimeOffset FixedNow = new(2026, 12, 25, 2, 15, 0, TimeSpan.Zero);

        private static ReportSnapshotItem Item(
            long id,
            string? code = null,
            long areaMm2 = 1_000_000,
            long qty = 1,
            string performer = "Tho 1",
            string printer = "Taimes",
            string customer = "Khach A",
            string material = "Hiflex",
            long widthMm = 1000,
            long heightMm = 1000,
            string? zone = "office_lan",
            long doneAt = 1796146200000)
            => new()
            {
                OrderId = id,
                OrderCode = code ?? $"PW-{id}",
                CustomerName = customer,
                PerformerDisplayName = performer,
                PrinterName = printer,
                MaterialName = material,
                WidthMm = widthMm,
                HeightMm = heightMm,
                Quantity = qty,
                AreaMm2 = areaMm2,
                DoneAt = doneAt,
                LastNetworkZone = zone,
            };

        private static MonthlyReportsView View(string yearMonth, params ReportSnapshotItem[] items)
            => new()
            {
                YearMonth = yearMonth,
                LiveTotalOrders = items.Length,
                LiveTotalAreaMm2 = items.Sum(i => i.AreaMm2),
                LiveItems = items.ToList(),
                Reports = new List<MonthlyReportRecord>(),
            };

        private static (ApiClient Api, TempDirScope Tmp, TestLocalizationProvider Loc) CreateHarness(StubHttpHandler? handler = null)
        {
            var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            handler ??= new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}"));
            var api = new ApiClient(store, "0.9.0", handler);
            api.SetBearerToken("tok", DeploymentA, 10);
            return (api, tmp, new TestLocalizationProvider());
        }

        private static async Task<(LiveReportExportService Service, LiveReportSnapshot Snapshot)> LoadSnapshotAsync(
            ApiClient api,
            MonthlyReportsView view,
            string roleCode)
        {
            var svc = new LiveReportExportService(api, () => FixedNow);
            return (svc, (await svc.LoadAsync(view.YearMonth, roleCode))!);
        }

        private static StubHttpHandler JsonHandler(MonthlyReportsView view)
        {
            string json = JsonSerializer.Serialize(view, ApiClient.JsonOptions);
            return new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, json));
        }

        [Fact]
        public async Task LoadAsync_And_Invalidation_Reject_Stale_LoadId_And_Preserve_Destination()
        {
            int calls = 0;
            using var handler = new StubHttpHandler((req, _) =>
            {
                calls++;
                string month = req.RequestUri!.Query.IndexOf("2026-11", StringComparison.Ordinal) >= 0 ? "2026-11" : "2026-12";
                string json = "{\"year_month\":\"" + month + "\",\"live_total_orders\":1,\"live_total_area_mm2\":1000000,\"reports\":[]," +
                              "\"live_items\":[{\"order_id\":" + calls + ",\"order_code\":\"PW-" + calls + "\",\"area_mm2\":1000000,\"done_at\":1796146200000}]}";
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, json);
            });

            (ApiClient api, TempDirScope tmp, TestLocalizationProvider loc) = CreateHarness(handler);
            using (tmp)
            using (api)
            {
                var svc = new LiveReportExportService(api, () => FixedNow);
                string outPath = Path.Combine(tmp.Path, "out.csv");
                File.WriteAllText(outPath, "keep-me");

                LiveReportSnapshot first = (await svc.LoadAsync("2026-11", "manager"))!;
                Assert.NotNull(first.LoadId);
                Assert.Equal("2026-11", first.YearMonth);
                Assert.True(first.IncludeZone);

                // Reloading issues a new load_id and invalidates the previous one.
                LiveReportSnapshot second = (await svc.LoadAsync("2026-11", "manager"))!;
                Assert.NotEqual(first.LoadId, second.LoadId);
                AssertStale(() => svc.Export(Request("csv", first.LoadId, 1), outPath, "manager", loc, "Mgr"), outPath);

                // Changing month invalidates the previous load_id.
                LiveReportSnapshot dec = (await svc.LoadAsync("2026-12", "manager"))!;
                Assert.Equal("2026-12", dec.YearMonth);
                AssertStale(() => svc.Export(Request("csv", second.LoadId, 2), outPath, "manager", loc, "Mgr"), outPath);

                // Changing role invalidates export.
                AssertStale(() => svc.Export(Request("csv", dec.LoadId, 3), outPath, "coordinator", loc, "Coord"), outPath);

                // Changing session ID invalidates export.
                api.SetBearerToken("tok", DeploymentA, 11);
                AssertStale(() => svc.Export(Request("csv", dec.LoadId, 3), outPath, "manager", loc, "Mgr"), outPath);

                // Reload under session 11, then change deployment ID.
                LiveReportSnapshot re = (await svc.LoadAsync("2026-12", "manager"))!;
                api.SetBearerToken("tok", DeploymentB, 11);
                AssertStale(() => svc.Export(Request("csv", re.LoadId, re.Items[0].OrderId), outPath, "manager", loc, "Mgr"), outPath);

                // Explicit Invalidate() clears Current and rejects export.
                LiveReportSnapshot active = (await svc.LoadAsync("2026-12", "manager"))!;
                svc.Invalidate();
                Assert.Null(svc.Current);
                AssertStale(() => svc.Export(Request("csv", active.LoadId, active.Items[0].OrderId), outPath, "manager", loc, "Mgr"), outPath);
            }
        }

        [Fact]
        public async Task LoadAsync_Invalidated_Or_SessionChanged_MidFlight_ReturnsNull()
        {
            LiveReportExportService? svc = null;
            int scenario = 0;
            ApiClient? apiRef = null;
            using var handler = new StubHttpHandler((_, _) =>
            {
                if (scenario == 0)
                {
                    svc!.Invalidate();
                }
                else if (scenario == 1)
                {
                    apiRef!.SetBearerToken("tok2", DeploymentB, 99);
                }
                else if (scenario == 2)
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.Forbidden, "{\"error_code\":\"forbidden\",\"message\":\"no\"}");
                }
                else if (scenario == 3)
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(View("2026-12", Item(1)), ApiClient.JsonOptions));
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"year_month\":\"2026-12\",\"reports\":[],\"live_items\":[]}");
            });

            (ApiClient api, TempDirScope tmp, _) = CreateHarness(handler);
            apiRef = api;
            using (tmp)
            using (api)
            {
                svc = new LiveReportExportService(api, () => FixedNow);
                Assert.Null(await svc.LoadAsync("2026-12", "manager"));
                Assert.Null(svc.Current);

                scenario = 1;
                Assert.Null(await svc.LoadAsync("2026-12", "manager"));
                Assert.Null(svc.Current);

                scenario = 3;
                Assert.NotNull(await svc.LoadAsync("2026-12", "manager"));
                scenario = 2;
                await Assert.ThrowsAsync<ApiException>(() => svc.LoadAsync("2026-12", "manager"));
                Assert.Null(svc.Current);
            }
        }

        [Fact]
        public async Task ResolveExportItems_Handles_Ordering_Selection_Scope_And_InvalidRequests()
        {
            MonthlyReportsView view = View("2026-12", Item(1), Item(2), Item(3));
            using var handler = JsonHandler(view);
            (ApiClient api, TempDirScope tmp, _) = CreateHarness(handler);
            using (tmp)
            using (api)
            {
                (_, LiveReportSnapshot snap) = await LoadSnapshotAsync(api, view, "coordinator");

                // Reordered order_ids are preserved verbatim.
                Assert.Equal(
                    new long[] { 3, 1, 2 },
                    LiveReportExportService.ResolveExportItems(snap, new long[] { 3, 1, 2 }).Select(i => i.OrderId).ToArray());

                // Selected IDs intersect preserving order_ids order (not selected_ids order).
                Assert.Equal(
                    new long[] { 3, 2 },
                    LiveReportExportService.ResolveExportItems(snap, new long[] { 3, 1, 2 }, new long[] { 2, 3 }).Select(i => i.OrderId).ToArray());

                // Empty selected_ids without scope="selected" falls back to all order_ids.
                Assert.Equal(
                    new long[] { 3, 1 },
                    LiveReportExportService.ResolveExportItems(snap, new long[] { 3, 1 }, Array.Empty<long>()).Select(i => i.OrderId).ToArray());

                // Explicit scope="all" or "filtered" ignores non-empty selected_ids.
                Assert.Equal(
                    new long[] { 3, 1, 2 },
                    LiveReportExportService.ResolveExportItems(snap, new long[] { 3, 1, 2 }, new long[] { 2 }, "filtered").Select(i => i.OrderId).ToArray());
                Assert.Equal(
                    new long[] { 3, 1, 2 },
                    LiveReportExportService.ResolveExportItems(snap, new long[] { 3, 1, 2 }, new long[] { 2 }, "all").Select(i => i.OrderId).ToArray());

                // Invalid requests throw invalid_export_request.
                AssertInvalid(() => LiveReportExportService.ResolveExportItems(snap, new long[] { 1, 2 }, Array.Empty<long>(), "selected"));
                AssertInvalid(() => LiveReportExportService.ResolveExportItems(snap, new long[] { 1, 2 }, null, "selected"));
                AssertInvalid(() => LiveReportExportService.ResolveExportItems(snap, new long[] { 1, 1 }));
                AssertInvalid(() => LiveReportExportService.ResolveExportItems(snap, new long[] { 1, 99 }));
                AssertInvalid(() => LiveReportExportService.ResolveExportItems(snap, new long[] { 1, 2 }, new long[] { 1, 1 }));
                AssertInvalid(() => LiveReportExportService.ResolveExportItems(snap, new long[] { 1, 2 }, new long[] { 3 }));
                AssertInvalid(() => LiveReportExportService.ResolveExportItems(snap, new long[] { 1, 2 }, new long[] { 99 }));
                AssertInvalid(() => LiveReportExportService.ResolveExportItems(snap, new long[] { 1, 2 }, null, "unknown"));
            }
        }

        [Fact]
        public async Task Export_BeforePublishCheck_False_And_InvalidFormat_Preserve_Destination()
        {
            MonthlyReportsView view = View("2026-12", Item(1));
            using var handler = JsonHandler(view);
            (ApiClient api, TempDirScope tmp, TestLocalizationProvider loc) = CreateHarness(handler);
            using (tmp)
            using (api)
            {
                (LiveReportExportService svc, LiveReportSnapshot snap) = await LoadSnapshotAsync(api, view, "manager");
                string outPath = Path.Combine(tmp.Path, "existing.xlsx");
                File.WriteAllText(outPath, "original");

                AssertInvalid(() => svc.Export(Request("pdf", snap.LoadId, 1), outPath, "manager", loc, "Mgr"));
                Assert.Equal("original", File.ReadAllText(outPath));

                AssertStale(() => svc.Export(Request("xlsx", snap.LoadId, 1), outPath, "manager", loc, "Mgr", _ => false), outPath, "original");

                // Hook invalidating snapshot mid-check must also block the write.
                AssertStale(() => svc.Export(Request("xlsx", snap.LoadId, 1), outPath, "manager", loc, "Mgr", _ =>
                {
                    svc.Invalidate();
                    return true;
                }), outPath, "original");
            }
        }

        [Fact]
        public async Task Export_Csv_And_Xlsx_EnforceRoleZone_Bom_FormulaEscaping_And_IntegerMm2Sum()
        {
            // Three 333,333 mm2 items sum to 999,999 mm2 -> 1.00 m2 (not 0.33 * 3 = 0.99).
            MonthlyReportsView view = View(
                "2026-12",
                Item(1, code: "PW-1", areaMm2: 333_333, qty: 2, customer: "  =SUM(A1)", zone: "office_lan"),
                Item(2, code: "PW-2", areaMm2: 333_333, qty: 1, customer: "", performer: "", printer: "Wit", widthMm: 0, heightMm: 0, zone: null),
                Item(3, code: "PW-3", areaMm2: 333_333, qty: 3, customer: "Khach C", zone: "workshop_lan"));
            view.LiveItems[0].FileVersion = 12;
            view.LiveItems[0].ExpectedDeliveryAt = 1797445800; // 2026-12-16 18:30 UTC, the next day in Vietnam
            using var handler = JsonHandler(view);
            (ApiClient api, TempDirScope tmp, TestLocalizationProvider loc) = CreateHarness(handler);
            using (tmp)
            using (api)
            {
                // Coordinator export: no LastNetworkZone column.
                (LiveReportExportService svc, LiveReportSnapshot coordSnap) = await LoadSnapshotAsync(api, view, "coordinator");
                string csvPath = Path.Combine(tmp.Path, "coord.csv");
                svc.Export(new LiveReportExportRequest
                {
                    Format = "csv",
                    LoadId = coordSnap.LoadId,
                    Scope = "filtered",
                    OrderIds = new long[] { 3, 1, 2 },
                }, csvPath, "coordinator", loc, "Coord");

                byte[] csvBytes = File.ReadAllBytes(csvPath);
                Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, csvBytes.Take(3).ToArray());
                string csv = Encoding.UTF8.GetString(csvBytes, 3, csvBytes.Length - 3);
                string[] lines = csv.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
                Assert.Equal(4, lines.Length);
                Assert.DoesNotContain(loc.Get(LocalizationKeys.ColLastNetworkZone), lines[0]);
                Assert.StartsWith("\"PW-3\",", lines[1], StringComparison.Ordinal);
                Assert.StartsWith("\"PW-1\",", lines[2], StringComparison.Ordinal);
                Assert.Contains("\"'  =SUM(A1)\"", lines[2]);
                Assert.StartsWith("\"PW-2\",", lines[3], StringComparison.Ordinal);
                Assert.Contains("\"\u2014\"", lines[3]);

                // Manager export: includes LastNetworkZone column, numeric cells, integer-summed total in metadata.
                LiveReportSnapshot mgrSnap = (await svc.LoadAsync(view.YearMonth, "manager"))!;
                string xlsxPath = Path.Combine(tmp.Path, "mgr.xlsx");
                File.WriteAllText(xlsxPath, "stale-xlsx");
                svc.Export(new LiveReportExportRequest
                {
                    Format = "xlsx",
                    LoadId = mgrSnap.LoadId,
                    Scope = "filtered",
                    OrderIds = new long[] { 3, 1, 2 },
                }, xlsxPath, "manager", loc, "Mgr");
                Assert.Empty(Directory.GetFiles(tmp.Path, "*.tmp.*"));

                using var zip = ZipFile.OpenRead(xlsxPath);
                XDocument sheet1 = LoadXml(zip, "xl/worksheets/sheet1.xml");
                List<XElement> rows = sheet1.Descendants(NsMain + "row").ToList();
                Assert.Equal(4, rows.Count);
                Assert.Contains(loc.Get(LocalizationKeys.ColLastNetworkZone), rows[0].ToString());
                Assert.Equal("PW-3", CellText(rows[1], 0));
                Assert.Equal("PW-1", CellText(rows[2], 0));
                Assert.Contains(loc.Get(LocalizationKeys.ColFileVersion), rows[0].Elements(NsMain + "c").ElementAt(1).ToString());
                Assert.Contains(loc.Get(LocalizationKeys.ColExpectedDelivery), rows[0].Elements(NsMain + "c").ElementAt(10).ToString());
                Assert.Equal("V12", CellText(rows[2], 1));
                Assert.Equal("17/12/2026 01:30 AM", CellText(rows[2], 10));
                Assert.Equal("'  =SUM(A1)", CellText(rows[2], 5));
                Assert.Equal("n", rows[2].Elements(NsMain + "c").ElementAt(8).Attribute("t")?.Value);
                Assert.Equal("2", rows[2].Elements(NsMain + "c").ElementAt(8).Element(NsMain + "v")?.Value);
                Assert.Equal("n", rows[2].Elements(NsMain + "c").ElementAt(9).Attribute("t")?.Value);
                Assert.Equal("0.333333", rows[2].Elements(NsMain + "c").ElementAt(9).Element(NsMain + "v")?.Value);
                Assert.Equal(loc.Get(LocalizationKeys.ZoneOfficeLan), CellText(rows[2], 11));
                Assert.Equal("\u2014", CellText(rows[3], 7));
                Assert.Equal(loc.Get(LocalizationKeys.ZoneUnknown), CellText(rows[3], 11));

                XDocument sheet2 = LoadXml(zip, "xl/worksheets/sheet2.xml");
                var meta = sheet2.Descendants(NsMain + "row")
                    .ToDictionary(r => CellText(r, 0), r => CellText(r, 1));
                Assert.Equal("year_month=2026-12", meta[loc.Get(LocalizationKeys.ExportMetaServerFilters)]);
                Assert.Equal(loc.Get(LocalizationKeys.ExportFiltersNone), meta[loc.Get(LocalizationKeys.ExportMetaClientFilters)]);
                Assert.Equal("3 / 3", meta[loc.Get(LocalizationKeys.ExportMetaRowScope)]);
                Assert.Equal("1.00", meta[loc.Get(LocalizationKeys.ExportMetaTotalAreaM2)]);
                Assert.Equal("\u2014", meta[loc.Get(LocalizationKeys.ExportMetaTruncatedNote)]);

                // The page sends every row it shows: fewer than the month has means its filter hid some, selected rows or not.
                foreach ((long[] shown, long[]? picked, string expected) in new[]
                {
                    (new long[] { 3, 1 }, (long[]?)null, LocalizationKeys.ExportFiltersOn),
                    (new long[] { 3, 1, 2 }, new long[] { 1 }, LocalizationKeys.ExportFiltersNone),
                })
                {
                    FilteredExportDocument doc = svc.BuildDocument(new LiveReportExportRequest
                    {
                        Format = "xlsx",
                        LoadId = mgrSnap.LoadId,
                        Scope = picked is null ? "filtered" : "selected",
                        OrderIds = shown,
                        SelectedIds = picked,
                    }, "manager", loc, "Mgr");
                    Assert.Equal(loc.Get(expected), doc.MetadataRows.Single(kv => kv.Key == loc.Get(LocalizationKeys.ExportMetaClientFilters)).Value);
                }

                // Static overload retains optional clientFilterSummary for WPF.
                FilteredExportDocument wpfDoc = LiveReportExportService.BuildDocument(
                    mgrSnap.Items, mgrSnap.Items.Count, mgrSnap.YearMonth, mgrSnap.IncludeZone, loc, "Mgr", FixedNow, "printer=all");
                Assert.Equal(
                    "printer=all",
                    wpfDoc.MetadataRows.Single(kv => kv.Key == loc.Get(LocalizationKeys.ExportMetaClientFilters)).Value);
            }
        }

        [Fact]
        public void BuildDocument_WithColumns_KeepsTheTotalsOfTheRows_AndTheUsualColumnsWithoutThem()
        {
            var loc = new TestLocalizationProvider();
            var items = new[] { Item(1, areaMm2: 333_333), Item(2, areaMm2: 333_333), Item(3, areaMm2: 333_333) };
            items[0].AssigneeUsername = "ha.lt";
            FilteredExportDocument Build(bool zone, params string[]? columns) =>
                LiveReportExportService.BuildDocument(items, 5, "2026-12", zone, loc, "Mgr", FixedNow, columns: columns);

            FilteredExportDocument usual = Build(true, null);
            Assert.Equal(new[]
            {
                LocalizationKeys.ColCode, LocalizationKeys.ColFileVersion, LocalizationKeys.ColDoneAt, LocalizationKeys.ColPerformer, LocalizationKeys.ColPrinter,
                LocalizationKeys.ColCustomer, LocalizationKeys.ColMaterial, LocalizationKeys.ColDimensions, LocalizationKeys.ColQuantity, LocalizationKeys.ColAreaM2,
                LocalizationKeys.ColExpectedDelivery, LocalizationKeys.ColLastNetworkZone,
            }.Select(loc.Get), usual.Columns.Select(c => c.Header));
            Assert.Equal(usual.Columns.Take(11).Select(c => c.Header), Build(false, null).Columns.Select(c => c.Header));

            string[] every = { "zone", "assignee", "due", "area", "qty", "dims", "material", "customer", "printer", "performer", "doneAt", "version", "code" };
            FilteredExportDocument chosen = Build(true, every);
            Assert.Equal(loc.Get(LocalizationKeys.KanbanAssignee), chosen.Columns[1].Header);
            Assert.Equal("ha.lt", chosen.Rows[0][1].TextValue); // no display name: the account, as in the table
            Assert.Equal(new[] { "area", "qty" }, every.Where((_, i) => chosen.Columns[i].IsNumeric && chosen.Rows[0][i].IsNumeric));
            // Every other column is the usual one, moved.
            Assert.Equal(usual.Columns.Select(c => c.Header).OrderBy(h => h), chosen.Columns.Where((_, i) => i != 1).Select(c => c.Header).OrderBy(h => h));
            Assert.Equal(usual.Rows[0].Select(c => c.TextValue ?? c.NumericValue.ToString()).OrderBy(t => t),
                chosen.Rows[0].Where((_, i) => i != 1).Select(c => c.TextValue ?? c.NumericValue.ToString()).OrderBy(t => t));

            foreach (FilteredExportDocument doc in new[] { usual, chosen, Build(false, LiveReportExportService.RequiredColumns.ToArray()) })
            {
                Assert.Equal(usual.MetadataRows, doc.MetadataRows);
                Assert.Contains(doc.MetadataRows, kv => kv.Key == loc.Get(LocalizationKeys.ExportMetaTotalAreaM2) && kv.Value == "1.00");
            }
            AssertInvalid(() => Build(false, every));
            AssertInvalid(() => Build(true, every.Where(c => c != "performer").ToArray()));
        }

        [Fact]
        public async Task LoadAsync_Handles_ReportSnapshotItem_Without_Revision_Or_Optional_Fields()
        {
            const string rawJson = "{\"year_month\":\"2026-12\",\"reports\":[],\"live_items\":[{\"order_id\":7,\"order_code\":\"PW-7\",\"quantity\":1,\"area_mm2\":500000,\"done_at\":1796146200000}]}";
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, rawJson));
            (ApiClient api, TempDirScope tmp, TestLocalizationProvider loc) = CreateHarness(handler);
            using (tmp)
            using (api)
            {
                var svc = new LiveReportExportService(api, () => FixedNow);
                LiveReportSnapshot snap = (await svc.LoadAsync("2026-12", "manager"))!;
                Assert.Equal(7, snap.Items[0].OrderId);
                FilteredExportDocument doc = svc.BuildDocument(Request("xlsx", snap.LoadId, 7), "manager", loc, "Mgr");
                Assert.Single(doc.Rows);
                Assert.Equal("PW-7", doc.Rows[0][0].TextValue);
                Assert.All(new[] { 1, 7, 10 }, i => Assert.Equal("\u2014", doc.Rows[0][i].TextValue));
                Assert.Equal(loc.Get(LocalizationKeys.ZoneUnknown), doc.Rows[0][11].TextValue);
            }
        }

        [Fact]
        public void EvaluateReconciliation_Uses_Only_Highest_RevisionNo()
        {
            Assert.Equal(ReportReconciliationState.NotFinalized, LiveReportExportService.EvaluateReconciliation(null));
            Assert.Equal(ReportReconciliationState.NotFinalized, LiveReportExportService.EvaluateReconciliation(Array.Empty<MonthlyReportRecord>()));

            // Unsorted: older revision #1 has divergence, latest revision #2 does not -> Matched (approved Web decision).
            var matched = new[]
            {
                new MonthlyReportRecord { Id = 1, RevisionNo = 1, HasPostFinalizeChanges = true },
                new MonthlyReportRecord { Id = 2, RevisionNo = 2, HasPostFinalizeChanges = false },
            };
            Assert.Equal(ReportReconciliationState.Matched, LiveReportExportService.EvaluateReconciliation(matched));

            // Unsorted: highest revision #3 has divergence even when #1 and #2 do not -> HasDivergence.
            var diverged = new[]
            {
                new MonthlyReportRecord { Id = 1, RevisionNo = 1, HasPostFinalizeChanges = false },
                new MonthlyReportRecord { Id = 3, RevisionNo = 3, HasPostFinalizeChanges = true },
                new MonthlyReportRecord { Id = 2, RevisionNo = 2, HasPostFinalizeChanges = false },
            };
            Assert.Equal(ReportReconciliationState.HasDivergence, LiveReportExportService.EvaluateReconciliation(diverged));
        }

        [Fact]
        public async Task OfficeShellViewModel_Keeps_HasAnyPostFinalizeDivergence_Behavior_For_Wpf()
        {
            const string reportsJson = "{\"year_month\":\"2026-12\",\"live_total_orders\":0,\"live_total_area_mm2\":0,\"live_items\":[]," +
                                       "\"reports\":[{\"id\":2,\"revision_no\":2,\"has_post_finalize_changes\":false}," +
                                       "{\"id\":1,\"revision_no\":1,\"has_post_finalize_changes\":true}]}";
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, reportsJson));
            (ApiClient api, TempDirScope tmp, TestLocalizationProvider loc) = CreateHarness(handler);
            using (tmp)
            using (api)
            {
                var vm = new OfficeShellViewModel(api, new LocalConfigStore(tmp.Path), new StubSmbProbe(), loc);
                await vm.LoadMonthlyReportsAsync();
                Assert.True(vm.HasAnyPostFinalizeDivergence);
            }
        }

        [Fact]
        public void ChartStats_Trim_GroupCaseInsensitive_SumIntegerMm2_And_SortDescending()
        {
            Assert.Empty(LiveReportExportService.BuildOperatorAreaStats(Array.Empty<ReportSnapshotItem>()));
            Assert.Empty(LiveReportExportService.BuildPrinterAreaStats(Array.Empty<ReportSnapshotItem>()));

            var items = new[]
            {
                Item(1, areaMm2: 333_333, performer: "Tho 1", printer: "Taimes"),
                Item(2, areaMm2: 333_333, performer: "  tho 1  ", printer: "  taimes "),
                Item(3, areaMm2: 333_333, performer: "THO 1", printer: "Wit"),
                Item(4, areaMm2: 2_000_000, performer: "   ", printer: ""),
                Item(5, areaMm2: 500_000, performer: null!, printer: null!),
            };

            IReadOnlyList<ChartBucket> opStats = LiveReportExportService.BuildOperatorAreaStats(items);
            Assert.Equal(2, opStats.Count);
            Assert.Equal("-", opStats[0].Label);
            Assert.Equal(2, opStats[0].OrderCount);
            Assert.Equal(2.5, opStats[0].AreaM2, 6);
            Assert.Equal("Tho 1", opStats[1].Label);
            Assert.Equal(3, opStats[1].OrderCount);
            Assert.Equal(0.999999, opStats[1].AreaM2, 6);

            IReadOnlyList<ChartBucket> prStats = LiveReportExportService.BuildPrinterAreaStats(items);
            Assert.Equal(3, prStats.Count);
            Assert.Equal("-", prStats[0].Label);
            Assert.Equal(2.5, prStats[0].AreaM2, 6);
            Assert.Equal("Taimes", prStats[1].Label);
            Assert.Equal(2, prStats[1].OrderCount);
            Assert.Equal(0.666666, prStats[1].AreaM2, 6);
            Assert.Equal("Wit", prStats[2].Label);
            Assert.Equal(0.333333, prStats[2].AreaM2, 6);
        }

        [Fact]
        public async Task Export_WithoutBeforePublishHook_StillRevalidatesSnapshotBeforeWritingFile()
        {
            (ApiClient api, TempDirScope tmp, TestLocalizationProvider innerLoc) = CreateHarness(
                JsonHandler(View("2026-12", Item(1))));
            using (tmp)
            using (api)
            {
                var svc = new LiveReportExportService(api, () => FixedNow);
                LiveReportSnapshot snap = (await svc.LoadAsync("2026-12", "manager"))!;
                string outPath = Path.Combine(tmp.Path, "no-hook.csv");
                File.WriteAllText(outPath, "keep-me");

                var invalidatingLoc = new InvalidatingLocalizationProvider(innerLoc, svc.Invalidate);
                AssertStale(
                    () => svc.Export(Request("csv", snap.LoadId, 1), outPath, "manager", invalidatingLoc, "Mgr"),
                    outPath);
            }
        }

        private sealed class InvalidatingLocalizationProvider : ILocalizationProvider
        {
            private readonly ILocalizationProvider _inner;
            private readonly Action _onFirstGet;
            private bool _triggered;

            public InvalidatingLocalizationProvider(ILocalizationProvider inner, Action onFirstGet)
            {
                _inner = inner;
                _onFirstGet = onFirstGet;
            }

            public string Get(string key)
            {
                if (!_triggered)
                {
                    _triggered = true;
                    _onFirstGet();
                }
                return _inner.Get(key);
            }

            public string Format(string key, params object[] args) => _inner.Format(key, args);
        }

        private static LiveReportExportRequest Request(string format, string loadId, params long[] orderIds) => new()
        {
            Format = format,
            LoadId = loadId,
            Scope = "filtered",
            OrderIds = orderIds,
        };

        private static void AssertStale(Action action, string destinationPath, string expectedContent = "keep-me")
        {
            Assert.Equal("stale_view", Assert.Throws<OrderSnapshotException>(action).ErrorCode);
            Assert.Equal(expectedContent, File.ReadAllText(destinationPath));
        }

        private static void AssertInvalid(Action action)
        {
            Assert.Equal("invalid_export_request", Assert.Throws<OrderSnapshotException>(action).ErrorCode);
        }

        private static XDocument LoadXml(ZipArchive zip, string entryName)
        {
            using Stream stream = zip.GetEntry(entryName)!.Open();
            return XDocument.Load(stream);
        }

        private static string CellText(XElement row, int index)
            => row.Elements(NsMain + "c").ElementAt(index).Descendants(NsMain + "t").First().Value;
    }
}
