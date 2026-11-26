using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class CrossStatsViewModelTests
    {
        private sealed class AsyncHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

            public AsyncHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
                => _responder = responder;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => _responder(request, cancellationToken);
        }

        private static CatalogStore CreateDefaultCatalogStore()
        {
            var store = new CatalogStore();
            store.SetSnapshot(
                new[]
                {
                    new PrinterRecord { Id = 1, Code = "P1", Name = "Taimes", Active = true, SortOrder = 10 },
                    new PrinterRecord { Id = 2, Code = "P2", Name = "Wit", Active = true, SortOrder = 20 },
                    new PrinterRecord { Id = 3, Code = "P3", Name = "UnusedPrinter", Active = true, SortOrder = 30 },
                },
                new[]
                {
                    new SimpleCatalogRecord { Id = 10, Name = "Hiflex", Active = true, SortOrder = 10 },
                    new SimpleCatalogRecord { Id = 11, Name = "Decal", Active = true, SortOrder = 20 },
                    new SimpleCatalogRecord { Id = 12, Name = "UnusedMaterial", Active = true, SortOrder = 30 },
                },
                new[]
                {
                    new SimpleCatalogRecord { Id = 100, Name = "Can mang", Active = true, SortOrder = 20 },
                    new SimpleCatalogRecord { Id = 101, Name = "Dong khoen", Active = true, SortOrder = 10 },
                    new SimpleCatalogRecord { Id = 102, Name = "UnusedPP", Active = true, SortOrder = 30 },
                },
                new Dictionary<long, List<long>>());
            return store;
        }

        [Fact]
        public async Task CancelBackgroundWork_ClearsBusyStateAndAllowsRestart()
        {
            using var tmp = new TempDirScope();
            var config = new LocalConfigStore(tmp.Path);
            var requestStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var handler = new AsyncHttpHandler(async (request, ct) =>
            {
                Uri uri = request.RequestUri!;
                if (uri.Query.Contains("month=2026-12"))
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
                }

                requestStarted.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, ct);
                return StubHttpHandler.JsonResponse(HttpStatusCode.NotFound, "{}");
            });
            using var api = new ApiClient(config, "1.0.0", handler);
            var vm = new CrossStatsViewModel(api, CreateDefaultCatalogStore(), config, new TestLocalizationProvider());

            Task initialLoad = vm.LoadStage1Async("2026-11");
            await requestStarted.Task;
            Assert.True(vm.IsBusy);
            Assert.True(vm.IsStage1Loading);

            vm.CancelBackgroundWork();
            await initialLoad;

            Assert.False(vm.IsStage1Loading);
            Assert.False(vm.IsBusy);
            await vm.LoadStage1Async("2026-12");

            Assert.False(vm.IsBusy);
            Assert.Equal(0, vm.SampleTotalOrders);
        }

        [Fact]
        public async Task OneStepLoad_Uses200Plus200Plus100_AggregatesPostProcessIds_And_PreservesAreaSum()
        {
            using var tmp = new TempDirScope();
            var cfg = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var catStore = CreateDefaultCatalogStore();

            var requestedLimits = new List<string>();
            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                string query = req.RequestUri!.Query;

                if (path == "/api/orders")
                {
                    requestedLimits.Add(query);
                    if (!query.Contains("cursor="))
                    {
                        string items = BuildDoneOrdersJson(1, 200);
                        return StubHttpHandler.JsonResponse(HttpStatusCode.OK, $"{{\"items\":[{items}],\"next_cursor\":\"c200\"}}");
                    }
                    if (query.Contains("cursor=c200"))
                    {
                        string items = BuildDoneOrdersJson(201, 200);
                        return StubHttpHandler.JsonResponse(HttpStatusCode.OK, $"{{\"items\":[{items}],\"next_cursor\":\"c400\"}}");
                    }
                    if (query.Contains("cursor=c400"))
                    {
                        string items = BuildDoneOrdersJson(401, 100);
                        return StubHttpHandler.JsonResponse(HttpStatusCode.OK, $"{{\"items\":[{items}],\"next_cursor\":\"c500\"}}");
                    }
                    string extra = BuildDoneOrdersJson(501, 20);
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, $"{{\"items\":[{extra}],\"next_cursor\":null}}");
                }

                // 1-step CrossStats must NEVER call /api/orders/{id}
                throw new InvalidOperationException($"Unexpected detail request: {path}");
            });

            using var api = new ApiClient(cfg, "1.0.0", handler);
            var vm = new CrossStatsViewModel(api, catStore, cfg, loc);

            await vm.LoadStage1Async("2026-11");

            Assert.Equal(3, requestedLimits.Count);
            Assert.Contains("limit=200", requestedLimits[0]);
            Assert.Contains("limit=200", requestedLimits[1]);
            Assert.Contains("limit=100", requestedLimits[2]);
            Assert.Equal(500, vm.SampleTotalOrders);
            Assert.True(vm.IsSampleTruncated);
            Assert.True(vm.CanLoadMore);
            Assert.True(vm.IsZeroUsageLocked);

            // Sum invariant across all buckets == SampleTotalAreaMm2
            long bucketSumMm2 = vm.Rows.Sum(r => r.TotalAreaMm2);
            Assert.Equal(vm.SampleTotalAreaMm2, bucketSumMm2);

            // Canonical post-process row (SortOrder 10="Dong khoen", SortOrder 20="Can mang") and empty -> NoPostProcess
            Assert.Contains(vm.Rows, r => r.PostProcessesText == "Dong khoen, Can mang");
            Assert.Contains(vm.Rows, r => r.PostProcessesText == loc.Get(LocalizationKeys.CrossStatsLabelNoPostProcess));

            // Load more (+500) loads remaining 20 orders (501..520) -> no longer truncated or locked
            await vm.LoadMoreStage1Async();
            Assert.Equal(520, vm.SampleTotalOrders);
            Assert.False(vm.IsSampleTruncated);
            Assert.False(vm.CanLoadMore);
            Assert.False(vm.IsZeroUsageLocked);
        }

        [Fact]
        public async Task DeterministicTieBreaking_ZeroDenominatorSharePct_And_ZeroUsageCatalogItems()
        {
            using var tmp = new TempDirScope();
            var cfg = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var catStore = CreateDefaultCatalogStore();

            using var handler = new StubHttpHandler((req, _) =>
            {
                // Both have 1 order & 2.00 m2 -> tie-break Alphabetical Printer: "Taimes" before "Wit"
                const string json = "{\"items\":[" +
                    "{\"id\":1,\"code\":\"PW-1\",\"status\":\"done\",\"revision\":1,\"done_at\":1000,\"printer_id\":2,\"material_id\":10,\"area_mm2\":2000000,\"post_process_ids\":[101]}," +
                    "{\"id\":2,\"code\":\"PW-2\",\"status\":\"done\",\"revision\":1,\"done_at\":1000,\"printer_id\":1,\"material_id\":10,\"area_mm2\":2000000,\"post_process_ids\":[]}" +
                    "],\"next_cursor\":null}";
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, json);
            });

            using var api = new ApiClient(cfg, "1.0.0", handler);
            var vm = new CrossStatsViewModel(api, catStore, cfg, loc);

            await vm.LoadStage1Async("2026-11");

            Assert.False(vm.IsZeroUsageLocked);
            Assert.Equal(2, vm.Rows.Count);
            Assert.Equal("1", vm.Rows[0].RankText);
            Assert.Equal("Taimes", vm.Rows[0].PrinterName);
            Assert.Equal(loc.Get(LocalizationKeys.CrossStatsLabelNoPostProcess), vm.Rows[0].PostProcessesText);
            Assert.Equal("2", vm.Rows[1].RankText);
            Assert.Equal("Wit", vm.Rows[1].PrinterName);
            Assert.Equal("Dong khoen", vm.Rows[1].PostProcessesText);

            // Zero usage lists UnusedPrinter, UnusedMaterial, and PostProcesses 100 & 102
            Assert.Contains(vm.ZeroUsageItems, z => z.ItemName == "UnusedPrinter");
            Assert.Contains(vm.ZeroUsageItems, z => z.ItemName == "UnusedMaterial");
            Assert.Contains(vm.ZeroUsageItems, z => z.ItemName == "Can mang");
            Assert.Contains(vm.ZeroUsageItems, z => z.ItemName == "UnusedPP");

            // Zero denominator SharePct safety before any orders exist -> doesn't throw DivideByZero
            var emptyVm = new CrossStatsViewModel(api, catStore, cfg, loc);
            emptyVm.RebuildAggregates();
            Assert.Empty(emptyVm.Rows);
        }

        private static string BuildDoneOrdersJson(int startId, int count)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < count; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }
                int id = startId + i;
                string pp = (id % 3 == 0) ? "[100,101,100]" : (id % 2 == 0 ? "[101]" : "[]");
                sb.Append($"{{\"id\":{id},\"code\":\"PW-{id}\",\"status\":\"done\",\"revision\":1,\"done_at\":1700000000000,\"printer_id\":1,\"material_id\":10,\"area_mm2\":1000000,\"post_process_ids\":{pp}}}");
            }
            return sb.ToString();
        }
    }
}
