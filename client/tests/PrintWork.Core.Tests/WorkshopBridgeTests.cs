using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class WorkshopBridgeTests
    {
        private static long Id(JsonElement row) => row.GetProperty("id").GetInt64();
        private static long Revision(JsonElement row) => row.GetProperty("revision").GetInt64();
        private static string? Text(JsonElement e, string name) => e.GetProperty(name).GetString();
        private static List<JsonElement> Rows(JsonElement board) => board.GetProperty("rows").EnumerateArray().ToList();
        private static List<JsonElement> Pending(JsonElement board) => Rows(board).Where(r => r.GetProperty("can_complete").GetBoolean()).ToList();
        private static object Batch(params (long Id, long Revision)[] items) =>
            new { items = items.Select(i => new { id = i.Id, expected_revision = i.Revision }).ToArray() };
        private static List<JsonElement> Results(JsonElement reply) => reply.GetProperty("results").EnumerateArray().ToList();
        private static int Count(JsonElement outbox, string name) => outbox.GetProperty(name).GetInt32();

        private static async Task<JsonElement> SettledBoardAsync(BridgeFixture f)
        {
            await f.SendAsync("GET", "workshop/board", null, 200);
            JsonElement board = default;
            for (int i = 0; i < 500; i++)
            {
                board = await f.SendAsync("GET", "workshop/board", null, 200);
                if (Pending(board).All(r => r.GetProperty("file_state").ValueKind != JsonValueKind.Null))
                {
                    return board;
                }
                await Task.Delay(10);
            }
            Assert.Fail("Files were never checked.");
            return board;
        }

        [Theory]
        [InlineData("op-1", "workshop/board")]
        [InlineData("coord-1", "orders")]
        public async Task A_new_connection_reads_the_catalogs_again_and_tells_the_page(string actor, string rows)
        {
            using var f = new BridgeFixture();
            f.SignIn(actor);
            await f.SendAsync("GET", rows, null, 200);
            f.ClearPushed();
            int before = f.Http.Paths("GET /api/catalogs/post-processes").Count();

            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready" });

            // catalog.updated may have been missed while the connection was away.
            Assert.Single(f.Pushed("catalog.updated"));
            await f.SendAsync("GET", rows, null, 200);
            Assert.True(f.Http.Paths("GET /api/catalogs/post-processes").Count() > before);
        }

        // ---- board ---------------------------------------------------------------------------------------------------

        [Fact]
        public async Task Board_holds_the_operators_own_working_set_and_follows_the_file_on_the_workshop_share()
        {
            using var f = new BridgeFixture();
            f.Probe.Result = path => path.Contains("PW-003") ? LocalSmbCheckResult.Missing : LocalSmbCheckResult.Exists;
            f.SignIn("op-1");

            JsonElement board = await SettledBoardAsync(f);

            Assert.Equal(new long[] { 2, 3, 5, 8, 11, 13, 15 }, Rows(board).Select(Id).OrderBy(id => id));
            Assert.All(Rows(board), r => Assert.False(r.TryGetProperty("zone", out _)));
            // The server says syncing for PW-002 and ready for PW-003; the file itself decides.
            Assert.Equal("ready", Text(Rows(board).Single(r => Id(r) == 2), "status"));
            Assert.Equal("sync", Text(Rows(board).Single(r => Id(r) == 3), "status"));
            Assert.Equal("missing", Text(Rows(board).Single(r => Id(r) == 3), "file_state"));
            Assert.Equal(5, Pending(board).Count);
            Assert.False(board.GetProperty("offline").GetBoolean());
            Assert.NotEqual(0, board.GetProperty("printers").GetArrayLength());
            Assert.Contains(f.Http.Paths("GET /api/orders?"), p => !p.Contains("status="));

            JsonElement calendar = await f.SendAsync("GET", "orders", null, 200);
            Assert.Equal("sync", Text(Rows(calendar).Single(r => Id(r) == 3), "status"));
            Assert.Contains(f.Http.Paths("GET /api/orders?"), p => p.Contains("status=done"));
            Assert.Empty(f.Http.Paths("GET /api/order-statistics"));
        }

        [Theory]
        [InlineData("POST", "orders")]
        [InlineData("POST", "orders/2/publish")]
        [InlineData("POST", "orders/batch/cancel")]
        [InlineData("GET", "order-statistics")]
        [InlineData("GET", "dropzone/files")]
        [InlineData("POST", "exports/xlsx")]
        [InlineData("GET", "reports/monthly")]
        [InlineData("POST", "reports/monthly/2026-12/finalize")]
        [InlineData("POST", "catalogs/materials")]
        [InlineData("GET", "admin/sessions")]
        [InlineData("PUT", "admin/role-mapping")]
        [InlineData("GET", "archives/capabilities")]
        public async Task An_operator_reaches_no_office_route(string method, string path)
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            Assert.Equal("forbidden_role", await f.ErrorAsync(method, path, new { }, 403));
            Assert.Empty(f.Http.All());
        }

        [Theory]
        [InlineData("GET", "workshop/board")]
        [InlineData("GET", "workshop/outbox")]
        [InlineData("POST", "workshop/outbox/2/dismiss")]
        public async Task Workshop_routes_are_for_operators_only(string method, string path)
        {
            using var f = new BridgeFixture();
            f.SignIn("mgr-1");
            Assert.Equal("forbidden_role", await f.ErrorAsync(method, path, new { }, 403));
            f.Api.SetBearerToken(null);
            Assert.Equal("session_expired", await f.ErrorAsync(method, path, new { }, 401));
            Assert.Empty(f.Http.All());
        }

        // ---- completion ----------------------------------------------------------------------------------------------

        [Fact]
        public async Task One_card_is_a_batch_of_one_with_the_values_core_loaded()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            JsonElement card = Pending(await f.SendAsync("GET", "workshop/board", null, 200))[0];

            JsonElement result = Results(await f.SendAsync("POST", $"orders/{Id(card)}/complete", new { expected_revision = Revision(card), expected_file_version = 99 }, 200)).Single();

            Assert.Equal("completed", Text(result, "status"));
            Assert.Equal(Revision(card) + 1, result.GetProperty("current_revision").GetInt64());
            JsonElement sent = JsonDocument.Parse(f.Http.Bodies("POST /api/orders/batch/complete").Single()).RootElement.GetProperty("items")[0];
            Assert.Equal(card.GetProperty("file_version").GetInt32(), sent.GetProperty("expected_file_version").GetInt32());
            Assert.Equal(Text(result, "client_op_id"), Text(sent, "client_op_id"));
            Assert.Equal(0, Count(await f.SendAsync("GET", "workshop/outbox", null, 200), "pending"));
            await BridgeFixture.WaitAsync(() => f.Pushed("local.refresh").Any(p => Text(p, "scope") == "workshop"), "board refresh");
        }

        [Fact]
        public async Task A_batch_answers_every_item_in_order_and_bad_batches_send_nothing()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            List<JsonElement> cards = Pending(await f.SendAsync("GET", "workshop/board", null, 200));

            // 4 belongs to another operator, the second card was seen at an older revision.
            List<JsonElement> results = Results(await f.SendAsync("POST", "orders/batch/complete",
                Batch((4, 2), (Id(cards[0]), Revision(cards[0])), (Id(cards[1]), Revision(cards[1]) + 5)), 200));

            Assert.Equal(new[] { "rejected", "completed", "conflict" }, results.Select(r => Text(r, "status")));
            Assert.Equal(new[] { "order_not_found", null, "revision_conflict" }, results.Select(r => Text(r, "error_code")));

            f.Http.Clear();
            Assert.Equal("validation_failed", await f.ErrorAsync("POST", "orders/batch/complete", Batch(), 400));
            Assert.Equal("validation_failed", await f.ErrorAsync("POST", "orders/batch/complete", Batch((2, 2), (2, 2)), 400));
            Assert.Equal("validation_failed", await f.ErrorAsync("POST", "orders/batch/complete",
                Batch(Enumerable.Range(1, 51).Select(i => ((long)i, 1L)).ToArray()), 400));
            f.DocumentAlive = false;
            Assert.Equal("stale_window", await f.ErrorAsync("POST", $"orders/{Id(cards[2])}/complete", new { expected_revision = Revision(cards[2]) }, 409));
            Assert.Empty(f.Http.Paths("POST "));
        }

        [Fact]
        public async Task A_manual_file_replaced_behind_the_same_revision_is_a_conflict_online_and_on_replay()
        {
            using var f = new BridgeFixture(data =>
            {
                foreach (OrderListItemResponse o in data.Orders.Where(o => o.Id is 2 or 3 or 8))
                {
                    o.PathSourceType = "manual";
                    o.FileRelPath = "Taimes/" + o.Code + ".tif";
                    o.FileGeneration = o.Id == 8 ? null : "gen-1";
                }
            });
            f.SignIn("op-1");
            Dictionary<long, long> revisions = Rows(await f.SendAsync("GET", "workshop/board", null, 200)).ToDictionary(Id, Revision);

            f.Away = true;
            JsonElement queued = Results(await f.SendAsync("POST", "orders/3/complete", new { expected_revision = revisions[3] }, 200)).Single();
            Assert.Equal("queued", Text(queued, "status"));
            f.Away = false;
            f.Data.Orders.Where(o => o.Id is 2 or 3).ToList().ForEach(o => o.FileGeneration = "gen-2");

            JsonElement online = Results(await f.SendAsync("POST", "orders/2/complete", new { expected_revision = revisions[2] }, 200)).Single();
            Assert.Equal("conflict", Text(online, "status"));
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready" });
            JsonElement outbox = await f.SendAsync("GET", "workshop/outbox", null, 200);
            Assert.Equal((0, 2), (Count(outbox, "pending"), Count(outbox, "conflicts")));

            // Without a known generation nothing may be pinned, so nothing is queued either.
            JsonElement unknown = Results(await f.SendAsync("POST", "orders/8/complete", new { expected_revision = revisions[8] }, 200)).Single();
            Assert.Equal(("rejected", "file_missing_for_operation"), (Text(unknown, "status"), Text(unknown, "error_code")));
        }

        [Fact]
        public async Task Without_a_connection_the_card_is_queued_on_disk_and_replayed_with_the_same_operation_id()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            List<JsonElement> cards = Pending(await f.SendAsync("GET", "workshop/board", null, 200));
            f.Away = true;

            JsonElement queued = Results(await f.SendAsync("POST", $"orders/{Id(cards[0])}/complete", new { expected_revision = Revision(cards[0]) }, 200)).Single();

            Assert.Equal("queued", Text(queued, "status"));
            Assert.True(File.Exists(f.OutboxPath("an.nv")));
            Assert.Equal(1, f.Pushed("local.outbox").Last().GetProperty("pending").GetInt32());
            f.Now = f.Now.AddSeconds(30);
            JsonElement board = await f.SendAsync("GET", "workshop/board", null, 200);
            Assert.True(board.GetProperty("offline").GetBoolean());
            JsonElement row = Rows(board).Single(r => Id(r) == Id(cards[0]));
            Assert.Equal("pending_sync", Text(row.GetProperty("outbox"), "state"));
            Assert.False(row.GetProperty("can_complete").GetBoolean());
            // Nothing verified about an order outside the working set, so nothing is queued.
            Assert.Equal("server_unreachable", Text(Results(await f.SendAsync("POST", "orders/4/complete", new { expected_revision = 2 }, 200)).Single(), "error_code"));

            f.Away = false;
            f.Http.Clear();
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready" });

            Assert.Contains(Text(queued, "client_op_id")!, f.Http.Bodies("POST /api/orders/batch/complete").Single());
            Assert.StartsWith("GET /api/auth/me", f.Http.All()[0]);
            Assert.Equal(0, f.Pushed("local.outbox").Last().GetProperty("pending").GetInt32());
            await BridgeFixture.WaitAsync(() => f.Data.Orders.Single(o => o.Id == Id(cards[0])).Status == "done", "order done");
        }

        [Fact]
        public async Task A_conflict_stays_until_the_operator_dismisses_it()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            JsonElement card = Pending(await f.SendAsync("GET", "workshop/board", null, 200))[0];
            f.Data.Orders.Single(o => o.Id == Id(card)).FileVersion++;

            Assert.Equal("conflict", Text(Results(await f.SendAsync("POST", $"orders/{Id(card)}/complete", new { expected_revision = Revision(card) }, 200)).Single(), "status"));
            Assert.Equal("conflict", Text((await f.SendAsync("GET", "workshop/outbox", null, 200)).GetProperty("items")[0], "state"));
            f.DocumentAlive = false;
            Assert.Equal("stale_window", await f.ErrorAsync("POST", $"workshop/outbox/{Id(card)}/dismiss", null, 409));
            f.DocumentAlive = true;

            Assert.Equal(0, Count(await f.SendAsync("POST", $"workshop/outbox/{Id(card)}/dismiss", null, 200), "conflicts"));
            Assert.Equal("not_found", await f.ErrorAsync("POST", $"workshop/outbox/{Id(card)}/dismiss", null, 404));
        }

        [Fact]
        public async Task In_a_network_known_to_be_wrong_a_completion_is_refused_not_queued()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            List<JsonElement> cards = Pending(await f.SendAsync("GET", "workshop/board", null, 200));
            f.Bridge.OnNetworkZoneRejected();
            f.Http.Clear();

            List<JsonElement> results = Results(await f.SendAsync("POST", "orders/batch/complete",
                Batch((Id(cards[0]), Revision(cards[0])), (Id(cards[1]), Revision(cards[1]))), 200));

            Assert.All(results, r => Assert.Equal(("rejected", "network_zone_forbidden"), (Text(r, "status"), Text(r, "error_code"))));
            Assert.Empty(f.Http.Paths("POST "));
            Assert.Empty(f.Workshop.Outbox!.Snapshot());
        }

        private static HttpResponseMessage WrongNetwork() =>
            StubHttpHandler.JsonResponse(HttpStatusCode.Forbidden, "{\"error_code\":\"network_zone_forbidden\",\"message\":\"x\"}");

        private static string Ds918(BridgeFixture f) => f.Pushed("local.nas_status").Select(s => Text(s, "ds918")).LastOrDefault() ?? "unknown";

        /// <summary>A file lands on the share, and longer than the watcher gathers events has passed.</summary>
        private static async Task DropFileAsync(BridgeFixture f)
        {
            File.WriteAllText(Path.Combine(f.Folder.Path, Guid.NewGuid().ToString("N") + ".tif"), "x");
            await Task.Delay(1000);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task The_share_is_left_alone_from_a_refused_network_until_the_server_accepts_it_again(bool byRequest)
        {
            using var f = new BridgeFixture();
            var asked = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var arrived = false;
            f.Probe.Result = path =>
            {
                asked.Enqueue(path);
                return path.Contains("PW-003") && !Volatile.Read(ref arrived) ? LocalSmbCheckResult.Missing : LocalSmbCheckResult.Exists;
            };
            f.SignIn("op-1");
            JsonElement board = await SettledBoardAsync(f);
            await BridgeFixture.WaitAsync(() => Ds918(f) == "online", "folder watched");
            await DropFileAsync(f);
            string[] watched = asked.Distinct().OrderBy(p => p).ToArray();
            Assert.Contains(watched, p => p.Contains("PW-003"));

            if (byRequest)
            {
                f.Reply = _ => WrongNetwork();
                await f.SendAsync("POST", $"orders/{Id(Pending(board)[0])}/complete", new { expected_revision = Revision(Pending(board)[0]) }, 200);
            }
            else
            {
                f.Bridge.OnNetworkZoneRejected();
            }
            while (asked.TryDequeue(out _))
            {
            }
            Volatile.Write(ref arrived, true);
            await DropFileAsync(f);
            Assert.Empty(asked);
            Assert.Equal("unknown", Ds918(f));

            f.Reply = null;
            f.Now += TimeSpan.FromSeconds(30);
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready" });

            await BridgeFixture.WaitAsync(() => Ds918(f) == "online" && watched.All(asked.Contains), "the same files checked again");
            Assert.All(Pending(await SettledBoardAsync(f)), r => Assert.Equal("exists", Text(r, "file_state")));
            int before = asked.Count;
            await DropFileAsync(f);
            Assert.True(asked.Count > before);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_session_does_not_touch_the_share_before_the_server_accepted_its_network(bool refused)
        {
            using var f = new BridgeFixture();
            f.Away = !refused;
            f.Reply = _ => WrongNetwork();
            f.SignIn("op-1");
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready" });
            f.Bridge.WorkshopRootChanged();
            await DropFileAsync(f);
            Assert.DoesNotContain(f.Pushed("local.nas_status"), s => Text(s, "ds918") != "unknown");

            f.Away = false;
            f.Reply = null;
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready" });
            await BridgeFixture.WaitAsync(() => Ds918(f) == "online", "folder watched");
            Assert.All(Pending(await SettledBoardAsync(f)), r => Assert.Equal("exists", Text(r, "file_state")));
        }

        [Theory]
        [InlineData("<html>nginx 10.1.2.3</html>", "server_unreachable")]
        [InlineData("{\"error_code\":\"internal_error\",\"message\":\"SQL secret\"}", "internal_error")]
        public async Task The_queue_keeps_an_error_code_never_the_text_of_a_server_or_gateway(string body, string code)
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            JsonElement card = Pending(await f.SendAsync("GET", "workshop/board", null, 200))[0];
            f.Reply = r => r.RequestUri.AbsolutePath == "/api/orders/batch/complete" ? StubHttpHandler.JsonResponse(HttpStatusCode.BadGateway, body) : null;
            await f.SendAsync("POST", $"orders/{Id(card)}/complete", new { expected_revision = Revision(card) }, 200);
            Assert.Equal(code, f.Workshop.Outbox!.Snapshot().Single().LastError);

            f.Reply = r => r.RequestUri.AbsolutePath == "/api/orders/batch/complete" ? StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                "{\"succeeded\":[],\"failed\":[{\"id\":" + Id(card) + ",\"status_code\":409,\"error_code\":\"revision_conflict\",\"message\":\"raw text\"}]}") : null;
            await f.Workshop.FlushOutboxAsync();
            Assert.Equal("revision_conflict", f.Workshop.Outbox!.Snapshot().Single().LastError);
        }

        [Theory]
        [InlineData(false, "Failed to persist workshop outbox before send: ")]
        [InlineData(true, "Could not update workshop outbox metadata: ")]
        public async Task A_queue_file_that_cannot_be_written_is_logged_without_its_path(bool afterSend, string message)
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            List<JsonElement> cards = Pending(await f.SendAsync("GET", "workshop/board", null, 200));
            f.Away = true;
            await f.SendAsync("POST", $"orders/{Id(cards[0])}/complete", new { expected_revision = Revision(cards[0]) }, 200);
            f.Away = false;
            FileStream? held = null;
            FileStream Hold() => held ??= new FileStream(f.OutboxPath("an.nv"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            f.Reply = r => r.RequestUri.AbsolutePath == "/api/orders/batch/complete" && Hold() is not null ? throw new HttpRequestException("away") : null;
            try
            {
                if (!afterSend)
                {
                    Hold();
                }
                await f.SendAsync("POST", $"orders/{Id(cards[1])}/complete", new { expected_revision = Revision(cards[1]) }, 200);
            }
            finally
            {
                held?.Dispose();
            }

            string line = File.ReadAllLines(Directory.GetFiles(f.Store.LogsDirectory, "printwork-*.log").Single()).Last(l => l.Contains(message));
            Assert.Matches("^[A-Za-z]+Exception$", line.Substring(line.IndexOf(message, StringComparison.Ordinal) + message.Length));
        }

        // ---- one owner of the queue file -----------------------------------------------------------------------------

        [Fact]
        public async Task While_the_wpf_shell_is_active_the_bridge_never_opens_the_queue_file()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1", open: false);
            var wpf = new OfflineOutboxService(f.Store, BridgeFixture.Deployment, "an.nv");

            Assert.False(f.Bridge.HasSession);
            Assert.Equal("forbidden_role", await f.ErrorAsync("GET", "workshop/board", null, 403));
            f.Bridge.OnStreamOpened();
            f.Bridge.OnFallbackPoll();
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready" });

            Assert.Null(f.Workshop.Outbox);
            Assert.True(wpf.CanSend);
            Assert.Empty(f.Http.All());
        }

        [Fact]
        public async Task A_wpf_shell_that_takes_over_during_a_send_keeps_every_entry()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            List<JsonElement> cards = Pending(await f.SendAsync("GET", "workshop/board", null, 200));
            var reached = new TaskCompletionSource<bool>();
            var release = new TaskCompletionSource<bool>();
            f.Http.Gate = async request =>
            {
                if (request.RequestUri.AbsolutePath == "/api/orders/batch/complete")
                {
                    reached.TrySetResult(true);
                    await release.Task;
                }
            };
            Task<JsonElement> sending = f.SendAsync("POST", $"orders/{Id(cards[0])}/complete", new { expected_revision = Revision(cards[0]) }, 200);
            await reached.Task;

            f.Bridge.CloseWorkshop();
            var wpf = new OfflineOutboxService(f.Store, BridgeFixture.Deployment, "an.nv");
            Assert.True(wpf.TryEnqueue(new[] { new OfflineOutboxItem { ClientOpId = "wpf-op", Username = "an.nv", OrderId = Id(cards[1]), QueuedAtMs = 5 } }));
            release.SetResult(true);
            await sending;

            List<OfflineOutboxItem> onDisk = new OfflineOutboxService(f.Store, BridgeFixture.Deployment, "an.nv").Snapshot();
            Assert.Equal(new[] { Id(cards[0]), Id(cards[1]) }.OrderBy(id => id), onDisk.Select(i => i.OrderId).OrderBy(id => id));
            Assert.Equal("forbidden_role", await f.ErrorAsync("GET", "workshop/board", null, 403));
        }

        [Fact]
        public void A_session_that_ends_while_its_workshop_opens_leaves_no_scope_behind()
        {
            using var f = new BridgeFixture();
            f.Native.WatchedRoot = _ =>
            {
                f.ClearLogin();
                return f.Folder.Path;
            };
            f.SignIn("op-1");
            Assert.Null(f.Workshop.Outbox);
            Assert.False(f.Bridge.HasSession);
        }

        // ---- leaving, hiding, revocation, 426 ------------------------------------------------------------------------

        private static async Task<JsonElement> QueueOneAsync(BridgeFixture f)
        {
            JsonElement card = Pending(await f.SendAsync("GET", "workshop/board", null, 200))[0];
            f.Away = true;
            JsonElement queued = Results(await f.SendAsync("POST", $"orders/{Id(card)}/complete", new { expected_revision = Revision(card) }, 200)).Single();
            Assert.Equal("queued", Text(queued, "status"));
            f.Away = false;
            return queued;
        }

        [Fact]
        public async Task A_slow_logout_never_touches_the_workshop_or_the_queue_of_the_next_operator()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            JsonElement left = await QueueOneAsync(f);
            var asked = new TaskCompletionSource<bool>();
            var release = new TaskCompletionSource<bool>();
            f.Http.Gate = async r =>
            {
                if (r.RequestUri.AbsolutePath == "/api/auth/logout")
                {
                    asked.TrySetResult(true);
                    await release.Task;
                }
            };
            f.Reply = r => r.RequestUri.AbsolutePath == "/api/auth/logout"
                ? StubHttpHandler.JsonResponse(HttpStatusCode.Unauthorized, "{\"error_code\":\"session_revoked\",\"message\":\"x\"}")
                : null;
            bool loginSawClosedScope = false;
            Task leaving = PrintWork.Desktop.App.LeaveSessionAsync(f.ClearLogin, () => loginSawClosedScope = f.Workshop.Outbox is null, () => f.Api.LogoutAsync());
            await asked.Task;
            Assert.True(loginSawClosedScope);

            f.SignInAs("binh.tv", "B", "operator");
            await QueueOneAsync(f);
            OfflineOutboxService? queue = f.Workshop.Outbox;
            f.ClearPushed();
            release.SetResult(true);
            await leaving;
            f.Bridge.OnSessionInvalidated();

            Assert.Same(queue, f.Workshop.Outbox);
            Assert.True(queue!.CanSend);
            Assert.Equal("binh.tv", queue.Username);
            Assert.Empty(f.Pushed("session_revoked"));
            Assert.All(Rows(await f.SendAsync("GET", "workshop/board", null, 200)), r => Assert.Equal("binh.tv", Text(r, "performer_username")));
            Assert.Equal(1, Count(await f.SendAsync("GET", "workshop/outbox", null, 200), "pending"));
            Assert.Equal(Text(left, "client_op_id"), new OfflineOutboxService(f.Store, BridgeFixture.Deployment, "an.nv").Snapshot().Single().ClientOpId);
        }

        [Fact]
        public async Task Hiding_the_window_keeps_the_queue_owner_and_the_queue_still_goes_out()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            await QueueOneAsync(f);
            OfflineOutboxService? queue = f.Workshop.Outbox;
            CloseWithX(f);
            f.Http.Clear();
            Assert.Same(queue, f.Workshop.Outbox);
            Assert.True(queue!.CanSend);

            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready" });
            Assert.Single(f.Http.Paths("POST /api/orders/batch/complete"));
            Assert.Empty(queue.Snapshot());
        }

        /// <summary>
        /// The X button of a signed-in window. No await in here: the form belongs to this thread, and closing it from another one waits for a
        /// message loop that a test does not have.
        /// </summary>
        private static void CloseWithX(BridgeFixture f)
        {
            SynchronizationContext? context = SynchronizationContext.Current;
            try
            {
                using var host = new LocalWebHost((_, _) => Task.FromResult(LocalResponse.NoContent()), new Dictionary<string, byte[]>(), string.Empty);
                using var windows = new HostWindowManager(host, f.Store, devTools: false) { HideOnClose = () => f.Bridge.HasSession };
                using var form = new NativeBridgeControllerTests.QuietForm();
                _ = windows.RunWindow(form, host.RegisterWindow(), () => Task.CompletedTask);
                form.Close();
                Assert.False(form.IsDisposed);
                Assert.False(windows.OnScreen); // new orders go to the tray from here on
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(context);
            }
        }

        [Fact]
        public async Task A_revoked_session_closes_the_workshop_before_anything_else_and_keeps_the_queue_file()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            JsonElement queued = await QueueOneAsync(f);
            bool closedFirst = false;
            // Subscribed after the bridge, like App's own handler.
            f.Api.SessionInvalidated += (_, _) => closedFirst = f.Workshop.Outbox is null && !f.Bridge.HasSession;
            f.Reply = _ => StubHttpHandler.JsonResponse(HttpStatusCode.Unauthorized, "{\"error_code\":\"session_revoked\",\"message\":\"x\"}");
            await f.SendAsync("GET", "orders/2", null, 401);

            Assert.True(closedFirst);
            Assert.Single(f.Pushed("session_revoked"));
            Assert.Equal(Text(queued, "client_op_id"), new OfflineOutboxService(f.Store, BridgeFixture.Deployment, "an.nv").Snapshot().Single().ClientOpId);
        }

        [Fact]
        public async Task A_mandatory_update_closes_the_workshop_at_once_and_nothing_is_sent_behind_the_gate()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            JsonElement queued = await QueueOneAsync(f);
            var updates = new UpdateService(f.Api, f.Store);
            var backend = new CoreBridgeBackend(f.Api, f.Store, updates, () => null, () => { }, office: f.Bridge);
            f.Http.Clear();

            updates.MarkUpgradeRequired();

            Assert.Null(f.Workshop.Outbox);
            Assert.True(backend.IsUpdateRequired);
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready" });
            f.Bridge.OnFallbackPoll();
            Assert.Empty(f.Http.All());
            Assert.Equal(Text(queued, "client_op_id"), new OfflineOutboxService(f.Store, BridgeFixture.Deployment, "an.nv").Snapshot().Single().ClientOpId);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Closing_the_window_with_queued_completions_loses_none_of_them(bool restart)
        {
            using var folder = new TempDirScope();
            string op;
            using (var f = new BridgeFixture(folder: folder))
            {
                f.SignIn("op-1");
                op = Text(await QueueOneAsync(f), "client_op_id")!;
                // Chrome --app= closes for real: the document is gone, the process and its session stay in the tray.
                f.DocumentAlive = false;
                if (!restart)
                {
                    f.Bridge.OnFallbackPoll();
                    await BridgeFixture.WaitAsync(() => f.Workshop.Outbox!.Snapshot().Count == 0, "queue sent");
                    Assert.Contains(op, f.Http.Bodies("POST /api/orders/batch/complete").Last());
                    return;
                }
            }
            using var next = new BridgeFixture(folder: folder);
            next.SignIn("op-1");
            Assert.Equal(1, Count(await next.SendAsync("GET", "workshop/outbox", null, 200), "pending"));
            await next.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready" });
            Assert.Contains(op, next.Http.Bodies("POST /api/orders/batch/complete").Single());
            Assert.Empty(next.Workshop.Outbox!.Snapshot());
        }

        // ---- offline start, logout -----------------------------------------------------------------------------------

        [Fact]
        public async Task An_offline_start_shows_the_saved_rows_and_logout_leaves_nothing_for_the_next_operator()
        {
            using var folder = new TempDirScope();
            using (var online = new BridgeFixture(folder: folder))
            {
                online.SignIn("op-1");
                await online.SendAsync("GET", "workshop/board", null, 200);
                await online.SendAsync("GET", "orders/2", null, 200);
            }
            using var f = new BridgeFixture(folder: folder) { Away = true };
            f.SignIn("op-1");

            JsonElement board = await f.SendAsync("GET", "workshop/board", null, 200);
            Assert.Equal(7, Rows(board).Count);
            Assert.True(board.GetProperty("offline").GetBoolean());
            JsonElement calendar = await f.SendAsync("GET", "orders", null, 200);
            Assert.False(calendar.GetProperty("complete").GetBoolean());
            Assert.Equal(JsonValueKind.Null, calendar.GetProperty("load_id").ValueKind);
            JsonElement detail = await f.SendAsync("GET", "orders/2", null, 200);
            Assert.True(detail.GetProperty("offline").GetBoolean());
            Assert.NotEqual(0, detail.GetProperty("events").GetArrayLength());
            Assert.NotEqual(0, (await f.SendAsync("GET", "catalogs", null, 200)).GetProperty("printers").GetArrayLength());

            f.Api.SetBearerToken(null);
            f.Bridge.EndSession();
            Assert.Equal("session_expired", await f.ErrorAsync("GET", "workshop/board", null, 401));
            Assert.Null(f.Workshop.Outbox);
            f.SignIn("op-1");
            f.Bridge.CloseWorkshop();
            Assert.Equal("forbidden_role", await f.ErrorAsync("GET", "orders/2", null, 403));
        }

        [Fact]
        public async Task The_fallback_poll_brings_an_offline_board_back_and_tells_the_page()
        {
            using var f = new BridgeFixture { Away = true };
            f.SignIn("op-1");
            Assert.Empty(Rows(await f.SendAsync("GET", "workshop/board", null, 200)));
            await BridgeFixture.WaitAsync(() => f.Pushed("local.refresh").Any(p => Text(p, "scope") == "workshop"), "offline news"); // or it comes after the clear and passes for the poll
            f.Away = false;
            f.ClearPushed();

            f.Bridge.OnFallbackPoll();

            await BridgeFixture.WaitAsync(() => f.Pushed("local.refresh").Any(p => Text(p, "scope") == "workshop"), "refresh");
            JsonElement board = await f.SendAsync("GET", "workshop/board", null, 200);
            Assert.False(board.GetProperty("offline").GetBoolean());
            Assert.Equal(7, Rows(board).Count);
        }

        [Fact]
        public async Task A_refused_network_zone_is_a_waiting_board_not_an_empty_one()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            await f.SendAsync("GET", "workshop/board", null, 200);
            f.Now = f.Now.AddSeconds(30);
            f.Reply = r => r.RequestUri.AbsolutePath == "/api/orders"
                ? StubHttpHandler.JsonResponse(HttpStatusCode.Forbidden, "{\"error_code\":\"network_zone_forbidden\",\"message\":\"x\"}")
                : null;
            JsonElement board = await f.SendAsync("GET", "workshop/board", null, 200);
            Assert.True(board.GetProperty("waiting_workshop_route").GetBoolean());
            Assert.Equal(7, Rows(board).Count);
        }

        // ---- alerts, files, layout -----------------------------------------------------------------------------------

        [Fact]
        public async Task An_alert_reaches_the_page_once_marks_the_card_and_goes_with_the_opened_detail()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            await f.SendAsync("GET", "workshop/board", null, 200);
            f.Data.Orders.Single(o => o.Id == 2).SeenAt = null;
            var alert = new ServerEventMessage { Type = "order_urgent_alert", OrderId = 2, EventId = 40, AlertKind = "file_replaced" };
            await f.Bridge.HandleServerEventAsync(alert);
            await f.Bridge.HandleServerEventAsync(alert);
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "order_urgent_alert", OrderId = 999, EventId = 41 });

            Assert.Equal(2, f.Pushed("order_urgent_alert").Count);
            JsonElement board = await f.SendAsync("GET", "workshop/board", null, 200);
            Assert.True(Rows(board).Single(r => Id(r) == 2).GetProperty("urgent").GetBoolean());
            Assert.Equal(999, board.GetProperty("hidden_alert_order_ids")[0].GetInt64());
            Assert.Empty(f.Http.Paths("POST /api/orders/2/seen"));

            await f.SendAsync("POST", "orders/2/seen", new { expected_file_version = 1 }, 200);
            Assert.Single(f.Http.Paths("POST /api/orders/2/seen"));
            Assert.False(Rows(await f.SendAsync("GET", "workshop/board", null, 200)).Single(r => Id(r) == 2).GetProperty("urgent").GetBoolean());
        }

        [Fact]
        public async Task New_orders_are_told_once_and_never_for_what_was_there_at_sign_in()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            var told = new List<List<long>>();
            string text = string.Empty;
            f.Bridge.NewOrders += list =>
            {
                text = OfficeBridge.NewOrdersText(DesktopLocalizationProvider.Instance, list);
                told.Add(list.Select(o => o.Id).ToList());
            };
            await f.SendAsync("GET", "workshop/board", null, 200);
            Assert.Empty(told);
            async Task GiveAsync(string user, params long[] ids)
            {
                f.Data.Orders.Where(o => ids.Contains(o.Id)).ToList().ForEach(o =>
                {
                    o.PerformerUsername = user;
                    o.Revision++;
                });
                f.ClearPushed();
                await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed", OrderIds = ids.ToList() });
                await BridgeFixture.WaitAsync(() => f.Pushed("local.refresh").Any(p => Text(p, "scope") == "workshop"), "refresh");
            }

            // 4 is over already: nothing to print. 2 was on the board and only changed.
            await GiveAsync("an.nv", 2, 4, 7);
            await BridgeFixture.WaitAsync(() => told.Count == 1, "news");
            Assert.Equal(new long[] { 7 }, told.Single());
            OrderListItemResponse order = f.Data.Orders.Single(o => o.Id == 7);
            Assert.Contains(order.Code, text);
            Assert.Contains(order.CustomerName!, text);

            await GiveAsync("binh.tv", 7);
            Assert.Single(told);
            await GiveAsync("an.nv", 7);
            await BridgeFixture.WaitAsync(() => told.Count == 2, "news");
            Assert.Equal(2, told.Count);
            Assert.Equal(DesktopLocalizationProvider.Instance.Format(LocalizationKeys.KanbanNewOrders, 2),
                OfficeBridge.NewOrdersText(DesktopLocalizationProvider.Instance, new[] { order, order }));

            // The next account starts without news as well.
            f.ClearLogin();
            f.SignIn("op-1");
            await f.SendAsync("GET", "workshop/board", null, 200);
            Assert.Equal(2, told.Count);
        }

        [Theory]
        [InlineData(5)]
        [InlineData(999)]
        public async Task An_opened_alert_stays_gone_for_orders_the_server_no_longer_marks_as_seen(long orderId)
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            await f.SendAsync("GET", "workshop/board", null, 200);
            ServerEventMessage Alert(long eventId) => new() { Type = "order_urgent_alert", OrderId = orderId, EventId = eventId, AlertKind = "file_replaced" };
            async Task<bool> RaisedAsync()
            {
                JsonElement board = await f.SendAsync("GET", "workshop/board", null, 200);
                return Rows(board).Any(r => r.GetProperty("urgent").GetBoolean()) || board.GetProperty("hidden_alert_order_ids").GetArrayLength() != 0;
            }
            await f.Bridge.HandleServerEventAsync(Alert(40));
            Assert.True(await RaisedAsync());

            await f.SendAsync("POST", $"orders/{orderId}/seen", new { expected_file_version = 1 }, orderId == 5 ? 200 : 404);
            Assert.False(await RaisedAsync());
            Assert.Empty(f.Http.Paths("POST "));
            // The dismissal holds for that event; the next one is news again.
            await f.Bridge.HandleServerEventAsync(Alert(40));
            Assert.False(await RaisedAsync());
            await f.Bridge.HandleServerEventAsync(Alert(41));
            Assert.True(await RaisedAsync());
        }

        [Fact]
        public async Task Operator_events_without_ids_reload_the_board()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            await f.SendAsync("GET", "workshop/board", null, 200);
            f.Data.Orders.Single(o => o.Id == 2).CustomerName = "Changed";
            f.ClearPushed();

            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed", TargetUsername = "an.nv" });

            await BridgeFixture.WaitAsync(() => f.Pushed("local.refresh").Any(p => Text(p, "scope") == "workshop"), "refresh");
            Assert.Equal("Changed", Text(Rows(await f.SendAsync("GET", "workshop/board", null, 200)).Single(r => Id(r) == 2), "customer"));
        }

        [Fact]
        public async Task Files_open_from_the_workshop_share_also_without_a_connection()
        {
            using var f = new BridgeFixture();
            var opened = new List<VerifiedSmbTarget>();
            f.Native.Open = (target, _, _) =>
            {
                opened.Add(target);
                return Task.FromResult(SmbOpenResult.Opened);
            };
            f.SignIn("op-1");
            await f.SendAsync("GET", "workshop/board", null, 200);
            await f.SendAsync("POST", "smb/open", new { order_id = 2, file_version = 1 }, 204);
            f.Away = true;
            await f.SendAsync("POST", "smb/reveal", new { order_id = 2, file_version = 1 }, 204);

            Assert.Equal(2, opened.Count);
            Assert.All(opened, t => Assert.StartsWith(@"\\192.168.1.10\SanXuat\", t.FullPath));
            Assert.Equal("file_version_conflict", await f.ErrorAsync("POST", "smb/open", new { order_id = 2, file_version = 7 }, 409));
            Assert.Equal("validation_failed", await f.ErrorAsync("POST", "smb/open", new { rel_path = "QA/poster-01.tif" }, 400));
        }

        [Fact]
        public async Task Board_and_detail_say_when_the_catalogs_could_not_be_read()
        {
            using var f = new BridgeFixture();
            bool down = true;
            f.Reply = r => down && r.RequestUri.AbsolutePath.StartsWith("/api/catalogs/", StringComparison.Ordinal)
                ? StubHttpHandler.JsonResponse(HttpStatusCode.ServiceUnavailable, "{\"error_code\":\"internal_error\",\"message\":\"x\"}") : null;
            static bool Unavailable(JsonElement e) => e.TryGetProperty("catalogs_unavailable", out JsonElement v) && v.GetBoolean();
            f.SignIn("op-1");
            Assert.True(Unavailable(await f.SendAsync("GET", "orders/2", null, 200)));
            JsonElement board = await f.SendAsync("GET", "workshop/board", null, 200);
            Assert.True(Unavailable(board));
            Assert.NotEmpty(Rows(board));

            // Opening an order reads them again, so its names are right without a board load.
            down = false;
            Assert.False(Unavailable(await f.SendAsync("GET", "orders/2", null, 200)));
            Assert.False(Unavailable(await f.SendAsync("GET", "workshop/board", null, 200)));
        }

        [Fact]
        public async Task Kanban_choices_are_kept_for_operators_and_checked()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            object Kanban(string group, string column, string mode = "compact", params object?[] own) => new
            {
                patch = new
                {
                    kanban = new
                    {
                        group_by = group, sort_by = "delivery_at", sort_direction = "asc", collapsed_columns = new[] { column },
                        collapsed_groups = new[] { "ready:printer:TAIMES" }, pinned_order_ids = new[] { 8, 2 },
                        card_mode = mode, card_modes = own,
                    },
                },
            };
            await f.SendAsync("PUT", "ui-layout", Kanban("printer", "cancelled"), 200);
            JsonElement kanban = (await f.SendAsync("GET", "ui-layout", null, 200)).GetProperty("kanban");
            Assert.Equal("printer", Text(kanban, "group_by"));
            Assert.Equal(new long[] { 8, 2 }, kanban.GetProperty("pinned_order_ids").EnumerateArray().Select(e => e.GetInt64()));
            await f.SendAsync("PUT", "ui-layout", Kanban("secret", "cancelled"), 400);
            await f.SendAsync("PUT", "ui-layout", Kanban("printer", "draft"), 400);
            await f.SendAsync("PUT", "ui-layout", Kanban("printer", "cancelled", "tiny"), 400);
            await f.SendAsync("PUT", "ui-layout", Kanban("printer", "cancelled", "full", new { order_id = 8, mode = "tiny" }), 400);
            await f.SendAsync("PUT", "ui-layout", Kanban("printer", "cancelled", "full", new { order_id = 0, mode = "header" }), 400);
            await f.SendAsync("PUT", "ui-layout", Kanban("printer", "cancelled", "full", new object?[] { null }), 400);
            kanban = (await f.SendAsync("GET", "ui-layout", null, 200)).GetProperty("kanban");
            Assert.Equal("compact", Text(kanban, "card_mode"));
            await f.SendAsync("PUT", "ui-layout", new { patch = new { kanban = new { group_by = "none" } } }, 400);

            f.SignIn("coord-1");
            Assert.False((await f.SendAsync("GET", "ui-layout", null, 200)).TryGetProperty("kanban", out _));
            await f.SendAsync("PUT", "ui-layout", Kanban("printer", "cancelled"), 400);
        }

        [Fact]
        public async Task The_kinds_of_the_cards_belong_to_the_account_and_reset_with_its_layout()
        {
            using var f = new BridgeFixture();
            object Cards(string mode, params object[] own) => new
            {
                patch = new
                {
                    kanban = new
                    {
                        group_by = "none", sort_by = "updated_at", sort_direction = "desc", collapsed_columns = new string[0],
                        collapsed_groups = new string[0], pinned_order_ids = new long[0], card_mode = mode, card_modes = own,
                    },
                },
            };
            async Task<string> Kinds()
            {
                JsonElement kanban = (await f.SendAsync("GET", "ui-layout", null, 200)).GetProperty("kanban");
                return Text(kanban, "card_mode") + ":" + string.Join(",", kanban.GetProperty("card_modes").EnumerateArray().Select(m => m.GetProperty("order_id") + "=" + Text(m, "mode")));
            }

            f.SignIn("op-1");
            Assert.Equal("full:", await Kinds());
            await f.SendAsync("PUT", "ui-layout", Cards("header", new { order_id = 8, mode = "full" }, new { order_id = 2, mode = "compact" }), 200);
            f.SignInAs("binh.tq", "Binh", "operator");
            Assert.Equal("full:", await Kinds());
            await f.SendAsync("PUT", "ui-layout", Cards("compact", new { order_id = 8, mode = "header" }), 200);
            f.SignIn("op-1");
            Assert.Equal("header:8=full,2=compact", await Kinds());

            await f.SendAsync("DELETE", "ui-layout", null, 200);
            Assert.Equal("full:", await Kinds());
            f.SignInAs("binh.tq", "Binh", "operator");
            Assert.Equal("compact:8=header", await Kinds());

            await f.SendAsync("PUT", "ui-layout", Cards("full", Enumerable.Range(1, 201).Select(id => (object)new { order_id = id, mode = "header" }).ToArray()), 200);
            List<string> kept = (await Kinds()).Substring("full:".Length).Split(',').ToList();
            Assert.Equal((200, "2=header", "201=header"), (kept.Count, kept[0], kept[199])); // the oldest one went
        }
    }
}
