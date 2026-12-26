using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    internal sealed class StubSmbProbe : ILocalSmbProbe
    {
        public LocalSmbCheckResult NextResult { get; set; } = LocalSmbCheckResult.Exists;
        public string? LastOpenedRelPath { get; private set; }
        public int ProbeCallCount { get; private set; }

        public Task<LocalSmbCheckResult> CheckFileExistsAsync(string? relPath, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            ProbeCallCount++;
            return Task.FromResult(NextResult);
        }

        public bool OpenInExplorer(string? relPath)
        {
            LastOpenedRelPath = relPath;
            return true;
        }

        public Task<bool> OpenInExplorerAsync(string? relPath, CancellationToken ct = default)
        {
            LastOpenedRelPath = relPath;
            return Task.FromResult(true);
        }

        public string? BuildUncPath(string? relPath) => relPath;
    }

    public sealed class OrderViewModelTests
    {
        [Fact]
        public async Task Published_Order_Patch_Omits_PrinterId_And_MainGrid_Remains_Visible()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var smb = new StubSmbProbe();

            const string publishedDetailJson = @"{
              ""order"": {
                ""id"": 10,
                ""code"": ""PW-2026-000010"",
                ""customer_name"": ""Acme"",
                ""assignee_username"": ""coord1"",
                ""assignee_display_name"": ""Coord One"",
                ""performer_username"": ""in01"",
                ""performer_display_name"": ""Op One"",
                ""received_date"": ""2026-11-22"",
                ""printer_id"": 1,
                ""printer_code"": ""TAIMES"",
                ""printer_name"": ""Taimes"",
                ""material_id"": 1,
                ""material_name"": ""Hiflex"",
                ""width_mm"": 1000,
                ""height_mm"": 2000,
                ""quantity"": 2,
                ""area_mm2"": 4000000,
                ""dim_unit"": ""mm"",
                ""area_unit"": ""m2"",
                ""path_source_type"": ""dropzone"",
                ""file_rel_path"": ""2026-11-22/PW-2026-000010_v1_banner.tif"",
                ""file_version"": 1,
                ""published_at"": 1700000000000,
                ""file_published_at"": 1700000000000,
                ""status"": ""pending"",
                ""revision"": 2,
                ""created_at"": 1700000000000,
                ""updated_at"": 1700000000000
              },
              ""post_process_ids"": [],
              ""file_versions"": [],
              ""events"": [],
              ""nas_status"": { ""ds923"": ""ready"", ""ds918"": ""ready"", ""ds918_checked_at"": 1700000000000 }
            }";

            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/orders/10" && req.Method.Method == "PATCH")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, publishedDetailJson);
                }
                if (path == "/api/orders")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[],\"next_cursor\":null}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            var vm = new OfficeShellViewModel(api, store, smb, loc);
            vm.SetActor(new ActorInfo { Username = "coord1", DisplayName = "Coord", RoleCode = "coordinator" });
            vm.Detail.LoadDetail(System.Text.Json.JsonSerializer.Deserialize<OrderDetailResponse>(publishedDetailJson, ApiClient.JsonOptions)!);
            vm.Detail.UpdateCatalogs(
                new[] { new PrinterRecord { Id = 1, Active = true, MaxWidthMm = 1600 } },
                new[]
                {
                    new SimpleCatalogRecord { Id = 1, Active = true },
                    new SimpleCatalogRecord { Id = 2, Active = true },
                    new SimpleCatalogRecord { Id = 3, Active = true },
                },
                Array.Empty<SimpleCatalogRecord>(),
                new Dictionary<long, List<long>> { [1] = new List<long> { 3 } });

            Assert.False(vm.Detail.IsPrinterEditable);
            Assert.True(vm.Detail.RequiresReasonForPatch);

            vm.Detail.WidthInput = "1700";
            Assert.Null(vm.Detail.BuildPatchRequest("data_entry_correction", "Updated width", out string? dimensionError));
            Assert.Equal(loc.Get(LocalizationKeys.InspectorDimensionsExceedPrinter), dimensionError);
            vm.Detail.WidthInput = "1000";
            vm.Detail.SelectedMaterialId = 2;
            Assert.Null(vm.Detail.BuildPatchRequest("data_entry_correction", "Updated material", out string? pairError));
            Assert.Equal(loc.Get(LocalizationKeys.ErrorKey("material_incompatible")), pairError);
            vm.Detail.SelectedMaterialId = 3;
            Assert.NotNull(vm.Detail.BuildPatchRequest("data_entry_correction", "Updated material", out string? compatibleError));
            Assert.Null(compatibleError);
            vm.Detail.SelectedMaterialId = 1;
            vm.Detail.QuantityInput = "3";

            bool ok = await vm.SaveSelectedOrderPatchAsync("data_entry_correction", "Updated qty");
            Assert.True(ok);

            RecordedRequest? patchReq = handler.Requests.Find(r => r.Method.Method == "PATCH");
            Assert.NotNull(patchReq);
            Assert.DoesNotContain("\"printer_id\"", patchReq!.Body, StringComparison.Ordinal);
            Assert.Contains("\"quantity\":3", patchReq.Body, StringComparison.Ordinal);

            // Closing all side drawers never hides main orders table.
            vm.IsDropzoneOpen = false;
            vm.IsFiltersOpen = false;
            vm.IsDetailOpen = false;
            Assert.True(vm.IsMainGridVisible);

            UiPreferences savedPrefs = store.LoadUiPreferences();
            Assert.False(savedPrefs.DropzonePanelOpen);
            Assert.False(savedPrefs.FiltersPanelOpen);
            Assert.False(savedPrefs.DetailPanelOpen);
        }

        [Fact]
        public async Task Workshop_OneClick_Complete_Succeeds_Without_Reason_And_Highlights_Urgent_Alerts()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var smb = new StubSmbProbe();

            const string detailJson = @"{
              ""order"": {
                ""id"": 20,
                ""code"": ""PW-2026-000020"",
                ""customer_name"": ""ClientB"",
                ""assignee_username"": ""coord1"",
                ""assignee_display_name"": ""Coord"",
                ""performer_username"": ""in01"",
                ""performer_display_name"": ""Operator"",
                ""file_rel_path"": ""2026-11-22/PW-2026-000020_v2_poster.tif"",
                ""file_version"": 2,
                ""published_at"": 1700000000000,
                ""status"": ""pending"",
                ""revision"": 3,
                ""created_at"": 1700000000000,
                ""updated_at"": 1700000000000
              },
              ""post_process_ids"": [],
              ""file_versions"": [],
              ""events"": [],
              ""nas_status"": { ""ds923"": ""ready"", ""ds918"": ""ready"" }
            }";

            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/orders/20/complete" || path == "/api/orders/20")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, detailJson);
                }
                if (path == "/api/orders/20/seen")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"order_id\":20,\"file_version\":2,\"seen_at\":1700000001000,\"revision\":3,\"ignored_stale\":false,\"newly_marked\":true}");
                }
                if (path == "/api/orders")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[],\"next_cursor\":null}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            var vm = new WorkshopShellViewModel(api, store, smb, loc);
            vm.SetActor(new ActorInfo { Username = "in01", DisplayName = "Operator", RoleCode = "operator" });

            string? alertReceived = null;
            vm.UrgentAlertArrived += (_, msg) => alertReceived = msg;
            await vm.HandleServerEventAsync(new ServerEventMessage
            {
                Type = "order_urgent_alert",
                OrderId = 20,
                AlertKind = "file_replaced",
            });
            Assert.NotNull(alertReceived);
            Assert.Contains(20L, vm.UrgentAlertOrderIds);

            vm.Detail.LoadDetail(System.Text.Json.JsonSerializer.Deserialize<OrderDetailResponse>(detailJson, ApiClient.JsonOptions)!);
            bool completed = await vm.CompleteSelectedOrderOneClickAsync();
            Assert.True(completed);

            RecordedRequest? completeReq = handler.Requests.Find(r => r.PathAndQuery == "/api/orders/20/complete");
            Assert.NotNull(completeReq);
            Assert.DoesNotContain("\"reason_code\"", completeReq!.Body, StringComparison.Ordinal);

            vm.IsDetailOpen = false;
            Assert.True(vm.IsMainGridVisible);
        }

        [Fact]
        public async Task Admin_RetentionDays_Validates_Bounds_0_To_365()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();

            var sent = new List<string>();
            using var handler = new StubHttpHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/admin/settings")
                {
                    sent.Add(req.Content!.ReadAsStringAsync().Result);
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"file_retention_days\":30}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            var admin = new AdminCatalogViewModel(api, loc);
            admin.SetRole("manager");

            admin.FileRetentionDaysText = "999";
            await admin.SaveRetentionDaysAsync();
            Assert.Empty(handler.Requests);

            admin.FileRetentionDaysText = "30";
            await admin.SaveRetentionDaysAsync();
            Assert.Single(handler.Requests);
            Assert.Equal("PUT", handler.Requests[0].Method.Method);
            Assert.Equal("{\"file_retention_days\":30}", Assert.Single(sent));
        }

        [Fact]
        public async Task Office_SelectOrder_DoesNotProbeSmb_ProtectsDirtyEdits_And_DetailPreservesMaterialAndUnitConversion()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var smb = new StubSmbProbe();

            const string orderDetailJson = @"{
              ""order"": {
                ""id"": 42,
                ""code"": ""PW-2026-000042"",
                ""customer_name"": ""Delta Print"",
                ""assignee_username"": ""coord1"",
                ""assignee_display_name"": ""Coord One"",
                ""performer_username"": ""in01"",
                ""performer_display_name"": ""Op One"",
                ""printer_id"": 1,
                ""material_id"": 10,
                ""width_mm"": 2000,
                ""height_mm"": 3000,
                ""quantity"": 2,
                ""area_mm2"": 12000000,
                ""dim_unit"": ""mm"",
                ""area_unit"": ""m2"",
                ""path_source_type"": ""dropzone"",
                ""file_rel_path"": ""2026-11-22/PW-2026-000042_v1_banner.tif"",
                ""file_version"": 1,
                ""published_at"": 1700000000000,
                ""status"": ""pending"",
                ""revision"": 1,
                ""created_at"": 1700000000000,
                ""updated_at"": 1700000000000
              },
              ""post_process_ids"": [],
              ""file_versions"": [],
              ""events"": [],
              ""nas_status"": { ""ds923"": ""ready"", ""ds918"": ""ready"" }
            }";

            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/orders/42")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, orderDetailJson);
                }
                if (path == "/api/reports/monthly")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"year_month\":\"2026-11\",\"live_total_orders\":0,\"live_total_area_mm2\":0,\"reports\":[],\"live_items\":[]}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[],\"next_cursor\":null}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            var vm = new OfficeShellViewModel(api, store, smb, loc);
            vm.SetActor(new ActorInfo { Username = "coord1", DisplayName = "Coord", RoleCode = "coordinator" });
            vm.Detail.UpdateCatalogs(
                new[] { new PrinterRecord { Id = 1, Code = "P1", Name = "Taimes", MaxWidthMm = 3200, Active = true } },
                new[]
                {
                    new SimpleCatalogRecord { Id = 10, Name = "Hiflex", Active = true },
                    new SimpleCatalogRecord { Id = 11, Name = "Decal", Active = true },
                },
                Array.Empty<SimpleCatalogRecord>(),
                new System.Collections.Generic.Dictionary<long, System.Collections.Generic.List<long>>
                {
                    [1] = new() { 10 },
                });

            var rowItem = new OrderRowItem(
                System.Text.Json.JsonSerializer.Deserialize<OrderListItemResponse>(
                    "{\"id\":42,\"code\":\"PW-2026-000042\",\"customer_name\":\"Delta Print\",\"assignee_username\":\"coord1\",\"assignee_display_name\":\"Coord One\",\"printer_id\":1,\"material_id\":10,\"width_mm\":2000,\"height_mm\":3000,\"quantity\":2,\"dim_unit\":\"mm\",\"status\":\"pending\",\"revision\":1,\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}}",
                    ApiClient.JsonOptions)!,
                loc,
                false);

            await vm.SelectOrderAsync(rowItem);
            Assert.Equal(0, smb.ProbeCallCount);
            Assert.Equal(10L, vm.Detail.SelectedMaterialId);
            Assert.Single(vm.Detail.CompatibleMaterials);
            Assert.False(vm.Detail.IsDirty);

            vm.Detail.DimUnit = "m";
            Assert.Equal("2", vm.Detail.WidthInput);
            Assert.Equal("3", vm.Detail.HeightInput);
            Assert.True(vm.Detail.IsDirty);

            // Server change event should not clobber dirty unsaved edits.
            vm.Detail.CustomerName = "Edited Customer";
            await vm.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed", OrderId = 42 });
            Assert.Equal("Edited Customer", vm.Detail.CustomerName);

            // Empty month clears SelectedReport instead of keeping stale selection.
            vm.SelectedReport = new MonthlyReportDisplayItem(new MonthlyReportRecord { Id = 99, RevisionNo = 1 }, loc);
            await vm.LoadMonthlyReportsAsync();
            Assert.Null(vm.SelectedReport);
        }

        [Fact]
        public void LoadDetail_Preserves_SelectedMaterialId_When_TwoWay_Binding_Resets_On_Clear()
        {
            var loc = new TestLocalizationProvider();
            var detailVm = new OrderDetailViewModel(loc);
            detailVm.UpdateCatalogs(
                new[] { new PrinterRecord { Id = 1, Code = "P1", Name = "Taimes", MaxWidthMm = 3200, Active = true } },
                new[] { new SimpleCatalogRecord { Id = 10, Name = "Hiflex 3.2m", Active = true } },
                Array.Empty<SimpleCatalogRecord>(),
                new System.Collections.Generic.Dictionary<long, System.Collections.Generic.List<long>>
                {
                    [1] = new() { 10 },
                });

            // Simulate WPF TwoWay Selector resetting SelectedValue to null on CollectionChanged.Reset.
            detailVm.CompatibleMaterials.CollectionChanged += (_, _) =>
            {
                if (detailVm.CompatibleMaterials.Count == 0)
                {
                    detailVm.SelectedMaterialId = null;
                }
            };

            detailVm.LoadDetail(new OrderDetailResponse
            {
                Order = new OrderRecord
                {
                    Id = 101,
                    Code = "PW-2026-000101",
                    CustomerName = "Acme",
                    PrinterId = 1,
                    MaterialId = 10,
                    WidthMm = 1000,
                    HeightMm = 2000,
                    Quantity = 1,
                    DimUnit = "mm",
                    Status = "pending",
                    Revision = 1,
                },
            });

            Assert.Equal(10L, detailVm.SelectedMaterialId);
            Assert.False(detailVm.IsDirty);
        }

        [Fact]
        public async Task Office_Kpis_And_Monthly_Chart_Stats_Aggregate_ClientSide_Correctly()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var smb = new StubSmbProbe();

            const string ordersJson = "{\"items\":[" +
                "{\"id\":1,\"code\":\"PW-2026-000001\",\"status\":\"pending\",\"published_at\":1700000000000,\"seen_at\":null,\"area_mm2\":10000000,\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}}," +
                "{\"id\":2,\"code\":\"PW-2026-000002\",\"status\":\"done\",\"published_at\":1700000000000,\"seen_at\":1700000005000,\"area_mm2\":5500000,\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"syncing\"}}," +
                "{\"id\":3,\"code\":\"PW-2026-000003\",\"status\":\"pending\",\"published_at\":null,\"seen_at\":null,\"area_mm2\":2000000,\"nas_status\":{\"ds923\":\"in_dropzone\",\"ds918\":\"in_dropzone\"}}" +
                "],\"next_cursor\":null}";

            const string reportsJson = "{\"year_month\":\"2026-11\",\"live_total_orders\":3,\"live_total_area_mm2\":18000000,\"reports\":[],\"live_items\":[" +
                "{\"order_code\":\"PW-1\",\"customer_name\":\"A\",\"assignee_display_name\":\"C\",\"performer_display_name\":\"Tho 1\",\"printer_name\":\"Taimes\",\"material_name\":\"Hiflex\",\"width_mm\":1000,\"height_mm\":5000,\"quantity\":2,\"area_mm2\":10000000,\"done_at\":1700000000000}," +
                "{\"order_code\":\"PW-2\",\"customer_name\":\"B\",\"assignee_display_name\":\"C\",\"performer_display_name\":\"Tho 1\",\"printer_name\":\"Wit\",\"material_name\":\"Decal\",\"width_mm\":1000,\"height_mm\":3000,\"quantity\":1,\"area_mm2\":3000000,\"done_at\":1700000000000}," +
                "{\"order_code\":\"PW-3\",\"customer_name\":\"C\",\"assignee_display_name\":\"C\",\"performer_display_name\":\"Tho 2\",\"printer_name\":\"Taimes\",\"material_name\":\"Hiflex\",\"width_mm\":1000,\"height_mm\":5000,\"quantity\":1,\"area_mm2\":5000000,\"done_at\":1700000000000}" +
                "]}";

            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/orders")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, ordersJson);
                }
                if (path == "/api/reports/monthly")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, reportsJson);
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            var vm = new OfficeShellViewModel(api, store, smb, loc);
            vm.SetActor(new ActorInfo { Username = "mgr", DisplayName = "Mgr", RoleCode = "manager" });

            await vm.LoadOrdersAsync(resetCursor: true);
            Assert.Equal(3, vm.KpiTotalOrders);
            Assert.Equal(2, vm.KpiPendingOrders);
            Assert.Equal(1, vm.KpiAlertOrders);
            Assert.Equal(1, vm.KpiDoneOrders);
            Assert.Equal("17.50", vm.KpiTotalAreaM2Text);
            Assert.Equal("pending", vm.Orders[0].StatusTone);
            Assert.Equal("done", vm.Orders[1].StatusTone);
            Assert.Equal("draft", vm.Orders[2].StatusTone);

            await vm.LoadMonthlyReportsAsync();
            Assert.True(vm.HasLiveReportItems);
            System.Collections.Generic.IReadOnlyList<ChartBucket> opStats = vm.BuildOperatorAreaStats();
            Assert.Equal(2, opStats.Count);
            Assert.Equal("Tho 1", opStats[0].Label);
            Assert.Equal(13.0, opStats[0].AreaM2, 2);
            Assert.Equal("Tho 2", opStats[1].Label);
            Assert.Equal(5.0, opStats[1].AreaM2, 2);

            System.Collections.Generic.IReadOnlyList<ChartBucket> prStats = vm.BuildPrinterAreaStats();
            Assert.Equal(2, prStats.Count);
            Assert.Equal("Taimes", prStats[0].Label);
            Assert.Equal(15.0, prStats[0].AreaM2, 2);
            Assert.Equal("Wit", prStats[1].Label);
            Assert.Equal(3.0, prStats[1].AreaM2, 2);
        }

        [Fact]
        public async Task Workshop_Kpis_And_Dropzone_Tones_Compute_Correctly()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var smb = new StubSmbProbe();

            const string ordersJson = "{\"items\":[" +
                "{\"id\":10,\"code\":\"PW-10\",\"status\":\"pending\",\"published_at\":1700000000000,\"seen_at\":null,\"area_mm2\":8000000,\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}}," +
                "{\"id\":11,\"code\":\"PW-11\",\"status\":\"done\",\"published_at\":1700000000000,\"seen_at\":1700000001000,\"area_mm2\":4500000,\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"syncing\"}}" +
                "],\"next_cursor\":null}";

            using var handler = new StubHttpHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/orders")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, ordersJson);
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            var ws = new WorkshopShellViewModel(api, store, smb, loc);
            ws.SetActor(new ActorInfo { Username = "tho01", DisplayName = "Tho 01", RoleCode = "operator" });
            await ws.RefreshQueueAsync();

            Assert.Equal(1, ws.KpiPendingOrders);
            Assert.Equal(1, ws.KpiUrgentAlertOrders);
            Assert.Equal(1, ws.KpiDoneOrders);
            Assert.Equal("12.50", ws.KpiTotalAreaM2Text);

            var dzReady = new DropzoneRowItem(new DropzoneFileItem { RelPath = "Taimes/banner.tif", State = "ready" }, loc);
            Assert.Equal("banner.tif", dzReady.FileNameOnly);
            Assert.Equal("Taimes", dzReady.FolderPrefix);
            Assert.Equal("done", dzReady.StateTone);
        }

        [Fact]
        public async Task Office_Default_UiPreferences_Collapse_Dropzone_And_Filters_And_Track_Badges()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var smb = new StubSmbProbe();

            UiPreferences defaults = store.LoadUiPreferences();
            Assert.False(defaults.DropzonePanelOpen);
            Assert.False(defaults.FiltersPanelOpen);
            Assert.True(defaults.DetailPanelOpen);

            const string dropzoneJson = "{\"items\":[" +
                "{\"rel_path\":\"Taimes/a.tif\",\"size_bytes\":1024,\"modified_at\":1700000000000,\"state\":\"ready\"}," +
                "{\"rel_path\":\"Wit/b.tif\",\"size_bytes\":0,\"modified_at\":0,\"state\":\"missing\"}" +
                "]}";
            const string ordersJson = "{\"items\":[" +
                "{\"id\":1,\"code\":\"PW-1\",\"status\":\"pending\",\"published_at\":1700000000000,\"seen_at\":null,\"area_mm2\":2000000,\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}}" +
                "],\"next_cursor\":null}";

            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/dropzone/files")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, dropzoneJson);
                }
                if (path == "/api/orders")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, ordersJson);
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            var vm = new OfficeShellViewModel(api, store, smb, loc);
            Assert.False(vm.IsDropzoneOpen);
            Assert.False(vm.IsFiltersOpen);
            Assert.True(vm.IsDetailOpen);
            Assert.Equal(0, vm.ActiveAdvancedFilterCount);
            Assert.False(vm.HasActiveAdvancedFilters);

            await vm.RefreshAllOrdersTabAsync();
            Assert.Equal(1, vm.DropzoneReadyCount);
            Assert.True(vm.HasDropzoneReadyFiles);
            Assert.Equal(1, vm.KpiAlertOrders);
            Assert.True(vm.HasAlertOrders);

            vm.ScopeMineOnly = true;
            vm.FilterMonth = "2026-11";
            vm.FilterStatus = "pending";
            vm.FilterPrinterId = 1;
            vm.FilterAssignee = "coord1";
            vm.FilterPerformer = "tho01";
            Assert.Equal(6, vm.ActiveAdvancedFilterCount);
            Assert.True(vm.HasActiveAdvancedFilters);

            vm.ClearFilters();
            Assert.Equal(0, vm.ActiveAdvancedFilterCount);
            Assert.False(vm.HasActiveAdvancedFilters);
            Assert.Equal(200, vm.BuildOrderFilterQuery().Limit);
        }

        [Fact]
        public async Task Office_ClientQuickSearch_SseMergeVsOver200_CatalogStore_And_HiddenAlerts()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var smb = new StubSmbProbe();
            var catStore = new CatalogStore();

            int ordersGetCount = 0;
            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/catalogs/printers")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[{\"id\":1,\"code\":\"P1\",\"name\":\"Taimes\",\"max_width_mm\":3200,\"active\":true,\"sort_order\":10}]}");
                }
                if (path == "/api/catalogs/materials")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[{\"id\":10,\"name\":\"Hiflex\",\"active\":true,\"sort_order\":10}]}");
                }
                if (path == "/api/catalogs/post-processes")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[{\"id\":100,\"name\":\"Can mang\",\"active\":true,\"sort_order\":10}]}");
                }
                if (path == "/api/catalogs/printers/1/materials")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"material_ids\":[10]}");
                }
                if (path == "/api/orders/2")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"order\":{\"id\":2,\"code\":\"PW-2\",\"status\":\"done\",\"revision\":3,\"done_at\":1700000005000,\"published_at\":1700000000000},\"post_process_ids\":[100],\"nas_status\":{}}");
                }
                if (path == "/api/orders")
                {
                    ordersGetCount++;
                    string json = ordersGetCount == 1
                        ? "{\"items\":[{\"id\":1,\"code\":\"PW-1\",\"customer_name\":\"Alpha\",\"status\":\"pending\",\"published_at\":1700000000000,\"seen_at\":null,\"dropzone_rel_path\":\"DZ/urgent.tif\",\"nas_status\":{}},{\"id\":2,\"code\":\"PW-2\",\"customer_name\":\"Beta\",\"status\":\"done\",\"revision\":3,\"done_at\":1700000005000,\"published_at\":1700000000000,\"seen_at\":1700000001000,\"file_rel_path\":\"Prod/beta.tif\",\"nas_status\":{}}],\"next_cursor\":null}"
                        : "{\"items\":[{\"id\":1,\"code\":\"PW-1\",\"customer_name\":\"Alpha Updated\",\"status\":\"pending\",\"published_at\":1700000000000,\"seen_at\":null,\"dropzone_rel_path\":\"DZ/urgent.tif\",\"nas_status\":{}},{\"id\":2,\"code\":\"PW-2\",\"customer_name\":\"Beta\",\"status\":\"done\",\"revision\":3,\"done_at\":1700000005000,\"published_at\":1700000000000,\"seen_at\":1700000001000,\"file_rel_path\":\"Prod/beta.tif\",\"nas_status\":{}}],\"next_cursor\":null}";
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, json);
                }
                if (path == "/api/reports/monthly")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"year_month\":\"2026-11\",\"live_total_orders\":0,\"live_total_area_mm2\":0,\"reports\":[],\"live_items\":[]}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            var vm = new OfficeShellViewModel(api, store, smb, loc, catStore);
            await vm.InitializeAsync(new ActorInfo { Username = "coord1", DisplayName = "Coord", RoleCode = "coordinator" });

            // Coordinator initialize fires 0 requests to /api/admin/*
            Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.StartsWith("/api/admin/", StringComparison.Ordinal));
            Assert.Single(vm.Printers);
            Assert.Single(vm.Admin.Printers);
            Assert.Single(vm.Detail.CompatibleMaterials);

            // ClientQuickSearchText is decoupled from server ?q= and matches FileRelPath ?? DropzoneRelPath
            vm.ClientQuickSearchText = "beta.tif";
            Assert.Null(vm.BuildOrderFilterQuery().Q);
            Assert.False(vm.OrdersFilterEngine.Matches(vm.Orders[0]));
            Assert.True(vm.OrdersFilterEngine.Matches(vm.Orders[1]));

            // KPI invariant even when client filter hides alert order PW-1
            Assert.Equal(1, vm.KpiAlertOrders);
            Assert.Equal(1, vm.HiddenAlertCount);
            Assert.True(vm.HasHiddenAlerts);

            // RevealHiddenAlerts clears client filter and activates alert chip
            vm.QuickStatusFilter = "alert";
            vm.RevealHiddenAlerts();
            Assert.Equal("alert", vm.QuickStatusFilter);
            Assert.False(vm.OrdersFilterEngine.Matches(vm.Orders[1]));
            Assert.Equal(string.Empty, vm.ClientQuickSearchText);
            Assert.Equal(1L, vm.SelectedOrder?.Id);
            Assert.Equal(0, vm.HiddenAlertCount);

            vm.FilterQuery = "first";
            Assert.Null(vm.BuildOrderFilterQuery().Q);
            await vm.ApplyServerFiltersAsync();
            vm.FilterQuery = "unsubmitted";
            await vm.LoadOrdersAsync(resetCursor: true);
            Assert.Equal("first", vm.BuildOrderFilterQuery().Q);
            Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.Contains("unsubmitted"));

            // Selecting a done order populates Detail
            await vm.SelectOrderAsync(vm.Orders[1]);
            Assert.Equal(2L, vm.Detail.OrderId);

            // SSE orders_changed <= 200 merges in-place preserving selection on ID 2
            await vm.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed" });
            Assert.Equal(2L, vm.SelectedOrder?.Id);
            Assert.Equal("Alpha Updated", vm.Orders[0].CustomerName);
            Assert.False(vm.HasPendingRemoteUpdates);

            // SSE orders_changed > 200 sets HasPendingRemoteUpdates instead of full reload
            int callsBeforeOver200 = ordersGetCount;
            for (int i = 0; i < 200; i++)
            {
                vm.Orders.Add(new OrderRowItem(new OrderListItemResponse { Id = 1000 + i, Code = $"PW-{1000 + i}" }, loc, false));
            }
            await vm.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed" });
            Assert.True(vm.HasPendingRemoteUpdates);
            Assert.Equal(callsBeforeOver200, ordersGetCount);
        }

        [Fact]
        public async Task AdminCatalog_CoordinatorReadOnly_SessionThreeStates_And_CompatDirtyTracking()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var catStore = new CatalogStore();
            var fixedNow = new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero);
            long nowMs = fixedNow.ToUnixTimeMilliseconds();

            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/catalogs/printers")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[{\"id\":1,\"code\":\"P1\",\"name\":\"Taimes\",\"max_width_mm\":3200,\"active\":true,\"sort_order\":10}]}");
                }
                if (path == "/api/catalogs/materials")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[{\"id\":10,\"name\":\"Hiflex\",\"active\":true,\"sort_order\":10},{\"id\":11,\"name\":\"Decal\",\"active\":true,\"sort_order\":20}]}");
                }
                if (path == "/api/catalogs/printers/1/materials")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"material_ids\":[10]}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            var admin = new AdminCatalogViewModel(api, loc, catStore, () => fixedNow);
            admin.SetRole("coordinator");
            Assert.True(admin.IsCoordinatorReadOnly);

            await admin.RefreshAllCatalogsAsync();
            Assert.DoesNotContain(handler.Requests, r => r.PathAndQuery.StartsWith("/api/admin/", StringComparison.Ordinal));

            // Compat dirty tracking and revert
            Assert.False(admin.HasUnsavedCompatChanges);
            admin.CompatMaterialChoices[1].IsSelected = true;
            await admin.RefreshAllCatalogsAsync();
            Assert.True(admin.CompatMaterialChoices[1].IsSelected);
            Assert.True(admin.HasUnsavedCompatChanges);
            Assert.Equal(1, admin.UnsavedCompatChangeCount);
            admin.RevertCompatChangesCommand.Execute(null);
            Assert.False(admin.HasUnsavedCompatChanges);
            Assert.False(admin.CompatMaterialChoices[1].IsSelected);

            // SessionDisplayItem 3-state differentiation: Revoked, Expired, Active
            var revoked = new SessionDisplayItem(new SessionRecord { Id = 1, ExpiresAt = nowMs + 60_000, RevokedAt = nowMs - 1000 }, loc, nowMs);
            var expired = new SessionDisplayItem(new SessionRecord { Id = 2, ExpiresAt = nowMs - 1000, RevokedAt = null }, loc, nowMs);
            var active = new SessionDisplayItem(new SessionRecord { Id = 3, ExpiresAt = nowMs + 60_000, RevokedAt = null }, loc, nowMs);
            Assert.Equal("cancelled", revoked.StatusTone);
            Assert.Equal("draft", expired.StatusTone);
            Assert.Equal("done", active.StatusTone);
        }

        [Fact]
        public async Task AdminCatalog_CoordinatorRole_BlocksAllMutatingOperationsWithZeroHttpWrites()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var catStore = new CatalogStore();

            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/catalogs/printers")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[{\"id\":1,\"code\":\"P1\",\"name\":\"Taimes\",\"max_width_mm\":3200,\"active\":true,\"sort_order\":10}]}");
                }
                if (path == "/api/catalogs/materials")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[{\"id\":10,\"name\":\"Hiflex\",\"active\":true,\"sort_order\":10},{\"id\":11,\"name\":\"Decal\",\"active\":true,\"sort_order\":20}]}");
                }
                if (path == "/api/catalogs/printers/1/materials")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"material_ids\":[10]}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            var admin = new AdminCatalogViewModel(api, loc, catStore);
            admin.SetRole("coordinator");
            await admin.RefreshAllCatalogsAsync();

            int requestsAfterRefresh = handler.Requests.Count;
            admin.NewPrinterRow.Code = "NEW";
            admin.NewPrinterRow.Name = "New Printer";
            admin.NewPrinterRow.MaxWidthMmText = "1600";
            admin.NewMaterialRow.Name = "New Material";
            admin.FileRetentionDaysText = "30";
            admin.CompatMaterialChoices[1].IsSelected = true;

            Assert.Null(await admin.CreatePrinterInlineAsync());
            Assert.Null(await admin.CreateSimpleCatalogInlineAsync("materials"));
            Assert.Null(await admin.UpdatePrinterAsync(1, "Modified", 2000));
            Assert.Null(await admin.UpdateSimpleCatalogAsync("materials", 10, "Modified"));
            await admin.TogglePrinterActiveAsync(admin.Printers[0]);
            await admin.ToggleSimpleItemActiveAsync("materials", admin.Materials[0]);
            await admin.SavePrinterMaterialsAsync();
            await admin.SaveRetentionDaysAsync();
            await admin.RevokeSessionAsync(1);
            await admin.RevokeAllSessionsAsync();

            Assert.Equal(requestsAfterRefresh, handler.Requests.Count);
            Assert.Single(admin.Printers);
            Assert.Equal("Taimes", admin.Printers[0].Name);
            Assert.Equal(2, admin.Materials.Count);
        }

        [Fact]
        public async Task WorkshopShell_SingleColumnFilter_KpiInvariant_And_RevealHiddenUrgentAlerts()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var smb = new StubSmbProbe();

            const string ordersJson = "{\"items\":[" +
                "{\"id\":10,\"code\":\"PW-10\",\"customer_name\":\"Alpha\",\"status\":\"pending\",\"published_at\":1700000000000,\"seen_at\":null,\"dropzone_rel_path\":\"DZ/file_a.tif\",\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}}," +
                "{\"id\":11,\"code\":\"PW-11\",\"customer_name\":\"Beta\",\"status\":\"done\",\"published_at\":1700000000000,\"seen_at\":1700000001000,\"file_rel_path\":\"Prod/file_b.tif\",\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}}" +
                "],\"next_cursor\":null}";

            using var handler = new StubHttpHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/orders")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, ordersJson);
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            var ws = new WorkshopShellViewModel(api, store, smb, loc);
            await ws.RefreshQueueAsync();

            ws.QuickSearchText = "file_b.tif";
            Assert.False(ws.OrdersFilterEngine.Matches(ws.Orders[0]));
            Assert.True(ws.OrdersFilterEngine.Matches(ws.Orders[1]));

            // Urgent KPI stays invariant even while filtered
            Assert.Equal(1, ws.KpiUrgentAlertOrders);
            Assert.Equal(1, ws.HiddenUrgentAlertCount);
            Assert.True(ws.HasHiddenUrgentAlerts);

            ws.RevealHiddenUrgentAlerts();
            Assert.Equal(string.Empty, ws.QuickSearchText);
            Assert.Equal("alert", ws.QuickStatusFilter);
            Assert.Equal(10L, ws.SelectedOrder?.Id);
            Assert.Equal(0, ws.HiddenUrgentAlertCount);
        }

        [Fact]
        public async Task DeleteSelectedDraftOrder_And_OrderDeletedEvent_CloseDrawerAndRemoveRow()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var smb = new StubSmbProbe();

            string? deletedQuery = null;
            bool draftPresent = true;
            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (req.Method == HttpMethod.Delete && path == "/api/orders/50")
                {
                    deletedQuery = req.RequestUri.Query;
                    draftPresent = false;
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }
                if (path == "/api/orders/50")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"order\":{\"id\":50,\"code\":\"PW-50\",\"status\":\"pending\",\"file_version\":0,\"published_at\":null,\"revision\":3},\"post_process_ids\":[],\"nas_status\":{}}");
                }
                if (path == "/api/orders")
                {
                    string items = draftPresent
                        ? "{\"id\":50,\"code\":\"PW-50\",\"status\":\"pending\",\"file_version\":0,\"published_at\":null,\"revision\":3,\"nas_status\":{}}"
                        : string.Empty;
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, $"{{\"items\":[{items}],\"next_cursor\":null}}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            var vm = new OfficeShellViewModel(api, store, smb, loc);
            await vm.InitializeAsync(new ActorInfo { Username = "coord1", DisplayName = "Coord", RoleCode = "coordinator" });
            await vm.SelectOrderAsync(vm.Orders[0]);
            Assert.True(vm.Detail.CanDeleteDraft);

            // Remote order_deleted closes drawer even when dirty
            vm.Detail.CustomerName = "Dirty edit";
            Assert.True(vm.Detail.IsDirty);
            await vm.HandleServerEventAsync(new ServerEventMessage { Type = "order_deleted", OrderId = 50 });
            Assert.Empty(vm.Orders);
            Assert.False(vm.Detail.HasOrder);

            // Re-seed and test local DeleteSelectedDraftOrderAsync
            draftPresent = true;
            await vm.RefreshAllOrdersTabAsync();
            await vm.SelectOrderAsync(vm.Orders[0]);
            Assert.True(await vm.DeleteSelectedDraftOrderAsync());
            Assert.Equal("?expected_revision=3", deletedQuery);
            Assert.False(vm.Detail.HasOrder);
            Assert.Empty(vm.Orders);
        }

        [Fact]
        public async Task Wave4_WorkshopViewMode_HeaderSuffix_SharedFilterSort_And_OrderRowItemProjection()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var smb = new StubSmbProbe();

            const string ppJson = "{\"items\":[" +
                "{\"id\":1,\"name\":\"Can mang\",\"active\":true,\"sort_order\":1}," +
                "{\"id\":2,\"name\":\"Cat CNC\",\"active\":true,\"sort_order\":2}," +
                "{\"id\":3,\"name\":\"Dong khoen\",\"active\":true,\"sort_order\":3}" +
                "]}";
            const string ordersJson = "{\"items\":[" +
                "{\"id\":1,\"code\":\"PW-2026-000001\",\"customer_name\":\"A\",\"status\":\"pending\",\"published_at\":1700000000000,\"area_mm2\":1000000,\"file_rel_path\":\"2026-11-27/PW-2026-000001_v2_banner.tif\",\"post_process_ids\":[1,2,3],\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}}," +
                "{\"id\":2,\"code\":\"PW-2026-000002\",\"customer_name\":\"B\",\"status\":\"pending\",\"published_at\":1700000000000,\"area_mm2\":3000000,\"file_rel_path\":\"2026-11-27/poster.pdf\",\"post_process_ids\":[1],\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}}" +
                "],\"next_cursor\":null}";

            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/catalogs/post-processes")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, ppJson);
                }
                if (path == "/api/orders")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, ordersJson);
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            var ws = new WorkshopShellViewModel(api, store, smb, loc);
            await ws.InitializeAsync(new ActorInfo { Username = "tho01", DisplayName = "Tho 01", RoleCode = "operator" });

            Assert.True(ws.IsCardView);
            Assert.Contains(loc.Get(LocalizationKeys.WorkshopViewCards), ws.HeaderTitle);

            OrderRowItem first = ws.Orders[0];
            Assert.True(first.HasManagedFilePrefix);
            Assert.Equal("PW", first.FilePrefixChip);
            Assert.Equal("v2", first.FileVersionChip);
            Assert.Equal("banner.tif", first.CleanFileName);
            Assert.Equal(2, first.PostProcessChips.Count);
            Assert.Equal("+1", first.ExtraPostProcessBadge);

            ws.SetSortCriteria("AreaM2", descending: true);
            var sorted = ws.GetFilteredAndSortedOrders();
            Assert.Equal(2, sorted.Count);
            Assert.Equal(2L, sorted[0].Id);
            Assert.Equal(1L, sorted[1].Id);

            ws.IsTableView = true;
            Assert.Equal(WorkshopViewMode.Table, store.LoadUiPreferences().WorkshopViewMode);
            Assert.Contains(loc.Get(LocalizationKeys.WorkshopViewTable), ws.HeaderTitle);
        }
    }
}
