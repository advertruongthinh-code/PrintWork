using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class Wave7RouteTests
    {
        private const string Deployment = "77dd6a1d-342f-4ae7-a534-b27334063f13";

        private static TrustedEndpointCatalog CreateDualRouteCatalog() => TrustedEndpointCatalog.Parse(
            "{\"catalog_version\":1,\"endpoints\":[" +
            "{\"id\":\"office\",\"label\":\"Office LAN\",\"origin\":\"https://office.example.test\",\"expected_dns_name\":\"office.example.test\",\"expected_deployment_id\":\"" + Deployment + "\",\"pins\":[]}," +
            "{\"id\":\"workshop\",\"label\":\"Workshop LAN\",\"origin\":\"https://workshop.example.test\",\"expected_dns_name\":\"workshop.example.test\",\"expected_deployment_id\":\"" + Deployment + "\",\"pins\":[]}" +
            "]}");

        private static HttpResponseMessage LoginOkJson() => StubHttpHandler.JsonResponse(
            HttpStatusCode.OK,
            "{\"deployment_id\":\"" + Deployment + "\",\"session_id\":10,\"token\":\"tok-op\",\"expires_at\":4102444800000," +
            "\"actor\":{\"username\":\"in01\",\"display_name\":\"Operator\",\"role\":\"operator\"}}");

        [Fact]
        public async Task ZoneForbiddenOnOfficeRouteRecoversAndPinsWorkshopEndpoint()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var hitCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            bool officeRejectsSession = false;

            using var handler = new StubHttpHandler((request, _) =>
            {
                string host = request.RequestUri!.Host;
                lock (hitCounts)
                {
                    hitCounts[host] = hitCounts.TryGetValue(host, out int c) ? c + 1 : 1;
                }

                if (request.RequestUri.AbsolutePath == "/api/health")
                {
                    if (host == "workshop.example.test")
                    {
                        Thread.Sleep(25);
                    }
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"" + Deployment + "\"}");
                }

                if (request.RequestUri.AbsolutePath == "/api/auth/login")
                {
                    return LoginOkJson();
                }

                if (host == "office.example.test" && officeRejectsSession)
                {
                    return StubHttpHandler.JsonResponse(
                        HttpStatusCode.Forbidden,
                        "{\"error_code\":\"network_zone_forbidden\",\"message\":\"Operator workshop only\"}");
                }

                if (request.RequestUri.AbsolutePath == "/api/auth/me")
                {
                    return StubHttpHandler.JsonResponse(
                        HttpStatusCode.OK,
                        "{\"username\":\"in01\",\"display_name\":\"Operator\",\"role\":\"operator\"}");
                }

                if (request.RequestUri.AbsolutePath == "/api/orders")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[],\"total\":0}");
                }

                return StubHttpHandler.JsonResponse(HttpStatusCode.NotFound, "{\"error_code\":\"not_found\"}");
            });

            using var api = new ApiClient(store, "0.7.0", handler, CreateDualRouteCatalog());
            await api.LoginAsync("in01", "pw");
            Assert.Equal("office", api.Routes.State.ActiveDataEndpoint?.Id);
            officeRejectsSession = true;

            // Office returns 403 network_zone_forbidden -> RecoverFromNetworkZoneForbiddenAsync excludes office and pins workshop
            TrustedEndpoint? recovered = await api.RecoverFromNetworkZoneForbiddenAsync(new Uri("https://office.example.test"));
            Assert.NotNull(recovered);
            Assert.Equal("workshop", recovered!.Id);
            Assert.Equal("workshop", api.PinnedSessionEndpoint?.Id);

            // Subsequent REST call goes directly to pinned workshop endpoint, not office
            int officeHitsBefore = hitCounts["office.example.test"];
            OrderListResponse orders = await api.ListOrdersAsync(new OrderListQuery { Limit = 10 });
            Assert.Empty(orders.Items);
            Assert.Equal(officeHitsBefore, hitCounts["office.example.test"]);
        }

        [Fact]
        public async Task ProbeAuthMeForZoneForbiddenDisambiguatesZoneVsProxy403()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            bool returnZoneCode = true;

            using var handler = new StubHttpHandler((request, _) =>
            {
                Assert.Equal("/api/auth/me", request.RequestUri!.AbsolutePath);
                return returnZoneCode
                    ? StubHttpHandler.JsonResponse(HttpStatusCode.Forbidden, "{\"error_code\":\"network_zone_forbidden\",\"message\":\"Zone forbidden\"}")
                    : StubHttpHandler.JsonResponse(HttpStatusCode.Forbidden, "{\"error_code\":\"proxy_denied\",\"message\":\"Proxy blocked\"}");
            });

            using var api = new ApiClient(store, "0.7.0", handler, CreateDualRouteCatalog());
            var origin = new Uri("https://office.example.test");

            Assert.True(await api.ProbeAuthMeForZoneForbiddenAsync(origin, "tok-op"));
            returnZoneCode = false;
            Assert.False(await api.ProbeAuthMeForZoneForbiddenAsync(origin, "tok-op"));
        }

        [Fact]
        public async Task SseZoneForbiddenDoesNotFallbackToWebSocketOnSameOrigin()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var cfg = store.LoadConfig();
            cfg.EventsTransport = "auto";
            store.SaveConfig(cfg);

            var officePaths = new List<string>();
            var workshopSseConnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool officeRejectsSession = false;

            using var handler = new StubHttpHandler((request, _) =>
            {
                string host = request.RequestUri!.Host;
                string path = request.RequestUri.AbsolutePath;
                if (host == "office.example.test" && officeRejectsSession)
                {
                    lock (officePaths)
                    {
                        officePaths.Add(path);
                    }
                }
                if (path == "/api/health")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"" + Deployment + "\"}");
                }
                if (path == "/api/auth/login")
                {
                    return LoginOkJson();
                }
                if (path == "/api/auth/me")
                {
                    if (host == "office.example.test" && officeRejectsSession)
                    {
                        return StubHttpHandler.JsonResponse(HttpStatusCode.Forbidden, "{\"error_code\":\"network_zone_forbidden\"}");
                    }
                    return StubHttpHandler.JsonResponse(
                        HttpStatusCode.OK,
                        "{\"actor\":{\"username\":\"in01\",\"display_name\":\"Operator\",\"role\":\"operator\"}}");
                }
                if (path == "/api/events")
                {
                    if (host == "office.example.test")
                    {
                        return StubHttpHandler.JsonResponse(
                            HttpStatusCode.Forbidden,
                            "{\"error_code\":\"network_zone_forbidden\",\"message\":\"Workshop only\"}");
                    }
                    workshopSseConnected.TrySetResult(true);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "event: stream_ready\ndata: {\"type\":\"stream_ready\"}\n\n",
                            System.Text.Encoding.UTF8,
                            "text/event-stream"),
                    };
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.NotFound, "{}");
            });

            using var api = new ApiClient(store, "0.7.0", handler, CreateDualRouteCatalog());
            await api.LoginAsync("in01", "pw");
            officeRejectsSession = true;

            using var listener = new SseEventListener(store, api, handler);
            listener.Start();
            try
            {
                Task completed = await Task.WhenAny(workshopSseConnected.Task, Task.Delay(5000));
                Assert.Same(workshopSseConnected.Task, completed);
                Assert.Equal("workshop", api.PinnedSessionEndpoint?.Id);
                Assert.DoesNotContain("/api/events/ws", officePaths);
            }
            finally
            {
                await listener.StopAsync();
            }
        }

        [Fact]
        public async Task OutboxFlushPausesOnZoneForbiddenWithoutMarkingConflictAndPreservesDpapi()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var dpapi = new RememberedSessionStore(store);
            Guid deploymentId = Guid.Parse(Deployment);
            dpapi.Save(new RememberedSession
            {
                Session = new PersistedSession
                {
                    Token = "tok-op",
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30).ToUnixTimeMilliseconds(),
                    Actor = new ActorInfo { Username = "in01", DisplayName = "Operator", RoleCode = "operator" },
                },
                DeploymentId = deploymentId,
                SessionId = 10,
                CanonicalUsername = "in01",
            });
            store.SaveOfflineOutbox(deploymentId, "in01", new List<OfflineOutboxItem>
            {
                new()
                {
                    ClientOpId = "op-1",
                    Username = "in01",
                    OrderId = 42,
                    OrderCode = "DH-042",
                    ExpectedRevision = 1,
                    ClientCompletedAtMs = 1700000000000,
                    QueuedAtMs = 1700000000000,
                    SyncState = OfflineOutboxItem.SyncStatePending,
                },
            });

            bool rejectZone = false;
            using var handler = new StubHttpHandler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath == "/api/health")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"" + Deployment + "\"}");
                }
                if (request.RequestUri.AbsolutePath == "/api/auth/login")
                {
                    return LoginOkJson();
                }
                if (rejectZone)
                {
                    return StubHttpHandler.JsonResponse(
                        HttpStatusCode.Forbidden,
                        "{\"error_code\":\"network_zone_forbidden\",\"message\":\"Workshop only\"}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}");
            });

            using var api = new ApiClient(store, "0.7.0", handler, CreateDualRouteCatalog());
            await api.LoginAsync("in01", "pw");
            rejectZone = true;

            var vm = new WorkshopShellViewModel(api, store, new FakeSmbProbe(), new TestLocalizationProvider(), deploymentId: deploymentId);
            await vm.InitializeAsync(new ActorInfo { Username = "in01", DisplayName = "Operator", RoleCode = "operator" });

            Assert.True(vm.IsWaitingWorkshopRoute);
            Assert.Equal(1, vm.PendingOutboxCount);
            Assert.Equal(0, vm.ConflictOutboxCount);
            Assert.NotNull(dpapi.Load());
            List<OfflineOutboxItem> savedOutbox = store.LoadOfflineOutbox(deploymentId, "in01");
            Assert.Single(savedOutbox);
            Assert.Equal(OfflineOutboxItem.SyncStatePending, savedOutbox[0].SyncState);
        }

        [Fact]
        public void OperatorLoginRejectedOnOfficeZoneTranslatesToWorkshopOnlyMessage()
        {
            var loc = new TestLocalizationProvider();
            var ex = new ApiException(HttpStatusCode.Forbidden, "network_zone_forbidden", "Workshop only");
            string text = ViewModelHelpers.TranslateException(ex, loc);
            Assert.Equal(loc.Get(LocalizationKeys.ErrorNetworkZoneForbiddenLogin), text);
        }

        private sealed class FakeSmbProbe : ILocalSmbProbe
        {
            public Task<LocalSmbCheckResult> CheckFileExistsAsync(string? relPath, TimeSpan? timeout = null, CancellationToken ct = default) => Task.FromResult(LocalSmbCheckResult.Missing);
            public bool OpenInExplorer(string? relPath) => false;
            public Task<bool> OpenInExplorerAsync(string? relPath, CancellationToken ct = default) => Task.FromResult(false);
            public string? BuildUncPath(string? relPath) => null;
        }
    }
}
