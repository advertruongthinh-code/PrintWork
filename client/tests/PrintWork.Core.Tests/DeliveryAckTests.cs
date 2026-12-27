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
using Xunit;

namespace PrintWork.Core.Tests
{
    /// <summary>Delivery milestones (ADR #211): what the server says about a delivery and the acks this PC sends.</summary>
    public sealed class DeliveryAckTests
    {
        private static readonly Guid DeploymentId = Guid.Parse("22222222-2222-2222-2222-222222222222");

        private const string MyDelivery =
            "{\"delivery_id\":\"d-1\",\"delivery_seq\":2,\"file_version\":3,\"state\":\"sent\",\"sent_at\":1798190000000," +
            "\"received_at\":null,\"seen_at\":null,\"seen_queued_offline\":false}";
        private const string Summary =
            "{\"delivery_seq\":2,\"sent_at\":1798190000000,\"target_device_count\":2,\"received_device_count\":1,\"seen_device_count\":0," +
            "\"first_received_at\":1798190004000,\"first_seen_at\":null,\"seen_queued_offline\":false,\"aggregate_state\":\"received\",\"wave_reason\":\"file_replaced\"}";

        [Fact]
        public void Order_rows_and_details_carry_the_delivery_fields_and_an_older_server_leaves_them_empty()
        {
            OrderDetailResponse detail = Read<OrderDetailResponse>(
                "{\"order\":{\"id\":7,\"delivery_seq\":2,\"last_dispatched_at\":1798190000000},\"delivery_summary\":" + Summary +
                ",\"my_delivery\":" + MyDelivery + ",\"deliveries\":[{\"device_id\":\"PC-01\",\"state\":\"received\",\"sent_at\":1798190000000," +
                "\"received_at\":1798190004000,\"seen_at\":null,\"seen_queued_offline\":false,\"performer_username\":\"in01\"}]}");
            Assert.Equal(1798190004000, Assert.Single(detail.Deliveries).ReceivedAt);

            // A row read alone replaces the one of the list, so nothing may get lost on the way.
            OrderListItemResponse row = OrderSnapshotStore.ToListItem(detail);
            Assert.Equal(2, row.DeliverySeq);
            Assert.Equal(1798190000000, row.LastDispatchedAt);
            Assert.Equal("received", row.DeliverySummary!.AggregateState);
            Assert.Equal((1, 2, "file_replaced"), (row.DeliverySummary.ReceivedDeviceCount, row.DeliverySummary.TargetDeviceCount, row.DeliverySummary.WaveReason));
            Assert.Equal(("d-1", 2, 3, "sent"), (row.MyDelivery!.DeliveryId, row.MyDelivery.DeliverySeq, row.MyDelivery.FileVersion, row.MyDelivery.State));

            OrderDetailResponse old = Read<OrderDetailResponse>("{\"order\":{\"id\":7}}");
            Assert.Null(old.Order.DeliverySeq);
            Assert.Null(old.MyDelivery);
            Assert.Null(old.DeliverySummary);
            Assert.Empty(old.Deliveries);
        }

