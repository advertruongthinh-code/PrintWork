using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class OrderSnapshotStoreTests
    {
        private static readonly Guid DeploymentId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

        private sealed class FakeOrder
        {
            public long Id;
            public long CreatedAt;
            public long Revision = 1;
            public string Status = "pending";
            public string? ReceivedDate = "2026-12-10";
            public long? DoneAt;
        }

        private static string Json(FakeOrder o)
            => "{\"id\":" + o.Id + ",\"code\":\"PW-" + o.Id + "\",\"assignee_username\":\"ha.lt\",\"assignee_display_name\":\"Ha\"," +
               "\"status\":\"" + o.Status + "\",\"revision\":" + o.Revision + ",\"created_at\":" + o.CreatedAt +
               ",\"updated_at\":" + (o.CreatedAt + o.Revision) + ",\"file_version\":1,\"published_at\":1" +
               (o.ReceivedDate is null ? string.Empty : ",\"received_date\":\"" + o.ReceivedDate + "\"") +
               (o.DoneAt is long d ? ",\"done_at\":" + d : string.Empty) + "}";

        // Serves /api/orders?status=... and /api/order-statistics with offset cursors over created_at DESC, id DESC.
        private sealed class FakeServer
        {
            public Dictionary<string, List<FakeOrder>> Streams { get; } = new(StringComparer.Ordinal)
            {
                ["pending"] = new(), ["done"] = new(), ["cancelled"] = new(), ["stats"] = new(),
            };
            public int PageSize { get; set; } = OrderSnapshotStore.PageLimit;
            public Func<string, int, string?>? CursorOverride { get; set; }
            public Action<string>? OnPage { get; set; }
            public Dictionary<long, FakeOrder?> Details { get; } = new();

            public HttpResponseMessage Respond(HttpRequestMessage req)
            {
                string path = req.RequestUri!.AbsolutePath;
                Dictionary<string, string> q = req.RequestUri.Query.TrimStart('?').Split('&')
                    .Where(p => p.Length > 0).Select(p => p.Split('='))
                    .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
                if (path.StartsWith("/api/orders/", StringComparison.Ordinal))
                {
                    long id = long.Parse(path.Substring("/api/orders/".Length), CultureInfo.InvariantCulture);
                    return Details.TryGetValue(id, out FakeOrder? d) && d is not null
                        ? StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"order\":" + Json(d) + ",\"file_generation\":\"g\"}")
                        : StubHttpHandler.JsonResponse(HttpStatusCode.NotFound, "{\"error_code\":\"not_found\",\"message\":\"x\"}");
                }
                string key = path == "/api/order-statistics" ? "stats" : q["status"];
                Assert.Equal("200", q["limit"]);
                OnPage?.Invoke(key);
                List<FakeOrder> list = Streams[key]
                    .OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id).ToList();
                int offset = q.TryGetValue("cursor", out string? c) ? int.Parse(c, CultureInfo.InvariantCulture) : 0;
                List<FakeOrder> page = list.Skip(offset).Take(PageSize).ToList();
                string? next = offset + page.Count < list.Count ? (offset + page.Count).ToString(CultureInfo.InvariantCulture) : null;
                if (CursorOverride is not null)
                {
                    next = CursorOverride(key, offset) ?? next;
                }
                string nextJson = next is null ? "null" : "\"" + next + "\"";
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                    "{\"items\":[" + string.Join(",", page.Select(Json)) + "],\"next_cursor\":" + nextJson + "}");
            }
        }

        private static (StubHttpHandler Handler, ApiClient Api, TempDirScope Tmp) Create(FakeServer server)
        {
            var tmp = new TempDirScope();
            var handler = new StubHttpHandler((req, _) => server.Respond(req));
            var api = new ApiClient(new LocalConfigStore(tmp.Path), "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            return (handler, api, tmp);
        }

        private static List<FakeOrder> Orders(int count, long idStart = 1, string status = "pending")
            => Enumerable.Range(0, count).Select(i => new FakeOrder { Id = idStart + i, CreatedAt = 1_000_000 + idStart + i, Status = status }).ToList();

        [Fact]
        public async Task All_MergesThreeStatusStreams_InServerOrder_AcrossPages()
        {
            var server = new FakeServer { PageSize = 2 };
            server.Streams["pending"].AddRange(new[] { new FakeOrder { Id = 1, CreatedAt = 50 }, new FakeOrder { Id = 4, CreatedAt = 20 }, new FakeOrder { Id = 7, CreatedAt = 5 } });
            server.Streams["done"].AddRange(new[] { new FakeOrder { Id = 2, CreatedAt = 40, Status = "done" }, new FakeOrder { Id = 5, CreatedAt = 20, Status = "done" } });
            server.Streams["cancelled"].Add(new FakeOrder { Id = 3, CreatedAt = 30, Status = "cancelled" });
            (StubHttpHandler handler, ApiClient api, TempDirScope tmp) = Create(server);
            using (tmp)
            using (api)
            {
                var store = new OrderSnapshotStore(api);
                OrderSnapshot? snap = await store.LoadAsync(OrderSnapshotScope.All);

                Assert.NotNull(snap);
                Assert.Equal(new long[] { 1, 2, 3, 5, 4, 7 }, snap!.Items.Select(o => o.Id).ToArray());
                Assert.True(snap.Complete);
                Assert.NotNull(snap.LoadId);
                Assert.All(handler.Requests, r => Assert.StartsWith("/api/orders?", r.PathAndQuery, StringComparison.Ordinal));
                Assert.Contains(handler.Requests, r => r.PathAndQuery.Contains("status=pending") && r.PathAndQuery.Contains("cursor=2"));
            }
        }

        [Theory]
        [InlineData(0, false)]
        [InlineData(199, false)]
        [InlineData(200, false)]
        [InlineData(201, false)]
        [InlineData(1999, false)]
        [InlineData(2000, false)]
        [InlineData(2001, true)]
        public async Task Period_UsesStatistics_AndTruncatesOnlyAtTheUniqueId2001(int rows, bool truncated)
        {
            var server = new FakeServer();
            server.Streams["stats"].AddRange(Orders(rows));
            (StubHttpHandler handler, ApiClient api, TempDirScope tmp) = Create(server);
            using (tmp)
            using (api)
            {
                var store = new OrderSnapshotStore(api);
                OrderSnapshot? snap = await store.LoadAsync(OrderSnapshotScope.Period(new DateTime(2026, 12, 1), new DateTime(2026, 12, 31)));

                Assert.Equal(Math.Min(rows, OrderSnapshotStore.MaxRows), snap!.Items.Count);
                Assert.Equal(truncated, snap.Truncated);
                Assert.Equal(!truncated, snap.LoadId is not null);
                Assert.All(handler.Requests, r =>
                {
                    Assert.StartsWith("/api/order-statistics?from=2026-12-01&through=2026-12-31&limit=200", r.PathAndQuery, StringComparison.Ordinal);
                    Assert.DoesNotContain("status", r.PathAndQuery, StringComparison.Ordinal);
                });
                if (truncated)
                {
                    Assert.Throws<OrderSnapshotException>(() => store.GetExportable(null));
                }
            }
        }

        [Theory]
        [InlineData(2000, false)]
        [InlineData(2001, true)]
        public async Task Open_ReadsOnlyThePendingStream_AndLosesItsLoadIdOverTheRowLimit(int rows, bool truncated)
        {
            var server = new FakeServer();
            server.Streams["pending"].AddRange(Orders(rows));
            server.Streams["done"].AddRange(Orders(3, 5000, "done"));
            (StubHttpHandler handler, ApiClient api, TempDirScope tmp) = Create(server);
            using (tmp)
            using (api)
            {
                var store = new OrderSnapshotStore(api);
                OrderSnapshot snap = (await store.LoadAsync(OrderSnapshotScope.Open))!;
                Assert.Equal(OrderSnapshotStore.MaxRows, snap.Items.Count);
                Assert.Equal(truncated, snap.LoadId is null);
                Assert.All(handler.Requests, r => Assert.Contains("status=pending", r.PathAndQuery, StringComparison.Ordinal));
                if (truncated)
                {
                    return;
                }

                // Completed or cancelled leaves the set, a pending order of any day belongs to it.
                foreach (string status in new[] { "done", "cancelled" })
                {
                    server.Details[1] = new FakeOrder { Id = 1, CreatedAt = 1_000_001, Revision = 2, Status = status, DoneAt = 1_797_354_000_000 };
                    OrderSnapshotUpdate update = await RefreshAsync(store, 1);
                    Assert.True(update.NeedsFullReload);
                    Assert.False(update.Changed);
                }
                server.Details[1] = new FakeOrder { Id = 1, CreatedAt = 1_000_001, Revision = 3, ReceivedDate = "2020-01-01" };
                Assert.True((await RefreshAsync(store, 1)).Changed);
            }
        }

        [Fact]
        public async Task DuplicateIdAt2000_ReadsOnToANewIdBeforeDecidingTruncation()
        {
            var server = new FakeServer();
            List<FakeOrder> pending = Orders(2000);
            server.Streams["pending"].AddRange(pending);
            // The same order seen again in another stream with identical data is dropped, not counted as the 2,001st.
            server.Streams["done"].Add(new FakeOrder { Id = pending[0].Id, CreatedAt = pending[0].CreatedAt, Status = "pending" });
            (_, ApiClient api, TempDirScope tmp) = Create(server);
            using (tmp)
            using (api)
            {
                OrderSnapshot? snap = await new OrderSnapshotStore(api).LoadAsync(OrderSnapshotScope.All);
                Assert.Equal(2000, snap!.Items.Count);
                Assert.True(snap.Complete);
            }
        }

        [Fact]
        public async Task ConflictingDuplicate_ReloadsTwiceThenPublishesUnsyncedWithoutLoadId()
        {
            var server = new FakeServer();
            server.Streams["pending"].Add(new FakeOrder { Id = 1, CreatedAt = 10, Revision = 1 });
            server.Streams["done"].Add(new FakeOrder { Id = 1, CreatedAt = 10, Revision = 2, Status = "done" });
            int pendingPages = 0;
            server.OnPage = key => pendingPages += key == "pending" ? 1 : 0;
            (_, ApiClient api, TempDirScope tmp) = Create(server);
            using (tmp)
            using (api)
            {
                OrderSnapshot? snap = await new OrderSnapshotStore(api).LoadAsync(OrderSnapshotScope.All);
                Assert.Equal(1 + OrderSnapshotStore.MaxAutoReloads, pendingPages);
                Assert.True(snap!.Unsynced);
                Assert.Null(snap.LoadId);
                Assert.Equal(2, Assert.Single(snap.Items).Revision);
            }
        }

        [Fact]
        public async Task EventDuringLoad_DiscardsResultAndReloads()
        {
            var server = new FakeServer();
            server.Streams["stats"].AddRange(Orders(3));
            OrderSnapshotStore? store = null;
            int pages = 0;
            server.OnPage = _ =>
            {
                if (++pages == 1)
                {
                    store!.NoteServerChange();
                }
            };
            (_, ApiClient api, TempDirScope tmp) = Create(server);
            using (tmp)
            using (api)
            {
                store = new OrderSnapshotStore(api);
                OrderSnapshot? snap = await store.LoadAsync(OrderSnapshotScope.Period(new DateTime(2026, 12, 1), new DateTime(2026, 12, 31)));
                Assert.Equal(2, pages);
                Assert.True(snap!.Complete);
            }
        }

        [Fact]
        public async Task RepeatedCursor_FailsWithoutPublishing()
        {
            var server = new FakeServer { PageSize = 1, CursorOverride = (_, _) => "1" };
            server.Streams["stats"].AddRange(Orders(5));
            (_, ApiClient api, TempDirScope tmp) = Create(server);
            using (tmp)
            using (api)
            {
                var store = new OrderSnapshotStore(api);
                OrderSnapshotException ex = await Assert.ThrowsAsync<OrderSnapshotException>(
                    () => store.LoadAsync(OrderSnapshotScope.Period(new DateTime(2026, 12, 1), new DateTime(2026, 12, 31))));
                Assert.Equal("cursor_stalled", ex.ErrorCode);
                Assert.Null(store.Current);
            }
        }

        [Fact]
        public async Task ResetDuringLoad_DropsTheLateResult_AndUnauthorizedClearsData()
        {
            var server = new FakeServer();
            server.Streams["stats"].AddRange(Orders(3));
            OrderSnapshotStore? store = null;
            server.OnPage = _ => store!.Reset();
            (_, ApiClient api, TempDirScope tmp) = Create(server);
            using (tmp)
            using (api)
            {
                store = new OrderSnapshotStore(api);
                OrderSnapshotScope period = OrderSnapshotScope.Period(new DateTime(2026, 12, 1), new DateTime(2026, 12, 31));
                Assert.Null(await store.LoadAsync(period));
                Assert.Null(store.Current);
            }

            using var tmp2 = new TempDirScope();
            int calls = 0;
            using var handler = new StubHttpHandler((req, _) => ++calls == 1
                ? server.Respond(req)
                : StubHttpHandler.JsonResponse(HttpStatusCode.Forbidden, "{\"error_code\":\"forbidden\",\"message\":\"x\"}"));
            using var api2 = new ApiClient(new LocalConfigStore(tmp2.Path), "1.0.0", handler);
            api2.SetBearerToken("tok", DeploymentId, 1);
            var store2 = new OrderSnapshotStore(api2);
            OrderSnapshotScope scope = OrderSnapshotScope.Period(new DateTime(2026, 12, 1), new DateTime(2026, 12, 31));
            server.OnPage = null;
            Assert.NotNull(await store2.LoadAsync(scope));
            await Assert.ThrowsAsync<ApiException>(() => store2.LoadAsync(scope));
            Assert.Null(store2.Current);
        }

        [Fact]
        public async Task RefreshOrders_UpdatesInPlace_RemovesMissing_AndAsksReloadWhenRowLeavesPeriod()
        {
            var server = new FakeServer();
            server.Streams["stats"].AddRange(Orders(3));
            (_, ApiClient api, TempDirScope tmp) = Create(server);
            using (tmp)
            using (api)
            {
                var store = new OrderSnapshotStore(api);
                OrderSnapshot first = (await store.LoadAsync(OrderSnapshotScope.Period(new DateTime(2026, 12, 1), new DateTime(2026, 12, 31))))!;

                server.Details[2] = new FakeOrder { Id = 2, CreatedAt = 1_000_002, Revision = 5 };
                server.Details[1] = null;
                OrderSnapshotUpdate update = await RefreshAsync(store, 2, 1);
                Assert.True(update.Changed);
                Assert.False(update.NeedsFullReload);
                Assert.Equal(new long[] { 3, 2 }, update.Snapshot!.Items.Select(o => o.Id).ToArray());
                Assert.Equal(5, update.Snapshot.Items[1].Revision);
                Assert.NotEqual(first.LoadId, update.Snapshot.LoadId);
                Assert.Throws<OrderSnapshotException>(() => store.GetExportable(first.LoadId));
                Assert.Same(update.Snapshot, store.GetExportable(update.Snapshot.LoadId));

                // Completed outside the period: done rows count by done_at, so it leaves the period.
                server.Details[3] = new FakeOrder { Id = 3, CreatedAt = 1_000_003, Revision = 2, Status = "done", DoneAt = 1_700_000_000_000 };
                OrderSnapshotUpdate moved = await RefreshAsync(store, 3);
                Assert.True(moved.NeedsFullReload);
                Assert.False(moved.Changed);

                // New order inside the period also needs a full reload to keep server order and the cap.
                server.Details[9] = new FakeOrder { Id = 9, CreatedAt = 1_000_009 };
                Assert.True((await RefreshAsync(store, 9)).NeedsFullReload);
            }
        }

        private static async Task<OrderSnapshotUpdate> RefreshAsync(OrderSnapshotStore store, params long[] ids)
            => store.ApplyOrders(await Task.WhenAll(ids.Select(id => store.ReadOrderAsync(id))));

        [Fact]
        public async Task RequestReload_CoalescesBurstIntoOneLoad_AndWaitsFiveSecondsSinceLastFullReload()
        {
            var server = new FakeServer();
            server.Streams["stats"].AddRange(Orders(2));
            var delays = new List<TimeSpan>();
            DateTimeOffset now = new(2026, 12, 25, 8, 0, 0, TimeSpan.Zero);
            var gate = new TaskCompletionSource<bool>();
            (StubHttpHandler handler, ApiClient api, TempDirScope tmp) = Create(server);
            using (tmp)
            using (api)
            {
                var store = new OrderSnapshotStore(api, () => now, async (d, ct) =>
                {
                    delays.Add(d);
                    if (delays.Count == 1)
                    {
                        await gate.Task;
                    }
                    now += d;
                });
                await store.LoadAsync(OrderSnapshotScope.Period(new DateTime(2026, 12, 1), new DateTime(2026, 12, 31)));
                int loadsBefore = handler.Requests.Count;
                now += TimeSpan.FromSeconds(1);

                Task<OrderSnapshot?> a = store.RequestReloadAsync();
                Task<OrderSnapshot?> b = store.RequestReloadAsync();
                Task<OrderSnapshot?> c = store.RequestReloadAsync();
                Assert.Same(a, b);
                Assert.Same(a, c);
                gate.SetResult(true);
                await a;

                Assert.Equal(new[] { OrderSnapshotStore.CoalesceWindow, TimeSpan.FromSeconds(3.5) }, delays);
                Assert.Equal(loadsBefore + 1, handler.Requests.Count);
                Task<OrderSnapshot?> next = store.RequestReloadAsync();
                Assert.NotSame(a, next);
                await next;
            }
        }
    
        [Fact]
        public async Task OfficeQaDataset_IsDeterministic_CoversEveryGroupPrinterMaterialOverTwelveMonths_AndLoadsComplete()
        {
            OfficeQaDatasetResult a = OfficeQaDataset.Generate();
            OfficeQaDatasetResult b = OfficeQaDataset.Generate();
            Assert.Equal(OfficeQaDataset.DefaultOrderCount, a.Orders.Count);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(a.Orders), System.Text.Json.JsonSerializer.Serialize(b.Orders));
            Assert.NotEqual(
                System.Text.Json.JsonSerializer.Serialize(a.Orders),
                System.Text.Json.JsonSerializer.Serialize(OfficeQaDataset.Generate(seed: 7).Orders));

            Assert.Equal(new[] { "cancelled", "done", "draft", "ready", "sync" },
                a.Orders.Select(o => WebOrderProjector.StatusGroup(o, o.NasStatus.Ds918)).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToArray());
            Assert.Equal(a.Printers.Count, a.Orders.Select(o => o.PrinterId).Distinct().Count());
            Assert.Equal(a.Materials.Count, a.Orders.Select(o => o.MaterialId).Distinct().Count());
            Assert.Contains(a.Orders, o => o.ReceivedDate is null);
            List<string> months = a.Orders.Where(o => o.ReceivedDate is not null).Select(o => o.ReceivedDate!.Substring(0, 7)).Distinct().ToList();
            Assert.True(months.Count >= 12);
            Assert.Equal(a.Orders.Count, a.Orders.Select(o => o.Id).Distinct().Count());

            var server = new FakeServer();
            using var tmp = new TempDirScope();
            using var handler = new StubHttpHandler((req, _) =>
            {
                string status = req.RequestUri!.Query.Split('&').First(p => p.Contains("status=")).Split('=')[1];
                int offset = req.RequestUri.Query.Contains("cursor=")
                    ? int.Parse(req.RequestUri.Query.Split('&').First(p => p.Contains("cursor=")).Split('=')[1], CultureInfo.InvariantCulture)
                    : 0;
                List<OrderListItemResponse> list = a.Orders.Where(o => o.Status == status).ToList();
                var page = new OrderListResponse { Items = list.Skip(offset).Take(200).ToList() };
                page.NextCursor = offset + 200 < list.Count ? (offset + 200).ToString(CultureInfo.InvariantCulture) : null;
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(page, ApiClient.JsonOptions));
            });
            using var api = new ApiClient(new LocalConfigStore(tmp.Path), "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            OrderSnapshot? snap = await new OrderSnapshotStore(api).LoadAsync(OrderSnapshotScope.All);
            Assert.True(snap!.Complete);
            Assert.Equal(a.Orders.Select(o => o.Id), snap.Items.Select(o => o.Id));
        }
    }
}
