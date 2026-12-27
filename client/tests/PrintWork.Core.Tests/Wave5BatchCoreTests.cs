using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class Wave5BatchCoreTests
    {
        private static readonly Guid DeploymentId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

        private static string OrderItemJson(
            long id,
            string code,
            string status,
            long revision,
            int fileVersion,
            string? fileRelPath = null,
            string? dropzoneRelPath = null,
            long? publishedAt = 1700000000000)
        {
            string pubJson = publishedAt.HasValue ? publishedAt.Value.ToString() : "null";
            string fileJson = fileRelPath is null ? "null" : $"\"{fileRelPath}\"";
            string dzJson = dropzoneRelPath is null ? "null" : $"\"{dropzoneRelPath}\"";
            string pstJson = fileRelPath is not null ? "\"manual\"" : (dropzoneRelPath is not null ? "\"dropzone\"" : "null");
            return "{" +
                $"\"id\":{id}," +
                $"\"code\":\"{code}\"," +
                "\"customer_name\":\"Khach Batch\"," +
                "\"assignee_username\":\"coord1\"," +
                "\"assignee_display_name\":\"Coord One\"," +
                "\"performer_username\":\"in01\"," +
                "\"performer_display_name\":\"Tho In 01\"," +
                "\"received_date\":\"2026-11-27\"," +
                "\"printer_id\":1," +
                "\"printer_code\":\"TAIMES\"," +
                "\"printer_name\":\"Taimes C8\"," +
                "\"material_id\":1," +
                "\"material_name\":\"Hiflex\"," +
                "\"width_mm\":1000," +
                "\"height_mm\":1000," +
                "\"quantity\":2," +
                "\"area_mm2\":2000000," +
                "\"dim_unit\":\"mm\"," +
                "\"area_unit\":\"m2\"," +
                $"\"path_source_type\":{pstJson}," +
                $"\"dropzone_rel_path\":{dzJson}," +
                "\"pending_dropzone_cleanup_path\":null," +
                $"\"file_rel_path\":{fileJson}," +
                $"\"file_version\":{fileVersion}," +
                $"\"published_at\":{pubJson}," +
                "\"file_published_at\":null," +
                $"\"status\":\"{status}\"," +
                "\"seen_at\":null," +
                "\"done_at\":null," +
                "\"deleted_at\":null," +
                "\"notes\":\"note\"," +
                "\"post_process_ids\":[]," +
                $"\"revision\":{revision}," +
                "\"created_at\":1700000000000," +
                "\"updated_at\":1700000000000," +
                "\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}" +
                "}";
        }

        [Fact]
        public void DuplicatePendingStore_RoundTrips_Dpapi_And_Isolates_By_Scope()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            Guid otherDeployment = Guid.Parse("11111111-2222-3333-4444-555555555555");

            var batches = new List<DuplicatePendingBatch>
            {
                new DuplicatePendingBatch
                {
                    BatchOpId = "op-batch-1",
                    CreatedAtMs = 1763890000000,
                    PayloadUtf8Base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"batch_op_id\":\"op-batch-1\"}")),
                    SourceOrderIds = new List<long> { 10, 11 },
                    Status = DuplicatePendingBatch.StatusPending,
                },
            };

            store.SavePendingDuplicateBatches(DeploymentId, "Coord1", batches);
            Assert.True(File.Exists(store.GetDuplicatePendingPath(DeploymentId, "coord1")));

            List<DuplicatePendingBatch> loaded = store.LoadPendingDuplicateBatches(DeploymentId, "coord1");
            Assert.Single(loaded);
            Assert.Equal("op-batch-1", loaded[0].BatchOpId);
            Assert.Empty(store.LoadPendingDuplicateBatches(otherDeployment, "coord1"));

            store.SavePendingDuplicateBatches(DeploymentId, "coord1", new List<DuplicatePendingBatch>());
            Assert.False(File.Exists(store.GetDuplicatePendingPath(DeploymentId, "coord1")));
        }

        [Fact]
        public async Task Office_Staging_ZeroHttpCalls_PrunesDeletedIds_And_ExportsSelectedXlsxAndSmbPaths()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveConfig(new ClientConfig
            {
                ServerBaseUrl = "http://127.0.0.1:8080",
                OfficeDropzoneUncRoot = @"\\DS923\XuatFile",
                WorkshopUncRoot = @"\\DS918\SanXuat",
                OfficeSanXuatUncRoot = @"\\DS923\SanXuat",
            });

            var loc = new TestLocalizationProvider();
            using var handler = new StubHttpHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/orders")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"items\":[" +
                        OrderItemJson(101, "PW-2026-000101", "pending", 2, 1, fileRelPath: "2026-11-27/a.tif") + "," +
                        OrderItemJson(102, "PW-2026-000102", "pending", 1, 0, dropzoneRelPath: "2026/b.tif", publishedAt: null) + "," +
                        OrderItemJson(103, "PW-2026-000103", "pending", 1, 0, fileRelPath: null, dropzoneRelPath: null, publishedAt: null) +
                        "],\"next_cursor\":null}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            var vm = new OfficeShellViewModel(api, store, new StubSmbProbe(), loc);
            await vm.InitializeAsync(new ActorInfo { Username = "coord1", DisplayName = "Coord", RoleCode = "coordinator" });

            int reqsBeforeStage = handler.Requests.Count;
            vm.ToggleStageOrder(vm.Orders[0]);
            vm.ToggleStageOrder(vm.Orders[1]);
            vm.ToggleStageOrder(vm.Orders[2]);
            Assert.Equal(3, vm.StagedCount);
            Assert.Equal(reqsBeforeStage, handler.Requests.Count);

            // Filtering hides some staged rows and surfaces HiddenStagedCount
            vm.ClientQuickSearchText = "000101";
            Assert.Equal(2, vm.HiddenStagedCount);
            vm.ClientQuickSearchText = string.Empty;

            // Pure client-side SMB path builder (published -> OfficeSanXuatUncRoot, dropzone draft -> OfficeDropzoneUncRoot, empty draft skipped)
            var (paths, skipped) = vm.BuildSelectedSmbPaths();
            Assert.Equal(2, paths.Count);
            Assert.Equal(1, skipped);
            Assert.Contains(@"\\DS923\SanXuat\2026-11-27\a.tif", paths);
            Assert.DoesNotContain(paths, p => p.StartsWith(@"\\DS918\", StringComparison.Ordinal));
            Assert.Contains(@"\\DS923\XuatFile\2026\b.tif", paths);

            // ExportSelectedOrdersToXlsx writes without HTTP calls
            string xlsxPath = Path.Combine(tmp.Path, "selected.xlsx");
            vm.ExportSelectedOrdersToXlsx(xlsxPath);
            Assert.True(File.Exists(xlsxPath));
            Assert.Equal(reqsBeforeStage, handler.Requests.Count);

            // OrderDeleted with order_ids prunes staged selections
            await vm.HandleServerEventAsync(new ServerEventMessage
            {
                Type = "order_deleted",
                OrderIds = new List<long> { 102, 103 },
            });
            Assert.Equal(1, vm.StagedCount);
            Assert.Single(vm.Orders);
        }

        [Fact]
        public async Task Office_BatchPublish_Chunks20_RetainsFailedAndUnprocessed_And_DuplicateHandlesMismatch()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();

            var publishCalls = new List<int>();
            int dupAttempts = 0;
            byte[]? firstDupBytes = null;
            byte[]? secondDupBytes = null;

            using var handler = new StubHttpHandler((req, body) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/orders/batch/publish")
                {
                    using JsonDocument doc = JsonDocument.Parse(body);
                    int count = doc.RootElement.GetProperty("items").GetArrayLength();
                    publishCalls.Add(count);
                    if (publishCalls.Count == 1)
                    {
                        return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                            "{\"succeeded\":[{\"id\":1,\"code\":\"PW-1\",\"revision\":2,\"status\":\"pending\",\"file_version\":1}]," +
                            "\"failed\":[{\"id\":2,\"status_code\":409,\"error_code\":\"revision_conflict\",\"message\":\"conflict\"}]," +
                            "\"unprocessed_ids\":[3]}");
                    }
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"succeeded\":[{\"id\":21,\"code\":\"PW-21\",\"revision\":2,\"status\":\"pending\",\"file_version\":1}],\"failed\":[]}");
                }
                if (path == "/api/orders/batch/duplicate")
                {
                    dupAttempts++;
                    if (dupAttempts == 1)
                    {
                        firstDupBytes = Encoding.UTF8.GetBytes(body);
                        return StubHttpHandler.JsonResponse(HttpStatusCode.ServiceUnavailable, "{\"error_code\":\"internal_error\",\"message\":\"down\"}");
                    }
                    if (dupAttempts == 2)
                    {
                        secondDupBytes = Encoding.UTF8.GetBytes(body);
                        return StubHttpHandler.JsonResponse(HttpStatusCode.Conflict, "{\"error_code\":\"batch_payload_mismatch\",\"message\":\"mismatch\"}");
                    }
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"succeeded\":[],\"failed\":[]}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[],\"next_cursor\":null}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            var vm = new OfficeShellViewModel(api, store, new StubSmbProbe(), loc);
            await vm.InitializeAsync(new ActorInfo { Username = "coord1", DisplayName = "Coord", RoleCode = "coordinator" });

            var snaps = Enumerable.Range(1, 21)
                .Select(i => new StagedOrderSnapshot { OrderId = i, OrderCode = $"PW-{i}", CheckedRevision = 1, CheckedFileVersion = 0 })
                .ToList();
            BatchActionReport pubReport = await vm.BatchPublishStagedOrdersAsync(snaps);
            Assert.Equal(new[] { 20, 1 }, publishCalls);
            Assert.Equal(2, pubReport.Succeeded.Count);
            Assert.Single(pubReport.Failed);
            Assert.Equal(new long[] { 3 }, pubReport.UnprocessedIds);

            // Duplicate persists DPAPI before HTTP, replays bit-for-bit identical bytes, and marks uncertain on 409 batch_payload_mismatch
            var dupSnaps = new List<StagedOrderSnapshot>
            {
                new StagedOrderSnapshot { OrderId = 2, OrderCode = "PW-2", CheckedRevision = 1, CheckedFileVersion = 1 },
            };
            await vm.BatchDuplicateStagedOrdersAsync("2026-11-27", dupSnaps);
            Assert.True(vm.HasPendingDuplicateBatches);
            Assert.False(vm.HasUncertainDuplicateBatches);

            // Same row again after the lost reply: asked first, and "no" makes no second batch.
            IReadOnlyList<long>? asked = null;
            await vm.BatchDuplicateStagedOrdersAsync("2026-11-27", dupSnaps, busy =>
            {
                asked = busy;
                return false;
            });
            Assert.Equal(new long[] { 2 }, asked);
            Assert.Single(vm.PendingDuplicateBatches);
            Assert.Equal("loc:Err_duplicate_in_progress", vm.StatusMessage);

            await vm.ReconcilePendingDuplicateBatchesAsync();
            Assert.NotNull(firstDupBytes);
            Assert.Equal(firstDupBytes, secondDupBytes);
            Assert.True(vm.HasUncertainDuplicateBatches);

            string batchOpId = vm.PendingDuplicateBatches[0].BatchOpId;
            vm.AcknowledgeUncertainDuplicateBatch(batchOpId);
            Assert.False(vm.HasPendingDuplicateBatches);
        }

        [Fact]
        public async Task Workshop_BatchComplete_OutboxDeploymentMismatchPreservesPending_And_AlertCatchUpDeduplicates()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            int catchupPages = 0;

            using var handler = new StubHttpHandler((req, _) =>
            {
                string pq = req.RequestUri!.PathAndQuery;
                if (req.RequestUri.AbsolutePath == "/api/orders" && pq.Contains("alert_after_event_id"))
                {
                    catchupPages++;
                    if (catchupPages == 1)
                    {
                        return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                            "{\"items\":[],\"next_cursor\":null," +
                            "\"alert_events\":[{\"event_id\":11,\"order_id\":501,\"alert_kind\":\"file_replaced\",\"file_version\":2}]," +
                            "\"alert_cursor\":11,\"alert_has_more\":true}");
                    }
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"items\":[],\"next_cursor\":null," +
                        "\"alert_events\":[{\"event_id\":12,\"order_id\":502,\"alert_kind\":\"printer_changed\",\"file_version\":1}]," +
                        "\"alert_cursor\":15,\"alert_has_more\":false}");
                }
                if (req.RequestUri.AbsolutePath == "/api/orders")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"items\":[" + OrderItemJson(501, "PW-2026-000501", "pending", 2, 1, fileRelPath: "2026-11-27/a.tif") + "],\"next_cursor\":null}");
                }
                if (req.RequestUri.AbsolutePath == "/api/orders/batch/complete")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.Conflict,
                        "{\"error_code\":\"deployment_mismatch\",\"message\":\"cluster mismatch\"}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            var vm = new WorkshopShellViewModel(api, store, new StubSmbProbe(), loc, deploymentId: DeploymentId);
            await vm.InitializeAsync(new ActorInfo { Username = "in01", DisplayName = "In 01", RoleCode = "operator" });

            var alerts = new List<string>();
            vm.UrgentAlertArrived += (_, m) => alerts.Add(m);

            // First stream_ready sets high-water mark at 10
            await vm.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready", AlertThroughEventId = 10 });
            // Live alert event_id 11 arrives during gap
            await vm.HandleServerEventAsync(new ServerEventMessage
            {
                Type = "order_urgent_alert",
                EventId = 11,
                OrderId = 501,
                AlertKind = "file_replaced",
                FileVersion = 2,
            });
            Assert.Single(alerts);

            // Reconnect stream_ready with AlertThroughEventId=15 pages catch-up and deduplicates event 11, delivering only 12
            await vm.HandleServerEventAsync(new ServerEventMessage { Type = "stream_ready", AlertThroughEventId = 15 });
            Assert.Equal(2, catchupPages);
            Assert.Equal(2, alerts.Count);

            // Outbox flush hitting 409 deployment_mismatch keeps item in SyncStatePending (not SyncStateConflict)
            store.SaveOfflineOutbox(DeploymentId, "in01", new List<OfflineOutboxItem>
            {
                new OfflineOutboxItem
                {
                    ClientOpId = "op-dep-1",
                    Username = "in01",
                    OrderId = 501,
                    OrderCode = "PW-2026-000501",
                    ExpectedRevision = 2,
                    ExpectedFileVersion = 1,
                    ClientCompletedAtMs = 1763890000000,
                    QueuedAtMs = 1763890000000,
                    SyncState = OfflineOutboxItem.SyncStatePending,
                },
            });
            await vm.InitializeAsync(new ActorInfo { Username = "in01", DisplayName = "In 01", RoleCode = "operator" });
            List<OfflineOutboxItem> outboxAfter = store.LoadOfflineOutbox(DeploymentId, "in01");
            Assert.Single(outboxAfter);
            Assert.Equal(OfflineOutboxItem.SyncStatePending, outboxAfter[0].SyncState);
            Assert.Equal(0, vm.ConflictOutboxCount);
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData("confirmed-generation", false)]
        [InlineData("cached-list-generation", true)]
        public async Task Workshop_OfflineManualComplete_RequiresAndPersistsConfirmedGeneration(string? generation, bool detailOffline)
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            string order = OrderItemJson(501, "PW-2026-000501", "pending", 2, 1, fileRelPath: "2026-11-27/a.tif");
            string listOrder = order.Substring(0, order.Length - 1) +
                ",\"file_generation\":" + JsonSerializer.Serialize(generation) + "}";
            using var handler = new StubHttpHandler((req, _) =>
                req.RequestUri!.AbsolutePath switch
                {
                    "/api/orders" => StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"items\":[" + listOrder + "],\"next_cursor\":null}"),
                    "/api/orders/501" when detailOffline => StubHttpHandler.JsonResponse(HttpStatusCode.ServiceUnavailable, "{}"),
                    "/api/orders/501" => StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"order\":" + order + ",\"file_generation\":" + JsonSerializer.Serialize(generation) + "}"),
                    "/api/orders/501/seen" => StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"order_id\":501,\"file_version\":1,\"seen_at\":1700000000001,\"revision\":2}"),
                    "/api/orders/501/complete" => StubHttpHandler.JsonResponse(HttpStatusCode.ServiceUnavailable, "{}"),
                    "/api/orders/batch/complete" => StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"succeeded\":[],\"failed\":[{\"id\":501,\"status_code\":400,\"error_code\":\"validation_failed\"}]}"),
                    _ => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}"),
                });
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            var vm = new WorkshopShellViewModel(api, store, new StubSmbProbe(), loc, deploymentId: DeploymentId);
            var actor = new ActorInfo { Username = "in01", DisplayName = "In 01", RoleCode = "operator" };
            await vm.InitializeAsync(actor);
            await vm.SelectOrderAndMarkSeenAsync(Assert.Single(vm.Orders));

            bool queued = await vm.CompleteSelectedOrderOneClickAsync();
            List<OfflineOutboxItem> stored = store.LoadOfflineOutbox(DeploymentId, "in01");
            if (generation is null)
            {
                Assert.False(queued);
                Assert.Empty(stored);
                Assert.Equal(loc.Get(LocalizationKeys.MsgManualFileGenerationUnavailable), vm.StatusMessage);
                return;
            }

            Assert.True(queued);
            OfflineOutboxItem existing = Assert.Single(stored);
            Assert.Equal(generation, existing.ExpectedFileGeneration);
            existing.ExpectedFileGeneration = null;
            store.SaveOfflineOutbox(DeploymentId, "in01", stored);
            await vm.InitializeAsync(actor);
            Assert.Equal(OfflineOutboxItem.SyncStateConflict,
                Assert.Single(store.LoadOfflineOutbox(DeploymentId, "in01")).SyncState);
        }

        [Fact]
        public async Task AdminCatalog_BatchRevoke_UnstagesSucceededAndKeepsFailed()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();

            using var handler = new StubHttpHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/admin/sessions/batch-revoke")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"succeeded\":[{\"session_id\":10,\"outcome\":\"revoked\"}]," +
                        "\"failed\":[{\"session_id\":99,\"status_code\":404}]}");
                }
                if (req.RequestUri.AbsolutePath == "/api/admin/sessions")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"items\":[{\"id\":10,\"username\":\"in01\",\"display_name\":\"In 01\",\"role_code\":\"operator\",\"device_id\":\"PC1\",\"created_at\":1700000000000,\"expires_at\":1800000000000,\"revoked_at\":null,\"revoked_by\":null},{\"id\":99,\"username\":\"in02\",\"display_name\":\"In 02\",\"role_code\":\"operator\",\"device_id\":\"PC2\",\"created_at\":1700000000000,\"expires_at\":1800000000000,\"revoked_at\":null,\"revoked_by\":null}]}");
                }
                if (req.RequestUri.AbsolutePath == "/api/admin/settings")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"file_retention_days\":30}");
                }
                if (req.RequestUri.AbsolutePath == "/api/admin/diagnostics")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        $"{{\"server_version\":\"1.0.0\",\"deployment_id\":\"{DeploymentId}\",\"thumbs_status\":\"ok\",\"active_sse_connections\":1,\"active_ws_connections\":0,\"ad_realm\":\"AD\",\"ad_ldap_configured\":true,\"nas_state\":\"ready\"}}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            var vm = new AdminCatalogViewModel(api, loc, new CatalogStore());
            vm.SetRole("manager");
            vm.ToggleStageSession(10);
            vm.ToggleStageSession(99);
            Assert.True(vm.HasStagedSessions);

            BatchRevokeSessionsResponse? resp = await vm.BatchRevokeStagedSessionsAsync();
            Assert.NotNull(resp);
            Assert.Single(resp!.Succeeded);
            Assert.Single(resp.Failed);
            Assert.Equal(new long[] { 99 }, vm.StagedSessionIds.ToArray());
        }
    
        private static List<StagedOrderSnapshot> DupSnapshots(int count)
            => Enumerable.Range(1, count)
                .Select(i => new StagedOrderSnapshot { OrderId = i, OrderCode = $"PW-{i}", CheckedRevision = 1, CheckedFileVersion = 1 })
                .ToList();

        [Fact]
        public async Task DuplicateService_Splits51Into50And1_PersistsBeforeSend_AndResendsSameBytesAfterLostResponse()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var bodies = new List<string>();
            int persistedAtFirstSend = -1;
            bool dropResponse = true;
            using var handler = new StubHttpHandler((req, body) =>
            {
                if (persistedAtFirstSend < 0)
                {
                    persistedAtFirstSend = store.LoadPendingDuplicateBatches(DeploymentId, "coord1").Count;
                }
                bodies.Add(body);
                if (dropResponse)
                {
                    throw new HttpRequestException("response lost after the server created the orders");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                    "{\"succeeded\":[{\"id\":900,\"source_id\":1,\"code\":\"PW-900\",\"revision\":1,\"status\":\"pending\",\"file_version\":0}],\"failed\":[]}");
            });
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);

            var service = new OfficeDuplicateBatchService(api, store);
            OfficeDuplicateBatchResult first = await service.SubmitAsync("coord1", "2026-12-16", DupSnapshots(51));
            Assert.Equal(2, persistedAtFirstSend);
            Assert.Single(bodies);
            Assert.Equal(2, first.Batches.Count);
            Assert.Equal("server_unreachable", first.Batches[0].LastError);
            using (JsonDocument doc = JsonDocument.Parse(bodies[0]))
            {
                Assert.Equal(OfficeDuplicateBatchService.MaxItemsPerBatch, doc.RootElement.GetProperty("items").GetArrayLength());
            }

            // Restart: a new service instance replays the stored batches with identical bytes and IDs, no new batch.
            dropResponse = false;
            var restarted = new OfficeDuplicateBatchService(api, store);
            OfficeDuplicateBatchResult replay = await restarted.ReplayPendingAsync("coord1");
            Assert.Equal(3, bodies.Count);
            Assert.Equal(bodies[0], bodies[1]);
            using (JsonDocument doc = JsonDocument.Parse(bodies[2]))
            {
                Assert.Equal(1, doc.RootElement.GetProperty("items").GetArrayLength());
            }
            Assert.True(replay.AnyResolved);
            Assert.Empty(replay.Batches);
            Assert.Empty(store.LoadPendingDuplicateBatches(DeploymentId, "coord1"));
        }

        [Fact]
        public async Task DuplicateService_SaveFailure_SendsNothing()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            Directory.CreateDirectory(store.GetDuplicatePendingPath(DeploymentId, "coord1"));
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"succeeded\":[],\"failed\":[]}"));
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);

            var service = new OfficeDuplicateBatchService(api, store);
            await Assert.ThrowsAnyAsync<Exception>(() => service.SubmitAsync("coord1", null, DupSnapshots(2)));
            Assert.Empty(handler.Requests);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DuplicateService_UnreadablePendingFile_IsAnError_SendsNothing_AndKeepsTheBytes(bool held)
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            string path = store.GetDuplicatePendingPath(DeploymentId, "coord1");
            byte[] damaged = { 1, 2, 3, 4 };
            File.WriteAllBytes(path, damaged);
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"succeeded\":[],\"failed\":[]}"));
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            var service = new OfficeDuplicateBatchService(api, store);

            using (held ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None) : null)
            {
                await Assert.ThrowsAsync<DuplicatePendingUnreadableException>(() => service.SubmitAsync("coord1", null, DupSnapshots(2)));
                Assert.Throws<DuplicatePendingUnreadableException>(() => service.Acknowledge("coord1", "x"));
                Assert.Throws<DuplicatePendingUnreadableException>(() => service.Load("coord1"));
            }
            Assert.Empty(handler.Requests);
            // Held by another program: untouched in place. Damaged: kept aside under its quarantine name.
            string kept = held ? path : Assert.Single(Directory.GetFiles(tmp.Path, "*.corrupt-*"));
            Assert.Equal(damaged, File.ReadAllBytes(kept));
        }

        [Fact]
        public async Task DuplicateService_SessionSwitchDuringTheFirstRequest_LeavesTheRestPendingForTheFirstUser()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            ApiClient? api = null;
            using var handler = new StubHttpHandler((_, _) =>
            {
                api!.SetBearerToken("tokB", DeploymentId, 2);
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"succeeded\":[],\"failed\":[]}");
            });
            using (api = new ApiClient(store, "1.0.0", handler))
            {
                api.SetBearerToken("tokA", DeploymentId, 1);
                await new OfficeDuplicateBatchService(api, store).SubmitAsync("coord1", null, DupSnapshots(51));
                Assert.Single(handler.Requests);
                Assert.Equal(new long[] { 51 }, Assert.Single(store.LoadPendingDuplicateBatches(DeploymentId, "coord1")).SourceOrderIds);
            }
        }

        [Fact]
        public async Task DuplicateService_SessionSwitchWhileWaitingForTheGate_SendsNothingForTheNextAccount()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var entered = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var handler = new StubHttpHandler((_, _) =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                // 401 of the old session: it must not stop the new one.
                return StubHttpHandler.JsonResponse(HttpStatusCode.Unauthorized, "{\"error_code\":\"unauthorized\",\"message\":\"x\"}");
            });
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tokA", DeploymentId, 1);
            var service = new OfficeDuplicateBatchService(api, store);
            Task first = Task.Run(() => service.SubmitAsync("coord1", null, DupSnapshots(1)));
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
            Task waiting = service.SubmitAsync("coord1", null, DupSnapshots(2).Skip(1).ToList());
            Task replay = service.ReplayPendingAsync("coord1");
            api.SetBearerToken("tokB", DeploymentId, 2);
            release.Set();
            await Task.WhenAll(first, waiting, replay);
            Assert.Single(handler.Requests);
            Assert.Equal(2, store.LoadPendingDuplicateBatches(DeploymentId, "coord1").Count);
            await service.SubmitAsync("coord2", null, DupSnapshots(1));
            Assert.Equal(2, handler.Requests.Count);
        }

        [Fact]
        public async Task DuplicateService_FileRecoveredFromBackup_NeverResendsAStoppedBatch()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.Forbidden, "{\"error_code\":\"forbidden_role\",\"message\":\"x\"}"));
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            await new OfficeDuplicateBatchService(api, store).SubmitAsync("coord1", null, DupSnapshots(1));
            Assert.Single(handler.Requests);

            // The save before the 403 still calls the batch pending.
            File.WriteAllBytes(store.GetDuplicatePendingPath(DeploymentId, "coord1"), new byte[] { 1, 2, 3 });
            var restarted = new LocalConfigStore(tmp.Path);
            OfficeDuplicateBatchResult replay = await new OfficeDuplicateBatchService(api, restarted).ReplayPendingAsync("coord1");
            Assert.Single(handler.Requests);
            foreach (DuplicatePendingBatch batch in replay.Batches.Concat(new LocalConfigStore(tmp.Path).LoadPendingDuplicateBatches(DeploymentId, "coord1")))
            {
                Assert.Equal(DuplicatePendingBatch.StatusUncertain, batch.Status);
                Assert.Equal("duplicate_pending_unreadable", batch.LastError);
            }
            Assert.Single(replay.Batches);
        }

        [Fact]
        public void DuplicateService_ParallelAcknowledges_LoseNoChange()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            List<string> ids = Enumerable.Range(1, 60).Select(i => "op" + i).ToList();
            store.SavePendingDuplicateBatches(DeploymentId, "coord1", ids
                .Select(id => new DuplicatePendingBatch { BatchOpId = id, Status = DuplicatePendingBatch.StatusUncertain }).ToList());
            using var api = new ApiClient(store, "1.0.0", new StubHttpHandler((_, _) => throw new InvalidOperationException()));
            api.SetBearerToken("tok", DeploymentId, 1);

            Parallel.ForEach(ids, new ParallelOptions { MaxDegreeOfParallelism = 8 },
                id => new OfficeDuplicateBatchService(api, store).Acknowledge("coord1", id));
            // The backup copy went with the last batch, so nothing settled comes back.
            Assert.Empty(store.LoadPendingDuplicateBatches(DeploymentId, "coord1"));
        }

        [Theory]
        [InlineData(404)]
        [InlineData(426)]
        [InlineData(429)]
        public async Task DuplicateService_UnlistedStatus_KeepsTheBatch_AndReturnsTheFirstResult(int status)
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            int calls = 0;
            using var handler = new StubHttpHandler((_, _) => ++calls == 1
                ? StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                    "{\"succeeded\":[{\"id\":900,\"source_id\":1,\"code\":\"PW-900\",\"revision\":1,\"status\":\"pending\",\"file_version\":0}],\"failed\":[]}")
                : StubHttpHandler.JsonResponse((HttpStatusCode)status, "{\"error_code\":\"some_code\",\"message\":\"x\"}"));
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);

            OfficeDuplicateBatchResult result = await new OfficeDuplicateBatchService(api, store).SubmitAsync("coord1", null, DupSnapshots(51));
            Assert.Equal(900, Assert.Single(result.Succeeded).Id);
            Assert.Equal(DuplicatePendingBatch.StatusPending, Assert.Single(result.Batches).Status);
            Assert.IsType<ApiException>(result.LastError);
        }

        [Theory]
        [InlineData(400, "validation_failed", "dropped")]
        [InlineData(422, "validation_failed", "dropped")]
        [InlineData(409, "batch_payload_mismatch", "uncertain")]
        [InlineData(409, "revision_conflict", "uncertain")]
        [InlineData(403, "forbidden", "uncertain")]
        [InlineData(401, "unauthorized", "pending")]
        [InlineData(500, "internal_error", "pending")]
        [InlineData(503, "internal_error", "pending")]
        public async Task DuplicateService_MapsServerErrorsToBatchState(int status, string errorCode, string expected)
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse((HttpStatusCode)status,
                $"{{\"error_code\":\"{errorCode}\",\"message\":\"x\"}}"));
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);

            var service = new OfficeDuplicateBatchService(api, store);
            OfficeDuplicateBatchResult result = await service.SubmitAsync("coord1", null, DupSnapshots(1));
            List<DuplicatePendingBatch> stored = store.LoadPendingDuplicateBatches(DeploymentId, "coord1");
            switch (expected)
            {
                case "dropped":
                    Assert.Empty(stored);
                    break;
                case "uncertain":
                    Assert.Equal(DuplicatePendingBatch.StatusUncertain, Assert.Single(stored).Status);
                    Assert.True(result.AnyUncertain);
                    // Uncertain batches are never replayed automatically.
                    int before = handler.Requests.Count;
                    await service.ReplayPendingAsync("coord1");
                    Assert.Equal(before, handler.Requests.Count);
                    break;
                default:
                    Assert.Equal(DuplicatePendingBatch.StatusPending, Assert.Single(stored).Status);
                    break;
            }
            Assert.Equal(status == 401, result.AuthRequired);
            if (status == 401)
            {
                // Same session: nothing more is sent until a new session exists.
                int before = handler.Requests.Count;
                await service.ReplayPendingAsync("coord1");
                Assert.Equal(before, handler.Requests.Count);
            }
        }

        [Fact]
        public async Task DuplicateService_IsolatesBatchesByDeploymentAndUser()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.ServiceUnavailable,
                "{\"error_code\":\"internal_error\",\"message\":\"down\"}"));
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("tok", DeploymentId, 1);
            var service = new OfficeDuplicateBatchService(api, store);
            await service.SubmitAsync("coord1", null, DupSnapshots(1));
            Assert.Single(store.LoadPendingDuplicateBatches(DeploymentId, "coord1"));

            // Another user on the same deployment sees and sends nothing.
            int before = handler.Requests.Count;
            OfficeDuplicateBatchResult other = await service.ReplayPendingAsync("coord2");
            Assert.Empty(other.Batches);
            Assert.Equal(before, handler.Requests.Count);

            // Another deployment sees nothing either.
            api.SetBearerToken("tok2", Guid.NewGuid(), 2);
            Assert.Empty(service.Load("coord1"));
            Assert.Empty((await service.ReplayPendingAsync("coord1")).Batches);
            Assert.Equal(before, handler.Requests.Count);
        }
    }
}
