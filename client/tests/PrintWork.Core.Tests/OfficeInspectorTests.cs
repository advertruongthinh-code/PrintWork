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
