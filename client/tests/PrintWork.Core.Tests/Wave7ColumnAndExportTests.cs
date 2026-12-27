using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class Wave7ColumnAndExportTests
    {
        [Fact]
        public void OrderRowAndDetailProjectNetworkZoneForManagerOnly()
        {
            var loc = new TestLocalizationProvider();
            var item = new OrderListItemResponse
            {
                Id = 1,
                Code = "DH-001",
                Status = "pending",
                UpdatedAt = 1700000000000,
                LastNetworkZone = "office_lan",
            };
            var row = new OrderRowItem(item, loc, isAlertHighlighted: false);
            Assert.Equal("office_lan", row.LastNetworkZone);
            Assert.Equal(loc.Get(LocalizationKeys.ZoneOfficeLan), row.LastNetworkZoneLabel);

            var detailVm = new OrderDetailViewModel(loc);
            detailVm.LoadDetail(new OrderDetailResponse { Order = new OrderRecord { Id = 1, Code = "DH-001", Status = "pending", LastNetworkZone = "external_internet" } });
            detailVm.SetRole("coordinator");
            Assert.False(detailVm.ShowNetworkZone);

            detailVm.SetRole("manager");
            Assert.True(detailVm.ShowNetworkZone);
            Assert.Equal(loc.Get(LocalizationKeys.ZoneExternalInternet), detailVm.LastNetworkZoneLabel);
        }

        [Theory]
        [InlineData(null, "probe_unavailable", LocalizationKeys.NasNotPublished)]
        [InlineData(null, "in_dropzone", LocalizationKeys.NasNotPublished)]
        [InlineData(1700000000000L, "probe_unavailable", "Nas_probe_unavailable")]
        public void A_draft_is_never_released_on_DS918_and_a_released_order_keeps_its_state(long? publishedAt, string state, string key)
        {
            var loc = new TestLocalizationProvider();
            var nas = new DualNasStatus { Ds923 = "ready", Ds918 = state };
            var row = new OrderRowItem(new OrderListItemResponse { Id = 1, Code = "DH-001", Status = "pending", PublishedAt = publishedAt, NasStatus = nas }, loc, isAlertHighlighted: false);
            var detail = new OrderDetailViewModel(loc);
            detail.LoadDetail(new OrderDetailResponse { Order = new OrderRecord { Id = 1, Code = "DH-001", Status = "pending", PublishedAt = publishedAt }, NasStatus = nas });
            Assert.Equal(new[] { loc.Get(key), loc.Get(key) }, new[] { row.Ds918Text, detail.Ds918Text });
            Assert.EndsWith("DS918+: " + loc.Get(key), detail.NasStatusSummaryText);
        }

        [Theory]
        [InlineData(null, null, "Nas_awaiting_file")]
        [InlineData(null, "dropzone", "Nas_in_dropzone")]
        [InlineData(1700000000000L, null, "Nas_in_dropzone")]
        public void Only_a_draft_without_a_file_waits_for_one_on_DS923(long? publishedAt, string? source, string key)
        {
            var loc = new TestLocalizationProvider();
            var nas = new DualNasStatus { Ds923 = "in_dropzone", Ds918 = "in_dropzone" };
            var row = new OrderRowItem(new OrderListItemResponse { Id = 1, Code = "DH-001", Status = "pending", PublishedAt = publishedAt, PathSourceType = source, NasStatus = nas }, loc, isAlertHighlighted: false);
            var detail = new OrderDetailViewModel(loc);
            detail.LoadDetail(new OrderDetailResponse { Order = new OrderRecord { Id = 1, Code = "DH-001", Status = "pending", PublishedAt = publishedAt, PathSourceType = source }, NasStatus = nas });
            Assert.Equal(new[] { loc.Get(key), loc.Get(key) }, new[] { row.Ds923Text, detail.Ds923Text });
        }

        [Fact]
        public async Task LocalXlsxExportIncludesNetworkZoneOnlyForManager()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}"));
            using var api = new ApiClient(store, "0.7.0", handler);
            var loc = new TestLocalizationProvider();

            var vm = new OfficeShellViewModel(api, store, new LocalSmbProbe(store), loc);
            var sampleRow = new OrderRowItem(
                new OrderListItemResponse
                {
                    Id = 10,
                    Code = "DH-010",
                    Status = "pending",
                    UpdatedAt = 1700000000000,
                    LastNetworkZone = "workshop_lan",
                },
                loc,
                isAlertHighlighted: false);

            vm.SetActor(new ActorInfo { Username = "coord01", DisplayName = "Coordinator", RoleCode = "coordinator" });
            string coordPath = Path.Combine(tmp.Path, "coord.xlsx");
            vm.ExportFilteredOrdersToXlsx(coordPath, new[] { sampleRow });
            string coordSheet = ReadSheetXml(coordPath);
            Assert.DoesNotContain(loc.Get(LocalizationKeys.ColLastNetworkZone), coordSheet);
            Assert.DoesNotContain(loc.Get(LocalizationKeys.ZoneWorkshopLan), coordSheet);

            vm.SetActor(new ActorInfo { Username = "mgr01", DisplayName = "Manager", RoleCode = "manager" });
            string mgrPath = Path.Combine(tmp.Path, "mgr.xlsx");
            vm.ExportFilteredOrdersToXlsx(mgrPath, new[] { sampleRow });
            string mgrSheet = ReadSheetXml(mgrPath);
            Assert.Contains(loc.Get(LocalizationKeys.ColLastNetworkZone), mgrSheet);
            Assert.Contains(loc.Get(LocalizationKeys.ZoneWorkshopLan), mgrSheet);
            await Task.CompletedTask;
        }

        [Fact]
        public void UpdateColumnPreferencesUpgradesToSchemaV3AndPreservesV2Entries()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            UiPreferences initial = store.LoadUiPreferences();
            initial.ColumnLayoutSchemaVersion = 2;
            initial.ColumnLayouts["office.orders.Customer"] = new ColumnLayoutEntry { Width = 148, DisplayIndex = 3 };
            store.SaveUiPreferences(initial);

            UiPreferences loadedV2 = store.LoadUiPreferences();
            Assert.Null(loadedV2.ColumnLayouts["office.orders.Customer"].IsVisible);

            UiPreferences updated = store.UpdateColumnPreferences(prefs =>
            {
                prefs.ColumnLayouts["office.orders.Printer"] = new ColumnLayoutEntry { Width = 130, DisplayIndex = 4, IsVisible = false };
            });

            Assert.Equal(3, updated.ColumnLayoutSchemaVersion);
            Assert.Equal(148, updated.ColumnLayouts["office.orders.Customer"].Width);
            Assert.Null(updated.ColumnLayouts["office.orders.Customer"].IsVisible);
            Assert.False(updated.ColumnLayouts["office.orders.Printer"].IsVisible);
        }

        [Fact]
        public void OrderRecordDeserializesExpectedDeliveryAndRowItemPropagatesIt()
        {
            const string json = "{\"id\":7,\"code\":\"DH-007\",\"status\":\"pending\",\"expected_delivery_at\":1796146200}";
            OrderListItemResponse? dto = System.Text.Json.JsonSerializer.Deserialize<OrderListItemResponse>(json);
            Assert.NotNull(dto);
            Assert.Equal(1796146200L, dto!.ExpectedDeliveryAt);

            var row = new OrderRowItem(dto, new TestLocalizationProvider(), isAlertHighlighted: false);
            Assert.Equal(1796146200L, row.ExpectedDeliveryAt);
        }

        [Fact]
        public void LocalXlsxExportContainsExpectedDeliveryColumnAndUtcPlus7Value()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}"));
            using var api = new ApiClient(store, "0.7.0", handler);
            var loc = new TestLocalizationProvider();
            var vm = new OfficeShellViewModel(api, store, new LocalSmbProbe(store), loc);
            vm.SetActor(new ActorInfo { Username = "coord01", DisplayName = "Coordinator", RoleCode = "coordinator" });

            long epoch = new DateTimeOffset(2026, 12, 1, 17, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            OrderRowItem withDelivery = BuildRow(loc, 11, "DH-011", epoch);
            OrderRowItem withoutDelivery = BuildRow(loc, 12, "DH-012", null);

            string path = Path.Combine(tmp.Path, "delivery.xlsx");
            vm.ExportFilteredOrdersToXlsx(path, new[] { withDelivery, withoutDelivery });
            string sheet = ReadSheetXml(path);
            Assert.Contains(loc.Get(LocalizationKeys.ColExpectedDelivery), sheet);
            Assert.Contains("02/12/2026 12:30 AM", sheet);
        }

        [Fact]
        public void LocalXlsxExportUsesSelectedRowsWhenAnySelectedElseFilteredRows()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}"));
            using var api = new ApiClient(store, "0.7.0", handler);
            var loc = new TestLocalizationProvider();
            var vm = new OfficeShellViewModel(api, store, new LocalSmbProbe(store), loc);
            vm.SetActor(new ActorInfo { Username = "coord01", DisplayName = "Coordinator", RoleCode = "coordinator" });

            OrderRowItem a = BuildRow(loc, 21, "DH-AAA", null);
            OrderRowItem b = BuildRow(loc, 22, "DH-BBB", null);

            string selectedPath = Path.Combine(tmp.Path, "selected.xlsx");
            vm.ExportFilteredOrdersToXlsx(selectedPath, new[] { a, b }, new[] { b });
            string selectedSheet = ReadSheetXml(selectedPath);
            Assert.Contains("DH-BBB", selectedSheet);
            Assert.DoesNotContain("DH-AAA", selectedSheet);

            string filteredPath = Path.Combine(tmp.Path, "filtered.xlsx");
            vm.ExportFilteredOrdersToXlsx(filteredPath, new[] { a, b }, Array.Empty<OrderRowItem>());
            string filteredSheet = ReadSheetXml(filteredPath);
            Assert.Contains("DH-AAA", filteredSheet);
            Assert.Contains("DH-BBB", filteredSheet);
        }

        [Theory]
        [InlineData(LocalizationKeys.ColExpectedDelivery, "Th\u1eddi \u0111i\u1ec3m giao d\u1ef1 ki\u1ebfn")]
        [InlineData(LocalizationKeys.ColDoneAt, "Th\u1eddi \u0111i\u1ec3m ho\u00e0n th\u00e0nh")]
        public void OrderTimeColumnLabelsMatchTheApprovedNames(string key, string expected)
        {
            XDocument resx = XDocument.Load(Path.Combine(FindDesktopDir(), "Resources", "Strings.resx"));
            string? value = resx.Descendants("data")
                .Where(d => (string?)d.Attribute("name") == key)
                .Select(d => d.Element("value")?.Value)
                .FirstOrDefault();
            Assert.Equal(expected, value);
        }

        [Fact]
        public void CompletionTimeRemainsVisibleAfterReopenAndKeepsOriginalPrecisionUntilEdited()
        {
            var localMidnight = new DateTimeOffset(2026, 12, 2, 0, 30, 0, TimeSpan.FromHours(7));
            long originalMs = localMidnight.ToUnixTimeMilliseconds() + 42_123;
            var order = new OrderRecord { Id = 11, Status = "done", DoneAt = originalMs };
            var detail = new OrderDetailResponse { Order = order };
            var vm = new OrderDetailViewModel(new TestLocalizationProvider());
            vm.SetRole("coordinator");
            vm.LoadDetail(detail);
            Assert.True(vm.ShowCompletionTime);
            Assert.True(vm.CanEditCompletionTime);
            Assert.True(vm.RequiresCompletionEditReason);
            Assert.Equal("02/12/2026 12:30 AM", vm.CompletionTimeText);
            Assert.Equal(localMidnight.ToUnixTimeSeconds(), vm.CompletionEditSeconds);
            Assert.False(vm.HasCompletionEdit);
            Assert.Equal(originalMs, vm.CurrentDetail?.Order.DoneAt);
            vm.CompletionEditSeconds += 60;
            Assert.True(vm.HasCompletionEdit);

            vm.SetRole("manager");
            Assert.False(vm.RequiresCompletionEditReason);
            vm.SetRole("operator");
            Assert.False(vm.CanEditCompletionTime);
            vm.SetRole("coordinator");
            order.Status = "pending";
            vm.LoadDetail(detail);
            Assert.True(vm.ShowCompletionTime);
            Assert.False(vm.CanEditCompletionTime);

            order.Status = "done";
            order.DoneAt = null;
            vm.LoadDetail(detail);
            Assert.True(vm.ShowCompletionTime);
            Assert.Equal("-", vm.CompletionTimeText);
            Assert.Null(vm.CompletionEditSeconds);
            Assert.False(vm.HasCompletionEdit);
        }

        [Fact]
        public void ColumnFilterPopupUsesClaudePopoverStyling()
        {
            string xaml = File.ReadAllText(Path.Combine(FindDesktopDir(), "Controls", "ColumnFilterPopup.xaml"));
            string styles = File.ReadAllText(Path.Combine(FindDesktopDir(), "Themes", "BaseStyles.xaml"));
            Assert.Contains("Width=\"282\"", xaml);
            Assert.Contains("Style=\"{StaticResource TablePopoverFrameStyle}\"", xaml);
            int frameStart = styles.IndexOf("x:Key=\"TablePopoverFrameStyle\"", StringComparison.Ordinal);
            Assert.True(frameStart >= 0);
            int frameEnd = styles.IndexOf("</Style>", frameStart, StringComparison.Ordinal);
            Assert.True(frameEnd > frameStart);
            string frame = styles.Substring(frameStart, frameEnd - frameStart);
            Assert.Contains("Property=\"CornerRadius\" Value=\"14\"", frame);
            Assert.Contains("ElevatedSurfaceBrush", frame);
            Assert.Contains("BorderSubtleBrush", frame);
        }

        [Fact]
        public void TableFilterControllerAnchorsPopupToClickedTriggerAndClosesOnOutsideClick()
        {
            string cs = File.ReadAllText(Path.Combine(FindDesktopDir(), "Controls", "TableFilterController.cs"));
            Assert.Contains("PlacementTarget = e.Anchor", cs);
            Assert.Contains("PlacementMode.Bottom", cs);
            Assert.Contains("StaysOpen = false", cs);
        }

        [Fact]
        public void ExplorerSelectionBehaviorContract()
        {
            string controls = Path.Combine(FindDesktopDir(), "Controls");
            string cs = File.ReadAllText(Path.Combine(controls, "ExplorerSelectionBehavior.cs"));
            Assert.Contains("RegisterAttached", cs);
            Assert.Contains("DataGridSelectionMode.Extended", cs);
            Assert.Contains("DataGridSelectionUnit.FullRow", cs);
            Assert.Contains("list.SelectionMode = SelectionMode.Extended", cs);
            Assert.Contains("selector.Loaded += OnSelectorLoaded", cs);
            Assert.Contains("selector.Loaded -= OnSelectorLoaded", cs);
            Assert.Contains("PreviewKeyDown", cs);
            Assert.Contains("Key.Escape", cs);
            Assert.Contains("UnselectAll()", cs);
            Assert.Contains("PreviewMouseLeftButtonDown", cs);
            Assert.Contains("PreviewMouseRightButtonDown", cs);
            Assert.Contains("DataGridRow", cs);
            Assert.Contains("DataGridColumnHeader", cs);
            Assert.Contains("ListBoxItem", cs);
            Assert.Contains("GridViewColumnHeader", cs);
            Assert.Contains("ScrollBar", cs);
            Assert.Contains("Thumb", cs);
            Assert.Contains("ButtonBase", cs);

            Assert.False(File.Exists(Path.Combine(controls, "MarqueeSelectionAdorner.cs")));
            Assert.False(File.Exists(Path.Combine(controls, "IPlaceholderRow.cs")));

            string baseStyles = File.ReadAllText(Path.Combine(FindDesktopDir(), "Themes", "BaseStyles.xaml"));
            Assert.Contains("ExplorerSelectionBehavior.IsEnabled", baseStyles);

            string dropzoneView = File.ReadAllText(Path.Combine(controls, "DropzoneExplorerView.xaml"));
            string dropzoneCode = File.ReadAllText(Path.Combine(controls, "DropzoneExplorerView.xaml.cs"));
            Assert.Contains("ExplorerSelectionBehavior.IsEnabled=\"True\"", dropzoneView);
            Assert.Contains("Key.Delete", dropzoneCode);
            Assert.Contains("await ExecuteRemoveFromSelectionAsync()", dropzoneCode);
        }

        [Fact]
        public void QuickAddRowPresenterStaysOutsideDataGridItemsSource()
        {
            string cs = File.ReadAllText(Path.Combine(FindDesktopDir(), "Controls", "QuickAddRowPresenter.cs"));
            Assert.Contains("class QuickAddRowPresenter : Panel", cs);
            Assert.DoesNotContain("ItemsSource =", cs);
            Assert.DoesNotContain("SelectedItems.Add", cs);
        }

        [Fact]
        public async Task AdminCatalogDelete409EscalationUpdatesTokenAndAction()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            string printerDeleteAction = "archived";
            string printerToken = "tok-v1";
            int deleteCalls = 0;

            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (req.Method == HttpMethod.Delete && path == "/api/catalogs/printers/1")
                {
                    deleteCalls++;
                    if (deleteCalls == 1)
                    {
                        printerDeleteAction = "hard_deleted";
                        printerToken = "tok-v2";
                        return StubHttpHandler.JsonResponse(HttpStatusCode.Conflict, "{\"error_code\":\"catalog_conflict\"}");
                    }
                    Assert.Contains("expected_token=tok-v2", req.RequestUri.Query);
                    Assert.Contains("expected_action=hard_deleted", req.RequestUri.Query);
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"action\":\"hard_deleted\"}");
                }
                if (path == "/api/catalogs/printers")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        $"{{\"items\":[{{\"id\":1,\"code\":\"P1\",\"name\":\"Printer 1\",\"max_width_mm\":1600,\"active\":false,\"delete_action\":\"{printerDeleteAction}\",\"read_token\":\"{printerToken}\"}}]}}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "0.8.0", handler);
            var catalogStore = new CatalogStore();
            await catalogStore.RefreshAsync(api);
            var loc = new TestLocalizationProvider();
            var vm = new AdminCatalogViewModel(api, loc, catalogStore);
            vm.SetRole("manager");

            PrinterRecord initial = Assert.Single(vm.Printers);
            Assert.False(await vm.DeleteCatalogItemAsync("printers", initial.Id, initial.ReadToken, initial.DeleteAction));
            PrinterRecord? escalated = vm.TryGetEscalatedPrinterDelete(initial);
            Assert.NotNull(escalated);
            Assert.Equal("hard_deleted", escalated!.DeleteAction);
            Assert.Equal("tok-v2", escalated.ReadToken);

            Assert.True(await vm.DeleteCatalogItemAsync("printers", escalated.Id, escalated.ReadToken, escalated.DeleteAction));
            Assert.Equal(2, deleteCalls);
        }

        [Fact]
        public void SessionsFilterEngineSupportsCreatedAtLabelAndNetworkZones()
        {
            using var tmp = new TempDirScope();
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}"));
            using var api = new ApiClient(new LocalConfigStore(tmp.Path), "0.8.0", handler);
            var loc = new TestLocalizationProvider();
            var vm = new AdminCatalogViewModel(api, loc);

            PrintWork.Core.Filtering.ColumnFilterDescriptor<SessionDisplayItem> createdDesc =
                vm.SessionsFilterEngine.Descriptors.Single(d => d.ColumnKey == "CreatedAt");
            Assert.Equal(LocalizationKeys.AdminSessionCreatedAt, createdDesc.HeaderKey);
            Assert.Contains(vm.SessionsFilterEngine.Descriptors, d => d.ColumnKey == "CreatedNetworkZone");
            Assert.Contains(vm.SessionsFilterEngine.Descriptors, d => d.ColumnKey == "LastNetworkZone");

            long createdMs = new DateTimeOffset(2026, 12, 2, 1, 5, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
            var s1 = new SessionDisplayItem(new SessionRecord
            {
                Id = 1, Username = "u1", CreatedAt = createdMs, ExpiresAt = createdMs + 3_600_000,
                CreatedNetworkZone = "office_lan", LastNetworkZone = "external_internet",
            }, loc, nowEpochMs: createdMs);
            var s2 = new SessionDisplayItem(new SessionRecord
            {
                Id = 2, Username = "u2", CreatedAt = createdMs, ExpiresAt = createdMs + 3_600_000,
                CreatedNetworkZone = "workshop_lan", LastNetworkZone = "workshop_lan",
            }, loc, nowEpochMs: createdMs);

            IReadOnlyList<PrintWork.Core.Filtering.DistinctFilterValue> distinctCreated =
                vm.SessionsFilterEngine.GetDistinctValuesForColumn(new[] { s1, s2 }, "CreatedAt");
            Assert.Equal("02/12/2026 08:05 AM", Assert.Single(distinctCreated).DisplayLabel);

            IReadOnlyList<PrintWork.Core.Filtering.DistinctFilterValue> distinctZone =
                vm.SessionsFilterEngine.GetDistinctValuesForColumn(new[] { s1, s2 }, "LastNetworkZone");
            vm.SessionsFilterEngine.SetColumnFilter(new PrintWork.Core.Filtering.ColumnFilterCriterion
            {
                ColumnKey = "LastNetworkZone",
                HasChecklistFilter = true,
                SelectedChecklistValues = new HashSet<string>(StringComparer.Ordinal)
                {
                    distinctZone.Single(v => v.DisplayLabel == loc.Get(LocalizationKeys.ZoneExternalInternet)).NormalizedKey,
                },
            });
            Assert.True(vm.SessionsFilterEngine.Matches(s1));
            Assert.False(vm.SessionsFilterEngine.Matches(s2));

            vm.Sessions.Add(s1);
            vm.Sessions.Add(s2);
            vm.SetStagedSessions(new[] { 1L, 2L });
            Assert.Equal(2, vm.StagedSessionCount);
            Assert.True(s1.IsStaged && s2.IsStaged);
        }

        private static OrderListItemResponse WebSource(long id, long? areaMm2, string status = "pending", long? publishedAt = 1, string ds918 = "ready")
            => new()
            {
                Id = id,
                Code = $"PW-{id}",
                Status = status,
                PublishedAt = publishedAt,
                FileVersion = publishedAt is null ? 0 : 2,
                AreaMm2 = areaMm2,
                Quantity = 3,
                WidthMm = 1000,
                HeightMm = 2000,
                ReceivedDate = "2026-12-14",
                ExpectedDeliveryAt = 1797390000,
                SeenAt = 1797213600000,
                LastNetworkZone = "office_lan",
                AssigneeUsername = "ha.lt",
                AssigneeDisplayName = "Ha",
                PostProcessIds = new List<long> { 7, 8 },
                NasStatus = new DualNasStatus { Ds923 = "ready", Ds918 = ds918 },
            };

        [Fact]
        public void WebOrderProjectorMatchesWpfRowTextAndHidesZoneOutsideManager()
        {
            var loc = new TestLocalizationProvider();
            OrderListItemResponse src = WebSource(1, 4_800_000);
            var names = new Dictionary<long, string> { [7] = "Lam" };
            var wpf = new OrderRowItem(src, loc, isAlertHighlighted: false, postProcessNames: names);

            WebOrderRow row = new WebOrderProjector(includeZone: false, names).Project(src);
            Assert.Equal(wpf.AreaM2Text, row.Area);
            Assert.Equal(4_800_000, row.AreaSort);
            Assert.Equal(wpf.ReceivedDateText, row.Received);
            Assert.Equal("2026-12-14", row.ReceivedSort);
            Assert.Equal(wpf.ExpectedDeliveryText, row.Due);
            Assert.Equal(wpf.SeenAtText, row.SeenAt);
            Assert.Equal(wpf.DimensionsText, row.Dims);
            Assert.Equal(wpf.AllPostProcessChips, row.Finishes);
            Assert.Equal("V2", row.Version);
            Assert.Equal("ready", row.Status);
            Assert.Null(row.Zone);
            Assert.DoesNotContain("\"zone\"", System.Text.Json.JsonSerializer.Serialize(row));
            Assert.Equal("office_lan", new WebOrderProjector(includeZone: true).Project(src).Zone);

            Assert.Equal("draft", WebOrderProjector.StatusGroup(WebSource(2, 1, publishedAt: null), "ready"));
            Assert.Equal("sync", WebOrderProjector.StatusGroup(WebSource(3, 1), "syncing"));
            Assert.Equal("done", WebOrderProjector.StatusGroup(WebSource(4, 1, status: "done"), "syncing"));
            Assert.Equal("cancelled", WebOrderProjector.StatusGroup(WebSource(5, 1, status: "cancelled"), "ready"));

            var project = new WebOrderProjector(includeZone: false);
            Assert.Equal(new[] { "in_dropzone", "in_dropzone", "probe_unavailable" }, new[]
            {
                WebSource(2, 1, publishedAt: null, ds918: "probe_unavailable"),
                WebSource(5, 1, status: "cancelled", publishedAt: null, ds918: "probe_unavailable"),
                WebSource(3, 1, ds918: "probe_unavailable"),
            }.Select(o => project.Project(o).Ds918));
        }

        [Fact]
        public void SnapshotExportKeepsTableOrderSumsIntegerAreaAndRejectsStaleOrForeignRows()
        {
            var loc = new TestLocalizationProvider();
            var snapshot = new OrderSnapshot(OrderSnapshotScope.All, 7,
                new List<OrderListItemResponse> { WebSource(1, 1_000_001), WebSource(2, 1_000_001), WebSource(3, null) },
                truncated: false, unsynced: false);
            var projector = new WebOrderProjector(includeZone: false);
            var columns = new[] { "code", "area", "status", "customer" };

            FilteredExportDocument doc = ClientXlsxExporter.BuildOrderSnapshotDocument(
                snapshot, new long[] { 3, 1, 2 }, columns, projector, loc, "Ha", DateTimeOffset.FromUnixTimeSeconds(0));
            Assert.Equal(new[] { "PW-3", "PW-1", "PW-2" }, doc.Rows.Select(r => r[0].TextValue).ToArray());
            Assert.Equal(1.000001m, doc.Rows[1][1].NumericValue);
            Assert.Null(doc.Rows[0][1].NumericValue);
            Assert.Equal("loc:" + LocalizationKeys.KanbanReady, doc.Rows[0][2].TextValue);
            Assert.Contains(doc.MetadataRows, kv => kv.Key == "loc:" + LocalizationKeys.ExportMetaTotalAreaM2 && kv.Value == "2.00");
            Assert.Contains(doc.MetadataRows, kv => kv.Key == "loc:" + LocalizationKeys.ExportMetaRowScope && kv.Value == "3 / 3");

            Assert.Equal("invalid_export_request", Assert.Throws<OrderSnapshotException>(() => ClientXlsxExporter.BuildOrderSnapshotDocument(
                snapshot, new long[] { 1, 99 }, columns, projector, loc, "Ha", DateTimeOffset.FromUnixTimeSeconds(0))).ErrorCode);
            Assert.Equal("invalid_export_request", Assert.Throws<OrderSnapshotException>(() => ClientXlsxExporter.BuildOrderSnapshotDocument(
                snapshot, new long[] { 1, 1 }, columns, projector, loc, "Ha", DateTimeOffset.FromUnixTimeSeconds(0))).ErrorCode);
            Assert.Equal("invalid_export_request", Assert.Throws<OrderSnapshotException>(() => ClientXlsxExporter.BuildOrderSnapshotDocument(
                snapshot, new long[] { 1 }, new[] { "code", "customer", "status", "zone" }, projector, loc, "Ha", DateTimeOffset.FromUnixTimeSeconds(0))).ErrorCode);

            var truncated = new OrderSnapshot(OrderSnapshotScope.All, 8, snapshot.Items, truncated: true, unsynced: false);
            Assert.Equal("stale_view", Assert.Throws<OrderSnapshotException>(() => ClientXlsxExporter.BuildOrderSnapshotDocument(
                truncated, new long[] { 1 }, columns, projector, loc, "Ha", DateTimeOffset.FromUnixTimeSeconds(0))).ErrorCode);
        }

        [Fact]
        public void SnapshotExportUsesTheTextsHeadersAndDisplayUnitsOfTheWebTable()
        {
            var loc = new TestLocalizationProvider();
            OrderListItemResponse sync = WebSource(1, 2_500_000);
            (sync.WidthMm, sync.HeightMm, sync.DimUnit) = (2500, 1000, "m");
            sync.NasStatus.Ds918 = "syncing";
            OrderListItemResponse draft = WebSource(2, null, publishedAt: null);
            var snapshot = new OrderSnapshot(OrderSnapshotScope.All, 7, new List<OrderListItemResponse> { sync, draft }, truncated: false, unsynced: false);
            FilteredExportDocument Build(params string[] columns) => ClientXlsxExporter.BuildOrderSnapshotDocument(
                snapshot, new long[] { 1, 2 }, columns, new WebOrderProjector(includeZone: true), loc, "Ha", DateTimeOffset.FromUnixTimeSeconds(0), "cm", "cm2");

            FilteredExportDocument doc = Build("status", "version", "area", "dims", "code", "customer");
            Assert.Equal(new[] { "loc:Status_pending_sync", "v2", null, "250\u00d7100 cm" }, doc.Rows[0].Take(4).Select(c => c.TextValue));
            Assert.Equal(25_000m, doc.Rows[0][2].NumericValue);
            Assert.Equal(new[] { "loc:Status_draft", "\u2014" }, doc.Rows[1].Take(2).Select(c => c.TextValue));
            Assert.Equal("loc:Office_AreaColUnit:loc:Kpi_TotalAreaShort|cm\u00b2", doc.Columns[2].Header);

            // Same header keys as the table itself.
            string js = File.ReadAllText(Path.Combine(FindDesktopDir(), "WebUI", "js", "views", "orders-view.js"));
            IReadOnlyList<FilteredExportColumn> all = Build(WebOrderProjector.ColumnKeys.ToArray()).Columns;
            foreach (string key in WebOrderProjector.ColumnKeys.Where(k => k != "area"))
            {
                string label = System.Text.RegularExpressions.Regex.Match(js, "\\[\"" + key + "\", \"([A-Za-z0-9_]+)\"").Groups[1].Value;
                Assert.Equal("loc:" + label, all[WebOrderProjector.ColumnKeys.ToList().IndexOf(key)].Header);
            }
        }

        [Fact]
        public void TheExportDialogTheCoreAndTheServerNameTheSameColumns()
        {
            // The quoted words of the part of a source file that starts at from.
            static string[] Words(string source, string from, string to)
            {
                int start = source.IndexOf(from, StringComparison.Ordinal);
                Assert.True(start >= 0, from);
                start += from.Length;
                return Regex.Matches(source.Substring(start, source.IndexOf(to, start, StringComparison.Ordinal) - start), "[\"']([A-Za-z0-9_]+)[\"']")
                    .Cast<Match>().Select(m => m.Groups[1].Value).ToArray();
            }
            string views = Path.Combine(FindDesktopDir(), "WebUI", "js", "views");
            string dialog = File.ReadAllText(Path.Combine(views, "export-templates.js"));
            string server = File.ReadAllText(Path.Combine(FindDesktopDir(), "..", "..", "..", "server", "src", "reports.rs"));
            string required = dialog.Substring(dialog.IndexOf("REQUIRED_COLUMNS = ", StringComparison.Ordinal));
            string ready = dialog.Substring(dialog.IndexOf("TEMPLATES = ", StringComparison.Ordinal));

            Assert.Equal(ClientXlsxExporter.RequiredOrderColumns, Words(required, "orders: [", "]"));
            Assert.Equal(LiveReportExportService.RequiredColumns, Words(required, "reports: [", "]"));
            Assert.Equal(LiveReportExportService.RequiredColumns, Words(server, "const REQUIRED: [&str; 5] = [", "]"));

            string[] live = Words(dialog, "live: [", "]");
            string[] closed = Words(dialog, "snap: [", "]");
            LiveReportExportService.BuildDocument(Array.Empty<ReportSnapshotItem>(), 0, "2026-12", includeZone: true, new TestLocalizationProvider(), "Ha",
                DateTimeOffset.FromUnixTimeSeconds(0), columns: live); // throws on a key Core does not know
            // The zone stands there as a constant: clients may not ask for it.
            Assert.Equal(Regex.Matches(server, "\\bcolumn\\(\\s*\"(\\w+)\"").Cast<Match>()
                .Select(m => m.Groups[1].Value).Distinct().OrderBy(k => k), closed.OrderBy(k => k));

            string table = File.ReadAllText(Path.Combine(views, "orders-view.js"));
            table = table.Substring(table.IndexOf("const COLS = [", StringComparison.Ordinal));
            Assert.Equal(WebOrderProjector.ColumnKeys, Regex.Matches(table.Substring(0, table.IndexOf("];", StringComparison.Ordinal)), "\\[\"(\\w+)\"")
                .Cast<Match>().Select(m => m.Groups[1].Value));

            // The keys the ready-made templates name.
            int reports = ready.IndexOf("reports: [", StringComparison.Ordinal);
            string[] Named(string part) => part.Split(new[] { "sort: asc(" }, StringSplitOptions.None).Skip(1)
                .SelectMany(t => Words("(" + t, "(", ")").Concat(Words(t, "columns: [", "]"))).ToArray();
            Assert.Empty(Named(ready.Substring(0, reports)).Except(WebOrderProjector.ColumnKeys));
            Assert.Empty(Named(ready.Substring(reports)).Except(live.Intersect(closed)));
            Assert.Equal(7, ready.Split(new[] { "sort: asc(" }, StringSplitOptions.None).Length - 1);
        }

        private static OrderRowItem BuildRow(TestLocalizationProvider loc, long id, string code, long? expectedDeliveryAt)
        {
            return new OrderRowItem(
                new OrderListItemResponse
                {
                    Id = id,
                    Code = code,
                    Status = "pending",
                    UpdatedAt = 1700000000000,
                    ExpectedDeliveryAt = expectedDeliveryAt,
                },
                loc,
                isAlertHighlighted: false);
        }

        private static string FindDesktopDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                string direct = Path.Combine(dir.FullName, "src", "PrintWork.Desktop");
                if (Directory.Exists(direct))
                {
                    return direct;
                }
                string nested = Path.Combine(dir.FullName, "client", "src", "PrintWork.Desktop");
                if (Directory.Exists(nested))
                {
                    return nested;
                }
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate PrintWork.Desktop directory.");
        }

        private static string ReadSheetXml(string xlsxPath)
        {
            using ZipArchive zip = ZipFile.OpenRead(xlsxPath);
            ZipArchiveEntry entry = zip.Entries.First(e => e.FullName.EndsWith("sheet1.xml", StringComparison.OrdinalIgnoreCase));
            using var reader = new StreamReader(entry.Open());
            return reader.ReadToEnd();
        }
    }
}
