using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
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
            await f.Service.OnStreamReadyAsync("in01", 10);
            Assert.Equal(new[] { "me", "list", "ack received", "complete" }, f.Calls);

            f.Calls.Clear();
            f.Fail = _ => StubHttpHandler.JsonResponse(HttpStatusCode.NotFound, "{}");
            WorkshopStreamReadyResult ready = await f.Service.OnStreamReadyAsync("in01", 12);
            Assert.Equal(new[] { "me", "list", "ack received", "alerts" }, f.Calls);
            Assert.Equal(new long[] { 5 }, ready.NewUrgentOrderIds);
        }

        [Theory]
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

        [Fact]
        public async Task A_queue_file_damaged_together_with_its_backup_is_moved_aside_and_marks_are_saved_again()
        {
            using var f = new Server();
            string path = f.Store.GetSeenAckOutboxPath(DeploymentId, "in01", f.Store.LoadConfig().DeviceId);
            File.WriteAllText(path, "{damaged");
            File.WriteAllText(path + ".bak", "{damaged too");
            f.Attach();
            await f.Service.MarkSeenAsync(Opened(1), "in01", 1, offline: true);
            f.Attach();
            Assert.True(f.Service.HasWaitingAcks);
            Assert.Equal(new[] { "{damaged", "{damaged too" },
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
        public async Task Waiting_marks_belong_to_one_person_and_one_PC()
        {
            using var f = new Server();
            Assert.Null((await f.Service.MarkSeenAsync(Opened(1), "in01", 1, offline: true))!.SeenAt);
            Assert.Empty(f.Acks);

            f.Service.AttachScope(DeploymentId, 1, "in02");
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
            await f.Service.OnStreamReadyAsync("in01", 10);
            Assert.Equal(new[] { "me", "ack seen", "list", "ack received" }, f.Calls);
            Assert.True(f.Acks[0].Single().QueuedOffline);
        }

        [Fact]
        public async Task Opening_an_order_without_a_connection_is_told_later_by_the_poll()
        {
            using var f = new BridgeFixture(d => Give(d, 2));
            f.SignIn("op-1");
            await f.SendAsync("GET", "workshop/board", null, 200);
            f.Data.Orders.Single(o => o.Id == 2).SeenAt = null;
            f.Away = true;
            JsonElement kept = await f.SendAsync("POST", "orders/2/seen", new { expected_file_version = 1 }, 200);
            Assert.Equal(JsonValueKind.Null, kept.GetProperty("seen_at").ValueKind);

            f.Away = false;
            f.Bridge.OnFallbackPoll();
            await BridgeFixture.WaitAsync(() => f.Data.Orders.Single(o => o.Id == 2).MyDelivery!.SeenAt is not null, "seen of the poll");
            Assert.True(f.Data.Orders.Single(o => o.Id == 2).MyDelivery!.SeenQueuedOffline);
            Assert.Empty(f.Http.Paths("POST /api/orders/2/seen"));
        }

        [Fact]
        public async Task Opening_an_order_online_sends_one_seen_ack_and_clears_its_alert()
        {
            using var f = new BridgeFixture(d => Give(d, 2));
            f.SignIn("op-1");
            await f.SendAsync("GET", "workshop/board", null, 200);
            await f.Bridge.HandleServerEventAsync(new ServerEventMessage { Type = "order_urgent_alert", OrderId = 2, EventId = 40, AlertKind = "file_replaced" });
            Assert.Contains(2, f.Workshop.UrgentAlertOrderIds);

            JsonElement reply = await f.SendAsync("POST", "orders/2/seen", new { expected_file_version = 1 }, 200);
            Assert.NotEqual(JsonValueKind.Null, reply.GetProperty("seen_at").ValueKind);
            await f.SendAsync("POST", "orders/2/seen", new { expected_file_version = 1 }, 200);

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
            public Func<HttpRequestMessage, HttpResponseMessage>? Fail { get; set; }
            public string Status { get; set; } = "applied";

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
