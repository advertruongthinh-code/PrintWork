using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class AlertCatchUpServiceTests
    {
        private static readonly Guid DeploymentId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

        private static string Page(long eventId, string kind, long? cursor, bool hasMore)
            => "{\"items\":[],\"next_cursor\":null,\"alert_events\":[{\"event_id\":" + eventId + ",\"order_id\":" + (500 + eventId) +
               ",\"alert_kind\":\"" + kind + "\"}],\"alert_cursor\":" + (cursor?.ToString() ?? "null") +
               ",\"alert_has_more\":" + (hasMore ? "true" : "false") + "}";

        private static (StubHttpHandler, ApiClient, TempDirScope) Create(Queue<string> pages)
        {
            var tmp = new TempDirScope();
            var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, pages.Dequeue()));
            var api = new ApiClient(new LocalConfigStore(tmp.Path), "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            return (handler, api, tmp);
        }

        [Fact]
        public async Task FirstStreamReadySetsMark_ReconnectPagesOneByOne_AndDedupesLiveAlerts()
        {
            var pages = new Queue<string>(new[]
            {
                Page(11, "offline_conflict", 11, true),
                Page(12, "file_replaced", 15, false),
            });
            (StubHttpHandler handler, ApiClient api, TempDirScope tmp) = Create(pages);
            using (tmp)
            using (api)
            {
                var service = new AlertCatchUpService(api);
                AlertCatchUpResult init = await service.OnStreamReadyAsync("coord1", 10);
                Assert.True(init.Initialized);
                Assert.Empty(handler.Requests);
                Assert.Equal(10, service.GetMark("coord1"));

                Assert.True(service.TryAcceptLive("coord1", 11, "offline_conflict"));
                Assert.False(service.TryAcceptLive("coord1", 11, "offline_conflict"));

                AlertCatchUpResult caught = await service.OnStreamReadyAsync("coord1", 15);
                Assert.Equal(new long[] { 12 }, caught.NewAlerts.Select(a => a.EventId).ToArray());
                Assert.Equal(15, service.GetMark("coord1"));
                Assert.Equal(2, handler.Requests.Count);
                Assert.Contains("limit=1", handler.Requests[0].PathAndQuery);
                Assert.Contains("alert_after_event_id=10", handler.Requests[0].PathAndQuery);
                Assert.Contains("alert_through_event_id=15", handler.Requests[0].PathAndQuery);
                Assert.Contains("alert_after_event_id=11", handler.Requests[1].PathAndQuery);
            }
        }

        [Fact]
        public async Task StalledCursor_KeepsThePreviousMark_AndThrows()
        {
            var pages = new Queue<string>(new[]
            {
                Page(11, "offline_conflict", 10, true),
                Page(11, "offline_conflict", 11, true),
                Page(12, "file_replaced", 12, false),
            });
            (_, ApiClient api, TempDirScope tmp) = Create(pages);
            using (tmp)
            using (api)
            {
                var service = new AlertCatchUpService(api);
                await service.OnStreamReadyAsync("coord1", 10);

                await Assert.ThrowsAsync<AlertCatchUpException>(() => service.OnStreamReadyAsync("coord1", 20));
                Assert.Equal(10, service.GetMark("coord1"));

                // The retry delivers the alert that was fetched before the failure; nothing was marked seen then.
                AlertCatchUpResult retry = await service.OnStreamReadyAsync("coord1", 20);
                Assert.Equal(new long[] { 11, 12 }, retry.NewAlerts.Select(a => a.EventId).ToArray());
                Assert.Equal(20, service.GetMark("coord1"));
            }
        }

        [Fact]
        public async Task MarksAreSeparatedBySessionUserAndDeployment()
        {
            (_, ApiClient api, TempDirScope tmp) = Create(new Queue<string>());
            using (tmp)
            using (api)
            {
                var service = new AlertCatchUpService(api);
                await service.OnStreamReadyAsync("coord1", 10);
                Assert.Null(service.GetMark("coord2"));

                api.SetBearerToken("tok", DeploymentId, 2);
                Assert.Null(service.GetMark("coord1"));
                Assert.True((await service.OnStreamReadyAsync("coord1", 30)).Initialized);

                api.SetBearerToken("tok", Guid.NewGuid(), 2);
                Assert.Null(service.GetMark("coord1"));
            }
        }
    }
}
