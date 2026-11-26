using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class TrustedRouteTests
    {
        private const string Deployment = "77dd6a1d-342f-4ae7-a534-b27334063f13";
        private const string OtherDeployment = "fb96629e-184d-49ab-ac56-52d26d921e54";

        [Fact]
        public void OldSseSettingMigratesOnceAndExplicitSseSurvives()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            File.WriteAllText(store.ConfigPath, "{\"EventsTransport\":\"sse\"}");

            ClientConfig migrated = store.LoadConfig();
            Assert.Equal("auto", migrated.EventsTransport);
            Assert.Equal(1, migrated.ConfigSchemaVersion);

            migrated.EventsTransport = "sse";
            store.SaveConfig(migrated);
            Assert.Equal("sse", new LocalConfigStore(tmp.Path).LoadConfig().EventsTransport);
        }

        [Fact]
        public async Task DeploymentMismatchBlocksLoginButKeepsAnonymousUpdateRoute()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((request, _) =>
            {
                Assert.Null(request.Headers.Authorization);
                Assert.False(request.Headers.Contains("X-PrintWork-Deployment-Id"));
                Assert.Equal("trusted.example.test", request.RequestUri!.Host);
                return request.RequestUri.AbsolutePath switch
                {
                    "/api/health" => StubHttpHandler.JsonResponse(
                        HttpStatusCode.OK, "{\"deployment_id\":\"" + OtherDeployment + "\"}"),
                    "/api/version" => StubHttpHandler.JsonResponse(
                        HttpStatusCode.OK, "{\"latest_version\":\"1.2.0\"}"),
                    "/api/updates/printwork.exe" => new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("installer fixture"),
                    },
                    _ => throw new InvalidOperationException("Unexpected route " + request.RequestUri.AbsolutePath),
                };
            });
            using var api = new ApiClient(store, "1.0.0", handler, CreateCatalog());

            var mismatch = await Assert.ThrowsAsync<ApiException>(() => api.LoginAsync("in01", "fixture-password"));
            Assert.Equal("deployment_mismatch", mismatch.ErrorCode);
            Assert.Null(api.Routes.State.ActiveDataEndpoint);
            Assert.Equal("1.2.0", (await api.GetVersionAsync()).LatestVersion);
            string download = Path.Combine(tmp.Path, "installer.exe");
            await api.DownloadUpdateToFileAsync("/api/updates/printwork.exe", download);
            Assert.Equal("installer fixture", File.ReadAllText(download));
        }

        [Fact]
        public async Task LoginAndRestCarryExactVerifiedDeploymentAndIgnoreUserOrigin()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveConfig(new ClientConfig { ServerBaseUrl = "https://untrusted.example.test" });
            using var handler = new StubHttpHandler((request, _) =>
            {
                Assert.Equal("trusted.example.test", request.RequestUri!.Host);
                if (request.RequestUri.AbsolutePath == "/api/health")
                {
                    Assert.Null(request.Headers.Authorization);
                    Assert.False(request.Headers.Contains("X-PrintWork-Deployment-Id"));
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"" + Deployment + "\"}");
                }

                Assert.Equal(new[] { Deployment }, request.Headers.GetValues("X-PrintWork-Deployment-Id"));
                if (request.RequestUri.AbsolutePath == "/api/auth/login")
                {
                    Assert.Null(request.Headers.Authorization);
                    return StubHttpHandler.JsonResponse(
                        HttpStatusCode.OK,
                        "{\"token\":\"fixture-token\",\"session_id\":42,\"deployment_id\":\"" + Deployment + "\"}");
                }

                Assert.Equal("fixture-token", request.Headers.Authorization?.Parameter);
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"session_id\":42}");
            });
            using var api = new ApiClient(store, "1.0.0", handler, CreateCatalog());

            await api.LoginAsync("in01", "fixture-password");
            Assert.Equal(Guid.Parse(Deployment), api.SessionDeploymentId);
            Assert.Equal(42L, (await api.GetMeAsync()).SessionId);
        }

        [Fact]
        public void NewOutboxIgnoresLegacyFileAndPartitionsClusters()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveOfflineOutbox("in01", new() { new OfflineOutboxItem { OrderId = 11 } });

            var deployment = Guid.Parse(Deployment);
            Assert.Empty(store.LoadOfflineOutbox(deployment, "IN01"));
            Assert.True(store.HasLegacyOfflineOutbox("in01"));

            store.SaveOfflineOutbox(deployment, "IN01", new() { new OfflineOutboxItem { OrderId = 22 } });
            Assert.Equal(22L, Assert.Single(store.LoadOfflineOutbox(deployment, "in01")).OrderId);
            Assert.Empty(store.LoadOfflineOutbox(Guid.Parse(OtherDeployment), "in01"));
            Assert.Equal(11L, Assert.Single(store.LoadOfflineOutbox("in01")).OrderId);
        }

        [Fact]
        public async Task PendingOutboxWriteCannotUseReplacementAccountToken()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((request, body) =>
            {
                if (request.RequestUri!.AbsolutePath == "/api/health")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"" + Deployment + "\"}");
                }

                Assert.Equal("/api/auth/login", request.RequestUri.AbsolutePath);
                string username = body.Contains("in02") ? "in02" : "in01";
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"token\":\"fixture-token-" + username +
                    "\",\"session_id\":42,\"actor\":{\"username\":\"" + username +
                    "\"},\"deployment_id\":\"" + Deployment + "\"}");
            });
            using var api = new ApiClient(store, "1.0.0", handler, CreateCatalog());
            await api.LoginAsync("in01", "fixture");
            await api.LoginAsync("in02", "fixture");

            var expired = await Assert.ThrowsAsync<ApiException>(() => api.CompleteOrderOfflineAsync(
                11L, 2L, "fixture-operation", 1, 123L,
                expectedDeploymentId: Guid.Parse(Deployment), expectedSessionId: 42L, expectedUsername: "in01"));
            Assert.Equal("session_expired", expired.ErrorCode);
        }

        [Fact]
        public async Task InvalidatedInFlightHealthCannotAuthorizeLogin()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new PendingHealthHandler();
            using var api = new ApiClient(store, "1.0.0", handler, CreateCatalog());

            Task<PrintWork.Core.Contracts.LoginResponse> login = api.LoginAsync("in01", "fixture");
            await handler.Started.Task;
            api.MarkDeploymentMismatch(new Uri("https://trusted.example.test/api/events"));
            handler.Health.SetResult(StubHttpHandler.JsonResponse(
                HttpStatusCode.OK, "{\"deployment_id\":\"" + Deployment + "\"}"));

            await Assert.ThrowsAsync<HttpRequestException>(() => login);
            Assert.Null(api.Routes.State.ActiveDataEndpoint);
        }

        private sealed class PendingHealthHandler : HttpMessageHandler
        {
            public TaskCompletionSource<bool> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<HttpResponseMessage> Health { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Assert.Equal("/api/health", request.RequestUri!.AbsolutePath);
                Started.TrySetResult(true);
                return Health.Task;
            }
        }

        private static TrustedEndpointCatalog CreateCatalog() => TrustedEndpointCatalog.Parse(
            "{\"catalog_version\":1,\"endpoints\":[{\"id\":\"trusted\",\"label\":\"Test\"," +
            "\"origin\":\"https://trusted.example.test\",\"expected_dns_name\":\"trusted.example.test\"," +
            "\"expected_deployment_id\":\"" + Deployment + "\",\"pins\":[]}]}");
    }
}