        [Fact]
        public async Task The_ack_call_names_deployment_and_device_and_reads_one_result_per_item()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            string? deployment = null;
            string? device = null;
            using var handler = new StubHttpHandler((req, _) =>
            {
                deployment = req.Headers.GetValues("X-PrintWork-Deployment-Id").Single();
                device = req.Headers.GetValues("X-PrintWork-Device-Id").Single();
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                    "{\"results\":[{\"delivery_id\":\"d-1\",\"milestone\":\"seen\",\"status\":\"rejected\",\"ignored_stale\":false,\"revision\":null," +
                    "\"current_file_version\":null,\"current_delivery_seq\":null,\"status_code\":403,\"error_code\":\"delivery_device_mismatch\",\"message\":\"x\"}]}");
            });
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);

            DeliveryAckResponse reply = await api.AckDeliveriesAsync(new[]
            {
                new DeliveryAckItem { DeliveryId = "d-1", OrderId = 7, DeliverySeq = 2, FileVersion = 3, Milestone = "seen", QueuedOffline = true },
            });

            DeliveryAckResult result = Assert.Single(reply.Results);
            Assert.Equal(("rejected", 403, "delivery_device_mismatch"), (result.Status, result.StatusCode, result.ErrorCode));
            Assert.Equal("/api/deliveries/ack", Assert.Single(handler.Requests).PathAndQuery);
            Assert.Equal("{\"items\":[{\"delivery_id\":\"d-1\",\"order_id\":7,\"delivery_seq\":2,\"file_version\":3,\"milestone\":\"seen\",\"queued_offline\":true}]}",
                handler.Requests[0].Body);
            Assert.Equal(DeploymentId.ToString("D"), deployment);
            Assert.Equal(store.LoadConfig().DeviceId, device);
        }

        // ---- received ------------------------------------------------------------------------------------------------

        [Fact]
        public async Task Received_goes_out_once_for_pending_orders_still_marked_sent_in_batches_of_50()
        {
            using var f = new Server();
            var rows = Enumerable.Range(1, 60).Select(i => Row(i)).ToList();
            rows.Add(Row(61, state: "received"));
            rows.Add(Row(62, state: "seen"));
            rows.Add(Row(63, status: "done"));
            var plain = Row(64);
            plain.MyDelivery = null;
            rows.Add(plain);

            f.Fail = _ => StubHttpHandler.JsonResponse(HttpStatusCode.BadGateway, "{}");
            await f.Service.AckReceivedAsync(rows);
            Assert.Single(f.Acks);
            f.Fail = null;
            f.Acks.Clear();

            await f.Service.AckReceivedAsync(rows);
            await f.Service.AckReceivedAsync(rows);

            Assert.Equal(new[] { 50, 10 }, f.Acks.Select(a => a.Count));
            Assert.Equal(Enumerable.Range(1, 60).Select(i => "d-" + i), f.Acks.SelectMany(a => a).Select(i => i.DeliveryId));
            Assert.All(f.Acks.SelectMany(a => a), i => Assert.Equal(("received", false, 1), (i.Milestone, i.QueuedOffline, i.DeliverySeq)));
        }

        [Fact]
        public async Task Reconnecting_acks_received_before_completions_and_a_failed_ack_stops_neither_them_nor_the_alerts()
        {
            using var f = new Server();
            f.Rows.Add(Row(1));
            f.Store.SaveOfflineOutbox(DeploymentId, "in01", new List<OfflineOutboxItem>
            {
                new() { ClientOpId = "op-1", Username = "in01", OrderId = 9, ExpectedRevision = 1, ExpectedFileVersion = 1, SyncState = OfflineOutboxItem.SyncStatePending },
            });
            f.Attach();
            await f.Service.MarkSeenAsync(Opened(2), "in01", 1, offline: true);
            f.Fail = _ => StubHttpHandler.JsonResponse(HttpStatusCode.InternalServerError, "{}");
            await f.Service.OnStreamReadyAsync("in01", 10, () => f.Service.AckReceivedAsync(f.Rows));
            Assert.Equal(new[] { "me", "ack seen", "ack received", "complete" }, f.Calls);
            Assert.True(f.Service.HasWaitingAcks);

            f.Calls.Clear();
            WorkshopStreamReadyResult ready = await f.Service.OnStreamReadyAsync("in01", 12, () => throw new HttpRequestException("away"));
            Assert.Equal(new[] { "me", "ack seen", "alerts" }, f.Calls);
            Assert.Equal(new long[] { 5 }, ready.NewUrgentOrderIds);
        }

        [Theory]
        [InlineData(401, "invalid_token")]
        [InlineData(403, "network_zone_forbidden")]
        [InlineData(409, "deployment_mismatch")]
        [InlineData(426, "client_upgrade_required")]
        public async Task A_refusal_of_this_session_or_network_pauses_the_acks_until_the_connection_is_checked_again(int status, string code)
        {
            using var f = new Server();
            f.Fail = _ => StubHttpHandler.JsonResponse((HttpStatusCode)status, "{\"error_code\":\"" + code + "\",\"message\":\"x\"}");
            await f.Service.AckReceivedAsync(Enumerable.Range(1, 60).Select(i => Row(i)));
            f.Fail = null;
            int refused = f.Acks.Count;
            await f.Service.AckReceivedAsync(new[] { Row(1) });
            Assert.Equal(refused, f.Acks.Count);
            Assert.True(f.Service.HasWaitingAcks);

            f.Service.ResumeAcks();
            await f.Service.AckReceivedAsync(new[] { Row(1) });
            Assert.Equal(refused + 1, f.Acks.Count);
        }

        [Fact]
        public async Task The_board_acks_what_it_loads_also_through_events_and_the_fallback_poll()
        {
            using var f = new BridgeFixture(d => Give(d, 2));
            f.SignIn("op-1");
            await f.SendAsync("GET", "workshop/board", null, 200);
            await BridgeFixture.WaitAsync(() => f.Data.Orders.Single(o => o.Id == 2).MyDelivery!.State == "received", "ack of the board");

            Give(f.Data, 3);
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed", OrderIds = new List<long> { 3 } });
            await BridgeFixture.WaitAsync(() => f.Data.Orders.Single(o => o.Id == 3).MyDelivery!.State == "received", "ack of the event");

            Give(f.Data, 8);
            f.Bridge.OnFallbackPoll();
            await BridgeFixture.WaitAsync(() => f.Data.Orders.Single(o => o.Id == 8).MyDelivery!.State == "received", "ack of the poll");
            Assert.All(f.Http.Bodies("POST /api/deliveries/ack"), b => Assert.DoesNotContain("seen", b));
        }

        [Fact]
        public async Task Reconnecting_tells_received_when_this_PC_has_saved_the_order_and_before_the_completions()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            JsonElement board = await f.SendAsync("GET", "workshop/board", null, 200);
            JsonElement card = board.GetProperty("rows").EnumerateArray().First(r => r.GetProperty("status").GetString() is "ready" or "sync" && r.GetProperty("id").GetInt64() != 2);
            f.Away = true;
            await f.SendAsync("POST", $"orders/{card.GetProperty("id").GetInt64()}/complete", new { expected_revision = card.GetProperty("revision").GetInt64() }, 200);
            f.Away = false;
            Give(f.Data, 2);
            var saved = new List<bool>();
            var answered = new List<string>();
            f.Http.Gate = r => r.RequestUri.AbsolutePath == "/api/deliveries/ack" ? Task.Delay(100) : Task.CompletedTask;
            f.Reply = r =>
            {
                if (r.Method == HttpMethod.Post)
                {
                    answered.Add(r.RequestUri.AbsolutePath);
                }
                if (r.RequestUri.AbsolutePath == "/api/deliveries/ack")
                {
                    saved.Add(f.Store.LoadOrdersCache(BridgeFixture.Deployment, "an.nv").Items!.Any(o => o.MyDelivery?.DeliveryId == "d-2"));
                }
                return null;
            };
            f.Http.Clear();
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready" });
            Assert.True(Assert.Single(saved));
            Assert.Equal(new[] { "/api/deliveries/ack", "/api/orders/batch/complete" }, answered);
        }

        [Fact]
        public async Task Changing_between_stream_and_poll_repeats_no_mark()
        {
            using var f = new BridgeFixture(d => Give(d, 2));
            f.SignIn("op-1");
            var ready = new ServerEventMessage { Type = "stream_ready" };
            await f.Bridge.HandleServerEventAsync(ready);
            await f.SendAsync("POST", "orders/2/seen", new { expected_file_version = 1, delivery_id = "d-2" }, 200);
            f.Bridge.OnFallbackPoll();
            await f.Bridge.HandleServerEventAsync(ready);
            f.Bridge.OnFallbackPoll();
            await f.Bridge.HandleServerEventAsync(ready);
            Assert.Equal(new[] { "received", "seen" }, f.Http.Bodies("POST /api/deliveries/ack").Select(b => Read<DeliveryAckRequest>(b).Items.Single().Milestone));
        }

        // ---- another try -----------------------------------------------------------------------------------------------

        [Theory]
        [InlineData(502, "x")]
        [InlineData(403, "network_zone_forbidden")]
        public async Task An_ack_that_failed_goes_out_again_after_15_s_with_one_try_waiting_at_most(int status, string code)
        {
            using var f = new BridgeFixture(d => { Give(d, 2); Give(d, 3); });
            f.SignIn("op-1");
            f.Reply = r => r.RequestUri.AbsolutePath == "/api/deliveries/ack"
                ? StubHttpHandler.JsonResponse((HttpStatusCode)status, "{\"error_code\":\"" + code + "\",\"message\":\"x\"}")
                : null;
            await f.SendAsync("GET", "workshop/board", null, 200);
            await BridgeFixture.WaitAsync(() => f.Retries.Count == 1, "first wait");
            await f.SendAsync("POST", "orders/2/seen", new { expected_file_version = 1, delivery_id = "d-2" }, 200);
            Assert.Single(f.Retries);
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed", OrderIds = new List<long> { 2 } });
            await f.Workshop.FlushSeenAcksAsync(); // acks go one after the other: those of the steps above are over

            f.Http.Clear();
            f.Retries[0].SetResult(true);
            await BridgeFixture.WaitAsync(() => f.Retries.Count == 2, "second wait");
            string[] sent = f.Http.All().ToArray();
            Assert.True(sent.Length is 2 or 3, string.Join(", ", sent)); // the session and at most one ack of each kind: no rows, no catalogs

            f.Reply = null;
            f.Retries[1].SetResult(true);
            await BridgeFixture.WaitAsync(() => !f.Workshop.HasWaitingAcks, "acks");
            Assert.Equal("seen", f.Data.Orders.Single(o => o.Id == 2).MyDelivery!.State);
            Assert.Equal("received", f.Data.Orders.Single(o => o.Id == 3).MyDelivery!.State);
            Assert.Equal(2, f.Retries.Count);
        }

        [Fact]
        public async Task A_lone_seen_that_failed_while_the_stream_is_up_goes_out_again()
        {
            using var f = new BridgeFixture(d => Give(d, 2));
            f.SignIn("op-1");
            f.Bridge.SetLive(true);
            // The connection reads the board twice; the second read ends with an ack that starts the wait as well, so it is held.
            var held = new TaskCompletionSource<bool>();
            int boards = 0;
            f.Http.Gate = r => r.RequestUri.AbsolutePath == "/api/orders" && Interlocked.Increment(ref boards) > 1 ? held.Task : Task.CompletedTask;
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready" });
            f.Reply = r => r.RequestUri.AbsolutePath == "/api/deliveries/ack" ? StubHttpHandler.JsonResponse(HttpStatusCode.BadGateway, "{}") : null;
            await f.SendAsync("POST", "orders/2/seen", new { expected_file_version = 1, delivery_id = "d-2" }, 200);
            f.Reply = null;
            Assert.Single(f.Retries).SetResult(true);
            await BridgeFixture.WaitAsync(() => f.Data.Orders.Single(o => o.Id == 2).MyDelivery!.SeenAt is not null, "seen of the retry");
            held.SetResult(true);
        }

        [Fact]
        public async Task An_older_server_that_calls_the_mark_stale_keeps_the_alert()
        {
            using var f = new BridgeFixture();
            f.SignIn("op-1");
            f.Data.Orders.Single(o => o.Id == 2).SeenAt = null;
            await f.SendAsync("GET", "workshop/board", null, 200);
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "order_urgent_alert", OrderId = 2, EventId = 40, AlertKind = "file_replaced" });
            f.Reply = r => r.RequestUri.AbsolutePath == "/api/orders/2/seen"
                ? StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"order_id\":2,\"file_version\":2,\"seen_at\":null,\"revision\":9,\"ignored_stale\":true}")
                : null;
            await f.SendAsync("POST", "orders/2/seen", new { expected_file_version = 1 }, 200);
            Assert.Contains(2, f.Workshop.UrgentAlertOrderIds);
            f.Reply = null;
            await f.SendAsync("POST", "orders/2/seen", new { expected_file_version = 1 }, 200);
            Assert.DoesNotContain(2, f.Workshop.UrgentAlertOrderIds);
        }

        [Fact]
        public async Task Signing_out_ends_the_wait_and_a_poll_takes_its_place()
        {
            using var f = new BridgeFixture(d => Give(d, 2));
            f.SignIn("op-1");
            f.Reply = r => r.RequestUri.AbsolutePath == "/api/deliveries/ack" ? StubHttpHandler.JsonResponse(HttpStatusCode.BadGateway, "{}") : null;
            await f.SendAsync("GET", "workshop/board", null, 200);
            await BridgeFixture.WaitAsync(() => f.Retries.Count == 1, "first wait");
            f.Bridge.OnFallbackPoll();
            await BridgeFixture.WaitAsync(() => f.Retries.Count == 2, "wait after the poll");
            Assert.True(f.Retries[0].Task.IsCanceled);

            f.ClearLogin();
            Assert.True(f.Retries[1].Task.IsCanceled);
            Assert.False(f.Workshop.HasWaitingAcks);
        }

        // ---- seen ----------------------------------------------------------------------------------------------------

        private static OrderDetailResponse Opened(long id, int version = 1, long? seenHere = null, long? seenAnywhere = null)
        {
            OrderListItemResponse row = Row(id);
            row.FileVersion = row.MyDelivery!.FileVersion = version;
            row.SeenAt = seenAnywhere;
            row.MyDelivery.SeenAt = seenHere;
            return new OrderDetailResponse { Order = row, MyDelivery = row.MyDelivery };
        }

        [Fact]
        public async Task Seen_is_on_disk_before_it_is_sent_and_only_the_first_send_counts_as_online()
        {
            using var f = new Server();
            string path = f.Store.GetSeenAckOutboxPath(DeploymentId, "in01", f.Store.LoadConfig().DeviceId);
            string onDisk = string.Empty;
            f.Fail = _ =>
            {
                onDisk = File.ReadAllText(path);
                return StubHttpHandler.JsonResponse(HttpStatusCode.NotFound, "{}");
            };
            // Another PC has shown the order already; this one still sends its own mark.
            SeenResult? kept = await f.Service.MarkSeenAsync(Opened(1, seenAnywhere: 5), "in01", 1);
            Assert.Contains("d-1", onDisk);
            Assert.Null(kept!.SeenAt);
            Assert.False(kept.IgnoredStale);
            Assert.True(f.Service.HasWaitingAcks);

            // A new start of the program with the same person on the same PC.
            f.Fail = null;
            f.Attach();
            await f.Service.FlushSeenAcksAsync();
            Assert.Equal(new[] { false, true }, f.Acks.Select(a => a.Single().QueuedOffline));
            Assert.Equal("seen", f.Acks[1][0].Milestone);
            Assert.False(f.Service.HasWaitingAcks);
            f.Attach();
            await f.Service.FlushSeenAcksAsync();
            Assert.Equal(2, f.Acks.Count);
            Assert.DoesNotContain("/api/orders/1/seen", f.Calls);
        }

        [Theory]
        [InlineData("applied", true, false)]
        [InlineData("already_applied", true, false)]
        [InlineData("ignored_stale", false, true)]
        [InlineData("rejected", false, false)]
        public async Task Every_answered_mark_leaves_the_queue_and_only_a_recorded_one_is_told_as_seen(string status, bool seen, bool stale)
        {
            using var f = new Server { Status = status };
            f.Service.TryAcceptLiveAlert("in01", null, null, 1);
            SeenResult? result = await f.Service.MarkSeenAsync(Opened(1), "in01", 1);
            Assert.Equal((seen, stale), (result!.SeenAt is not null, result.IgnoredStale));
            Assert.False(f.Service.HasWaitingAcks);
            Assert.Equal(stale, f.Service.UrgentAlertOrderIds.Contains(1));
        }

        [Fact]
        public async Task A_mark_without_an_answer_of_its_own_stays()
        {
            using var f = new Server();
            await f.Service.MarkSeenAsync(Opened(1), "in01", 1, offline: true);
            f.Fail = _ => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"results\":null}");
            Assert.Null((await f.Service.MarkSeenAsync(Opened(2), "in01", 1))!.SeenAt);
            f.Fail = _ => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"results\":[null,{\"delivery_id\":\"d-1\",\"milestone\":\"seen\",\"status\":\"applied\"}]}");
            await f.Service.FlushSeenAcksAsync();
            f.Fail = null;
            await f.Service.FlushSeenAcksAsync();
            Assert.Equal(new[] { "d-1,d-2", "d-1,d-2", "d-2" }, f.Acks.Select(a => string.Join(",", a.Select(i => i.DeliveryId))));

            f.Fail = _ => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"results\":[]}");
            await f.Service.AckReceivedAsync(new[] { Row(3) });
            Assert.True(f.Service.HasWaitingAcks);
        }

        [Fact]
        public async Task Marks_leave_in_batches_of_50_and_stop_when_another_person_signs_in()
        {
            using var f = new Server();
            for (int i = 1; i <= 60; i++)
            {
                await f.Service.MarkSeenAsync(Opened(i), "in01", 1, offline: true);
            }
            f.Fail = _ =>
            {
                f.Api.SetBearerToken("tok2", DeploymentId, 2);
                f.Service.AttachScope(DeploymentId, 2, "in02");
                return null;
            };
            await f.Service.FlushSeenAcksAsync();
            Assert.Equal(50, Assert.Single(f.Acks).Count);

            // The late answer belonged to nobody: the first person's marks are all there and go out again.
            f.Fail = null;
            f.Acks.Clear();
            f.Api.SetBearerToken("tok", DeploymentId, 1);
            f.Attach();
            await f.Service.FlushSeenAcksAsync();
            Assert.Equal(new[] { 50, 10 }, f.Acks.Select(a => a.Count));
        }

        [Theory]
        [InlineData(400, "validation_failed")]
        [InlineData(403, "delivery_device_mismatch")]
        [InlineData(403, "forbidden_role")]
        public async Task A_refused_mark_is_dropped_and_logged(int status, string code)
        {
            using var f = new Server();
            f.Fail = _ => StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                "{\"results\":[{\"delivery_id\":\"d-1\",\"milestone\":\"seen\",\"status\":\"rejected\",\"status_code\":" + status + ",\"error_code\":\"" + code + "\"}]}");
            await f.Service.MarkSeenAsync(Opened(1), "in01", 1);
            Assert.False(f.Service.HasWaitingAcks);
            Assert.Contains($"Delivery ack rejected: seen {status} {code}", f.Log());
        }

        [Fact]
        public async Task A_revoked_session_keeps_its_marks_until_the_same_person_signs_in_again()
        {
            using var f = new Server();
            f.Fail = _ => StubHttpHandler.JsonResponse(HttpStatusCode.Unauthorized, "{\"error_code\":\"session_revoked\",\"message\":\"x\"}");
            await f.Service.MarkSeenAsync(Opened(1), "in01", 1);
            await f.Service.FlushSeenAcksAsync();
            Assert.Single(f.Acks);

            f.Fail = null;
            f.Service.DetachScope();
            f.Api.SetBearerToken("tok2", DeploymentId, 2);
            f.Service.AttachScope(DeploymentId, 2, "in01");
            await f.Service.FlushSeenAcksAsync();
            Assert.Equal((2, true), (f.Acks.Count, f.Acks.Last().Single().QueuedOffline));
            Assert.False(f.Service.HasWaitingAcks);
        }

        private const string Good = "{\"delivery_id\":\"d-1\",\"order_id\":1,\"delivery_seq\":1,\"file_version\":1,\"milestone\":\"seen\"}";

        [Fact]
        public async Task Unusable_entries_of_the_queue_file_never_reach_the_server_or_stop_the_connection()
        {
            using var f = new Server();
            string path = f.Store.GetSeenAckOutboxPath(DeploymentId, "in01", f.Store.LoadConfig().DeviceId);
            File.WriteAllText(path, "[null,{}," + Good.Replace("d-1", " ") + "," + Good.Replace("seen", "received") + "," + Good.Replace("\"order_id\":1", "\"order_id\":0") + "," + Good + "," + Good + "]");
            f.Attach();
            await f.Service.OnStreamReadyAsync("in01", 10);
            Assert.Equal("d-1", Assert.Single(f.Acks).Single().DeliveryId);
            Assert.False(f.Service.HasWaitingAcks);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_damaged_queue_file_with_no_good_backup_is_moved_aside_and_marks_are_saved_again(bool backup)
        {
            using var f = new Server();
            string path = f.Store.GetSeenAckOutboxPath(DeploymentId, "in01", f.Store.LoadConfig().DeviceId);
            File.WriteAllText(path, "{damaged");
            if (backup)
            {
                File.WriteAllText(path + ".bak", "{damaged too");
            }
            f.Attach();
            await f.Service.MarkSeenAsync(Opened(1), "in01", 1, offline: true);
            f.Attach();
            Assert.True(f.Service.HasWaitingAcks);
            Assert.Equal(backup ? new[] { "{damaged", "{damaged too" } : new[] { "{damaged" },
                Directory.GetFiles(Path.GetDirectoryName(path)!, "*.corrupt-*").Select(File.ReadAllText).OrderBy(t => t.Length));
        }

        [Fact]
        public async Task A_queue_file_another_program_holds_is_not_written_over()
        {
            using var f = new Server();
            string path = f.Store.GetSeenAckOutboxPath(DeploymentId, "in01", f.Store.LoadConfig().DeviceId);
            File.WriteAllText(path, "[" + Good + "]");
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                f.Attach();
            }
            await f.Service.MarkSeenAsync(Opened(2), "in01", 1, offline: true);
            Assert.Equal("[" + Good + "]", File.ReadAllText(path));
        }

        [Fact]
        public async Task Seen_is_sent_for_the_version_and_the_person_shown_only_and_an_older_server_gets_its_own_call()
        {
            using var f = new Server();
            Assert.Null(await f.Service.MarkSeenAsync(Opened(1, version: 2), "in01", 1));
            Assert.Null(await f.Service.MarkSeenAsync(Opened(1), "in02", 1));
            Assert.Null(await f.Service.MarkSeenAsync(Opened(1, seenHere: 9), "in01", 1));
            Assert.Empty(f.Acks);

            OrderDetailResponse old = Opened(1);
            old.MyDelivery = null;
            Assert.NotNull(await f.Service.MarkSeenAsync(old, "in01", 1));
            Assert.Empty(f.Acks);
            Assert.Equal(new[] { "/api/orders/1/seen" }, f.Calls);
        }

        [Fact]
        public async Task Waiting_marks_belong_to_one_person_one_PC_and_one_deployment()
        {
            using var f = new Server();
            Assert.Null((await f.Service.MarkSeenAsync(Opened(1), "in01", 1, offline: true))!.SeenAt);
            Assert.Empty(f.Acks);

            f.Service.AttachScope(DeploymentId, 1, "in02");
            Assert.False(f.Service.HasWaitingAcks);
            f.Service.AttachScope(Guid.NewGuid(), 1, "in01");
            Assert.False(f.Service.HasWaitingAcks);
            ClientConfig config = f.Store.LoadConfig();
            string device = config.DeviceId;
            config.DeviceId = "OTHER-PC";
            f.Store.SaveConfig(config);
            f.Attach();
            Assert.False(f.Service.HasWaitingAcks);

            config.DeviceId = device;
            f.Store.SaveConfig(config);
            f.Attach();
            Assert.True(f.Service.HasWaitingAcks);
        }

        [Fact]
        public async Task Reconnecting_sends_seen_then_received()
        {
            using var f = new Server();
            f.Rows.Add(Row(2));
            await f.Service.MarkSeenAsync(Opened(1), "in01", 1, offline: true);
            await f.Service.OnStreamReadyAsync("in01", 10, () => f.Service.AckReceivedAsync(f.Rows));
            Assert.Equal(new[] { "me", "ack seen", "ack received" }, f.Calls);
            Assert.True(f.Acks[0].Single().QueuedOffline);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)] // another PC finished it meanwhile: this PC's mark is still taken, once
        public async Task Opening_an_order_without_a_connection_is_told_later_by_the_poll(bool doneMeanwhile)
        {
            using var f = new BridgeFixture(d => Give(d, 2));
            f.SignIn("op-1");
            await f.SendAsync("GET", "workshop/board", null, 200);
            f.Data.Orders.Single(o => o.Id == 2).SeenAt = null;
            f.Away = true;
            JsonElement kept = await f.SendAsync("POST", "orders/2/seen", new { expected_file_version = 1, delivery_id = "d-2" }, 200);
            Assert.Equal(JsonValueKind.Null, kept.GetProperty("seen_at").ValueKind);

            f.Away = false;
            f.Data.Orders.Single(o => o.Id == 2).Status = doneMeanwhile ? "done" : "pending";
            f.Bridge.OnFallbackPoll();
            await BridgeFixture.WaitAsync(() => !f.Workshop.HasWaitingAcks, "seen of the poll");
            f.Bridge.OnFallbackPoll();
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready" });
            Assert.Single(f.Http.Bodies("POST /api/deliveries/ack"), b => b.Contains("\"seen\""));
            Assert.True(f.Data.Orders.Single(o => o.Id == 2).MyDelivery!.SeenQueuedOffline);
            Assert.Empty(f.Http.Paths("POST /api/orders/2/seen"));
        }

        [Theory]
        [InlineData(2, 200, 0)] // waiting to be printed, with a mark that can wait
        [InlineData(3, 200, 0)] // seen on this PC before the alert came
        [InlineData(5, 502, 0)] // finished as far as this PC knows
        [InlineData(999, 502, 0)] // not on this board
        [InlineData(999, 403, 403)] // refused for the network, not for the order
        public async Task An_alert_outlives_an_order_opened_without_the_server(long id, int answer, int refused)
        {
            using var f = new BridgeFixture(d =>
            {
                Give(d, 2);
                Give(d, 3);
                d.Orders.Single(o => o.Id == 3).MyDelivery!.SeenAt = 5;
            });
            f.SignIn("op-1");
            await f.SendAsync("GET", "workshop/board", null, 200);
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "order_urgent_alert", OrderId = id, EventId = 40, AlertKind = "printer_changed" });
            f.Reply = _ => refused == 0 ? throw new HttpRequestException("away")
                : StubHttpHandler.JsonResponse((HttpStatusCode)refused, "{\"error_code\":\"network_zone_forbidden\",\"message\":\"x\"}");
            object shown = id < 5 ? new { expected_file_version = 1, delivery_id = "d-" + id } : new { expected_file_version = 1 };
            await f.SendAsync("POST", $"orders/{id}/seen", shown, answer);
            Assert.Contains(id, f.Workshop.UrgentAlertOrderIds);

            f.Reply = null;
            await f.SendAsync("POST", $"orders/{id}/seen", shown, id == 999 ? 404 : 200);
            Assert.DoesNotContain(id, f.Workshop.UrgentAlertOrderIds);
        }

        [Fact]
        public async Task A_wave_that_was_not_on_screen_is_neither_marked_nor_is_its_alert_over()
        {
            using var f = new BridgeFixture(d => Give(d, 2));
            f.SignIn("op-1");
            await f.SendAsync("GET", "workshop/board", null, 200);
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "order_urgent_alert", OrderId = 2, EventId = 40, AlertKind = "printer_changed" });
            MyDelivery now = f.Data.Orders.Single(o => o.Id == 2).MyDelivery!;
            (now.DeliveryId, now.DeliverySeq) = ("d-2b", 2);
            foreach (string status in new[] { "done", "pending" })
            {
                f.Data.Orders.Single(o => o.Id == 2).Status = status;
                foreach (object shown in new object[] { new { expected_file_version = 1, delivery_id = "d-2" }, new { expected_file_version = 1 } })
                {
                    Assert.True((await f.SendAsync("POST", "orders/2/seen", shown, 200)).GetProperty("ignored_stale").GetBoolean());
                }
            }
            Assert.DoesNotContain(f.Http.Bodies("POST /api/deliveries/ack"), b => b.Contains("\"seen\""));
            Assert.Contains(2, f.Workshop.UrgentAlertOrderIds);

            // A new wave between this PC's reading and its mark: the server says so.
            var current = new { expected_file_version = 1, delivery_id = "d-2b" };
            f.Reply = r => r.RequestUri.AbsolutePath == "/api/deliveries/ack"
                ? StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"results\":[{\"delivery_id\":\"d-2b\",\"milestone\":\"seen\",\"status\":\"ignored_stale\",\"ignored_stale\":true}]}")
                : null;
            await f.SendAsync("POST", "orders/2/seen", current, 200);
            Assert.Contains(2, f.Workshop.UrgentAlertOrderIds);
            f.Reply = null;
            await f.SendAsync("POST", "orders/2/seen", current, 200);
            Assert.DoesNotContain(2, f.Workshop.UrgentAlertOrderIds);
        }

        [Fact]
        public async Task Opening_an_order_online_sends_one_seen_ack_and_clears_its_alert()
        {
            using var f = new BridgeFixture(d => Give(d, 2));
            f.SignIn("op-1");
            f.Data.Orders.Single(o => o.Id == 2).SeenAt = 5; // by another PC
            await f.SendAsync("GET", "workshop/board", null, 200);
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "order_urgent_alert", OrderId = 2, EventId = 40, AlertKind = "file_replaced" });
            Assert.Contains(2, f.Workshop.UrgentAlertOrderIds);

            JsonElement reply = await f.SendAsync("POST", "orders/2/seen", new { expected_file_version = 1, delivery_id = "d-2" }, 200);
            Assert.NotEqual(JsonValueKind.Null, reply.GetProperty("seen_at").ValueKind);
            await f.SendAsync("POST", "orders/2/seen", new { expected_file_version = 1, delivery_id = "d-2" }, 200);

            Assert.Single(f.Http.Bodies("POST /api/deliveries/ack"), b => b.Contains("\"seen\""));
            Assert.False(f.Data.Orders.Single(o => o.Id == 2).MyDelivery!.SeenQueuedOffline);
            Assert.DoesNotContain(2, f.Workshop.UrgentAlertOrderIds);
            Assert.Empty(f.Http.Paths("POST /api/orders/2/seen"));
        }

        // ---- Office --------------------------------------------------------------------------------------------------

        [Theory]
        [InlineData("waiting_device", false, "loc:Delivery_StateWaitingDevice")]
        [InlineData("sent", false, "loc:Delivery_StateSent")]
        [InlineData("received", false, "loc:Delivery_StateReceivedMachineCount:1|2")]
        [InlineData("seen", false, "loc:Delivery_StateSeen")]
        [InlineData("seen", true, "loc:Delivery_StateSeen, loc:Delivery_SeenQueuedOffline")]
        public void The_exported_delivery_reads_as_on_screen(string state, bool offline, string expected)
        {
            var summary = new DeliverySummary { AggregateState = state, TargetDeviceCount = 2, ReceivedDeviceCount = 1, SeenQueuedOffline = offline };
            Assert.Equal(expected, ClientXlsxExporter.DeliveryText(summary, new TestLocalizationProvider()));
        }

        [Fact]
        public async Task An_ack_reaches_the_office_table_although_the_revision_stays()
        {
            using var f = new BridgeFixture(d =>
            {
                d.Orders.Single(o => o.Id == 2).DeliverySummary = new DeliverySummary { AggregateState = "sent", TargetDeviceCount = 2 };
                d.Orders.Single(o => o.Id == 3).DeliverySeq = null; // as an older server sends it
            });
            f.SignIn("mgr-1");
            async Task<JsonElement> RowAsync(long id = 2) => (await f.SendAsync("GET", "orders", null, 200)).GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("id").GetInt64() == id);
            JsonElement before = await RowAsync();
            Assert.Equal("sent", before.GetProperty("delivery").GetString());
            Assert.Equal(1, before.GetProperty("delivery_seq").GetInt32());
            Assert.Equal(JsonValueKind.Null, (await RowAsync(3)).GetProperty("delivery_seq").ValueKind);

            f.Data.Orders.Single(o => o.Id == 2).DeliverySummary = new DeliverySummary { AggregateState = "received", TargetDeviceCount = 2, ReceivedDeviceCount = 1 };
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "orders_changed", OrderIds = new List<long> { 2 } });
            JsonElement after = await RowAsync();
            Assert.Equal("received", after.GetProperty("delivery").GetString());
            Assert.Equal(1, after.GetProperty("delivery_summary").GetProperty("received_device_count").GetInt32());
            Assert.Equal(before.GetProperty("revision").GetInt64(), after.GetProperty("revision").GetInt64());
        }

        private static void Give(OfficeQaDatasetResult data, long id)
        {
            OrderListItemResponse order = data.Orders.Single(o => o.Id == id);
            order.MyDelivery = new MyDelivery { DeliveryId = "d-" + id, DeliverySeq = 1, FileVersion = order.FileVersion, State = "sent", SentAt = 1 };
            order.DeliverySeq = 1;
        }

        private static OrderListItemResponse Row(long id, string state = "sent", string status = "pending") => new()
        {
            Id = id,
            Status = status,
            DeliverySeq = 1,
            FileVersion = 1,
            Revision = 2,
            PublishedAt = 1,
            PerformerUsername = "in01",
            MyDelivery = new MyDelivery { DeliveryId = "d-" + id, DeliverySeq = 1, FileVersion = 1, State = state },
        };

        /// <summary>A server with the ack route in front of an attached WorkshopDeliveryService.</summary>
        private sealed class Server : IDisposable
        {
            private readonly TempDirScope _folder = new();
            private readonly StubHttpHandler _http;

            public Server()
            {
                Store = new LocalConfigStore(_folder.Path);
                _http = new StubHttpHandler(Answer);
                Api = new ApiClient(Store, "1.0.0", _http);
                Api.SetBearerToken("tok", DeploymentId, 1);
                Service = new WorkshopDeliveryService(Api, Store, new StubSmbProbe());
                Attach();
            }

            public LocalConfigStore Store { get; }
            public ApiClient Api { get; }
            public WorkshopDeliveryService Service { get; }
            public List<OrderListItemResponse> Rows { get; } = new();
            public List<string> Calls { get; } = new();
            public List<List<DeliveryAckItem>> Acks { get; } = new();
            public Func<HttpRequestMessage, HttpResponseMessage?>? Fail { get; set; }
            public string Status { get; set; } = "applied";

            public string Log() => string.Concat(Directory.GetFiles(_folder.Path, "*.log", SearchOption.AllDirectories).Select(File.ReadAllText));

            public void Attach() => Service.AttachScope(DeploymentId, 1, "in01");

            private HttpResponseMessage Answer(HttpRequestMessage request, string body)
            {
                switch (request.RequestUri!.AbsolutePath)
                {
                    case "/api/auth/me":
                        Calls.Add("me");
                        return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"session_id\":1,\"username\":\"in01\",\"display_name\":\"In 01\",\"role_code\":\"operator\"}");
                    case "/api/deliveries/ack":
                        List<DeliveryAckItem> items = Read<DeliveryAckRequest>(body).Items.ToList();
                        Acks.Add(items);
                        Calls.Add("ack " + items[0].Milestone);
                        return Fail?.Invoke(request) ?? Ok(new DeliveryAckResponse
                        {
                            Results = items.Select(i => new DeliveryAckResult { DeliveryId = i.DeliveryId, Milestone = i.Milestone, Status = Status }).ToList(),
                        });
                    case "/api/orders/batch/complete":
                        Calls.Add("complete");
                        return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"succeeded\":[{\"id\":9,\"client_op_id\":\"op-1\",\"revision\":2,\"status\":\"done\",\"file_version\":1}],\"failed\":[]}");
                    case "/api/orders" when request.RequestUri.Query.Contains("alert_after_event_id"):
                        Calls.Add("alerts");
                        return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                            "{\"items\":[],\"alert_events\":[{\"event_id\":12,\"order_id\":5,\"alert_kind\":\"file_replaced\"}],\"alert_cursor\":12,\"alert_has_more\":false}");
                    case "/api/orders":
                        Calls.Add("list");
                        return Ok(new OrderListResponse { Items = Rows });
                    default:
                        Calls.Add(request.RequestUri.AbsolutePath);
                        return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"order_id\":1,\"file_version\":1,\"seen_at\":5,\"revision\":2,\"ignored_stale\":false}");
                }
            }

            private static HttpResponseMessage Ok<T>(T body) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(body, ApiClient.JsonOptions));

            public void Dispose()
            {
                Service.Dispose();
                Api.Dispose();
                _folder.Dispose();
            }
        }

        private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, ApiClient.JsonOptions)!;
    }
}
