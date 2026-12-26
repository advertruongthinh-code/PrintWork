using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class OfficeInspectorTests
    {
        [Fact]
        public void ExpectedDeliveryPatchDistinguishesUnchangedValueAndClear()
        {
            AssertDeliveryPatch(new OrderPatchRequest());
            AssertDeliveryPatch(new BatchPatchFieldsRequest());
        }

        [Fact]
        public void AnEmptyMaterialIsNeverSentAsNullByTheWpfForms()
        {
            var detail = new OrderDetailViewModel(new TestLocalizationProvider());
            detail.LoadDetail(new OrderDetailResponse
            {
                Order = new OrderRecord
                {
                    Id = 1, CustomerName = "Acme", Status = "pending", ReceivedDate = "2026-12-16", PrinterId = 1, MaterialId = 7,
                    WidthMm = 1000, HeightMm = 1000, Quantity = 1, Revision = 3,
                },
            });
            Assert.Equal(7L, detail.BuildPatchRequest(null, null, out _)!.MaterialId);
            detail.SelectedMaterialId = null; // the server keeps the saved one, as before
            OrderPatchRequest? patch = detail.BuildPatchRequest(null, null, out string? error);
            Assert.True(patch is not null, error);
            foreach (object request in new object[] { patch!, new OrderPatchRequest { MaterialId = null }, new BatchPatchFieldsRequest(), new ChangePrinterRequest(), new BatchChangePrinterRequest() })
            {
                Assert.DoesNotContain("material_id", JsonSerializer.Serialize(request, request.GetType(), ApiClient.JsonOptions));
            }
        }

        private static void AssertDeliveryPatch<T>(T request) where T : ExpectedDeliveryPatchRequest
        {
            using JsonDocument unchanged = JsonDocument.Parse(JsonSerializer.Serialize(request, ApiClient.JsonOptions));
            Assert.False(unchanged.RootElement.TryGetProperty("expected_delivery_at", out _));

            request.ExpectedDeliveryAt = 1796144400L;
            using JsonDocument assigned = JsonDocument.Parse(JsonSerializer.Serialize(request, ApiClient.JsonOptions));
            Assert.Equal(1796144400L, assigned.RootElement.GetProperty("expected_delivery_at").GetInt64());

            request.ClearExpectedDeliveryAt = true;
            string clearJson = JsonSerializer.Serialize(request, ApiClient.JsonOptions);
            using JsonDocument cleared = JsonDocument.Parse(clearJson);
            Assert.Equal(JsonValueKind.Null, cleared.RootElement.GetProperty("expected_delivery_at").ValueKind);
            Assert.True(JsonSerializer.Deserialize<T>(clearJson, ApiClient.JsonOptions)!.ClearExpectedDeliveryAt);
        }

        [Fact]
        public async Task CreateValidatesVietnamReceiptDayAndPrinterWidthBeforePosting()
        {
            const string createdJson = "{\"order\":{\"id\":31,\"customer_name\":\"Acme\",\"status\":\"pending\"}}";
            using var temp = new TempDirScope();
            using var handler = new StubHttpHandler((request, _) => request.Method == HttpMethod.Post
                ? StubHttpHandler.JsonResponse(HttpStatusCode.Created, createdJson)
                : StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}"));
            var config = new LocalConfigStore(temp.Path);
            using var api = new ApiClient(config, "1.0.0", handler);
            var loc = new TestLocalizationProvider();
            var midnight = new DateTimeOffset(2026, 12, 2, 17, 0, 0, TimeSpan.Zero);
            var vm = new OfficeShellViewModel(api, config, new StubSmbProbe(), loc, clock: () => midnight);

            Assert.True(vm.BeginCreateOrder());
            Assert.Equal("2026-12-03", vm.Detail.ReceivedDate);
            vm.Detail.UpdateCatalogs(
                new[]
                {
                    new PrinterRecord { Id = 1, Active = true, MaxWidthMm = 1000 },
                    new PrinterRecord { Id = 2, Active = true, MaxWidthMm = 2000 },
                },
                new[]
                {
                    new SimpleCatalogRecord { Id = 7, Active = true },
                    new SimpleCatalogRecord { Id = 8, Active = true },
                },
                Array.Empty<SimpleCatalogRecord>(),
                new Dictionary<long, List<long>> { [1] = new() { 7 }, [2] = new() { 8 } });
            vm.Detail.SelectedMaterialId = 7;
            Assert.Equal(1L, Assert.Single(vm.Detail.CompatiblePrinters).Id);
            vm.Detail.SelectedPrinterId = 1;
            Assert.Equal(7L, Assert.Single(vm.Detail.CompatibleMaterials).Id);

            vm.Detail.CustomerName = "Acme";
            vm.Detail.WidthInput = "1700";
            vm.Detail.HeightInput = "1050";
            vm.Detail.ExpectedDeliveryAt = midnight.ToUnixTimeSeconds() - 1;
            Assert.False(await vm.SaveNewOrderAsync());
            Assert.Equal(loc.Get(LocalizationKeys.InspectorDeliveryBeforeReceived), vm.StatusMessage);
            vm.Detail.ExpectedDeliveryAt = midnight.ToUnixTimeSeconds();
            Assert.False(await vm.SaveNewOrderAsync());
            Assert.Equal(loc.Get(LocalizationKeys.InspectorDimensionsExceedPrinter), vm.StatusMessage);
            Assert.Empty(handler.Requests);

            vm.Detail.HeightInput = "950";
            Assert.True(await vm.SaveNewOrderAsync());
            Assert.Equal(OrderInspectorMode.DetailEdit, vm.Detail.Mode);
            Assert.False(vm.Detail.IsDirty);
            RecordedRequest posted = Assert.Single(handler.Requests, request => request.Method == HttpMethod.Post);
            using JsonDocument body = JsonDocument.Parse(posted.Body);
            Assert.Equal(midnight.ToUnixTimeSeconds(), body.RootElement.GetProperty("expected_delivery_at").GetInt64());
            Assert.Equal(950L, body.RootElement.GetProperty("height_mm").GetInt64());
        }

        [Fact]
        public async Task InspectorPreservesDirtyDetailAndRetainedBatchRevisions()
        {
            using var temp = new TempDirScope();
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                "{\"order\":{\"id\":1,\"customer_name\":\"Saved\",\"revision\":3,\"status\":\"pending\"}}"));
            var config = new LocalConfigStore(temp.Path);
            using var api = new ApiClient(config, "1.0.0", handler);
            var loc = new TestLocalizationProvider();
            var vm = new OfficeShellViewModel(api, config, new StubSmbProbe(), loc);
            var first = new OrderRowItem(new OrderListItemResponse { Id = 1, Revision = 3, AreaMm2 = 2_000_000 }, loc, false);
            var updated = new OrderRowItem(new OrderListItemResponse { Id = 1, Revision = 4, AreaMm2 = 2_000_000 }, loc, false);
            var second = new OrderRowItem(new OrderListItemResponse { Id = 2, Revision = 5, AreaMm2 = 500_000 }, loc, false);
            await vm.SelectOrderAsync(first);
            vm.Detail.CustomerName = "Unsaved";

            Assert.False(vm.SetInspectorSelection(new[] { first, second }));
            Assert.False(vm.BeginCreateOrder());
            await vm.SelectOrderAsync(second);
            Assert.Equal("Unsaved", vm.Detail.CustomerName);
            Assert.Empty(vm.StagedSnapshots);

            vm.DiscardInspectorChanges();
            Assert.Equal("Saved", vm.Detail.CustomerName);
            Assert.True(vm.SetInspectorSelection(new[] { first, second }));
            Assert.Equal(OrderInspectorMode.BatchEdit, vm.Detail.Mode);
            Assert.Equal(2.5m, vm.StagedAreaM2);
            Assert.Equal("2.50 m\u00B2", vm.StagedAreaText);
            vm.UpdateDisplayUnits("cm", "cm2");
            Assert.Equal("25,000.00 cm\u00B2", vm.StagedAreaText);
            vm.UpdateDisplayUnits("mm", "m2");
            Assert.Equal("2.50 m\u00B2", vm.StagedAreaText);
            Assert.True(vm.SetInspectorSelection(new[] { updated, second }));
            Assert.Contains(vm.StagedSnapshots, entry => entry.OrderId == 1 && entry.CheckedRevision == 3);
            Assert.True(vm.SetInspectorSelection(new[] { first }));
            Assert.Equal(OrderInspectorMode.DetailEdit, vm.Detail.Mode);
            Assert.Empty(vm.StagedSnapshots);
        }

        [Fact]
        public async Task InspectorIgnoresDetailResponseFromAnOlderSelection()
        {
            using var temp = new TempDirScope();
            using var handler = new DeferredOrderHandler();
            var config = new LocalConfigStore(temp.Path);
            using var api = new ApiClient(config, "1.0.0", handler);
            var loc = new TestLocalizationProvider();
            var vm = new OfficeShellViewModel(api, config, new StubSmbProbe(), loc);
            var first = new OrderRowItem(new OrderListItemResponse { Id = 1 }, loc, false);
            var second = new OrderRowItem(new OrderListItemResponse { Id = 2 }, loc, false);

            Task selectFirst = vm.SelectOrderAsync(first);
            await vm.SelectOrderAsync(second);
            handler.FirstResponse.SetResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"order\":{\"id\":1}}"));
            await selectFirst;

            Assert.Same(second, vm.SelectedOrder);
            Assert.Equal(2L, vm.Detail.OrderId);
        }

        [Fact]
        public async Task SseMergePreservesUnchangedRowInstancesAndBatchEditSelection()
        {
            using var temp = new TempDirScope();
            int ordersCall = 0;
            using var handler = new StubHttpHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/orders")
                {
                    ordersCall++;
                    long rev2 = ordersCall == 1 ? 1L : 2L;
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        $"{{\"items\":[{{\"id\":1,\"code\":\"PW-1\",\"customer_name\":\"A\",\"status\":\"pending\",\"revision\":1,\"updated_at\":1000,\"nas_status\":{{}}}},{{\"id\":2,\"code\":\"PW-2\",\"customer_name\":\"B\",\"status\":\"pending\",\"revision\":{rev2},\"updated_at\":{rev2 * 1000},\"nas_status\":{{}}}}],\"next_cursor\":null}}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });
            var config = new LocalConfigStore(temp.Path);
            using var api = new ApiClient(config, "0.8.0", handler);
            var loc = new TestLocalizationProvider();
            var vm = new OfficeShellViewModel(api, config, new StubSmbProbe(), loc);
            await vm.LoadOrdersAsync(resetCursor: true);

            OrderRowItem firstBefore = vm.Orders[0];
            vm.SelectedOrder = vm.Orders[1];
            Assert.True(vm.SetInspectorSelection(new[] { vm.Orders[0], vm.Orders[1] }));
            Assert.Equal(OrderInspectorMode.BatchEdit, vm.Detail.Mode);
            Assert.Equal(2, vm.StagedCount);

            var eventsOrder = new List<string>();
            vm.OrdersMergeStarting += (_, _) => eventsOrder.Add("start");
            vm.Orders.CollectionChanged += (_, e) => eventsOrder.Add("collection:" + e.Action);
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(OfficeShellViewModel.SelectedOrder))
                {
                    eventsOrder.Add("selected");
                }
            };
            vm.OrdersMerged += (_, _) => eventsOrder.Add("merged");

            await vm.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed" });

            Assert.Same(firstBefore, vm.Orders[0]);
            Assert.True(vm.Orders[0].IsStaged);
            Assert.True(vm.Orders[1].IsStaged);
            Assert.Equal(2, vm.StagedCount);
            Assert.Equal(OrderInspectorMode.BatchEdit, vm.Detail.Mode);
            Assert.Equal("start", eventsOrder[0]);
            Assert.Equal("merged", eventsOrder[eventsOrder.Count - 1]);
            Assert.Contains("selected", eventsOrder);
            Assert.True(eventsOrder.IndexOf("selected") < eventsOrder.IndexOf("merged"));
        }

        [Fact]
        public async Task SseMergeWrapsRemovalBeforeOrdersMerged()
        {
            using var temp = new TempDirScope();
            int ordersCall = 0;
            using var handler = new StubHttpHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/orders")
                {
                    ordersCall++;
                    return ordersCall == 1
                        ? StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                            "{\"items\":[{\"id\":1,\"code\":\"PW-1\",\"status\":\"pending\",\"revision\":1,\"updated_at\":1000,\"nas_status\":{}},{\"id\":2,\"code\":\"PW-2\",\"status\":\"pending\",\"revision\":1,\"updated_at\":1000,\"nas_status\":{}}],\"next_cursor\":null}")
                        : StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                            "{\"items\":[{\"id\":1,\"code\":\"PW-1\",\"status\":\"pending\",\"revision\":1,\"updated_at\":1000,\"nas_status\":{}}],\"next_cursor\":null}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });
            var config = new LocalConfigStore(temp.Path);
            using var api = new ApiClient(config, "0.8.0", handler);
            var loc = new TestLocalizationProvider();
            var vm = new OfficeShellViewModel(api, config, new StubSmbProbe(), loc);
            await vm.LoadOrdersAsync(resetCursor: true);

            var eventsOrder = new List<string>();
            vm.OrdersMergeStarting += (_, _) => eventsOrder.Add("start");
            vm.Orders.CollectionChanged += (_, e) => eventsOrder.Add("collection:" + e.Action);
            vm.OrdersMerged += (_, _) => eventsOrder.Add("merged");

            await vm.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed" });

            Assert.Single(vm.Orders);
            Assert.Equal(new[] { "start", "collection:Remove", "merged" }, eventsOrder);
        }

        [Fact]
        public async Task DirtyInspectorBlockingSetsStatusMessageAndCalendarPagingFollowsNextCursor()
        {
            using var temp = new TempDirScope();
            using var handler = new StubHttpHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/orders")
                {
                    return req.RequestUri.Query.Contains("cursor=p2")
                        ? StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[{\"id\":2,\"code\":\"PW-2\",\"status\":\"pending\",\"nas_status\":{}}],\"next_cursor\":null}")
                        : StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[{\"id\":1,\"code\":\"PW-1\",\"status\":\"pending\",\"nas_status\":{}}],\"next_cursor\":\"p2\"}");
                }
                if (req.RequestUri.AbsolutePath == "/api/orders/1")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"order\":{\"id\":1,\"customer_name\":\"Saved\",\"revision\":1,\"status\":\"pending\"}}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });
            var config = new LocalConfigStore(temp.Path);
            using var api = new ApiClient(config, "0.8.0", handler);
            var loc = new TestLocalizationProvider();
            var vm = new OfficeShellViewModel(api, config, new StubSmbProbe(), loc);

            await vm.LoadOrdersAsync(resetCursor: true);
            Assert.Single(vm.Orders);
            Assert.True(vm.HasMoreOrders);

            vm.SetActiveWorkspaceTab(1);
            await vm.EnsureAllOrderPagesLoadedAsync();
            Assert.Equal(2, vm.Orders.Count);
            Assert.False(vm.HasMoreOrders);

            await vm.SelectOrderAsync(vm.Orders[0]);
            vm.Detail.CustomerName = "Unsaved";
            Assert.False(vm.SetInspectorSelection(new[] { vm.Orders[1] }));
            Assert.Equal(loc.Get(LocalizationKeys.InspectorUnsavedBlocksSelection), vm.StatusMessage);

            vm.DiscardInspectorChanges();
            await vm.SelectOrderAsync(vm.Orders[0]);
            Assert.Equal(string.Empty, vm.StatusMessage);
            vm.Detail.CustomerName = "Unsaved2";
            await vm.SelectOrderAsync(vm.Orders[1]);
            Assert.Equal(loc.Get(LocalizationKeys.InspectorUnsavedBlocksSelection), vm.StatusMessage);
        }

        private sealed class DeferredOrderHandler : HttpMessageHandler
        {
            public TaskCompletionSource<HttpResponseMessage> FirstResponse { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => request.RequestUri!.AbsolutePath == "/api/orders/1"
                    ? FirstResponse.Task
                    : Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"order\":{\"id\":2}}"));
        }
    }
}
