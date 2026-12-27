using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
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
            ReleaseManifestResponse manifest = await api.GetVersionAsync();
            Assert.Equal("1.2.0", manifest.LatestVersion);
            string download = Path.Combine(tmp.Path, "installer.exe");
            await api.DownloadUpdateToFileAsync("/api/updates/printwork.exe", download, endpoint: manifest.Endpoint);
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

        [Fact]
        public async Task TunnelWaitsBrieflyForReadyLanEvenWhenTunnelIsSelected()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveConfig(new ClientConfig { SelectedEndpointId = "public" });
            using var handler = new ParallelHealthHandler();
            using var api = new ApiClient(store, "1.0.0", handler, CreateParallelCatalog());

            Task<ActiveEndpointState> refresh = api.RefreshRoutesAsync();
            Assert.True(handler.BothStarted.Task.IsCompleted);
            handler.Tunnel.SetResult(Health(Deployment));
            Assert.False(refresh.IsCompleted);
            handler.Lan.SetResult(Health(Deployment));

            ActiveEndpointState state = await refresh;
            Assert.Equal("lan", state.ActiveDataEndpoint?.Id);
        }

        [Fact]
        public async Task HealthyLanDoesNotWaitForUnresponsiveTunnel()
        {
            using var tmp = new TempDirScope();
            using var handler = new ParallelHealthHandler();
            using var api = new ApiClient(new LocalConfigStore(tmp.Path), "1.0.0", handler, CreateParallelCatalog());
            api.Routes.ProbeTimeLimit = Timeout.InfiniteTimeSpan; // whoever waits for the silent server never ends

            Task<ActiveEndpointState> refresh = api.RefreshRoutesAsync();
            Assert.True(handler.BothStarted.Task.IsCompleted);
            handler.Lan.SetResult(Health(Deployment));

            Assert.Same(refresh, await Task.WhenAny(refresh, Task.Delay(10000)));
            Assert.Equal("lan", (await refresh).ActiveDataEndpoint?.Id);
        }

        [Fact]
        public async Task MismatchedLanCannotWinOverVerifiedTunnel()
        {
            using var tmp = new TempDirScope();
            using var handler = new ParallelHealthHandler();
            using var api = new ApiClient(new LocalConfigStore(tmp.Path), "1.0.0", handler, CreateParallelCatalog());
            Task<ActiveEndpointState> refresh = api.RefreshRoutesAsync();
            handler.Tunnel.SetResult(Health(Deployment));
            handler.Lan.SetResult(Health(OtherDeployment));
            Assert.Equal("public", (await refresh).ActiveDataEndpoint?.Id);
        }

        [Fact]
        public async Task TunnelWinsAfterLanGraceExpires()
        {
            using var tmp = new TempDirScope();
            using var handler = new ParallelHealthHandler();
            using var api = new ApiClient(new LocalConfigStore(tmp.Path), "1.0.0", handler, CreateParallelCatalog());
            api.Routes.ProbeTimeLimit = Timeout.InfiniteTimeSpan; // whoever waits for the silent server never ends

            Task<ActiveEndpointState> refresh = api.RefreshRoutesAsync();
            handler.Tunnel.SetResult(Health(Deployment));
            Assert.Same(refresh, await Task.WhenAny(refresh, Task.Delay(10000)));
            Assert.Equal(ActiveTransportKind.Tunnel, (await refresh).TransportKind);
        }

        [Fact]
        public async Task CustomDeploymentRequiresExplicitConfirmationAndFreshExactOriginPreflight()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveUserEndpoints(new[]
            {
                new UserEndpointEntry { Id = "custom", BaseUrl = "custom.example.test", ExpectedDeploymentId = Guid.Parse(Deployment) },
            });
            var catalog = new ConfiguredEndpointCatalog(CreateCatalog(), store);
            Assert.Equal(Guid.Empty, Assert.Single(catalog.Endpoints).ExpectedDeploymentId);
            int logins = 0;
            string serverDeployment = Deployment;
            using var handler = new StubHttpHandler((request, _) =>
            {
                Assert.Equal("custom.example.test", request.RequestUri!.Host);
                Assert.Null(request.Headers.Authorization);
                if (request.RequestUri.AbsolutePath == "/api/health")
                {
                    return Health(serverDeployment);
                }
                Assert.Equal("/api/auth/login", request.RequestUri.AbsolutePath);
                logins++;
                Assert.Equal(new[] { Deployment }, request.Headers.GetValues("X-PrintWork-Deployment-Id"));
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"token\":\"fixture-token\"," +
                    "\"session_id\":42,\"deployment_id\":\"" + Deployment + "\"}");
            });
            using var api = new ApiClient(store, "1.0.0", handler, catalog);
            var vm = new LoginViewModel(api, store, new UpdateService(api, store), new TestLocalizationProvider(),
                requireTrustedRoutes: true) { Username = "in01" };

            await vm.DiscoverRoutesAsync();
            Assert.True(vm.CanSubmit);
            Assert.Null(await vm.LoginAsync("fixture", confirm: _ => false));
            Assert.Equal(0, logins);
            Assert.Null(api.Routes.State.ActiveDataEndpoint);

            Assert.Null(await vm.LoginAsync("fixture", confirm: _ =>
            {
                serverDeployment = OtherDeployment;
                return true;
            }));
            Assert.Equal(0, logins);
            Assert.Null(api.Routes.State.ActiveDataEndpoint);

            serverDeployment = Deployment;
            await vm.DiscoverRoutesAsync();
            Assert.NotNull(await vm.LoginAsync("fixture"));
            Assert.Equal(1, logins);
            Assert.Equal(ActiveTransportKind.Tunnel, api.Routes.ActiveTransportKind);
        }

        [Fact]
        public async Task RememberedCustomApprovalReestablishesOnlyTheSameConfiguredOrigin()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveUserEndpoints(new[] { new UserEndpointEntry { Id = "custom", BaseUrl = "first.example.test" } });
            Guid deployment = Guid.Parse(Deployment);
            var remembered = new RememberedSessionStore(store);
            remembered.Save(new RememberedSession
            {
                CanonicalUsername = "in01", DeploymentId = deployment, SessionId = 42,
                ConfirmedCustomOrigin = "https://first.example.test",
                Session = new PersistedSession
                {
                    Token = "fixture-session", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds(),
                    Actor = new ActorInfo { Username = "in01", RoleCode = "operator" },
                },
            });

            using var handler = new StubHttpHandler((request, _) =>
            {
                Assert.Equal("first.example.test", request.RequestUri!.Host);
                Assert.Equal("/api/health", request.RequestUri.AbsolutePath);
                Assert.Null(request.Headers.Authorization);
                return Health(Deployment);
            });
            using var api = new ApiClient(store, "1.0.0", handler, new ConfiguredEndpointCatalog(CreateCatalog(), store));
            RememberedSession restored = Assert.IsType<RememberedSession>(remembered.Load());
            Assert.False(await api.TryRestoreSessionAsync(restored.Session.Token, deployment));
            Assert.True(api.RestoreRememberedEndpoint(restored));
            Assert.True(await api.TryRestoreSessionAsync(restored.Session.Token, deployment));

            store.SaveUserEndpoints(new[] { new UserEndpointEntry { Id = "custom", BaseUrl = "second.example.test" } });
            using var updated = new ApiClient(store, "1.0.0", handler, new ConfiguredEndpointCatalog(CreateCatalog(), store));
            Assert.False(updated.RestoreRememberedEndpoint(restored));
            Assert.False(await updated.TryRestoreSessionAsync(restored.Session.Token, deployment));
        }

        [Fact]
        public async Task ChangedConfiguredOriginInvalidatesPendingDeploymentApproval()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveUserEndpoints(new[] { new UserEndpointEntry { Id = "custom", BaseUrl = "first.example.test" } });
            using var handler = new StubHttpHandler((_, __) => Health(Deployment));
            using var api = new ApiClient(store, "1.0.0", handler, new ConfiguredEndpointCatalog(CreateCatalog(), store));
            EndpointProbeResult old = Assert.Single((await api.RefreshRoutesAsync()).Probes);

            store.SaveUserEndpoints(new[] { new UserEndpointEntry { Id = "custom", BaseUrl = "second.example.test" } });
            Assert.True(api.ReloadConfiguredEndpoints());
            Assert.Null(api.ConfirmDeployment(old));
            Assert.Equal("second.example.test", Assert.Single(api.Routes.Endpoints).Origin.Host);
            Assert.Null(api.Routes.State.ActiveDataEndpoint);
        }

        [Fact]
        public async Task AllProbesTimeOutEvenIfHandlerIgnoresCancellation()
        {
            using var tmp = new TempDirScope();
            using var handler = new ParallelHealthHandler();
            using var api = new ApiClient(new LocalConfigStore(tmp.Path), "1.0.0", handler, CreateParallelCatalog());
            Assert.Equal(1200, api.Routes.ProbeTimeLimit.TotalMilliseconds);

            Task<ActiveEndpointState> refresh = api.RefreshRoutesAsync();
            Assert.Same(refresh, await Task.WhenAny(refresh, Task.Delay(TimeSpan.FromSeconds(30))));
            Assert.Null((await refresh).ActiveDataEndpoint);
        }

        [Fact]
        public async Task DiscoverRoutesAsync_AutoSelectsRespondingUnconfirmedRouteAndClearsStaleInput()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveUserEndpoints(new[]
            {
                new UserEndpointEntry { Id = "first", Label = "Primary", BaseUrl = "first.example.test" },
                new UserEndpointEntry { Id = "second", Label = "Secondary", BaseUrl = "second.example.test" },
                new UserEndpointEntry { Id = "third", Label = "Tertiary", BaseUrl = "third.example.test" },
            });
            using var handler = new StubHttpHandler((request, _) =>
            {
                if (request.RequestUri!.Host == "first.example.test")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.ServiceUnavailable, "{}");
                }
                return Health(Deployment);
            });
            using var api = new ApiClient(store, "1.0.0", handler, new ConfiguredEndpointCatalog(CreateCatalog(), store));
            var vm = new LoginViewModel(api, store, new UpdateService(api, store), new TestLocalizationProvider(),
                requireTrustedRoutes: true) { Username = "in01" };

            vm.UpdateServerInput("https://unconfigured.example");
            Assert.False(vm.CanSubmit);

            await vm.DiscoverRoutesAsync();

            Assert.Contains(vm.SelectedEndpointId, new[] { "second", "third" });
            Assert.StartsWith($"loc:{LocalizationKeys.LoginRouteLatency}:", vm.SelectedEndpointLabel, StringComparison.Ordinal);
            Assert.True(vm.CanSubmit);
            Assert.Equal($"loc:{LocalizationKeys.LoginServerFoundPendingConfirm}", vm.ActiveTransportBadgeText);
            Assert.Equal($"loc:{LocalizationKeys.LoginServerFoundPendingPrompt}", vm.ConnectionStatus);

            vm.UpdateServerInput("https://unconfigured.example");
            Assert.False(vm.CanSubmit);
            vm.SelectedEndpointId = vm.SelectedEndpointId == "second" ? "third" : "second";
            Assert.True(vm.CanSubmit);

            vm.UpdateServerInput("https://unconfigured.example");
            Assert.False(vm.CanSubmit);
            vm.ReloadConnectionConfig();
            Assert.True(vm.CanSubmit);
        }

        [Fact]
        public void InternalCaLanCertificateIsOfferedForTofuWithSubjectAndIssuer()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            TrustedEndpoint endpoint = CreateOfficeLanEndpoint(store);
            using RSA caKey = RSA.Create(2048);
            using X509Certificate2 ca = CreateInternalCa(caKey);
            using X509Certificate2 leaf = CreateLanLeaf("10.0.0.10", ca, caKey);
            ObservedLanCertificate? observed = null;

            Assert.False(CertificatePinValidator.ValidateCertificate(endpoint, leaf, null, store, (_, offer) => observed = offer));

            Assert.NotNull(observed);
            Assert.False(observed!.IsMismatch);
            Assert.Equal("CN=nas-office-fixture", observed.Subject);
            Assert.Equal("CN=fixture-internal-ca", observed.Issuer);
            Assert.Equal(CertificatePinValidator.ComputeCertificateSha256Hex(leaf), observed.CertSha256);
            Assert.True(observed.NotAfterUtc > DateTime.UtcNow);
            Assert.False(store.TryGetTofuPin(CertificatePinValidator.GetPinKey(endpoint.Origin), out _));
        }

        [Fact]
        public void ChangedLanCertificateReportsMismatchWithOldAndNewDigestAndStaysBlocked()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            TrustedEndpoint endpoint = CreateOfficeLanEndpoint(store);
            using RSA caKey = RSA.Create(2048);
            using X509Certificate2 ca = CreateInternalCa(caKey);
            using X509Certificate2 original = CreateLanLeaf("10.0.0.10", ca, caKey);
            using X509Certificate2 replacement = CreateLanLeaf("10.0.0.10", ca, caKey);
            string pinned = CertificatePinValidator.ComputeCertificateSha256Hex(original);
            store.SaveTofuPin(CertificatePinValidator.GetPinKey(endpoint.Origin), pinned);
            ObservedLanCertificate? observed = null;

            Assert.True(CertificatePinValidator.ValidateCertificate(endpoint, original, null, store));
            Assert.False(CertificatePinValidator.ValidateCertificate(endpoint, replacement, null, store, (_, offer) => observed = offer));

            Assert.True(observed!.IsMismatch);
            Assert.Equal(pinned, observed.PinnedSha256);
            Assert.Equal(CertificatePinValidator.ComputeCertificateSha256Hex(replacement), observed.CertSha256);
        }

        [Fact]
        public void ApiClientOffersOnlyFirstTimeLanCertificateAndRefusesToOverrideMismatch()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var catalog = new ConfiguredEndpointCatalog(
                TrustedEndpointCatalog.Parse("{\"catalog_version\":1,\"endpoints\":[]}"), store);
            using var api = new ApiClient(store, "1.0.0", endpointCatalog: catalog);
            TrustedEndpoint endpoint = Assert.Single(catalog.Endpoints, e => e.Origin.Host == "10.0.0.10");
            using RSA caKey = RSA.Create(2048);
            using X509Certificate2 ca = CreateInternalCa(caKey);
            using X509Certificate2 first = CreateLanLeaf("10.0.0.10", ca, caKey);
            using X509Certificate2 second = CreateLanLeaf("10.0.0.10", ca, caKey);

            Assert.False(api.ValidateRouteCertificate(endpoint, first, null));
            ObservedLanCertificate offer = Assert.IsType<ObservedLanCertificate>(api.GetPendingLanCertificateDetails(endpoint));
            Assert.Equal("CN=fixture-internal-ca", offer.Issuer);
            Assert.False(api.ConfirmLanCertificate(endpoint, CertificatePinValidator.ComputeCertificateSha256Hex(second)));
            Assert.True(api.ConfirmLanCertificate(endpoint, offer.CertSha256));
            Assert.True(api.ValidateRouteCertificate(endpoint, first, null));

            Assert.False(api.ValidateRouteCertificate(endpoint, second, null));
            Assert.Null(api.GetPendingLanCertificate(endpoint));
            ObservedLanCertificate mismatch = Assert.IsType<ObservedLanCertificate>(api.GetLanCertificateMismatch(endpoint));
            Assert.Equal(offer.CertSha256, mismatch.PinnedSha256);
            Assert.False(api.ConfirmLanCertificate(endpoint, mismatch.CertSha256));
        }

        [Fact]
        public void LatestCertificateReplacesTheOfferAndAPinnedMatchClearsAStaleMismatch()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var catalog = new ConfiguredEndpointCatalog(
                TrustedEndpointCatalog.Parse("{\"catalog_version\":1,\"endpoints\":[]}"), store);
            using var api = new ApiClient(store, "1.0.0", endpointCatalog: catalog);
            TrustedEndpoint endpoint = Assert.Single(catalog.Endpoints, e => e.Origin.Host == "10.0.0.10");
            using RSA caKey = RSA.Create(2048);
            using X509Certificate2 ca = CreateInternalCa(caKey);
            using X509Certificate2 first = CreateLanLeaf("10.0.0.10", ca, caKey);
            using X509Certificate2 second = CreateLanLeaf("10.0.0.10", ca, caKey);
            string firstDigest = CertificatePinValidator.ComputeCertificateSha256Hex(first);
            string secondDigest = CertificatePinValidator.ComputeCertificateSha256Hex(second);

            Assert.False(api.ValidateRouteCertificate(endpoint, first, null));
            Assert.False(api.ValidateRouteCertificate(endpoint, second, null));
            Assert.Equal(secondDigest, api.GetPendingLanCertificate(endpoint));

            // The user was still reading the first fingerprint: that confirmation is void.
            Assert.False(api.ConfirmLanCertificate(endpoint, firstDigest));
            Assert.False(store.TryGetTofuPin(CertificatePinValidator.GetPinKey(endpoint.Origin), out _));
            Assert.True(api.ConfirmLanCertificate(endpoint, secondDigest));

            Assert.False(api.ValidateRouteCertificate(endpoint, first, null));
            Assert.NotNull(api.GetLanCertificateMismatch(endpoint));
            Assert.Null(api.GetPendingLanCertificate(endpoint));
            Assert.False(api.ConfirmLanCertificate(endpoint, firstDigest));
            Assert.True(api.ValidateRouteCertificate(endpoint, second, null));
            Assert.Null(api.GetLanCertificateMismatch(endpoint));
        }

        [Fact]
        public async Task CertificateChangedWhileTheDialogIsOpenTellsTheUserToTryAgain()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveUserEndpoints(new[] { new UserEndpointEntry { Id = "lan-office", Label = "Office", BaseUrl = "https://10.0.0.10:8443", Kind = "lan" } });
            var catalog = new ConfiguredEndpointCatalog(
                TrustedEndpointCatalog.Parse("{\"catalog_version\":1,\"endpoints\":[]}"), store);
            using var handler = new StubHttpHandler((_, _) => Health(Deployment));
            using var api = new ApiClient(store, "1.0.0", handler, catalog);
            TrustedEndpoint endpoint = Assert.Single(catalog.Endpoints);
            using RSA caKey = RSA.Create(2048);
            using X509Certificate2 ca = CreateInternalCa(caKey);
            using X509Certificate2 first = CreateLanLeaf("10.0.0.10", ca, caKey);
            using X509Certificate2 second = CreateLanLeaf("10.0.0.10", ca, caKey);
            var vm = new LoginViewModel(api, store, new UpdateService(api, store), new TestLocalizationProvider(),
                requireTrustedRoutes: true) { Username = "in01" };
            await vm.DiscoverRoutesAsync();
            Assert.False(api.ValidateRouteCertificate(endpoint, first, null));

            Assert.Null(await vm.LoginAsync("fixture", confirm: _ => false));
            Assert.Equal(string.Empty, vm.ErrorMessage); // the user cancelled: nothing to explain

            Assert.Null(await vm.LoginAsync("fixture", confirm: _ => !api.ValidateRouteCertificate(endpoint, second, null)));
            Assert.Equal($"loc:{LocalizationKeys.LoginStaleOffer}", vm.ErrorMessage);
        }

        [Theory]
        [InlineData("00000000-0000-0000-0000-000000000000")]
        [InlineData("11111111-1111-1111-1111-111111111111")]
        [InlineData(null)]
        public async Task HealthWithEmptyOrInvalidDeploymentIdReportsNoMeasurement(string? deployment)
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                deployment is null ? "{\"status\":\"ok\"}" : "{\"deployment_id\":\"" + deployment + "\"}"));
            using var api = new ApiClient(store, "1.0.0", handler, CreateCatalog());

            ActiveEndpointState state = await api.RefreshRoutesAsync();

            EndpointProbeResult probe = Assert.Single(state.Probes);
            Assert.Null(probe.RoundtripMs);
            Assert.Null(probe.ObservedDeploymentId);
            Assert.Null(state.ActiveDataEndpoint);
        }

        [Fact]
        public void The_shipped_catalog_names_the_office_and_remote_servers_and_keeps_every_default_row()
        {
            TrustedEndpointCatalog shipped = ShippedCatalog();
            Assert.InRange(shipped.CatalogVersion, 20261227, 20991231);
            Assert.Equal(new[]
            {
                "lan-office https://10.0.0.10:8443/ nas-adver-tt-hq.synology.me",
                "public-tunnel https://pw.truongthinhads.vn/ pw.truongthinhads.vn",
            }, shipped.Endpoints.Select(e => e.Id + " " + e.Origin + " " + e.ExpectedDnsName));
            Assert.All(shipped.Endpoints, e => Assert.Equal(Guid.Parse("0ce294a0-70ba-401f-848d-87b55d711189"), e.ExpectedDeploymentId));
            Assert.All(shipped.Endpoints, e => Assert.Empty(e.Pins));

            // A new PC lists the same servers, under the same names, as before the catalog had entries.
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            string[] Rows() => store.GetDefaultUserEndpoints().Select(e => e.Id + " " + e.Label + " " + e.BaseUrl).OrderBy(row => row).ToArray();
            string[] before = Rows();
            var catalog = new ConfiguredEndpointCatalog(shipped, store);
            Assert.Equal(before, Rows());
            Assert.Equal(Guid.Empty, Assert.Single(catalog.Endpoints, e => e.Id == "lan-workshop").ExpectedDeploymentId);

            // A list the user reordered and renamed keeps its trust by address; another address has none.
            store.SaveUserEndpoints(new[]
            {
                new UserEndpointEntry { Id = "custom-1", Label = "Home", BaseUrl = "https://pw.truongthinhads.vn" },
                new UserEndpointEntry { Id = "lan-office", Label = "Our NAS", BaseUrl = "https://10.0.0.10:8443" },
                new UserEndpointEntry { Id = "public-tunnel", Label = "Other", BaseUrl = "https://10.0.0.11:8443" },
            });
            Assert.True(catalog.Reload());
            Assert.Equal(new[] { "pw.truongthinhads.vn True", "nas-adver-tt-hq.synology.me True", "10.0.0.11 False" },
                catalog.Endpoints.Select(e => e.ExpectedDnsName + " " + (e.ExpectedDeploymentId != Guid.Empty)));
        }

        [Fact]
        public async Task A_session_whose_server_was_confirmed_by_hand_is_restored_on_the_shipped_catalog()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            TrustedEndpointCatalog shipped = ShippedCatalog();
            Guid deployment = shipped.Endpoints[0].ExpectedDeploymentId;
            using var handler = new StubHttpHandler((_, _) => Health(deployment.ToString("D")));
            using var api = new ApiClient(store, "1.0.0", handler, new ConfiguredEndpointCatalog(shipped, store));
            var saved = new RememberedSession
            {
                CanonicalUsername = "in01", SessionId = 42, DeploymentId = deployment, ConfirmedCustomOrigin = "https://pw.truongthinhads.vn",
            };

            Assert.True(api.RestoreRememberedEndpoint(saved));
            Assert.True(await api.TryRestoreSessionAsync("fixture-session", deployment, 42, "in01", saved.ConfirmedCustomOrigin));
            saved.DeploymentId = Guid.Parse(OtherDeployment);
            Assert.False(api.RestoreRememberedEndpoint(saved));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task The_old_sign_in_says_the_server_is_wrong_and_logs_the_details(bool certificate)
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            bool replaced = false;
            using var handler = new StubHttpHandler((_, _) => !replaced ? Health(Deployment)
                : certificate ? new HttpResponseMessage(HttpStatusCode.NotFound) : Health(OtherDeployment));
            TrustedEndpointCatalog office = TrustedEndpointCatalog.Parse(
                "{\"catalog_version\":1,\"endpoints\":[{\"id\":\"lan\",\"label\":\"LAN\",\"origin\":\"https://10.0.0.10:8443\"," +
                "\"expected_dns_name\":\"nas.example.test\",\"expected_deployment_id\":\"" + Deployment + "\",\"pins\":[]}]}");
            store.SaveUserEndpoints(new[] { new UserEndpointEntry { Id = "lan", Label = "LAN", BaseUrl = "https://10.0.0.10:8443" } });
            using var api = new ApiClient(store, "1.0.0", handler, new ConfiguredEndpointCatalog(office, store));
            var vm = new LoginViewModel(api, store, new UpdateService(api, store), new TestLocalizationProvider(),
                requireTrustedRoutes: true) { Username = "in01" };
            await vm.DiscoverRoutesAsync();
            Assert.True(vm.CanSubmit);
            Assert.Equal(string.Empty, vm.ConnectionStatus);

            replaced = true;
            string[] details = { Deployment, OtherDeployment };
            if (certificate)
            {
                using RSA caKey = RSA.Create(2048);
                using X509Certificate2 ca = CreateInternalCa(caKey);
                using X509Certificate2 leaf = CreateLanLeaf("nas.example.test", ca, caKey);
                details = new[] { new string('A', 64), CertificatePinValidator.ComputeCertificateSha256Hex(leaf) };
                store.SaveTofuPin("10.0.0.10:8443", details[0]);
                Assert.False(api.ValidateRouteCertificate(api.Routes.Endpoints[0], leaf, null));
            }
            Assert.Null(await vm.LoginAsync("fixture", confirm: _ => throw new InvalidOperationException("asked")));
            Assert.Equal("loc:Login_WrongServer", vm.ErrorMessage);

            await vm.DiscoverRoutesAsync();
            Assert.Equal("loc:Login_WrongServer", vm.ConnectionStatus);
            Assert.False(vm.CanSubmit);
            string log = File.ReadAllText(Assert.Single(Directory.GetFiles(store.LogsDirectory)));
            Assert.All(details, value => Assert.Contains(value, log));
        }

        [Theory]
        [InlineData(true, true, true, "trusted")] // renewed: name and public chain are valid, the old pin must not lock people out
        [InlineData(true, true, false, "mismatch")]
        [InlineData(true, false, true, "trusted")]
        [InlineData(true, false, false, "missing_root")] // Windows 7 without the root: named, never asked
        [InlineData(false, true, true, "mismatch")] // added by hand: as strict as before
        [InlineData(false, false, true, "trusted")]
        [InlineData(false, false, false, "offer")]
        public void A_built_in_lan_address_follows_its_name_and_public_chain_and_asks_nobody(bool builtIn, bool oldPin, bool publicChain, string expected)
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using RSA caKey = RSA.Create(2048);
            using X509Certificate2 ca = CreateInternalCa(caKey);
            using X509Certificate2 leaf = CreateLanLeaf("nas.example.test", ca, caKey);
            using X509Certificate2 otherName = CreateLanLeaf("other.example.test", ca, caKey);
            TrustedEndpoint endpoint = Assert.Single(TrustedEndpointCatalog.Parse(
                "{\"catalog_version\":1,\"endpoints\":[{\"id\":\"lan\",\"label\":\"LAN\",\"origin\":\"https://10.0.0.10:8443\"," +
                "\"expected_dns_name\":\"nas.example.test\",\"expected_deployment_id\":\"" + Deployment + "\",\"pins\":[]}]}").Endpoints);
            if (oldPin)
            {
                store.SaveTofuPin(CertificatePinValidator.GetPinKey(endpoint.Origin), new string('A', 64));
            }
            string outcome = "refused";
            bool Chain(X509Certificate2 _, X509Chain? offered, bool revocation, out bool untrustedRoot)
            {
                untrustedRoot = !publicChain;
                return publicChain;
            }
            bool Validate(X509Certificate2 cert) => CertificatePinValidator.ValidateCertificate(endpoint, cert, null, store,
                (_, seen) => outcome = seen.IsMismatch ? "mismatch" : "offer", _ => outcome = "missing_root", builtIn, Chain);

            Assert.False(Validate(otherName));
            Assert.Equal("refused", outcome);
            Assert.Equal(expected == "trusted", Validate(leaf));
            Assert.Equal(expected == "trusted" ? "refused" : expected, outcome);
        }

        /// <summary>The catalog inside PrintWork.Desktop.exe, without the machine catalog of this PC.</summary>
        internal static TrustedEndpointCatalog ShippedCatalog()
        {
            using Stream json = typeof(PrintWork.Desktop.App).Assembly.GetManifestResourceStream("PrintWork.Desktop.trusted-endpoints.json")!;
            using var reader = new StreamReader(json);
            return TrustedEndpointCatalog.Parse(reader.ReadToEnd());
        }

        private static TrustedEndpoint CreateOfficeLanEndpoint(LocalConfigStore store)
        {
            store.SaveUserEndpoints(new[] { new UserEndpointEntry { Id = "lan-office", BaseUrl = "10.0.0.10" } });
            var catalog = new ConfiguredEndpointCatalog(
                TrustedEndpointCatalog.Parse("{\"catalog_version\":1,\"endpoints\":[]}"), store);
            return Assert.Single(catalog.Endpoints);
        }

        internal static X509Certificate2 CreateInternalCa(RSA key)
        {
            var request = new CertificateRequest("CN=fixture-internal-ca", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(30));
        }

        internal static X509Certificate2 CreateLanLeaf(string host, X509Certificate2 ca, RSA caKey)
        {
            using RSA key = RSA.Create(2048);
            var request = new CertificateRequest("CN=nas-office-fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            if (IPAddress.TryParse(host, out IPAddress? ip))
            {
                san.AddIpAddress(ip);
            }
            else
            {
                san.AddDnsName(host);
            }
            request.CertificateExtensions.Add(san.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, critical: false));
            byte[] serial = Guid.NewGuid().ToByteArray();
            serial[0] &= 0x7f;
            using X509Certificate2 signed = request.Create(ca.SubjectName, X509SignatureGenerator.CreateForRSA(caKey, RSASignaturePadding.Pkcs1),
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), serial);
            return new X509Certificate2(signed.RawData);
        }

        private static HttpResponseMessage Health(string deployment) =>
            StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"" + deployment + "\"}");

        private static TrustedEndpointCatalog CreateParallelCatalog() => TrustedEndpointCatalog.Parse(
            "{\"catalog_version\":1,\"endpoints\":[" +
            "{\"id\":\"lan\",\"label\":\"LAN\",\"origin\":\"https://nas.local:8443\",\"expected_dns_name\":\"nas.local\"," +
            "\"expected_deployment_id\":\"" + Deployment + "\",\"pins\":[]}," +
            "{\"id\":\"public\",\"label\":\"Public\",\"origin\":\"https://trusted.example.test\",\"expected_dns_name\":\"trusted.example.test\"," +
            "\"expected_deployment_id\":\"" + Deployment + "\",\"pins\":[]}]}");

        private sealed class ParallelHealthHandler : HttpMessageHandler
        {
            private int _started;
            public TaskCompletionSource<bool> BothStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<HttpResponseMessage> Lan { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource<HttpResponseMessage> Tunnel { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Assert.Equal("/api/health", request.RequestUri!.AbsolutePath);
                Assert.Null(request.Headers.Authorization);
                if (Interlocked.Increment(ref _started) == 2)
                {
                    BothStarted.TrySetResult(true);
                }
                return request.RequestUri.Host == "nas.local" ? Lan.Task : Tunnel.Task;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    Lan.TrySetCanceled();
                    Tunnel.TrySetCanceled();
                }
                base.Dispose(disposing);
            }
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

        [Fact]
        public void EmptyEmbeddedCatalog_AcceptsMachineCatalog_WithVersionOne_AndPreservesDiagnostics()
        {
            TrustedEndpointCatalog emptyEmbedded = TrustedEndpointCatalog.Parse("{\"catalog_version\":1,\"endpoints\":[]}");
            TrustedEndpointCatalog machineV1 = CreateCatalog();

            TrustedEndpointCatalog merged = TrustedEndpointCatalog.MergeCatalogs(emptyEmbedded, machineV1);
            Assert.Same(machineV1, merged);
            Assert.Null(merged.Diagnostic);
            Assert.Single(merged.Endpoints);

            TrustedEndpointCatalog stillEmpty = TrustedEndpointCatalog.MergeCatalogs(emptyEmbedded, null);
            Assert.Empty(stillEmpty.Endpoints);
            Assert.Equal("endpoint_catalog_empty", stillEmpty.Diagnostic);

            TrustedEndpointCatalog rejectedSameVersion = TrustedEndpointCatalog.MergeCatalogs(machineV1, machineV1);
            Assert.Equal("outdated_or_empty_machine_catalog", rejectedSameVersion.Diagnostic);

            TrustedEndpointCatalog emptyMachineHighVer = TrustedEndpointCatalog.Parse("{\"catalog_version\":5,\"endpoints\":[]}");
            TrustedEndpointCatalog rejectedEmpty = TrustedEndpointCatalog.MergeCatalogs(emptyEmbedded, emptyMachineHighVer);
            Assert.Empty(rejectedEmpty.Endpoints);
            Assert.Equal("outdated_or_empty_machine_catalog", rejectedEmpty.Diagnostic);

            TrustedEndpointCatalog embeddedV2 = TrustedEndpointCatalog.Parse(
                "{\"catalog_version\":2,\"endpoints\":[{\"id\":\"trusted\",\"label\":\"Test\"," +
                "\"origin\":\"https://trusted.example.test\",\"expected_dns_name\":\"trusted.example.test\"," +
                "\"expected_deployment_id\":\"" + Deployment + "\",\"pins\":[]}]}");
            TrustedEndpointCatalog rejectedDowngrade = TrustedEndpointCatalog.MergeCatalogs(embeddedV2, machineV1);
            Assert.Equal(2, rejectedDowngrade.CatalogVersion);
            Assert.Equal("outdated_or_empty_machine_catalog", rejectedDowngrade.Diagnostic);
        }

        [Fact]
        public async Task HealthProbe_Excludes_502_503_404_And_Oversized_From_ActiveUpdateEndpoint()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            TrustedEndpointCatalog catalog = TrustedEndpointCatalog.Parse(
                "{\"catalog_version\":1,\"endpoints\":[" +
                "{\"id\":\"bad502\",\"label\":\"Bad 502\",\"origin\":\"https://e502.example.test\",\"expected_dns_name\":\"e502.example.test\",\"expected_deployment_id\":\"" + Deployment + "\",\"pins\":[]}," +
                "{\"id\":\"bad503\",\"label\":\"Bad 503\",\"origin\":\"https://e503.example.test\",\"expected_dns_name\":\"e503.example.test\",\"expected_deployment_id\":\"" + Deployment + "\",\"pins\":[]}," +
                "{\"id\":\"bad404\",\"label\":\"Bad 404\",\"origin\":\"https://e404.example.test\",\"expected_dns_name\":\"e404.example.test\",\"expected_deployment_id\":\"" + Deployment + "\",\"pins\":[]}," +
                "{\"id\":\"huge200\",\"label\":\"Huge 200\",\"origin\":\"https://huge.example.test\",\"expected_dns_name\":\"huge.example.test\",\"expected_deployment_id\":\"" + Deployment + "\",\"pins\":[]}" +
                "]}");

            using var handler = new StubHttpHandler((request, _) =>
            {
                return request.RequestUri!.Host switch
                {
                    "e502.example.test" => new HttpResponseMessage(HttpStatusCode.BadGateway),
                    "e503.example.test" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                    "e404.example.test" => new HttpResponseMessage(HttpStatusCode.NotFound),
                    "huge.example.test" => new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(new string('x', 17 * 1024)),
                    },
                    _ => new HttpResponseMessage(HttpStatusCode.InternalServerError),
                };
            });

            using var api = new ApiClient(store, "0.7.0", handler, catalog);
            ActiveEndpointState state = await api.RefreshRoutesAsync();

            Assert.Null(state.ActiveDataEndpoint);
            Assert.Null(state.ActiveUpdateEndpoint);
            Assert.All(state.Probes, p => Assert.Null(p.RoundtripMs));
        }

        [Fact]
        public void DefaultEndpoints_LocalizeWithVietnameseDiacriticsAndMatchSelection()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var catalog = new ConfiguredEndpointCatalog(
                TrustedEndpointCatalog.MergeCatalogs(
                    TrustedEndpointCatalog.Parse("{\"catalog_version\":1,\"endpoints\":[]}"), null),
                store);
            using var handler = new StubHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK));
            using var api = new ApiClient(store, "0.8.0", handler, catalog);
            var loc = new StubVietnameseEndpointLocalization();

            var vm = new LoginViewModel(api, store, new UpdateService(api, store), loc, requireTrustedRoutes: true);

            Assert.Equal("NAS v\u0103n ph\u00F2ng (10.0.0.10)", vm.EndpointChoices[0].Label);
            Assert.Equal("NAS x\u01B0\u1EDFng (192.168.1.10)", vm.EndpointChoices[1].Label);
            Assert.Equal("K\u1EBFt n\u1ED1i t\u1EEB xa (pw.truongthinhads.vn)", vm.EndpointChoices[2].Label);
            Assert.True(vm.TrySelectConfiguredServer("NAS x\u01B0\u1EDFng (192.168.1.10)"));
            Assert.Equal("lan-workshop", vm.SelectedEndpointId);
        }

        private sealed class StubVietnameseEndpointLocalization : ILocalizationProvider
        {
            public string Get(string key) => key switch
            {
                LocalizationKeys.SettingsEndpointOffice => "NAS v\u0103n ph\u00F2ng",
                LocalizationKeys.SettingsEndpointWorkshop => "NAS x\u01B0\u1EDFng",
                LocalizationKeys.SettingsEndpointRemote => "K\u1EBFt n\u1ED1i t\u1EEB xa",
                _ => key,
            };

            public string Format(string key, params object[] args) =>
                string.Format(System.Globalization.CultureInfo.InvariantCulture, Get(key), args);
        }
    }
}
