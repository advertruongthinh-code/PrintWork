using System;
using System.Linq;
using System.Net;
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

        private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, ApiClient.JsonOptions)!;
    }
}
