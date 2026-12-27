using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class OfflineWorkshopResilienceTests
    {
        private static readonly Guid DeploymentId = new("12345678-1234-4234-8234-123456789abc");
        private static string OrderItemJson(long id, string code, string status, long revision, int fileVersion, long? seenAt = null)
        {
            string seenJson = seenAt.HasValue ? seenAt.Value.ToString() : "null";
            return "{" +
                $"\"id\":{id},\"code\":\"{code}\",\"customer_name\":\"Acme Print\"," +
                "\"assignee_username\":\"coord1\",\"assignee_display_name\":\"Coord One\"," +
                "\"performer_username\":\"in01\",\"performer_display_name\":\"Tho In 01\"," +
                "\"printer_id\":1,\"printer_name\":\"Taimes\",\"material_id\":10,\"material_name\":\"Hiflex\"," +
                "\"width_mm\":1000,\"height_mm\":2000,\"quantity\":1,\"area_mm2\":2000000," +
                "\"dim_unit\":\"mm\",\"area_unit\":\"m2\",\"path_source_type\":\"dropzone\"," +
                $"\"file_rel_path\":\"2026-11-23/{code}_v{fileVersion}.tif\",\"file_version\":{fileVersion}," +
                $"\"published_at\":1700000000000,\"file_published_at\":1700000000000,\"status\":\"{status}\"," +
                $"\"seen_at\":{seenJson},\"revision\":{revision},\"created_at\":1700000000000,\"updated_at\":1700000000000," +
                "\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}}";
        }

        private static string OrderDetailJson(long id, string code, string status, long revision, int fileVersion, long? seenAt = null)
        {
            return "{\"order\":" + OrderItemJson(id, code, status, revision, fileVersion, seenAt) +
                ",\"post_process_ids\":[],\"file_versions\":[],\"events\":[],\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}}";
        }

        [Fact]
        public void Dpapi_Session_Protects_Token_On_Disk_And_ClearSession_Preserves_Outbox()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveConfig(new ClientConfig { ServerBaseUrl = "https://192.168.1.10:8443" });

            store.SavePersistedSession(new PersistedSession
            {
                Token = "secret-bearer-xyz",
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeMilliseconds(),
                ServerBaseUrl = "https://192.168.1.10:8443",
                Actor = new ActorInfo
                {
                    Username = "In01",
                    DisplayName = "Tho In 01",
                    RoleCode = "operator",
                },
            });

            string sessionPath = store.GetSessionFilePath("in01");
            Assert.True(File.Exists(sessionPath));
            byte[] rawBytes = File.ReadAllBytes(sessionPath);
            string rawUtf8 = Encoding.UTF8.GetString(rawBytes);
            Assert.DoesNotContain("secret-bearer-xyz", rawUtf8, StringComparison.Ordinal);

            PersistedSession? loaded = store.LoadLastOperatorSession();
            Assert.NotNull(loaded);
            Assert.Equal("secret-bearer-xyz", loaded!.Token);
            Assert.Equal("operator", loaded.Actor.RoleCode);

            store.SaveOfflineOutbox("in01", new List<OfflineOutboxItem>
            {
                new OfflineOutboxItem
                {
                    ClientOpId = "op-keep-1",
                    Username = "in01",
                    OrderId = 99,
                    OrderCode = "PW-2026-000099",
                    ExpectedRevision = 2,
                    ExpectedFileVersion = 1,
                },
            });

            store.ClearPersistedSession("in01");
            Assert.Null(store.LoadLastOperatorSession());
            List<OfflineOutboxItem> preserved = store.LoadOfflineOutbox("in01");
            Assert.Single(preserved);
            Assert.Equal("op-keep-1", preserved[0].ClientOpId);

            // Corrupt DPAPI payload fails closed as null rather than crashing.
            File.WriteAllBytes(store.GetSessionFilePath("corruptuser"), Encoding.UTF8.GetBytes("corrupted-bytes"));
            Assert.Null(store.LoadPersistedSession("corruptuser"));
        }

        [Fact]
        public async Task Workshop_OfflineMode_Loads_Cached_Data_Probes_Smb_And_Queues_Idempotent_Complete()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var smbOnline = new StubSmbProbe();
            var actor = new ActorInfo { Username = "in01", DisplayName = "Tho In 01", RoleCode = "operator" };

            using (var onlineHandler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/catalogs/printers")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[{\"id\":1,\"code\":\"T1\",\"name\":\"Taimes\",\"max_width_mm\":3200,\"active\":true}]}");
                }
                if (path == "/api/catalogs/materials" || path == "/api/catalogs/post-processes")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[{\"id\":10,\"name\":\"Hiflex\",\"active\":true}]}");
                }
                if (path == "/api/orders")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[" + OrderItemJson(501, "PW-2026-000501", "pending", 4, 1) + "],\"next_cursor\":null}");
                }
                if (path == "/api/orders/501")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, OrderDetailJson(501, "PW-2026-000501", "pending", 4, 1));
                }
                if (path == "/api/orders/501/seen")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"order_id\":501,\"file_version\":1,\"seen_at\":1700000001000,\"revision\":4,\"ignored_stale\":false}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}");
            }))
            {
                using var apiOnline = new ApiClient(store, "1.0.0", onlineHandler);
                var vmOnline = new WorkshopShellViewModel(apiOnline, store, smbOnline, loc, deploymentId: DeploymentId);
                await vmOnline.InitializeAsync(actor);
                await vmOnline.SelectOrderAndMarkSeenAsync(vmOnline.Orders[0]);
            }

            Assert.True(File.Exists(store.CatalogsCachePath));
            Assert.True(File.Exists(store.GetOrdersCachePath(DeploymentId, "in01")));
            Assert.False(File.Exists(store.GetOrdersCachePath("in01")));

            // Restart into 502 BadGateway (DS918+ proxy cannot reach DS923+ during WAN outage).
            var smbOffline = new StubSmbProbe();
            using var gatewayDownHandler = new StubHttpHandler((_, _) =>
                StubHttpHandler.JsonResponse(HttpStatusCode.BadGateway, "<html>502 Bad Gateway</html>"));
            using var apiOffline = new ApiClient(store, "1.0.0", gatewayDownHandler);
            var vmOffline = new WorkshopShellViewModel(apiOffline, store, smbOffline, loc, deploymentId: DeploymentId);

            await vmOffline.InitializeAsync(actor);
            Assert.True(vmOffline.IsOfflineMode);
            Assert.Equal($"loc:{LocalizationKeys.ConnOfflineWorkshop}", vmOffline.ConnectionBadgeText);
            Assert.Single(vmOffline.Orders);

            await vmOffline.SelectOrderAndMarkSeenAsync(vmOffline.Orders[0]);
            Assert.Equal(1, smbOffline.ProbeCallCount);
            Assert.Equal(501L, vmOffline.Detail.OrderId);
            Assert.True(vmOffline.Detail.CanOpenWorkshopFile);

            // Double-click Complete queues only one idempotent outbox operation.
            Assert.True(await vmOffline.CompleteSelectedOrderOneClickAsync());
            Assert.True(await vmOffline.CompleteSelectedOrderOneClickAsync());

            Assert.Equal(1, vmOffline.PendingOutboxCount);
            Assert.Equal($"loc:{LocalizationKeys.StatusPendingSync}", vmOffline.Orders[0].StatusText);

            List<OfflineOutboxItem> savedOutbox = store.LoadOfflineOutbox(DeploymentId, "in01");
            Assert.Single(savedOutbox);
            Assert.StartsWith("op-", savedOutbox[0].ClientOpId, StringComparison.Ordinal);
            Assert.Equal(4L, savedOutbox[0].ExpectedRevision);
            Assert.Equal(1, savedOutbox[0].ExpectedFileVersion);
            Assert.Equal(OfflineOutboxItem.SyncStatePending, savedOutbox[0].SyncState);
        }

        [Fact]
        public async Task UnreadableOutboxLocksTheWorkshopQueueAndSendsNothing()
        {
            using var temp = new TempDirScope();
            var store = new LocalConfigStore(temp.Path);
            File.WriteAllText(store.GetOfflineOutboxPath(DeploymentId, "in01"), "[{\"client_op_id\":\"op-");
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}"));
            using var api = new ApiClient(store, "1.0.0", handler);
            var vm = new WorkshopShellViewModel(api, store, new StubSmbProbe(), new TestLocalizationProvider(), deploymentId: DeploymentId);

            await vm.InitializeAsync(new ActorInfo { Username = "in01", RoleCode = "operator" });
            await vm.FlushOutboxAsync();

            Assert.True(vm.IsOutboxLocked);
            Assert.Equal(0, vm.PendingOutboxCount);
            Assert.DoesNotContain(handler.Requests, request => request.PathAndQuery.EndsWith("/complete", StringComparison.Ordinal));
            Assert.Single(Directory.GetFiles(temp.Path, "offline_outbox_*.corrupt-*"));
        }

        [Fact]
        public async Task A_completion_the_queue_did_not_take_is_never_reported_as_queued()
        {
            using var temp = new TempDirScope();
            var store = new LocalConfigStore(temp.Path);
            using var handler = new StubHttpHandler((_, _) => throw new HttpRequestException("away"));
            using var api = new ApiClient(store, "1.0.0", handler);
            api.SetBearerToken("t", DeploymentId, 1);
            var vm = new WorkshopShellViewModel(api, store, new StubSmbProbe(), new TestLocalizationProvider(), deploymentId: DeploymentId);
            await vm.InitializeAsync(new ActorInfo { Username = "in01", RoleCode = "operator" });
            var newOwner = new OfflineOutboxService(store, DeploymentId, "in01");

            BatchActionReport report = await vm.BatchCompleteStagedOrdersAsync(new[] { new StagedOrderSnapshot { OrderId = 7, CheckedRevision = 1, CheckedFileVersion = 1 } });
            Assert.Equal(new long[] { 7 }, report.UnprocessedIds);
            Assert.Equal("loc:Err_offline_outbox_locked", vm.StatusMessage);

            vm.Detail.LoadDetail(new OrderDetailResponse
            {
                Order = new OrderRecord { Id = 8, Code = "PW-8", Status = "pending", PublishedAt = 1, FileVersion = 1, Revision = 1, PathSourceType = "dropzone" },
            });
            Assert.False(await vm.CompleteSelectedOrderOneClickAsync());
            Assert.Equal("loc:Err_offline_outbox_locked", vm.StatusMessage);
            Assert.Empty(newOwner.Snapshot());
        }

        [Fact]
        public async Task DeploymentMismatchStopsAfterFirstOutboxRequestAndPreservesUnscopedAndOtherDeploymentFiles()
        {
            using var temp = new TempDirScope();
            var store = new LocalConfigStore(temp.Path);
            const string username = "in01";
            Guid otherDeployment = new("87654321-1234-4234-8234-123456789abc");
            var pending = new List<OfflineOutboxItem>
            {
                new() { ClientOpId = "synthetic-first", Username = username, OrderId = 101, SyncState = OfflineOutboxItem.SyncStatePending },
                new() { ClientOpId = "synthetic-second", Username = username, OrderId = 102, SyncState = OfflineOutboxItem.SyncStatePending },
            };
            var untouched = new List<OfflineOutboxItem>
            {
                new() { ClientOpId = "synthetic-other", Username = username, OrderId = 101, SyncState = OfflineOutboxItem.SyncStatePending },
            };
            store.SaveOfflineOutbox(DeploymentId, username, pending);
            store.SaveOfflineOutbox(otherDeployment, username, untouched);
            store.SaveOfflineOutbox(username, untouched);

            using var handler = new StubHttpHandler((request, _) =>
                request.Method == HttpMethod.Post
                    ? StubHttpHandler.JsonResponse(HttpStatusCode.Conflict, "{\"error_code\":\"deployment_mismatch\"}")
                    : StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}"));
            using var api = new ApiClient(store, "1.0.0", handler);
            var vm = new WorkshopShellViewModel(api, store, new StubSmbProbe(), new TestLocalizationProvider(), deploymentId: DeploymentId);
            await vm.InitializeAsync(new ActorInfo { Username = username, RoleCode = "operator" });
            await vm.FlushOutboxAsync();

            RecordedRequest first = Assert.Single(handler.Requests.FindAll(request => request.PathAndQuery.EndsWith("/complete", StringComparison.Ordinal)));
            Assert.Equal("/api/orders/batch/complete", first.PathAndQuery);
            Assert.Equal(2, vm.PendingOutboxCount);
            Assert.Equal(0, vm.ConflictOutboxCount);
            Assert.True(vm.HasLegacyOutbox);
            Assert.Equal(2, store.LoadOfflineOutbox(DeploymentId, username).Count);
            Assert.Equal("synthetic-other", Assert.Single(store.LoadOfflineOutbox(otherDeployment, username)).ClientOpId);
            Assert.Equal("synthetic-other", Assert.Single(store.LoadOfflineOutbox(username)).ClientOpId);
        }

        [Fact]
        public async Task Outbox_Flush_Handles_200_Sync_409_Conflict_And_401_Preserves_Outbox()
        {
            var loc = new TestLocalizationProvider();
            var actor = new ActorInfo { Username = "in01", DisplayName = "Tho In 01", RoleCode = "operator" };

            // 1. Clean 200 OK flush sends client_op_id, expected_revision, expected_file_version
            using (var tmp = new TempDirScope())
            {
                var store = new LocalConfigStore(tmp.Path);
                store.SaveOfflineOutbox(DeploymentId, "in01", new List<OfflineOutboxItem>
                {
                    new OfflineOutboxItem
                    {
                        ClientOpId = "op-clean-601",
                        Username = "in01",
                        OrderId = 601,
                        OrderCode = "PW-2026-000601",
                        ExpectedRevision = 2,
                        ExpectedFileVersion = 1,
                        ClientCompletedAtMs = 1763890000000,
                        QueuedAtMs = 1763890000000,
                        SyncState = OfflineOutboxItem.SyncStatePending,
                    },
                });

                using var handler = new StubHttpHandler((req, _) =>
                {
                    if (req.RequestUri!.AbsolutePath == "/api/orders/batch/complete")
                    {
                        return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                            "{\"succeeded\":[{\"id\":601,\"code\":\"PW-2026-000601\",\"revision\":3,\"status\":\"done\",\"file_version\":1,\"client_op_id\":\"op-clean-601\"}],\"failed\":[]}");
                    }
                    if (req.RequestUri.AbsolutePath == "/api/orders")
                    {
                        return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[" + OrderItemJson(601, "PW-2026-000601", "done", 3, 1, 1700000001000) + "],\"next_cursor\":null}");
                    }
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
                });

                using var api = new ApiClient(store, "1.0.0", handler);
                var vm = new WorkshopShellViewModel(api, store, new StubSmbProbe(), loc, deploymentId: DeploymentId);
                await vm.InitializeAsync(actor);

                RecordedRequest? completeReq = handler.Requests.Find(r => r.PathAndQuery == "/api/orders/batch/complete");
                Assert.NotNull(completeReq);
                using JsonDocument doc = JsonDocument.Parse(completeReq!.Body);
                JsonElement item0 = doc.RootElement.GetProperty("items")[0];
                Assert.Equal("op-clean-601", item0.GetProperty("client_op_id").GetString());
                Assert.Equal(2L, item0.GetProperty("expected_revision").GetInt64());
                Assert.Equal(1, item0.GetProperty("expected_file_version").GetInt32());
                Assert.Equal(1763890000000L, item0.GetProperty("client_completed_at_ms").GetInt64());

                Assert.Equal(0, vm.PendingOutboxCount);
                Assert.Equal(0, vm.ConflictOutboxCount);
                Assert.False(vm.IsOfflineMode);
                Assert.Empty(store.LoadOfflineOutbox(DeploymentId, "in01"));
            }

            // 2. 409 offline_complete_conflict marks conflict, halts retries, highlights row, and dismisses cleanly
            using (var tmp = new TempDirScope())
            {
                var store = new LocalConfigStore(tmp.Path);
                store.SaveOfflineOutbox(DeploymentId, "in01", new List<OfflineOutboxItem>
                {
                    new OfflineOutboxItem
                    {
                        ClientOpId = "op-conflict-602",
                        Username = "in01",
                        OrderId = 602,
                        OrderCode = "PW-2026-000602",
                        ExpectedRevision = 3,
                        ExpectedFileVersion = 1,
                        ClientCompletedAtMs = 1763890000000,
                        QueuedAtMs = 1763890000000,
                        SyncState = OfflineOutboxItem.SyncStatePending,
                    },
                });

                int completeAttempts = 0;
                using var handler = new StubHttpHandler((req, _) =>
                {
                    string path = req.RequestUri!.AbsolutePath;
                    if (path == "/api/orders/batch/complete")
                    {
                        completeAttempts++;
                        return StubHttpHandler.JsonResponse(
                            HttpStatusCode.OK,
                            "{\"succeeded\":[],\"failed\":[{\"id\":602,\"status_code\":409,\"error_code\":\"offline_complete_conflict\",\"message\":\"changed to V2\",\"client_op_id\":\"op-conflict-602\"}]}");
                    }
                    if (path == "/api/orders")
                    {
                        return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[" + OrderItemJson(602, "PW-2026-000602", "pending", 4, 2, 1700000001000) + "],\"next_cursor\":null}");
                    }
                    if (path == "/api/orders/602")
                    {
                        return StubHttpHandler.JsonResponse(HttpStatusCode.OK, OrderDetailJson(602, "PW-2026-000602", "pending", 4, 2, 1700000001000));
                    }
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
                });

                using var api = new ApiClient(store, "1.0.0", handler);
                var vm = new WorkshopShellViewModel(api, store, new StubSmbProbe(), loc, deploymentId: DeploymentId);
                string? urgentMsg = null;
                vm.UrgentAlertArrived += (_, m) => urgentMsg = m;

                await vm.InitializeAsync(actor);
                Assert.Equal(1, completeAttempts);
                Assert.Equal(0, vm.PendingOutboxCount);
                Assert.Equal(1, vm.ConflictOutboxCount);
                Assert.Equal($"loc:{LocalizationKeys.AlertKindKey("offline_conflict")}", urgentMsg);
                Assert.True(vm.Orders[0].IsAlertHighlighted);
                Assert.Equal($"loc:{LocalizationKeys.StatusOfflineConflict}", vm.Orders[0].StatusText);

                // Subsequent flush never retries a conflicted entry.
                await vm.FlushOutboxAsync();
                Assert.Equal(1, completeAttempts);

                await vm.SelectOrderAndMarkSeenAsync(vm.Orders[0]);
                Assert.True(vm.CanDismissSelectedConflict);
                vm.DismissConflictCommand.Execute(null);
                Assert.Equal(0, vm.ConflictOutboxCount);
                Assert.False(vm.CanDismissSelectedConflict);
                Assert.Empty(store.LoadOfflineOutbox(DeploymentId, "in01"));
            }

            // 3. 401 session_expired clears DPAPI session while preserving outbox for re-login
            using (var tmp = new TempDirScope())
            {
                var store = new LocalConfigStore(tmp.Path);
                var remembered = new RememberedSessionStore(store);
                remembered.Save(new RememberedSession
                {
                    Session = new PersistedSession
                    {
                        Token = "synthetic-expired-session",
                        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds(),
                        Actor = actor,
                    },
                    DeploymentId = DeploymentId,
                    SessionId = 42,
                    CanonicalUsername = actor.Username,
                });
                store.SaveOfflineOutbox(DeploymentId, "in01", new List<OfflineOutboxItem>
                {
                    new OfflineOutboxItem
                    {
                        ClientOpId = "op-auth-603",
                        Username = "in01",
                        OrderId = 603,
                        OrderCode = "PW-2026-000603",
                        ExpectedRevision = 1,
                        ExpectedFileVersion = 1,
                        ClientCompletedAtMs = 1763890000000,
                        QueuedAtMs = 1763890000000,
                        SyncState = OfflineOutboxItem.SyncStatePending,
                    },
                });

                using var handler = new StubHttpHandler((req, _) =>
                {
                    if (req.RequestUri!.AbsolutePath == "/api/orders/batch/complete")
                    {
                        return StubHttpHandler.JsonResponse(HttpStatusCode.Unauthorized, "{\"error_code\":\"session_expired\",\"message\":\"expired\"}");
                    }
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
                });

                using var api = new ApiClient(store, "1.0.0", handler);
                api.SetBearerToken("synthetic-expired-session");
                api.SessionInvalidated += (_, _) => remembered.Clear();
                var vm = new WorkshopShellViewModel(api, store, new StubSmbProbe(), loc, deploymentId: DeploymentId);
                await vm.InitializeAsync(actor);

                Assert.Null(remembered.Load());
                List<OfflineOutboxItem> stillQueued = store.LoadOfflineOutbox(DeploymentId, "in01");
                Assert.Single(stillQueued);
                Assert.Equal(OfflineOutboxItem.SyncStatePending, stillQueued[0].SyncState);
            }
        }

        [Fact]
        public async Task Tls_Error_Never_Enters_OfflineMode_And_UpdateService_Propagates_Tls()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var actor = new ActorInfo { Username = "in01", DisplayName = "Tho In 01", RoleCode = "operator" };

            using (var tlsHandler = new StubHttpHandler((_, _) =>
                throw new HttpRequestException("TLS failed", new AuthenticationException("Pinned cert mismatch"))))
            {
                using var apiTls = new ApiClient(store, "1.0.0", tlsHandler);
                var updateSvc = new UpdateService(apiTls, store);

                // UpdateService MUST propagate TLS errors rather than masking as ManifestUnavailable.
                await Assert.ThrowsAsync<HttpRequestException>(() => updateSvc.CheckForUpdatesAsync());

                // Workshop initialize refuses silent offline fallback on TLS failure.
                var vm = new WorkshopShellViewModel(apiTls, store, new StubSmbProbe(), loc, deploymentId: DeploymentId);
                await Assert.ThrowsAsync<HttpRequestException>(() => vm.InitializeAsync(actor));
                Assert.False(vm.IsOfflineMode);

                // Loaded order complete failing with TLS MUST NOT queue offline.
                vm.Detail.LoadDetail(JsonSerializer.Deserialize<OrderDetailResponse>(
                    OrderDetailJson(801, "PW-2026-000801", "pending", 1, 1),
                    ApiClient.JsonOptions)!);
                Assert.False(await vm.CompleteSelectedOrderOneClickAsync());
                Assert.False(vm.IsOfflineMode);
                Assert.Equal(0, vm.PendingOutboxCount);
                Assert.Contains(LocalizationKeys.NetTlsFailed, vm.StatusMessage, StringComparison.Ordinal);
            }

            // Network/502 error during version check DOES degrade cleanly to ManifestUnavailable.
            using (var downHandler = new StubHttpHandler((_, _) =>
                throw new HttpRequestException("down", new SocketException((int)SocketError.ConnectionRefused))))
            {
                using var apiDown = new ApiClient(store, "1.0.0", downHandler);
                var updateSvc = new UpdateService(apiDown, store);
                UpdateEvaluationResult res = await updateSvc.CheckForUpdatesAsync();
                Assert.Equal(UpdateEvaluationStatus.ManifestUnavailable, res.Status);
            }
        }

        [Fact]
        public async Task OfficeShellViewModel_OfflineConflictAlert_Highlights_Seen_Done_Row_And_Fires_UrgentAlert()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();

            using var handler = new StubHttpHandler((req, _) =>
            {
                if (req.RequestUri!.AbsolutePath == "/api/orders")
                {
                    return StubHttpHandler.JsonResponse(
                        HttpStatusCode.OK,
                        "{\"items\":[" + OrderItemJson(701, "PW-2026-000701", "done", 5, 1, 1700000001000) + "],\"next_cursor\":null}");
                }
                if (req.RequestUri.AbsolutePath == "/api/orders/701")
                {
                    return StubHttpHandler.JsonResponse(
                        HttpStatusCode.OK,
                        OrderDetailJson(701, "PW-2026-000701", "done", 5, 1, 1700000001000));
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "1.0.0", handler);
            var vm = new OfficeShellViewModel(api, store, new StubSmbProbe(), loc);
            vm.SetActor(new ActorInfo { Username = "coord1", DisplayName = "Coord One", RoleCode = "coordinator" });

            await vm.LoadOrdersAsync(resetCursor: true);
            Assert.Single(vm.Orders);
            Assert.False(vm.Orders[0].IsAlertHighlighted);

            string? alertMsg = null;
            vm.UrgentAlertArrived += (_, m) => alertMsg = m;
            await vm.HandleServerEventAsync(new ServerEventMessage
            {
                Type = "order_urgent_alert",
                OrderId = 701,
                AlertKind = "offline_conflict",
            });

            Assert.Equal($"loc:{LocalizationKeys.AlertKindKey("offline_conflict")}", alertMsg);
            Assert.Contains(701L, vm.ConflictAlertOrderIds);
            Assert.True(vm.Orders[0].IsAlertHighlighted);

            await vm.SelectOrderAsync(vm.Orders[0]);
            Assert.DoesNotContain(701L, vm.ConflictAlertOrderIds);
        }

        [Fact]
        public async Task Workshop_ZoneForbidden_PreservesDetail_QueuesOutbox_AndRecoversOnRefresh()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var actor = new ActorInfo { Username = "in01", DisplayName = "Tho In 01", RoleCode = "operator" };
            TrustedEndpointCatalog catalog = TrustedEndpointCatalog.Parse(
                "{\"catalog_version\":1,\"endpoints\":[" +
                "{\"id\":\"office\",\"label\":\"Office\",\"origin\":\"https://office.example.test\",\"expected_dns_name\":\"office.example.test\",\"expected_deployment_id\":\"" + DeploymentId + "\",\"pins\":[]}," +
                "{\"id\":\"workshop\",\"label\":\"Workshop\",\"origin\":\"https://workshop.example.test\",\"expected_dns_name\":\"workshop.example.test\",\"expected_deployment_id\":\"" + DeploymentId + "\",\"pins\":[]}" +
                "]}");

            bool rejectZone = false;
            bool workshopAvailable = false;
            using var handler = new StubHttpHandler((req, _) =>
            {
                string host = req.RequestUri!.Host;
                string path = req.RequestUri.AbsolutePath;
                if (path == "/api/health")
                {
                    if (host == "workshop.example.test" && !workshopAvailable)
                    {
                        return new HttpResponseMessage(HttpStatusCode.BadGateway);
                    }
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"" + DeploymentId + "\"}");
                }
                if (path == "/api/auth/login")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"deployment_id\":\"" + DeploymentId + "\",\"session_id\":10,\"token\":\"tok-op\",\"expires_at\":4102444800000,\"actor\":{\"username\":\"in01\",\"display_name\":\"Tho In 01\",\"role_code\":\"operator\"}}");
                }
                if (rejectZone && host == "office.example.test")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.Forbidden,
                        "{\"error_code\":\"network_zone_forbidden\",\"message\":\"Workshop only\"}");
                }
                if (path == "/api/auth/me")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"session_id\":10,\"username\":\"in01\",\"display_name\":\"Tho In 01\",\"role_code\":\"operator\"}");
                }
                if (path == "/api/catalogs/printers" || path == "/api/catalogs/materials" || path == "/api/catalogs/post-processes")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
                }
                if (path == "/api/orders")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"items\":[" +
                        OrderItemJson(501, "PW-2026-000501", "pending", 4, 1, 1700000001000) + "," +
                        OrderItemJson(502, "PW-2026-000502", "pending", 2, 1, 1700000001000) +
                        "],\"next_cursor\":null}");
                }
                if (path == "/api/orders/501")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, OrderDetailJson(501, "PW-2026-000501", "pending", 4, 1, 1700000001000));
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.NotFound, "{}");
            });

            using var api = new ApiClient(store, "0.8.0", handler, catalog);
            await api.LoginAsync("in01", "pw", confirmedEndpoint: catalog.Endpoints[0]);
            var vm = new WorkshopShellViewModel(api, store, new StubSmbProbe(), loc, deploymentId: DeploymentId);
            await vm.InitializeAsync(actor);
            await vm.SelectOrderAndMarkSeenAsync(vm.Orders[0]);
            Assert.Equal(501L, vm.Detail.OrderId);

            // Transition into network_zone_forbidden while workshop LAN is still unreachable.
            rejectZone = true;

            await vm.SelectOrderAndMarkSeenAsync(vm.Orders[1]);
            Assert.True(vm.IsWaitingWorkshopRoute);
            Assert.Equal(502L, vm.Detail.OrderId);
            Assert.Equal("PW-2026-000502", vm.Detail.CurrentDetail?.Order.Code);

            await vm.SelectOrderAndMarkSeenAsync(vm.Orders[0]);
            Assert.True(await vm.CompleteSelectedOrderOneClickAsync());
            Assert.True(vm.IsWaitingWorkshopRoute);
            Assert.Equal(1, vm.PendingOutboxCount);

            BatchActionReport batch = await vm.BatchCompleteStagedOrdersAsync(new[]
            {
                new StagedOrderSnapshot
                {
                    OrderId = 502L,
                    OrderCode = "PW-2026-000502",
                    CheckedRevision = 2L,
                    CheckedFileVersion = 1,
                },
            });
            Assert.Empty(batch.UnprocessedIds);
            Assert.True(vm.IsWaitingWorkshopRoute);
            Assert.Equal(2, vm.PendingOutboxCount);

            // Once workshop route becomes reachable, manual Refresh recovers immediately without waiting 30s backoff.
            workshopAvailable = true;
            await vm.RefreshQueueAsync();
            Assert.False(vm.IsWaitingWorkshopRoute);
            Assert.Equal("workshop", api.PinnedSessionEndpoint?.Id);
        }

        [Fact]
        public async Task Workshop_RefreshQueueAsync_PaginatesThroughAllNextCursors()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var loc = new TestLocalizationProvider();
            var actor = new ActorInfo { Username = "in01", DisplayName = "Tho In 01", RoleCode = "operator" };

            using var handler = new StubHttpHandler((req, _) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/api/orders")
                {
                    if (req.RequestUri.Query.Contains("cursor=page2"))
                    {
                        return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                            "{\"items\":[" + OrderItemJson(202, "PW-2026-000202", "pending", 1, 1) + "],\"next_cursor\":null}");
                    }
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"items\":[" + OrderItemJson(201, "PW-2026-000201", "pending", 1, 1) + "],\"next_cursor\":\"page2\"}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[]}");
            });

            using var api = new ApiClient(store, "0.8.0", handler);
            var vm = new WorkshopShellViewModel(api, store, new StubSmbProbe(), loc, deploymentId: DeploymentId);
            await vm.InitializeAsync(actor);

            Assert.Equal(2, vm.Orders.Count);
            Assert.Contains(vm.Orders, o => o.Id == 201L);
            Assert.Contains(vm.Orders, o => o.Id == 202L);
        }
    }
}
