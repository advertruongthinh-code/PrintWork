using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Text.Json;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class WorkshopDeliveryServiceTests
    {
        private static readonly Guid DeploymentId = Guid.Parse("77dd6a1d-342f-4ae7-a534-b27334063f13");
        private static readonly Guid OtherDeploymentId = Guid.Parse("88ee7b2e-4530-4bf8-b645-c38445174024");
        private static readonly DateTimeOffset FixedNow = DateTimeOffset.FromUnixTimeMilliseconds(1766640000000);

        private static OrderDetailResponse Detail(
            long id,
            string code = "PW-2026-000100",
            string status = "pending",
            long revision = 2,
            int fileVersion = 1,
            string? performer = "in01",
            string? pathSourceType = "dropzone",
            string? fileGeneration = null,
            long? publishedAt = 1700000000000,
            long? seenAt = 1700000001000) => new()
            {
                FileGeneration = fileGeneration,
                Order = new OrderRecord
                {
                    Id = id,
                    Code = code,
                    Status = status,
                    Revision = revision,
                    FileVersion = fileVersion,
                    PerformerUsername = performer,
                    PathSourceType = pathSourceType,
                    PublishedAt = publishedAt,
                    SeenAt = seenAt,
                },
            };

        private static string MeJson(long sessionId = 1, string username = "in01")
            => $"{{\"session_id\":{sessionId},\"username\":\"{username}\",\"display_name\":\"In 01\",\"role_code\":\"operator\"}}";

        private static string AlertPageJson(long eventId, long orderId, string kind, long? cursor, bool hasMore)
            => "{\"items\":[],\"next_cursor\":null,\"alert_events\":[{\"event_id\":" + eventId +
               ",\"order_id\":" + orderId + ",\"alert_kind\":\"" + kind + "\"}],\"alert_cursor\":" +
               (cursor?.ToString() ?? "null") + ",\"alert_has_more\":" + (hasMore ? "true" : "false") + "}";

        [Fact]
        public async Task StreamReady_CallsGetMe_FlushesOutboxBeforeCatchUp_AndDedupesLiveAlerts()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var callOrder = new List<string>();
            int alertPages = 0;

            store.SaveOfflineOutbox(DeploymentId, "in01", new List<OfflineOutboxItem>
            {
                new()
                {
                    ClientOpId = "op-pre-1",
                    Username = "in01",
                    OrderId = 500,
                    OrderCode = "PW-500",
                    ExpectedRevision = 1,
                    ExpectedFileVersion = 1,
                    ClientCompletedAtMs = 1766630000000,
                    QueuedAtMs = 1766630000000,
                    SyncState = OfflineOutboxItem.SyncStatePending,
                },
            });

            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/auth/me")
                {
                    callOrder.Add("me");
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, MeJson());
                }
                if (path == "/api/orders/batch/complete")
                {
                    callOrder.Add("flush");
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"succeeded\":[{\"id\":500,\"client_op_id\":\"op-pre-1\",\"revision\":2,\"status\":\"done\",\"file_version\":1}],\"failed\":[]}");
                }
                if (path == "/api/orders" && req.RequestUri.Query.Contains("alert_after_event_id"))
                {
                    callOrder.Add("catchup");
                    alertPages++;
                    return StubHttpHandler.JsonResponse(
                        HttpStatusCode.OK,
                        alertPages == 1
                            ? AlertPageJson(11, 501, "file_replaced", 11, true)
                            : AlertPageJson(12, 502, "printer_changed", 15, false));
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            var catchUp = new AlertCatchUpService(api);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), alertCatchUp: catchUp, clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");

            WorkshopStreamReadyResult init = await service.OnStreamReadyAsync("in01", 10);
            Assert.True(init.Alerts.Initialized);
            Assert.Equal(new[] { "me", "flush" }, callOrder);
            Assert.Single(init.OutboxFlush.Results);
            Assert.Equal(WorkshopCompleteResultItem.StatusCompleted, init.OutboxFlush.Results[0].Status);
            Assert.Equal(10, catchUp.GetMark("in01"));

            // Live alert event 11 is accepted once and deduped on repeat and during catch-up.
            Assert.True(service.TryAcceptLiveAlert("in01", 11, "file_replaced", 501));
            Assert.False(service.TryAcceptLiveAlert("in01", 11, "file_replaced", 501));
            Assert.Contains(501L, service.UrgentAlertOrderIds);

            callOrder.Clear();
            WorkshopStreamReadyResult reconnect = await service.OnStreamReadyAsync("in01", 15);
            Assert.Equal(new[] { "me", "catchup", "catchup" }, callOrder);
            Assert.Equal(new long[] { 502 }, reconnect.NewUrgentOrderIds);
            Assert.Contains(501L, service.UrgentAlertOrderIds);
            Assert.Contains(502L, service.UrgentAlertOrderIds);
            Assert.Equal(15, catchUp.GetMark("in01"));
            Assert.Contains("limit=1", handler.Requests.Last(r => r.PathAndQuery.Contains("alert_after_event_id")).PathAndQuery);
        }

        [Fact]
        public async Task StreamReady_StalledCursor_PreservesMark_AndViewModelHandlesWithoutThrowing()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var pages = new Queue<string>(new[]
            {
                AlertPageJson(11, 501, "file_replaced", 10, true),
                AlertPageJson(11, 501, "file_replaced", 11, true),
                AlertPageJson(12, 502, "printer_changed", 20, false),
            });

            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/auth/me")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, MeJson());
                }
                if (path == "/api/orders" && req.RequestUri.Query.Contains("alert_after_event_id"))
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, pages.Dequeue());
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);

            var catchUp = new AlertCatchUpService(api);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), alertCatchUp: catchUp, clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");
            await service.OnStreamReadyAsync("in01", 10);

            await Assert.ThrowsAsync<AlertCatchUpException>(() => service.OnStreamReadyAsync("in01", 20));
            Assert.Equal(10, catchUp.GetMark("in01"));

            WorkshopStreamReadyResult retry = await service.OnStreamReadyAsync("in01", 20);
            Assert.Equal(new long[] { 501, 502 }, retry.NewUrgentOrderIds);
            Assert.Equal(20, catchUp.GetMark("in01"));

            // WorkshopShellViewModel uses AlertCatchUpService and preserves the mark on stall.
            var vmCatchUp = new AlertCatchUpService(api);
            var vm = new WorkshopShellViewModel(
                api,
                store,
                new StubSmbProbe(),
                new TestLocalizationProvider(),
                clock: () => FixedNow,
                deploymentId: DeploymentId,
                alertCatchUp: vmCatchUp);
            await vm.InitializeAsync(new ActorInfo { Username = "in01", DisplayName = "In 01", RoleCode = "operator" });

            pages.Enqueue(AlertPageJson(21, 503, "file_replaced", 10, true));
            await vm.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready", AlertThroughEventId = 10 });
            Assert.Equal(10, vmCatchUp.GetMark("in01"));

            await vm.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready", AlertThroughEventId = 30 });
            Assert.Equal(10, vmCatchUp.GetMark("in01"));
            Assert.False(string.IsNullOrEmpty(vm.StatusMessage));
        }

        [Fact]
        public async Task ManualFileGenerationChanged_WithUnchangedRevision_MapsSingleAndReplayToConflict()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var recorded = new List<(string Path, string Body)>();
            bool returnOfflineOnce = false;

            using var handler = new StubHttpHandler((req, body) =>
            {
                recorded.Add((req.RequestUri!.AbsolutePath, body));
                if (req.RequestUri.AbsolutePath == "/api/orders/batch/complete")
                {
                    if (returnOfflineOnce)
                    {
                        returnOfflineOnce = false;
                        return StubHttpHandler.JsonResponse(HttpStatusCode.BadGateway, "{}");
                    }
                    using JsonDocument reqDoc = JsonDocument.Parse(body);
                    JsonElement item = reqDoc.RootElement.GetProperty("items")[0];
                    long id = item.GetProperty("id").GetInt64();
                    string opId = item.GetProperty("client_op_id").GetString()!;
                    string errorCode = id == 701 ? "file_version_conflict" : "offline_complete_conflict";
                    return StubHttpHandler.JsonResponse(
                        HttpStatusCode.OK,
                        $"{{\"succeeded\":[],\"failed\":[{{\"id\":{id},\"client_op_id\":\"{opId}\",\"status_code\":409,\"error_code\":\"{errorCode}\",\"message\":\"manual file changed\",\"conflict\":{{\"current_revision\":5,\"current_file_version\":1}}}}]}}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");

            // 1. Single-card online completion goes through POST /api/orders/batch/complete, never /api/orders/{id}/complete.
            WorkshopCompleteResponse single = await service.CompleteOrdersBatchAsync(
                new[] { Detail(701, "PW-701", revision: 5, fileVersion: 1, pathSourceType: "manual", fileGeneration: "gen-old-a") },
                "in01");

            Assert.DoesNotContain(recorded, r => r.Path == "/api/orders/701/complete");
            Assert.Equal("/api/orders/batch/complete", recorded[0].Path);
            using (JsonDocument doc = JsonDocument.Parse(recorded[0].Body))
            {
                JsonElement item0 = doc.RootElement.GetProperty("items")[0];
                Assert.Equal(5L, item0.GetProperty("expected_revision").GetInt64());
                Assert.Equal(1, item0.GetProperty("expected_file_version").GetInt32());
                Assert.Equal("gen-old-a", item0.GetProperty("expected_file_generation").GetString());
                Assert.Equal(FixedNow.ToUnixTimeMilliseconds(), item0.GetProperty("client_completed_at_ms").GetInt64());
                Assert.False(string.IsNullOrWhiteSpace(item0.GetProperty("client_op_id").GetString()));
            }

            WorkshopCompleteResultItem singleRes = Assert.Single(single.Results);
            Assert.Equal(WorkshopCompleteResultItem.StatusConflict, singleRes.Status);
            Assert.Equal("file_version_conflict", singleRes.ErrorCode);
            Assert.Equal(5L, singleRes.CurrentRevision);
            Assert.Equal(1, singleRes.CurrentFileVersion);

            OfflineOutboxItem storedConflict = Assert.Single(service.Outbox!.Snapshot());
            Assert.Equal(OfflineOutboxItem.SyncStateConflict, storedConflict.SyncState);

            // Conflict is not auto-deleted or re-sent on next flush.
            int countBeforeFlush = recorded.Count;
            WorkshopCompleteResponse noopFlush = await service.FlushOutboxAsync();
            Assert.Empty(noopFlush.Results);
            Assert.Equal(countBeforeFlush, recorded.Count);
            Assert.True(service.DismissConflict(701));
            Assert.Empty(service.Outbox.Snapshot());

            // 2. Offline replay preserves pinned expected_file_generation and client_op_id when revision is unchanged.
            returnOfflineOnce = true;
            WorkshopCompleteResponse queued = await service.CompleteOrdersBatchAsync(
                new[] { Detail(702, "PW-702", revision: 5, fileVersion: 1, pathSourceType: "manual", fileGeneration: "gen-old-b") },
                "in01");
            WorkshopCompleteResultItem queuedRes = Assert.Single(queued.Results);
            Assert.Equal(WorkshopCompleteResultItem.StatusQueued, queuedRes.Status);
            Assert.True(queued.IsOffline);
            string pinnedOpId = queuedRes.ClientOpId!;

            WorkshopCompleteResponse replayed = await service.FlushOutboxAsync();
            using (JsonDocument replayDoc = JsonDocument.Parse(recorded.Last().Body))
            {
                JsonElement item0 = replayDoc.RootElement.GetProperty("items")[0];
                Assert.Equal(pinnedOpId, item0.GetProperty("client_op_id").GetString());
                Assert.Equal(5L, item0.GetProperty("expected_revision").GetInt64());
                Assert.Equal(1, item0.GetProperty("expected_file_version").GetInt32());
                Assert.Equal("gen-old-b", item0.GetProperty("expected_file_generation").GetString());
            }

            WorkshopCompleteResultItem replayRes = Assert.Single(replayed.Results);
            Assert.Equal(WorkshopCompleteResultItem.StatusConflict, replayRes.Status);
            Assert.Equal("offline_complete_conflict", replayRes.ErrorCode);
            Assert.Equal(5L, replayRes.CurrentRevision);
            Assert.Equal(1, replayRes.CurrentFileVersion);
            Assert.Equal(OfflineOutboxItem.SyncStateConflict, Assert.Single(service.Outbox.Snapshot()).SyncState);
            Assert.True(service.DismissConflict(702));
            Assert.Empty(service.Outbox.Snapshot());
        }

        [Fact]
        public async Task CompleteOrdersBatch_MapsFullResultsMatrix()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, body) =>
            {
                using JsonDocument reqDoc = JsonDocument.Parse(body);
                var opById = reqDoc.RootElement.GetProperty("items")
                    .EnumerateArray()
                    .ToDictionary(i => i.GetProperty("id").GetInt64(), i => i.GetProperty("client_op_id").GetString()!);

                return StubHttpHandler.JsonResponse(
                    HttpStatusCode.OK,
                    "{" +
                    $"\"succeeded\":[{{\"id\":1,\"client_op_id\":\"{opById[1]}\",\"revision\":3,\"status\":\"done\",\"file_version\":1}}]," +
                    "\"failed\":[" +
                    $"{{\"id\":2,\"client_op_id\":\"{opById[2]}\",\"status_code\":409,\"error_code\":\"revision_conflict\",\"message\":\"rev changed\",\"conflict\":{{\"current_revision\":9,\"current_file_version\":2}}}}," +
                    $"{{\"id\":3,\"client_op_id\":\"{opById[3]}\",\"status_code\":409,\"error_code\":\"batch_payload_mismatch\",\"message\":\"payload mismatch\"}}," +
                    $"{{\"id\":4,\"client_op_id\":\"{opById[4]}\",\"status_code\":400,\"error_code\":\"validation_failed\",\"message\":\"bad request\"}}," +
                    $"{{\"id\":5,\"client_op_id\":\"{opById[5]}\",\"status_code\":403,\"error_code\":\"forbidden_role\",\"message\":\"forbidden\"}}," +
                    $"{{\"id\":6,\"client_op_id\":\"{opById[6]}\",\"status_code\":404,\"error_code\":\"order_not_found\",\"message\":\"missing\"}}," +
                    $"{{\"id\":7,\"client_op_id\":\"{opById[7]}\",\"status_code\":422,\"error_code\":\"file_missing_for_operation\",\"message\":\"unprocessable\"}}," +
                    $"{{\"id\":8,\"client_op_id\":\"{opById[8]}\",\"status_code\":409,\"error_code\":\"other_conflict\",\"message\":\"other 409\"}}," +
                    $"{{\"id\":9,\"client_op_id\":\"{opById[9]}\",\"status_code\":500,\"error_code\":\"internal_error\",\"message\":\"server error\"}}" +
                    "]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");

            var details = Enumerable.Range(1, 9).Select(i => Detail(i, $"PW-{i}")).ToList();
            WorkshopCompleteResponse resp = await service.CompleteOrdersBatchAsync(details, "in01");

            var byId = resp.Results.ToDictionary(r => r.Id);
            Assert.Equal(WorkshopCompleteResultItem.StatusCompleted, byId[1].Status);
            Assert.Equal(WorkshopCompleteResultItem.StatusConflict, byId[2].Status);
            Assert.Equal(9L, byId[2].CurrentRevision);
            Assert.Equal(2, byId[2].CurrentFileVersion);
            Assert.Equal(WorkshopCompleteResultItem.StatusConflict, byId[3].Status);
            Assert.Equal(WorkshopCompleteResultItem.StatusRejected, byId[4].Status);
            Assert.Equal(WorkshopCompleteResultItem.StatusRejected, byId[5].Status);
            Assert.Equal(WorkshopCompleteResultItem.StatusRejected, byId[6].Status);
            Assert.Equal(WorkshopCompleteResultItem.StatusRejected, byId[7].Status);
            Assert.Equal(WorkshopCompleteResultItem.StatusRejected, byId[8].Status);
            Assert.Equal(WorkshopCompleteResultItem.StatusQueued, byId[9].Status);

            var stored = service.Outbox!.Snapshot().ToDictionary(i => i.OrderId);
            Assert.False(stored.ContainsKey(1));
            foreach (long id in new long[] { 2, 3, 4, 5, 6, 7, 8 })
            {
                Assert.Equal(OfflineOutboxItem.SyncStateConflict, stored[id].SyncState);
                Assert.False(string.IsNullOrWhiteSpace(stored[id].LastError));
            }
            Assert.Equal(OfflineOutboxItem.SyncStatePending, stored[9].SyncState);
        }

        [Fact]
        public async Task CompleteOrdersBatch_DeploymentMismatch_MapsRejectedAndKeepsPending()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) =>
                StubHttpHandler.JsonResponse(HttpStatusCode.Conflict, "{\"error_code\":\"deployment_mismatch\",\"message\":\"mismatch\"}"));
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");

            WorkshopCompleteResponse resp = await service.CompleteOrdersBatchAsync(new[] { Detail(101) }, "in01");
            Assert.True(resp.DeploymentMismatch);
            Assert.True(service.HasDeploymentMismatch);
            Assert.Equal(WorkshopCompleteResultItem.StatusRejected, Assert.Single(resp.Results).Status);
            Assert.Equal("deployment_mismatch", resp.Results[0].ErrorCode);
            Assert.Equal(OfflineOutboxItem.SyncStatePending, Assert.Single(service.Outbox!.Snapshot()).SyncState);
        }

        [Fact]
        public async Task CompleteOrdersBatch_ManualMissingFileGeneration_RejectsWithoutEnqueueOrSend()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) => throw new InvalidOperationException("Should not send"));
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");

            WorkshopCompleteResponse resp = await service.CompleteOrdersBatchAsync(
                new[] { Detail(102, pathSourceType: "manual", fileGeneration: null) }, "in01");
            Assert.Equal(WorkshopCompleteResultItem.StatusRejected, Assert.Single(resp.Results).Status);
            Assert.Equal("validation_failed", resp.Results[0].ErrorCode);
            Assert.Empty(service.Outbox!.Snapshot());
            Assert.Empty(handler.Requests);
        }

        [Fact]
        public async Task CompleteOrdersBatch_LockedOutbox_RejectsWithoutSend()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            string path = store.GetOfflineOutboxPath(DeploymentId, "in01");
            File.WriteAllText(path, "[{\"broken\":");
            File.WriteAllText(path + ".bak", "{");
            using var handler = new StubHttpHandler((_, _) => throw new InvalidOperationException("Should not send"));
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");

            WorkshopCompleteResponse resp = await service.CompleteOrdersBatchAsync(new[] { Detail(103) }, "in01");
            Assert.Equal(WorkshopCompleteResultItem.StatusRejected, Assert.Single(resp.Results).Status);
            Assert.Equal("offline_outbox_locked", resp.Results[0].ErrorCode);
            Assert.Empty(handler.Requests);
        }

        [Fact]
        public async Task CompleteOrdersBatch_TlsError_RollsBackAndThrows()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) =>
                throw new HttpRequestException("TLS failed", new AuthenticationException("cert mismatch")));
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");

            await Assert.ThrowsAsync<HttpRequestException>(() => service.CompleteOrdersBatchAsync(new[] { Detail(104) }, "in01"));
            Assert.Empty(service.Outbox!.Snapshot());
            Assert.Empty(store.LoadOfflineOutbox(DeploymentId, "in01"));
        }

        [Fact]
        public async Task CompleteOrdersBatch_Unauthorized_SuspendsUntilStreamReadyResumesSameScope()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            bool unauthorized = true;
            int completeCalls = 0;
            using var handler = new StubHttpHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/orders/batch/complete")
                {
                    completeCalls++;
                    return unauthorized
                        ? StubHttpHandler.JsonResponse(HttpStatusCode.Unauthorized, "{\"error_code\":\"session_revoked\",\"message\":\"revoked\"}")
                        : StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"succeeded\":[{\"id\":105,\"revision\":3,\"status\":\"done\",\"file_version\":1}],\"failed\":[]}");
                }
                if (req.RequestUri.AbsolutePath == "/api/auth/me")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, MeJson());
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");

            WorkshopCompleteResponse resp = await service.CompleteOrdersBatchAsync(new[] { Detail(105) }, "in01");
            Assert.True(resp.AuthRequired);
            Assert.True(service.Outbox!.IsSuspended);
            Assert.Equal(WorkshopCompleteResultItem.StatusQueued, Assert.Single(resp.Results).Status);
            Assert.Single(service.Outbox.Snapshot());

            // Flush does nothing while suspended.
            await service.FlushOutboxAsync();
            Assert.Equal(1, completeCalls);

            // Wrong deployment cannot resume.
            Assert.False(service.Outbox.Resume(OtherDeploymentId, "in01"));

            // Re-authenticated same session resumes via OnStreamReadyAsync and flushes.
            unauthorized = false;
            api.SetBearerToken("tok-new", DeploymentId, 1);
            WorkshopStreamReadyResult resumed = await service.OnStreamReadyAsync("in01", 1);
            Assert.Equal(2, completeCalls);
            Assert.Equal(WorkshopCompleteResultItem.StatusCompleted, Assert.Single(resumed.OutboxFlush.Results).Status);
            Assert.Empty(service.Outbox.Snapshot());
        }

        [Fact]
        public async Task CompleteOrdersBatch_TransientError_PersistsBeforeSendAndReplaysSameClientOpId()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            int persistedCountAtSend = -1;
            var sentOps = new List<string>();
            bool failNetwork = true;
            using var handler = new StubHttpHandler((_, body) =>
            {
                if (persistedCountAtSend < 0)
                {
                    persistedCountAtSend = store.LoadOfflineOutbox(DeploymentId, "in01").Count;
                }
                using JsonDocument doc = JsonDocument.Parse(body);
                string op = doc.RootElement.GetProperty("items")[0].GetProperty("client_op_id").GetString()!;
                sentOps.Add(op);
                if (failNetwork)
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.BadGateway, "{}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                    $"{{\"succeeded\":[{{\"id\":106,\"client_op_id\":\"{op}\",\"revision\":3,\"status\":\"done\",\"file_version\":1}}],\"failed\":[]}}");
            });
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");

            WorkshopCompleteResponse queued = await service.CompleteOrdersBatchAsync(new[] { Detail(106) }, "in01");
            Assert.Equal(1, persistedCountAtSend);
            Assert.True(queued.IsOffline);
            Assert.Equal(WorkshopCompleteResultItem.StatusQueued, Assert.Single(queued.Results).Status);

            failNetwork = false;
            WorkshopCompleteResponse replayed = await service.FlushOutboxAsync();
            Assert.Equal(WorkshopCompleteResultItem.StatusCompleted, Assert.Single(replayed.Results).Status);
            Assert.Equal(2, sentOps.Count);
            Assert.Equal(sentOps[0], sentOps[1]);
        }

        [Fact]
        public async Task CompleteOrdersBatch_NetworkZoneForbidden_KeepsPendingAndRejectsNewWhileWaitingRoute()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) =>
                StubHttpHandler.JsonResponse(HttpStatusCode.Forbidden, "{\"error_code\":\"network_zone_forbidden\",\"message\":\"workshop only\"}"));
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");

            WorkshopCompleteResponse resp = await service.CompleteOrdersBatchAsync(new[] { Detail(107) }, "in01");
            Assert.True(resp.NetworkZoneForbidden);
            Assert.True(service.IsWaitingWorkshopRoute);
            Assert.Equal(WorkshopCompleteResultItem.StatusQueued, Assert.Single(resp.Results).Status);
            Assert.Equal(OfflineOutboxItem.SyncStatePending, Assert.Single(service.Outbox!.Snapshot()).SyncState);

            // While known to be outside workshop_lan, new completions are rejected immediately without enqueuing.
            int requestsBeforeKnownWrongZone = handler.Requests.Count;
            WorkshopCompleteResponse blocked = await service.CompleteOrdersBatchAsync(new[] { Detail(108) }, "in01");
            WorkshopCompleteResultItem blockedItem = Assert.Single(blocked.Results);
            Assert.Equal(WorkshopCompleteResultItem.StatusRejected, blockedItem.Status);
            Assert.Equal("network_zone_forbidden", blockedItem.ErrorCode);
            Assert.Equal(requestsBeforeKnownWrongZone, handler.Requests.Count);
            Assert.Single(service.Outbox.Snapshot());
        }

        [Fact]
        public async Task MarkSeenAsync_ChecksEligibility_AndPreservesUrgentAlertWhenIgnoredStale()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            bool ignoredStale = true;
            using var handler = new StubHttpHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/orders/801/seen")
                {
                    return StubHttpHandler.JsonResponse(
                        HttpStatusCode.OK,
                        $"{{\"order_id\":801,\"file_version\":2,\"seen_at\":1766640000000,\"revision\":4,\"ignored_stale\":{(ignoredStale ? "true" : "false")}}}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");
            Assert.True(service.TryAcceptLiveAlert("in01", 1, "file_replaced", 801));

            // Ineligible cases send no HTTP call.
            Assert.Null(await service.MarkSeenAsync(Detail(801, status: "done", seenAt: null), "in01", 1));
            Assert.Null(await service.MarkSeenAsync(Detail(801, publishedAt: null, seenAt: null), "in01", 1));
            Assert.Null(await service.MarkSeenAsync(Detail(801, fileVersion: 2, seenAt: 100), "in01", 2));
            Assert.Null(await service.MarkSeenAsync(Detail(801, performer: "in02", seenAt: null), "in01", 1));
            Assert.Null(await service.MarkSeenAsync(Detail(801, fileVersion: 2, seenAt: null), "in01", 1));
            Assert.Empty(handler.Requests);

            // ignored_stale=true keeps urgent alert.
            SeenResult? stale = await service.MarkSeenAsync(Detail(801, fileVersion: 2, seenAt: null), "in01", 2);
            Assert.NotNull(stale);
            Assert.True(stale!.IgnoredStale);
            Assert.Contains(801L, service.UrgentAlertOrderIds);

            // ignored_stale=false clears urgent alert.
            ignoredStale = false;
            SeenResult? fresh = await service.MarkSeenAsync(Detail(801, fileVersion: 2, seenAt: null), "in01", 2);
            Assert.NotNull(fresh);
            Assert.False(fresh!.IgnoredStale);
            Assert.DoesNotContain(801L, service.UrgentAlertOrderIds);
        }

        [Fact]
        public async Task HiddenUrgentAlerts_AndFileObserverDelegation_WorkAndDisposeCleanly()
        {
            using var tmp = new TempDirScope();
            string printerDir = Path.Combine(tmp.Path, "SanXuat");
            Directory.CreateDirectory(Path.Combine(printerDir, "2026-12-25"));
            string targetFile = Path.Combine(printerDir, "2026-12-25", "PW-2026-000901_v1_job.tif");
            File.WriteAllText(targetFile, "ready");

            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}"));
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);

            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");

            Assert.True(service.TryAcceptLiveAlert("in01", 1, "file_replaced", 901));
            Assert.True(service.TryAcceptLiveAlert("in01", 2, "printer_changed", 902));
            Assert.Equal(new long[] { 902 }, service.GetHiddenUrgentAlertIds(new long[] { 901 }));
            service.ClearUrgentAlert(902);
            Assert.Empty(service.GetHiddenUrgentAlertIds(new long[] { 901 }));

            var observer = new WorkshopFileObserver(
                (root, relPath, _) => Task.FromResult(
                    File.Exists(Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar)))
                        ? LocalSmbCheckResult.Exists
                        : LocalSmbCheckResult.Missing),
                debounceWindow: TimeSpan.FromMilliseconds(20),
                fallbackPollInterval: TimeSpan.FromSeconds(30));

            using (var injected = new WorkshopDeliveryService(api, store, new StubSmbProbe(), fileObserver: observer, clock: () => FixedNow))
            {
                var readyInjected = new TaskCompletionSource<WorkshopFileReadinessEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
                injected.FileReadinessChanged += (_, e) => readyInjected.TrySetResult(e);
                injected.AttachScope(DeploymentId, 1, "in01");
                injected.ConfigureWorkshopRoot(printerDir);
                injected.UpdateObservedOrders(new[] { new ObservedWorkshopOrder(901, "2026-12-25/PW-2026-000901_v1_job.tif", 1, "g1") });

                Task completed = await Task.WhenAny(readyInjected.Task, Task.Delay(3000));
                Assert.Same(readyInjected.Task, completed);
                Assert.True((await readyInjected.Task).IsReady);
            }

            // Injected observer is not disposed by WorkshopDeliveryService.Dispose().
            observer.Configure(DeploymentId, 2, "in01", printerDir);
            observer.Dispose();
        }

        [Fact]
        public async Task WorkshopShellViewModel_StreamReadyCatchUp502_DoesNotThrow_KeepsMark_AndSetsStatusMessage()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/auth/me")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, MeJson());
                }
                if (path == "/api/orders" && req.RequestUri.Query.Contains("alert_after_event_id"))
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.BadGateway, "{\"error_code\":\"bad_gateway\",\"message\":\"upstream failed\"}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            var catchUp = new AlertCatchUpService(api);
            var vm = new WorkshopShellViewModel(
                api,
                store,
                new StubSmbProbe(),
                new TestLocalizationProvider(),
                clock: () => FixedNow,
                deploymentId: DeploymentId,
                alertCatchUp: catchUp);
            await vm.InitializeAsync(new ActorInfo { Username = "in01", DisplayName = "In 01", RoleCode = "operator" });

            await vm.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready", AlertThroughEventId = 10 });
            Assert.Equal(10, catchUp.GetMark("in01"));

            await vm.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready", AlertThroughEventId = 15 });
            Assert.Equal(10, catchUp.GetMark("in01"));
            Assert.False(string.IsNullOrWhiteSpace(vm.StatusMessage));
        }

        [Fact]
        public async Task FlushOutboxAsync_TokenChangedToDifferentScope_MakesZeroHttpCalls_AndKeepsPending()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveOfflineOutbox(DeploymentId, "in01", new List<OfflineOutboxItem>
            {
                new()
                {
                    ClientOpId = "op-scope-1",
                    Username = "in01",
                    OrderId = 601,
                    OrderCode = "PW-601",
                    ExpectedRevision = 1,
                    ExpectedFileVersion = 1,
                    ClientCompletedAtMs = 1766630000000,
                    QueuedAtMs = 1766630000000,
                    SyncState = OfflineOutboxItem.SyncStatePending,
                },
            });

            using var handler = new StubHttpHandler((_, _) =>
                StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"succeeded\":[],\"failed\":[]}"));
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok-1", DeploymentId, 1);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");

            api.SetBearerToken("tok-other", OtherDeploymentId, 2);
            await service.FlushOutboxAsync();
            Assert.Empty(handler.Requests);
            Assert.Equal(OfflineOutboxItem.SyncStatePending, Assert.Single(service.Outbox!.Snapshot()).SyncState);

            api.SetBearerToken("tok-2", DeploymentId, 2);
            await service.FlushOutboxAsync();
            Assert.Empty(handler.Requests);
            Assert.Equal(OfflineOutboxItem.SyncStatePending, Assert.Single(service.Outbox!.Snapshot()).SyncState);
        }

        [Fact]
        public async Task FlushOutboxAsync_TokenChangedMidBatch_StopsBeforeSecondChunk_AndKeepsRemainingPending()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var items = Enumerable.Range(1, 51)
                .Select(i => new OfflineOutboxItem
                {
                    ClientOpId = $"op-batch-{i}",
                    Username = "in01",
                    OrderId = 700 + i,
                    OrderCode = $"PW-{700 + i}",
                    ExpectedRevision = 1,
                    ExpectedFileVersion = 1,
                    ClientCompletedAtMs = 1766630000000 + i,
                    QueuedAtMs = 1766630000000 + i,
                    SyncState = OfflineOutboxItem.SyncStatePending,
                })
                .ToList();
            store.SaveOfflineOutbox(DeploymentId, "in01", items);

            ApiClient? apiRef = null;
            using var handler = new StubHttpHandler((_, body) =>
            {
                using JsonDocument reqDoc = JsonDocument.Parse(body);
                string succeededJson = string.Join(
                    ",",
                    reqDoc.RootElement.GetProperty("items")
                        .EnumerateArray()
                        .Select(el =>
                        {
                            long id = el.GetProperty("id").GetInt64();
                            string opId = el.GetProperty("client_op_id").GetString()!;
                            return $"{{\"id\":{id},\"client_op_id\":\"{opId}\",\"revision\":2,\"status\":\"done\",\"file_version\":1}}";
                        }));
                apiRef!.SetBearerToken("tok-2", DeploymentId, 2);
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, $"{{\"succeeded\":[{succeededJson}],\"failed\":[]}}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            apiRef = api;
            api.SetBearerToken("tok-1", DeploymentId, 1);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");

            await service.FlushOutboxAsync();
            Assert.Single(handler.Requests);
            OfflineOutboxItem remaining = Assert.Single(service.Outbox!.Snapshot());
            Assert.Equal(751L, remaining.OrderId);
            Assert.Equal(OfflineOutboxItem.SyncStatePending, remaining.SyncState);
        }

        [Fact]
        public async Task OnStreamReadyAsync_OutboxFlushReturns400_StillSetsAlertMark_AndNextReconnectCatchesUpAlerts()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveOfflineOutbox(DeploymentId, "in01", new List<OfflineOutboxItem>
            {
                new()
                {
                    ClientOpId = "op-400-1",
                    Username = "in01",
                    OrderId = 511,
                    OrderCode = "PW-511",
                    ExpectedRevision = 1,
                    ExpectedFileVersion = 1,
                    ClientCompletedAtMs = 1766630000000,
                    QueuedAtMs = 1766630000000,
                    SyncState = OfflineOutboxItem.SyncStatePending,
                },
            });

            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/auth/me")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, MeJson());
                }
                if (path == "/api/orders/batch/complete")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.BadRequest, "{\"error_code\":\"validation_failed\",\"message\":\"bad\"}");
                }
                if (path == "/api/orders" && req.RequestUri.Query.Contains("alert_after_event_id=10"))
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, AlertPageJson(12, 512, "file_replaced", 12, false));
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            var catchUp = new AlertCatchUpService(api);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), alertCatchUp: catchUp, clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");

            WorkshopStreamReadyResult first = await service.OnStreamReadyAsync("in01", 10);
            Assert.IsType<ApiException>(first.OutboxFlushError);
            Assert.Equal(10, catchUp.GetMark("in01"));
            string[] logFiles = Directory.Exists(store.LogsDirectory)
                ? Directory.GetFiles(store.LogsDirectory, "printwork-*.log")
                : Array.Empty<string>();
            Assert.NotEmpty(logFiles);
            // Type, status and code end the line: no server text and no stack trace.
            Assert.Contains("Outbox batch sync error: ApiException 400 validation_failed" + Environment.NewLine, File.ReadAllText(logFiles[0]));

            WorkshopStreamReadyResult second = await service.OnStreamReadyAsync("in01", 15);
            Assert.Equal(15, catchUp.GetMark("in01"));
            Assert.Equal(new long[] { 12 }, second.Alerts.NewAlerts.Select(a => a.EventId).ToArray());
        }

        [Fact]
        public async Task FlushOutboxAsync_SuccessfulFlush_ClearsIsWaitingWorkshopRoute()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            bool forbidZone = true;
            using var handler = new StubHttpHandler((_, body) =>
            {
                if (forbidZone)
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.Forbidden, "{\"error_code\":\"network_zone_forbidden\",\"message\":\"workshop only\"}");
                }
                using JsonDocument reqDoc = JsonDocument.Parse(body);
                string opId = reqDoc.RootElement.GetProperty("items")[0].GetProperty("client_op_id").GetString()!;
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                    $"{{\"succeeded\":[{{\"id\":109,\"client_op_id\":\"{opId}\",\"revision\":3,\"status\":\"done\",\"file_version\":1}}],\"failed\":[]}}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), clock: () => FixedNow);
            service.AttachScope(DeploymentId, 1, "in01");

            await service.CompleteOrdersBatchAsync(new[] { Detail(109) }, "in01");
            Assert.True(service.IsWaitingWorkshopRoute);

            forbidZone = false;
            await service.FlushOutboxAsync();
            Assert.False(service.IsWaitingWorkshopRoute);
        }

        [Fact]
        public async Task MarkSeenAsync_RequiresAttachedActiveScopeAndMatchingSession()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) =>
                StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"order_id\":810,\"file_version\":1,\"seen_at\":1766640000000,\"revision\":3,\"ignored_stale\":false}"));

            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok-1", DeploymentId, 1);
            using var service = new WorkshopDeliveryService(api, store, new StubSmbProbe(), clock: () => FixedNow);

            SeenResult? unattached = await service.MarkSeenAsync(Detail(810, fileVersion: 1, seenAt: null), "in01", 1);
            Assert.Null(unattached);
            Assert.Empty(handler.Requests);

            service.AttachScope(DeploymentId, 1, "in01");
            api.SetBearerToken("tok-2", DeploymentId, 2);
            SeenResult? wrongSession = await service.MarkSeenAsync(Detail(810, fileVersion: 1, seenAt: null), "in01", 1);
            Assert.Null(wrongSession);
            Assert.Empty(handler.Requests);
        }
    }
}
