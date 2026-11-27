using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class ThumbnailClientTests
    {
        [Fact]
        public void ByteCache_Enforces_MaxBytes_Lru_And_Partitions_By_Scope()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var cache = new ThumbnailByteCacheService(store, maxBytes: 100);

            Guid depA = Guid.Parse("11111111-1111-4111-8111-111111111111");
            Guid depB = Guid.Parse("22222222-2222-4222-8222-222222222222");

            cache.SetScope(depA, "coord01");
            string realDzKey = "dz_" + new string('a', 64) + ".jpg";
            string realOrderKey = "ord_101_v1_" + new string('b', 16) + ".jpg";
            byte[] data40A = Enumerable.Repeat((byte)0xAA, 40).ToArray();
            byte[] data40B = Enumerable.Repeat((byte)0xBB, 40).ToArray();
            byte[] data40C = Enumerable.Repeat((byte)0xCC, 40).ToArray();

            cache.Put(realDzKey, data40A);
            cache.Put(realOrderKey, data40B);
            Assert.Equal(80, cache.CurrentBytes);

            // Touch key 1 so key 2 becomes LRU
            Assert.True(cache.TryGet(realDzKey, out byte[] got1));
            Assert.Equal(data40A, got1);

            // Adding key 3 (40 bytes -> 120 > 100) must evict key 2, keeping key 1 and key 3
            cache.Put("dz_key_3.jpg", data40C);
            Assert.True(cache.CurrentBytes <= 100);
            Assert.False(cache.TryGet(realOrderKey, out _));
            Assert.True(cache.TryGet(realDzKey, out _));
            Assert.True(cache.TryGet("dz_key_3.jpg", out _));

            // Invalid/traversal keys must be ignored
            cache.Put("../escape.jpg", data40A);
            cache.Put("bad.name.jpg", data40A);
            Assert.False(cache.TryGet("../escape.jpg", out _));
            Assert.False(cache.TryGet("bad.name.jpg", out _));

            // Scope isolation
            cache.SetScope(depB, "coord01");
            Assert.False(cache.TryGet(realDzKey, out _));
            Assert.Equal(0, cache.EntryCount);

            cache.SetScope(depA, "coord01");
            Assert.True(cache.TryGet(realDzKey, out _));
        }

        [Fact]
        public async Task Scheduler_Prioritizes_Detail_Over_Blocked_Grid_And_Cancels_PreSlot()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var cache = new ThumbnailByteCacheService(store);
            var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var gridStarted = 0;
            int g4TransportCalls = 0;

            var transport = new StubThumbnailTransport(async (kind, idOrPath, key, view, ct) =>
            {
                if (view == "detail")
                {
                    return ThumbnailFetchResponse.Ok(new byte[] { 1, 2, 3 }, "\"v1\"");
                }
                if (key == "dz_g4")
                {
                    Interlocked.Increment(ref g4TransportCalls);
                }
                Interlocked.Increment(ref gridStarted);
                await gate.Task.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return ThumbnailFetchResponse.Ok(new byte[] { 4, 5, 6 }, "\"g1\"");
            });

            using var scheduler = new ThumbnailFetchScheduler(
                transport,
                cache,
                () => DateTimeOffset.UtcNow,
                (_, _) => Task.CompletedTask);

            // Occupy all 3 grid slots
            var gridTasks = new[]
            {
                scheduler.FetchAsync(new ThumbnailRequest("dz_g1", ThumbnailTargetKind.Dropzone, ThumbnailPriority.Grid, relPath: "a/1.tif")),
                scheduler.FetchAsync(new ThumbnailRequest("dz_g2", ThumbnailTargetKind.Dropzone, ThumbnailPriority.Grid, relPath: "a/2.tif")),
                scheduler.FetchAsync(new ThumbnailRequest("dz_g3", ThumbnailTargetKind.Dropzone, ThumbnailPriority.Grid, relPath: "a/3.tif")),
            };

            while (Volatile.Read(ref gridStarted) < 3)
            {
                await Task.Delay(10);
            }

            // Queue a 4th grid request and cancel it before slot frees
            using var preCancelCts = new CancellationTokenSource();
            Task<ThumbnailResult> queuedGrid = scheduler.FetchAsync(
                new ThumbnailRequest("dz_g4", ThumbnailTargetKind.Dropzone, ThumbnailPriority.Grid, relPath: "a/4.tif"),
                preCancelCts.Token);
            preCancelCts.Cancel();
            ThumbnailResult queuedRes = await queuedGrid;
            Assert.Equal(ThumbnailLoadState.Cancelled, queuedRes.State);

            // Dedicated detail slot must succeed immediately even while all 3 grid slots are blocked
            ThumbnailResult detailRes = await scheduler.FetchAsync(
                new ThumbnailRequest("ord_101_v1_abcdef01.jpg", ThumbnailTargetKind.Order, ThumbnailPriority.Detail, orderId: 101));
            Assert.Equal(ThumbnailLoadState.Ready, detailRes.State);
            Assert.Equal(new byte[] { 1, 2, 3 }, detailRes.Bytes);

            gate.TrySetResult(true);
            await Task.WhenAll(gridTasks);
            Assert.Equal(0, g4TransportCalls);
        }

        [Fact]
        public async Task Scheduler_Retries_202_And_Trips_30s_Breaker_Only_On_Unavailable()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var cache = new ThumbnailByteCacheService(store);
            DateTimeOffset now = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
            var recordedDelays = new List<TimeSpan>();
            int callCount = 0;

            var transport = new StubThumbnailTransport((kind, idOrPath, key, view, ct) =>
            {
                callCount++;
                if (key == "dz_poll")
                {
                    if (callCount <= 5)
                    {
                        return Task.FromResult(ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.Pending, retryAfterSeconds: 1));
                    }
                    return Task.FromResult(ThumbnailFetchResponse.Ok(new byte[] { 9, 8, 7 }, "\"ok\""));
                }
                if (key == "dz_qfull")
                {
                    return Task.FromResult(ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.QueueFull, retryAfterSeconds: 1));
                }
                if (key == "dz_unavail")
                {
                    return Task.FromResult(ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.Unavailable, retryAfterSeconds: 30));
                }
                if (key == "dz_keychg")
                {
                    return Task.FromResult(ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.KeyChanged));
                }
                return Task.FromResult(ThumbnailFetchResponse.Simple(ThumbnailFetchStatus.Missing));
            });

            using var scheduler = new ThumbnailFetchScheduler(
                transport,
                cache,
                () => now,
                (span, _) =>
                {
                    recordedDelays.Add(span);
                    return Task.CompletedTask;
                });

            // 5 pending responses -> 4x 2s, 1x 8s, then OK
            ThumbnailResult pollRes = await scheduler.FetchAsync(
                new ThumbnailRequest("dz_poll", ThumbnailTargetKind.Dropzone, ThumbnailPriority.Grid, relPath: "a/p.tif"));
            Assert.Equal(ThumbnailLoadState.Ready, pollRes.State);
            Assert.Equal(5, recordedDelays.Count);
            Assert.All(recordedDelays.Take(4), d => Assert.Equal(TimeSpan.FromSeconds(2), d));
            Assert.Equal(TimeSpan.FromSeconds(8), recordedDelays[4]);

            // QueueFull must NOT trip 30s unavailable breaker
            int beforeUnavail = callCount;
            ThumbnailResult unavailRes = await scheduler.FetchAsync(
                new ThumbnailRequest("dz_unavail", ThumbnailTargetKind.Dropzone, ThumbnailPriority.Grid, relPath: "a/u.tif"));
            Assert.Equal(ThumbnailLoadState.Unavailable, unavailRes.State);
            Assert.Equal(beforeUnavail + 1, callCount);

            // Second call within 30s must hit circuit breaker (0 transport calls)
            ThumbnailResult breakerHit = await scheduler.FetchAsync(
                new ThumbnailRequest("dz_missing", ThumbnailTargetKind.Dropzone, ThumbnailPriority.Grid, relPath: "a/m.tif"));
            Assert.Equal(ThumbnailLoadState.Unavailable, breakerHit.State);
            Assert.Equal(beforeUnavail + 1, callCount);

            // Advance 31s -> breaker resets and KeyChanged event fires on 409
            now = now.AddSeconds(31);
            ThumbnailRequest? changedReq = null;
            scheduler.KeyChangedDetected += (_, r) => changedReq = r;
            ThumbnailResult keyChg = await scheduler.FetchAsync(
                new ThumbnailRequest("dz_keychg", ThumbnailTargetKind.Dropzone, ThumbnailPriority.Detail, relPath: "a/k.tif"));
            Assert.Equal(ThumbnailLoadState.KeyChanged, keyChg.State);
            Assert.NotNull(changedReq);
            Assert.Equal("dz_keychg", changedReq!.Key);
        }

        [Fact]
        public void ApiClient_IsTransientNetworkOrGatewayError_Ignores_Thumbnail_503()
        {
            Assert.False(ApiClient.IsTransientNetworkOrGatewayError(
                new ApiException(HttpStatusCode.ServiceUnavailable, "thumbnail_unavailable", "down")));
            Assert.False(ApiClient.IsTransientNetworkOrGatewayError(
                new ApiException(HttpStatusCode.ServiceUnavailable, "thumbnail_queue_full", "busy")));
            Assert.True(ApiClient.IsTransientNetworkOrGatewayError(
                new ApiException(HttpStatusCode.ServiceUnavailable, "internal_error", "gateway")));
        }

        [Fact]
        public async Task ApiClient_Thumbnail_Requests_Send_Query_Param_V()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((req, _) =>
            {
                return new System.Net.Http.HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.ByteArrayContent(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }),
                };
            });
            using var api = new ApiClient(store, "1.0.0", handler);

            ThumbnailFetchResponse dzResp = await api.GetDropzoneThumbnailAsync("Spike/a.tif", "dz_abc.jpg", view: "detail");
            Assert.Equal(ThumbnailFetchStatus.Ok, dzResp.Status);
            Assert.Contains("v=dz_abc.jpg", handler.Requests[0].PathAndQuery);
            Assert.Contains("view=detail", handler.Requests[0].PathAndQuery);

            ThumbnailFetchResponse ordResp = await api.GetOrderThumbnailAsync(101, "ord_101_v1_abc.jpg", version: 1, view: "detail");
            Assert.Equal(ThumbnailFetchStatus.Ok, ordResp.Status);
            Assert.Contains("v=ord_101_v1_abc.jpg", handler.Requests[1].PathAndQuery);
            Assert.Contains("version=1", handler.Requests[1].PathAndQuery);
        }

        [Fact]
        public async Task OfficeShellViewModel_Persists_DropzoneViewMode_And_Enforces_Batch100_And_Chunked_Remove()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var smb = new StubSmbProbe();
            var removeBatches = new List<int>();
            int batchDraftCalls = 0;

            using var handler = new StubHttpHandler((req, body) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/orders/batch-draft" && req.Method.Method == "POST")
                {
                    batchDraftCalls++;
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
                }
                if (path == "/api/dropzone/files/remove" && req.Method.Method == "POST")
                {
                    using JsonDocument doc = JsonDocument.Parse(body);
                    int count = doc.RootElement.GetProperty("rel_paths").GetArrayLength();
                    removeBatches.Add(count);
                    return StubHttpHandler.JsonResponse(
                        HttpStatusCode.OK,
                        $"{{\"removed\":{JsonSerializer.Serialize(Enumerable.Range(0, count).Select(i => $"f{i}.tif"))},\"skipped_attached\":[],\"items\":[]}}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            var vm = new OfficeShellViewModel(api, store, smb, loc);
            Assert.Equal(DropzoneViewMode.Details, vm.DropzoneViewMode);

            vm.DropzoneViewMode = DropzoneViewMode.Content;
            Assert.Equal(DropzoneViewMode.Content, store.LoadUiPreferences().DropzoneViewMode);

            // > 100 create batch draft must block client-side before calling API
            List<string> tooMany = Enumerable.Range(1, 101).Select(i => $"ThietKe01/f{i}.tif").ToList();
            bool created = await vm.CreateBatchDraftsFromDropzoneAsync(tooMany);
            Assert.False(created);
            Assert.Equal(0, batchDraftCalls);

            // 150 remove items must chunk into 100 + 50
            List<string> remove150 = Enumerable.Range(1, 150).Select(i => $"ThietKe01/r{i}.tif").ToList();
            bool removed = await vm.RemoveDropzoneFilesAsync(remove150);
            Assert.True(removed);
            Assert.Equal(new[] { 100, 50 }, removeBatches.ToArray());
        }

        private sealed class StubThumbnailTransport : IThumbnailTransport
        {
            private readonly Func<ThumbnailTargetKind, string, string, string?, CancellationToken, Task<ThumbnailFetchResponse>> _fn;

            public StubThumbnailTransport(
                Func<ThumbnailTargetKind, string, string, string?, CancellationToken, Task<ThumbnailFetchResponse>> fn)
            {
                _fn = fn;
            }

            public Task<ThumbnailFetchResponse> GetDropzoneThumbnailAsync(
                string relPath,
                string thumbKey,
                string? view = null,
                string? ifNoneMatch = null,
                CancellationToken ct = default)
                => _fn(ThumbnailTargetKind.Dropzone, relPath, thumbKey, view, ct);

            public Task<ThumbnailFetchResponse> GetOrderThumbnailAsync(
                long orderId,
                string thumbKey,
                int? version = null,
                string? view = null,
                string? ifNoneMatch = null,
                CancellationToken ct = default)
                => _fn(ThumbnailTargetKind.Order, orderId.ToString(), thumbKey, view, ct);
        }
    }
}
