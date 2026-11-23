using System;
using System.Net;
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

            Assert.False(vm.Detail.IsPrinterEditable);
            Assert.True(vm.Detail.RequiresReasonForPatch);

            bool ok = await vm.SaveSelectedOrderPatchAsync("data_entry_correction", "Updated qty");
            Assert.True(ok);

            RecordedRequest? patchReq = handler.Requests.Find(r => r.Method.Method == "PATCH");
            Assert.NotNull(patchReq);
            Assert.DoesNotContain("\"printer_id\"", patchReq!.Body, StringComparison.Ordinal);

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

            using var handler = new StubHttpHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/admin/settings")
                {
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
    }
}
