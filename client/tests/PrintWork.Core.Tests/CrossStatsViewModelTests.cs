using System;
using System.Collections.Generic;
using System.IO;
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

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CancelBackgroundWork_ClearsBusyStateAndAllowsRestart(bool cancelDuringStage2)
        {
            using var tmp = new TempDirScope();
            var config = new LocalConfigStore(tmp.Path);
            var index = new PostProcessIndexStore(config);
            var requestStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var handler = new AsyncHttpHandler(async (request, ct) =>
            {
                Uri uri = request.RequestUri!;
                if (uri.Query.Contains("month=2026-12"))
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
                }

                if (cancelDuringStage2 && uri.AbsolutePath == "/api/orders")
                {
                    string order = BuildDoneOrdersJson(1, 1);
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, $"{{\"items\":[{order}]}}");
                }

                requestStarted.TrySetResult(true);
                await Task.Delay(Timeout.Infinite, ct);
                return StubHttpHandler.JsonResponse(HttpStatusCode.NotFound, "{}");
            });
            using var api = new ApiClient(config, "1.0.0", handler);
            var vm = new CrossStatsViewModel(api, CreateDefaultCatalogStore(), index, config, new TestLocalizationProvider());

            Task initialLoad = vm.LoadStage1Async("2026-11");
            await requestStarted.Task;
            Assert.True(vm.IsBusy);
            Assert.Equal(cancelDuringStage2, vm.IsStage2Loading);

            vm.CancelBackgroundWork();
            await initialLoad;

            Assert.False(vm.IsStage1Loading);
            Assert.False(vm.IsStage2Loading);
            Assert.Equal(cancelDuringStage2, vm.NeedsManualStage2Trigger);
            await vm.LoadStage1Async("2026-12");

            Assert.False(vm.IsBusy);
            Assert.Equal(0, vm.SampleTotalOrders);
            Assert.Empty(vm.FailedOrderIds);
        }

        [Fact]
        public async Task Stage1_Uses_200Plus200Plus100_And_Stage2_LimitsConcurrencyTo4_And_PreservesAreaSum()
        {
            using var tmp = new TempDirScope();
            var cfg = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var catStore = CreateDefaultCatalogStore();
            var idxStore = new PostProcessIndexStore(cfg);

            var requestedLimits = new List<string>();
            int activeDetailCalls = 0;
            int maxObservedConcurrency = 0;
            int transientAttemptsForOrder5 = 0;

            using var handler = new AsyncHttpHandler(async (req, ct) =>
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
                        // Page 3 has limit=100; pre-seed 495 orders in index? Wait: let's return 100 and pre-cache 460 so <= 50 auto-runs!
                        string items = BuildDoneOrdersJson(401, 100);
                        return StubHttpHandler.JsonResponse(HttpStatusCode.OK, $"{{\"items\":[{items}],\"next_cursor\":\"c500\"}}");
                    }
                    string extra = BuildDoneOrdersJson(501, 20);
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, $"{{\"items\":[{extra}],\"next_cursor\":null}}");
                }

                if (path.StartsWith("/api/orders/", StringComparison.Ordinal))
                {
                    int cur = Interlocked.Increment(ref activeDetailCalls);
                    lock (requestedLimits)
                    {
                        if (cur > maxObservedConcurrency)
                        {
                            maxObservedConcurrency = cur;
                        }
                    }

                    await Task.Delay(15, ct);
                    Interlocked.Decrement(ref activeDetailCalls);

                    long id = long.Parse(path.Substring("/api/orders/".Length));
                    if (id == 5 && Interlocked.Increment(ref transientAttemptsForOrder5) == 1)
                    {
                        return StubHttpHandler.JsonResponse(HttpStatusCode.ServiceUnavailable, "{\"error_code\":\"internal_error\",\"message\":\"busy\"}");
                    }
                    if (id == 7)
                    {
                        return StubHttpHandler.JsonResponse(HttpStatusCode.NotFound, "{\"error_code\":\"order_not_found\",\"message\":\"missing\"}");
                    }

                    // Order 6 returns duplicate 100 and 101 out of SortOrder order -> canonical sorts 101 (SortOrder 10) then 100 (SortOrder 20)
                    string ppJson = id == 6 ? "[100, 101, 100]" : "[101]";
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        $"{{\"order\":{{\"id\":{id},\"code\":\"PW-{id}\",\"status\":\"done\",\"revision\":1,\"done_at\":1700000000000,\"printer_id\":1,\"material_id\":10,\"area_mm2\":1000000}},\"post_process_ids\":{ppJson},\"nas_status\":{{}}}}");
                }

                return StubHttpHandler.JsonResponse(HttpStatusCode.NotFound, "{}");
            });

            // Pre-populate index cache for IDs 11..520 so Stage 2 auto-triggers (only IDs 1..10 are missing <= 50)
            for (long i = 11; i <= 520; i++)
            {
                idxStore.SetBatchEntry(i, revision: 1, doneAtMs: 1_700_000_000_000, new[] { 101L });
            }
            idxStore.Flush();

            using var api = new ApiClient(cfg, "1.0.0", handler);
            var vm = new CrossStatsViewModel(api, catStore, idxStore, cfg, loc, retryDelayAsync: (_, _) => Task.CompletedTask);

            await vm.LoadStage1Async("2026-11");

            Assert.Equal(3, requestedLimits.Count);
            Assert.Contains("limit=200", requestedLimits[0]);
            Assert.Contains("limit=200", requestedLimits[1]);
            Assert.Contains("limit=100", requestedLimits[2]);
            Assert.Equal(500, vm.SampleTotalOrders);
            Assert.True(vm.IsSampleTruncated);
            Assert.True(vm.CanLoadMore);
            Assert.True(vm.IsZeroUsageLocked);
            Assert.True(maxObservedConcurrency <= 4);
            Assert.Equal(2, transientAttemptsForOrder5);

            // Order 7 failed 404 -> pinned bottom row with Rank="-"
            Assert.Single(vm.FailedOrderIds);
            Assert.Contains(7L, vm.FailedOrderIds);
            CrossStatsRowItem lastRow = vm.Rows.Last();
            Assert.True(lastRow.IsIncompletePostProcess);
            Assert.Equal("-", lastRow.RankText);

            // Sum invariant across all buckets (valid + failed incomplete) == SampleTotalAreaMm2
            long bucketSumMm2 = vm.Rows.Sum(r => r.TotalAreaMm2);
            Assert.Equal(vm.SampleTotalAreaMm2, bucketSumMm2);

            // Canonical post-process row (SortOrder 10="Dong khoen", SortOrder 20="Can mang")
            Assert.Contains(vm.Rows, r => r.PostProcessesText == "Dong khoen, Can mang");

            // Load more (+500) loads remaining 20 orders (501..520) -> no longer truncated
            await vm.LoadMoreStage1Async();
            Assert.Equal(520, vm.SampleTotalOrders);
            Assert.False(vm.IsSampleTruncated);
            Assert.False(vm.CanLoadMore);
            // Still locked because FailedOrderCount == 1
            Assert.True(vm.IsZeroUsageLocked);
        }

        [Fact]
        public async Task Stage1_WithOver50Missing_RequiresManualTrigger_And_401AbortsStage2()
        {
            using var tmp = new TempDirScope();
            var cfg = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var catStore = CreateDefaultCatalogStore();
            var idxStore = new PostProcessIndexStore(cfg);

            int detailCalls = 0;
            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/orders")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, $"{{\"items\":[{BuildDoneOrdersJson(1, 60)}],\"next_cursor\":null}}");
                }
                Interlocked.Increment(ref detailCalls);
                return StubHttpHandler.JsonResponse(HttpStatusCode.Unauthorized, "{\"error_code\":\"session_expired\",\"message\":\"expired\"}");
            });

            using var api = new ApiClient(cfg, "1.0.0", handler);
            var vm = new CrossStatsViewModel(api, catStore, idxStore, cfg, loc, retryDelayAsync: (_, _) => Task.CompletedTask);

            await vm.LoadStage1Async("2026-11");
            Assert.Equal(60, vm.PendingMissingPostProcessCount);
            Assert.True(vm.NeedsManualStage2Trigger);
            Assert.Equal(0, detailCalls);

            // Triggering Stage 2 hits 401 -> aborts batch early without completing all 60 requests
            await vm.AnalyzePostProcessesAsync();
            Assert.True(detailCalls < 60);
        }

        [Fact]
        public async Task DeterministicTieBreaking_ZeroDenominatorSharePct_And_ZeroUsageCatalogItems()
        {
            using var tmp = new TempDirScope();
            var cfg = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var catStore = CreateDefaultCatalogStore();
            var idxStore = new PostProcessIndexStore(cfg);

            idxStore.SetBatchEntry(1, 1, 1000, new[] { 101L });
            idxStore.SetBatchEntry(2, 1, 1000, new[] { 101L });

            using var handler = new StubHttpHandler((req, _) =>
            {
                // Both have 1 order & 2.00 m2 -> tie-break Alphabetical Printer: "Taimes" before "Wit"
                const string json = "{\"items\":[" +
                    "{\"id\":1,\"code\":\"PW-1\",\"status\":\"done\",\"revision\":1,\"done_at\":1000,\"printer_id\":2,\"material_id\":10,\"area_mm2\":2000000}," +
                    "{\"id\":2,\"code\":\"PW-2\",\"status\":\"done\",\"revision\":1,\"done_at\":1000,\"printer_id\":1,\"material_id\":10,\"area_mm2\":2000000}" +
                    "],\"next_cursor\":null}";
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, json);
            });

            using var api = new ApiClient(cfg, "1.0.0", handler);
            var vm = new CrossStatsViewModel(api, catStore, idxStore, cfg, loc);

            await vm.LoadStage1Async("2026-11");

            Assert.False(vm.IsZeroUsageLocked);
            Assert.Equal(2, vm.Rows.Count);
            Assert.Equal("1", vm.Rows[0].RankText);
            Assert.Equal("Taimes", vm.Rows[0].PrinterName);
            Assert.Equal("2", vm.Rows[1].RankText);
            Assert.Equal("Wit", vm.Rows[1].PrinterName);

            // Zero usage lists UnusedPrinter, UnusedMaterial, and PostProcesses 100 & 102
            Assert.Contains(vm.ZeroUsageItems, z => z.ItemName == "UnusedPrinter");
            Assert.Contains(vm.ZeroUsageItems, z => z.ItemName == "UnusedMaterial");
            Assert.Contains(vm.ZeroUsageItems, z => z.ItemName == "UnusedPP");

            // Zero denominator SharePct safety before any orders exist -> doesn't throw DivideByZero
            var emptyVm = new CrossStatsViewModel(api, catStore, idxStore, cfg, loc);
            emptyVm.RebuildAggregates();
            Assert.Empty(emptyVm.Rows);
        }

        [Fact]
        public void PostProcessIndexStore_InvalidatesOnRevisionOrDoneAtChange_EvictsLru_AndRecoversCorruptJson()
        {
            using var tmp = new TempDirScope();
            var cfg = new LocalConfigStore(tmp.Path);
            File.WriteAllText(cfg.PostProcessIndexPath, "{not valid json!!", Encoding.UTF8);

            // Corrupt JSON recovers safely to empty
            var store = new PostProcessIndexStore(cfg, maxEntries: 2);
            Assert.Equal(0, store.Count);

            store.SetBatchEntry(1, revision: 1, doneAtMs: 100, new[] { 10L });
            store.SetBatchEntry(2, revision: 1, doneAtMs: 200, new[] { 20L });
            // Touch order 1 so order 2 becomes LRU
            Assert.True(store.TryGet(1, 1, 100, out long[] ids1));
            Assert.Equal(new[] { 10L }, ids1);

            // Inserting order 3 evicts order 2
            store.SetBatchEntry(3, revision: 1, doneAtMs: 300, new[] { 30L });
            store.Flush();

            var reloaded = new PostProcessIndexStore(cfg, maxEntries: 2);
            Assert.Equal(2, reloaded.Count);
            Assert.True(reloaded.TryGet(1, 1, 100, out _));
            Assert.False(reloaded.TryGet(2, 1, 200, out _));

            // Revision or DoneAt mismatch causes cache miss
            Assert.False(reloaded.TryGet(1, revision: 2, doneAtMs: 100, out _));
            Assert.False(reloaded.TryGet(1, revision: 1, doneAtMs: 101, out _));
        }

        [Fact]
        public async Task CrossStats_WhenAllMissingDetailsFail_KeepsEnrichmentLocked()
        {
            using var tmp = new TempDirScope();
            var cfg = new LocalConfigStore(tmp.Path);
            ILocalizationProvider loc = new TestLocalizationProvider();
            CatalogStore catStore = CreateDefaultCatalogStore();
            var idxStore = new PostProcessIndexStore(cfg);

            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri?.AbsolutePath ?? "/";
                if (path == "/api/orders")
                {
                    const string json = "{\"items\":[{\"id\":1,\"code\":\"PW-1\",\"status\":\"done\",\"revision\":1,\"done_at\":1000,\"printer_id\":1,\"material_id\":10,\"area_mm2\":2000000}],\"next_cursor\":null}";
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, json);
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.InternalServerError, "{\"error\":{\"code\":\"internal_error\",\"message\":\"fail\"}}");
            });

            using var api = new ApiClient(cfg, "1.0.0", handler);
            var vm = new CrossStatsViewModel(api, catStore, idxStore, cfg, loc, retryDelayAsync: (_, _) => Task.CompletedTask);

            await vm.LoadStage1Async("2026-11");

            Assert.Equal(1, vm.FailedOrderCount);
            Assert.False(vm.IsPostProcessEnriched);
            Assert.True(vm.IsZeroUsageLocked);
            Assert.DoesNotContain(vm.ZeroUsageItems, z => z.CatalogKind == "post-processes");
        }

        private static string BuildDoneOrdersJson(int startId, int count)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < count; i++)
            {
                int id = startId + i;
                if (i > 0)
                {
                    sb.Append(',');
                }
                sb.Append($"{{\"id\":{id},\"code\":\"PW-{id}\",\"status\":\"done\",\"revision\":1,\"done_at\":1700000000000,\"printer_id\":1,\"material_id\":10,\"area_mm2\":1000000}}");
            }
            return sb.ToString();
        }
    }
}
