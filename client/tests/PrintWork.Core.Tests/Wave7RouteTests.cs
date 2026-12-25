using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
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

        [Fact]
        public void OfficeSanXuatRootDefaultsWhenBlankAndSurvivesCloneAndReload()
        {
            using var tmp = new TempDirScope();
            File.WriteAllText(Path.Combine(tmp.Path, "config.json"), "{\"OfficeSanXuatUncRoot\":\"  \"}");
            Assert.Equal(@"\\10.0.0.10\SanXuat", new LocalConfigStore(tmp.Path).LoadConfig().OfficeSanXuatUncRoot);

            var store = new LocalConfigStore(tmp.Path);
            ClientConfig cfg = store.LoadConfig();
            cfg.OfficeSanXuatUncRoot = @"\\nas-hq.adver-tt.local\SanXuat";
            store.SaveConfig(cfg);
            Assert.Equal(@"\\nas-hq.adver-tt.local\SanXuat", new LocalConfigStore(tmp.Path).LoadConfig().Clone().OfficeSanXuatUncRoot);
        }

        [Theory]
        [InlineData(@"\\nas-hq.adver-tt.local\SanXuat", "RequireMutualAuthentication=1, RequireIntegrity=1", true)]
        [InlineData(@"\\nas-hq.adver-tt.local\SanXuat\", "RequireIntegrity=1,RequireMutualAuthentication=1", true)]
        [InlineData(@"\\10.0.0.10\SanXuat", "RequireMutualAuthentication=1, RequireIntegrity=1", false)]
        [InlineData(@"\\nas-hq\SanXuat", "RequireMutualAuthentication=1, RequireIntegrity=1", false)]
        [InlineData(@"\\nas-hq.adver-tt.local\XuatFile", "RequireMutualAuthentication=1, RequireIntegrity=1", false)]
        [InlineData(@"\\nas-hq.adver-tt.local\SanXuat\sub", "RequireMutualAuthentication=1, RequireIntegrity=1", false)]
        [InlineData(@"\\nas-hq.adver-tt.local\SanXuat", "RequireMutualAuthentication=1", false)]
        [InlineData(@"\\nas-hq.adver-tt.local\SanXuat", "RequireMutualAuthentication=1, RequireIntegrity=1, RequireIntegrity=0", false)]
        [InlineData(@"\\nas-hq.adver-tt.local\SanXuat", null, false)]
        public void OfficeProductionShareNeedsDnsNameAndUncHardening(string configured, string? rule, bool accepted)
        {
            string? root = LocalSmbProbe.ValidateHardenedShare(configured, "SanXuat", _ => rule);
            Assert.Equal(accepted ? @"\\nas-hq.adver-tt.local\SanXuat" : null, root);
            Assert.Equal("OfficeProduction", LocalSmbProbe.OfficeProductionValue);
        }

        [Fact]
        public void VerifiedTargetUsesConfiguredRootAndRejectsEscapes()
        {
            var cfg = new ClientConfig { OfficeSanXuatUncRoot = @"\\nas-hq.adver-tt.local\SanXuat\" };
            VerifiedSmbTarget target = Assert.IsType<VerifiedSmbTarget>(
                VerifiedSmbTarget.TryCreate(cfg, SmbRootKind.OfficeSanXuat, "2026/12/LSX-1.pdf"));
            Assert.Equal(@"\\nas-hq.adver-tt.local\SanXuat", target.Root);
            Assert.Equal(@"\\nas-hq.adver-tt.local\SanXuat\2026\12\LSX-1.pdf", target.FullPath);
            Assert.Null(VerifiedSmbTarget.TryCreate(cfg, SmbRootKind.OfficeSanXuat, @"..\XuatFile\a.pdf"));
            Assert.Null(VerifiedSmbTarget.TryCreate(cfg, SmbRootKind.OfficeSanXuat, @"\\evil\share\a.pdf"));
            Assert.Null(VerifiedSmbTarget.TryCreate(new ClientConfig { WorkshopUncRoot = @"C:\SanXuat" },
                SmbRootKind.WorkshopSanXuat, "a.pdf"));
        }

        [Theory]
        [InlineData("job/run.exe")]
        [InlineData("job/link.lnk")]
        [InlineData("job/noext")]
        [InlineData("job/CON.pdf")]
        [InlineData("NUL/a.pdf")]
        [InlineData("job/lpt1 .tif")]
        [InlineData("job//a.pdf")]
        [InlineData("job/./a.pdf")]
        [InlineData("job/../a.pdf")]
        [InlineData("job/.hidden/a.pdf")]
        [InlineData("job/a.pdf:evil.pdf")]
        [InlineData("job./a.pdf")]
        [InlineData("1/2/3/4/5/6/7/8/9/10/a.pdf")]
        public void VerifiedTargetRejectsNonPrintFilesReservedNamesAndOddSegments(string relative)
        {
            var cfg = new ClientConfig { OfficeSanXuatUncRoot = @"\\nas-hq.adver-tt.local\SanXuat" };
            Assert.Null(VerifiedSmbTarget.TryCreate(cfg, SmbRootKind.OfficeSanXuat, relative));
            Assert.Null(LocalSmbProbe.BuildUncPathUnderRoot(cfg.OfficeSanXuatUncRoot, relative));
        }

        [Theory]
        [InlineData("a.TIFF")]
        [InlineData("2026/12/LSX-1.jpeg")]
        [InlineData("1/2/3/4/5/6/7/8/9/a.png")]
        [InlineData("CONSOLE/a.pdf")]
        public void VerifiedTargetAcceptsPrintFilesUnderTheRoot(string relative)
        {
            var cfg = new ClientConfig { OfficeSanXuatUncRoot = @"\\nas-hq.adver-tt.local\SanXuat" };
            Assert.Equal(@"\\nas-hq.adver-tt.local\SanXuat\" + relative.Replace('/', '\\'),
                VerifiedSmbTarget.TryCreate(cfg, SmbRootKind.OfficeSanXuat, relative)?.FullPath);
        }

        [Fact]
        public async Task OpenVerifiedOpensRevealsOrReportsMissingWithoutLeavingTheRoot()
        {
            using var tmp = new TempDirScope();
            string root = Path.Combine(tmp.Path, "SanXuat");
            Directory.CreateDirectory(Path.Combine(root, "job"));
            File.WriteAllText(Path.Combine(root, "job", "a.pdf"), "x");
            var launched = new List<string>();
            var probe = new LocalSmbProbe(new LocalConfigStore(tmp.Path), null, args => { launched.Add(args); return true; });
            VerifiedSmbTarget Target(string rel) => new(root, rel, Path.Combine(root, rel));

            Assert.Equal(SmbOpenResult.Opened, await probe.OpenVerifiedAsync(Target(@"job\a.pdf"), SmbOpenMode.Open, CancellationToken.None));
            Assert.Equal(SmbOpenResult.Opened, await probe.OpenVerifiedAsync(Target(@"job\a.pdf"), SmbOpenMode.Reveal, CancellationToken.None));
            Assert.Equal(SmbOpenResult.FileMissing, await probe.OpenVerifiedAsync(Target(@"job\b.pdf"), SmbOpenMode.Open, CancellationToken.None));
            Assert.Equal(SmbOpenResult.Opened, await probe.OpenVerifiedAsync(Target(@"job\b.pdf"), SmbOpenMode.Reveal, CancellationToken.None));
            Assert.Equal(SmbOpenResult.FileMissing, await probe.OpenVerifiedAsync(Target("c.pdf"), SmbOpenMode.Reveal, CancellationToken.None));
            Assert.Equal(SmbOpenResult.FileMissing, await probe.OpenVerifiedAsync(Target(@"gone\c.pdf"), SmbOpenMode.Reveal, CancellationToken.None));
            File.WriteAllText(Path.Combine(root, "job", "run.exe"), "x");
            Assert.Equal(SmbOpenResult.InvalidPath, await probe.OpenVerifiedAsync(Target(@"job\run.exe"), SmbOpenMode.Open, CancellationToken.None));

            string file = Path.Combine(root, "job", "a.pdf");
            Assert.Equal(new[] { $"\"{file}\"", $"/select,\"{file}\"", $"\"{Path.Combine(root, "job")}\"" }, launched);
        }

        private static TrustedEndpointCatalog CreateDualRouteCatalog() => TrustedEndpointCatalog.Parse(
            "{\"catalog_version\":1,\"endpoints\":[" +
            "{\"id\":\"office\",\"label\":\"Office LAN\",\"origin\":\"https://office.example.test\",\"expected_dns_name\":\"office.example.test\",\"expected_deployment_id\":\"" + Deployment + "\",\"pins\":[]}," +
            "{\"id\":\"workshop\",\"label\":\"Workshop LAN\",\"origin\":\"https://workshop.example.test\",\"expected_dns_name\":\"workshop.example.test\",\"expected_deployment_id\":\"" + Deployment + "\",\"pins\":[]}" +
            "]}");

        private static HttpResponseMessage LoginOkJson() => StubHttpHandler.JsonResponse(
            HttpStatusCode.OK,
            "{\"deployment_id\":\"" + Deployment + "\",\"session_id\":10,\"token\":\"tok-op\",\"expires_at\":4102444800000," +
            "\"actor\":{\"username\":\"in01\",\"display_name\":\"Operator\",\"role_code\":\"operator\"}}");

        [Theory]
        [InlineData(10L, true, false)]
        [InlineData(11L, false, false)]
        [InlineData(10L, true, true)]
        [InlineData(11L, false, true)]
        public async Task ZoneForbiddenPinsWorkshopOnlyWhenItConfirmsTheSameSession(
            long candidateSessionId, bool expectedRecovery, bool restoreSession)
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
                        "{\"session_id\":" + candidateSessionId + ",\"username\":\"in01\",\"display_name\":\"Operator\",\"role_code\":\"operator\"}");
                }

                if (request.RequestUri.AbsolutePath == "/api/orders")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[],\"total\":0}");
                }

                return StubHttpHandler.JsonResponse(HttpStatusCode.NotFound, "{\"error_code\":\"not_found\"}");
            });

            TrustedEndpointCatalog catalog = CreateDualRouteCatalog();
            using var api = new ApiClient(store, "0.7.0", handler, catalog);
            if (restoreSession)
            {
                Assert.True(await api.TryRestoreSessionAsync("tok-op", Guid.Parse(Deployment),
                    sessionId: 10, username: "in01", confirmedCustomOrigin: null));
            }
            else
            {
                await api.LoginAsync("in01", "pw", confirmedEndpoint: catalog.Endpoints[0]);
            }
            officeRejectsSession = true;

            Uri? rejected = new Uri("https://office.example.test");
            if (!restoreSession)
            {
                ApiException denied = await Assert.ThrowsAsync<ApiException>(
                    () => api.ListOrdersAsync(new OrderListQuery { Limit = 10 }));
                Assert.True(ApiClient.IsNetworkZoneForbidden(denied));
                rejected = null;
            }
            int requestsBeforeRecovery = handler.Requests.Count;
            hitCounts.TryGetValue("office.example.test", out int officeHitsBefore);
            TrustedEndpoint? recovered = await api.RecoverFromNetworkZoneForbiddenAsync(rejected);
            hitCounts.TryGetValue("office.example.test", out int officeHitsAfterRecovery);
            Assert.Equal(officeHitsBefore, officeHitsAfterRecovery);
            if (!expectedRecovery)
            {
                Assert.Null(recovered);
                Assert.Null(api.PinnedSessionEndpoint);
                ApiException blocked = await Assert.ThrowsAsync<ApiException>(
                    () => api.ListOrdersAsync(new OrderListQuery { Limit = 10 }));
                Assert.True(ApiClient.IsNetworkZoneForbidden(blocked));
                Assert.DoesNotContain(handler.Requests.GetRange(requestsBeforeRecovery, handler.Requests.Count - requestsBeforeRecovery),
                    request => request.PathAndQuery.StartsWith("/api/orders", StringComparison.Ordinal));
                return;
            }
            Assert.NotNull(recovered);
            Assert.Equal("workshop", recovered!.Id);
            Assert.Equal("workshop", api.PinnedSessionEndpoint?.Id);

            // Subsequent REST call goes directly to pinned workshop endpoint, not office
            OrderListResponse orders = await api.ListOrdersAsync(new OrderListQuery { Limit = 10 });
            Assert.Empty(orders.Items);
            hitCounts.TryGetValue("office.example.test", out int officeHitsAfter);
            Assert.Equal(officeHitsBefore, officeHitsAfter);
        }

        [Fact]
        public async Task RetryLoginHonorsExplicitlySelectedWorkshopEndpoint()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath == "/api/health")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"" + Deployment + "\"}");
                }
                Assert.Equal("/api/auth/login", request.RequestUri.AbsolutePath);
                return request.RequestUri.Host == "workshop.example.test"
                    ? LoginOkJson()
                    : StubHttpHandler.JsonResponse(HttpStatusCode.Forbidden, "{\"error_code\":\"network_zone_forbidden\"}");
            });
            TrustedEndpointCatalog catalog = CreateDualRouteCatalog();
            using var api = new ApiClient(store, "0.7.0", handler, catalog);
            var vm = new LoginViewModel(api, store, new UpdateService(api, store), new TestLocalizationProvider(),
                requireTrustedRoutes: true) { Username = "in01" };
            await vm.DiscoverRoutesAsync();
            vm.SelectedEndpointId = "office";

            Assert.Null(await vm.LoginAsync("pw"));
            vm.SelectedEndpointId = "workshop";
            Assert.True(vm.CanSubmit);
            Assert.NotNull(await vm.LoginAsync("pw"));
            Assert.Equal("workshop", api.PinnedSessionEndpoint?.Id);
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
        public async Task DeploymentMismatchInvalidatesThePinBeforeCreatingAnotherEventRequest()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            bool officeHasChangedDeployment = false;
            int anonymousProbesAfterMismatch = 0;
            using var handler = new StubHttpHandler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath == "/api/health")
                {
                    if (officeHasChangedDeployment)
                    {
                        Assert.Null(request.Headers.Authorization);
                        Interlocked.Increment(ref anonymousProbesAfterMismatch);
                    }
                    string id = officeHasChangedDeployment && request.RequestUri.Host == "office.example.test"
                        ? "11111111-1111-1111-1111-111111111111"
                        : Deployment;
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"" + id + "\"}");
                }
                Assert.Equal("/api/auth/login", request.RequestUri.AbsolutePath);
                return LoginOkJson();
            });

            TrustedEndpointCatalog catalog = CreateDualRouteCatalog();
            using var api = new ApiClient(store, "0.7.0", handler, catalog);
            await api.LoginAsync("in01", "pw", confirmedEndpoint: catalog.Endpoints[0]);
            officeHasChangedDeployment = true;
            api.MarkDeploymentMismatch(new Uri("https://office.example.test/api/events"));

            using HttpRequestMessage next = await api.CreateEventRequestAsync();
            Assert.True(anonymousProbesAfterMismatch > 0);
            Assert.Equal("workshop.example.test", next.RequestUri!.Host);
            Assert.Equal("Bearer", next.Headers.Authorization?.Scheme);
        }

        [Fact]
        public async Task SseZoneForbiddenReconnectsOverSseOnVerifiedWorkshop()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var cfg = store.LoadConfig();
            cfg.EventsTransport = "auto";
            store.SaveConfig(cfg);

            var workshopSseConnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool officeRejectsSession = false;

            using var handler = new StubHttpHandler((request, _) =>
            {
                string host = request.RequestUri!.Host;
                string path = request.RequestUri.AbsolutePath;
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
                        "{\"session_id\":10,\"username\":\"in01\",\"display_name\":\"Operator\",\"role_code\":\"operator\"}");
                }
                if (path == "/api/events")
                {
                    if (host == "office.example.test")
                    {
                        return StubHttpHandler.JsonResponse(
                            HttpStatusCode.Forbidden,
                            "{\"error_code\":\"network_zone_forbidden\",\"message\":\"Workshop only\"}");
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            "event: stream_ready\ndata: {\"type\":\"stream_ready\",\"deployment_id\":\"" + Deployment + "\"}\n\n",
                            System.Text.Encoding.UTF8,
                            "text/event-stream"),
                    };
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.NotFound, "{}");
            });

            TrustedEndpointCatalog catalog = CreateDualRouteCatalog();
            using var api = new ApiClient(store, "0.7.0", handler, catalog);
            await api.LoginAsync("in01", "pw", confirmedEndpoint: catalog.Endpoints[0]);
            officeRejectsSession = true;

            using var listener = new SseEventListener(store, api, handler);
            listener.ConnectionStateChanged += (_, state) =>
            {
                if (state == LiveConnectionState.ConnectedSse && api.PinnedSessionEndpoint?.Id == "workshop")
                {
                    workshopSseConnected.TrySetResult(true);
                }
            };
            listener.Start();
            try
            {
                Task completed = await Task.WhenAny(workshopSseConnected.Task, Task.Delay(5000));
                Assert.Same(workshopSseConnected.Task, completed);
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

        [Fact]
        public async Task StartupRestore_TransientGetMeError_ReturnsNull_AndAllowsOfflineOperatorBind_WhileAuthAndUpgradePropagate()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            Guid deploymentId = Guid.Parse(Deployment);
            HttpStatusCode? forcedMeStatus = null;
            bool throwSocketOnMe = false;

            using var handler = new StubHttpHandler((request, _) =>
            {
                if (request.RequestUri!.AbsolutePath == "/api/health")
                {
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"" + Deployment + "\"}");
                }
                if (request.RequestUri.AbsolutePath == "/api/auth/me")
                {
                    if (throwSocketOnMe)
                    {
                        throw new HttpRequestException("down", new SocketException((int)SocketError.ConnectionReset));
                    }
                    if (forcedMeStatus.HasValue)
                    {
                        return StubHttpHandler.JsonResponse(forcedMeStatus.Value, "{\"error_code\":\"gateway_or_auth\"}");
                    }
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}");
            });

            using var api = new ApiClient(store, "0.7.0", handler, CreateDualRouteCatalog());
            Assert.True(await api.TryRestoreSessionAsync("tok-op", deploymentId, 10L, "in01", null));

            forcedMeStatus = HttpStatusCode.BadGateway;
            Assert.Null(await api.TryGetMeForStartupRestoreAsync());
            Assert.True(api.TryBindOfflineSession("tok-op", deploymentId, 10L, "in01", null));

            forcedMeStatus = null;
            throwSocketOnMe = true;
            Assert.Null(await api.TryGetMeForStartupRestoreAsync());
            Assert.True(api.TryBindOfflineSession("tok-op", deploymentId, 10L, "in01", null));

            throwSocketOnMe = false;
            forcedMeStatus = HttpStatusCode.Unauthorized;
            ApiException unauthorized = await Assert.ThrowsAsync<ApiException>(() => api.TryGetMeForStartupRestoreAsync());
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

            forcedMeStatus = (HttpStatusCode)426;
            ApiException upgrade = await Assert.ThrowsAsync<ApiException>(() => api.TryGetMeForStartupRestoreAsync());
            Assert.Equal(426, (int)upgrade.StatusCode);

            forcedMeStatus = null;
            Assert.False(api.TryBindOfflineSession("tok-op", Guid.Parse("11111111-1111-4111-8111-111111111111"), 10L, "in01", null));
        }

        [Fact]
        public async Task StartupRestore_PropagatesTlsError_And_RecoversOrFallsBackOnZoneForbidden()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            Guid deploymentId = Guid.Parse(Deployment);
            bool throwTlsOnMe = false;
            bool workshopAvailable = false;

            using var handler = new StubHttpHandler((request, _) =>
            {
                string host = request.RequestUri!.Host;
                string path = request.RequestUri.AbsolutePath;
                if (path == "/api/health")
                {
                    if (host == "workshop.example.test" && !workshopAvailable)
                    {
                        return StubHttpHandler.JsonResponse(HttpStatusCode.BadGateway, "{}");
                    }
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"" + Deployment + "\"}");
                }
                if (path == "/api/auth/me")
                {
                    if (throwTlsOnMe)
                    {
                        throw new HttpRequestException("TLS mismatch", new AuthenticationException("Pinned cert mismatch"));
                    }
                    if (host == "office.example.test")
                    {
                        return StubHttpHandler.JsonResponse(HttpStatusCode.Forbidden, "{\"error_code\":\"network_zone_forbidden\"}");
                    }
                    return StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                        "{\"session_id\":10,\"username\":\"in01\",\"display_name\":\"Operator\",\"role_code\":\"operator\"}");
                }
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}");
            });

            using var api = new ApiClient(store, "0.8.0", handler, CreateDualRouteCatalog());
            Assert.True(await api.TryRestoreSessionAsync("tok-op", deploymentId, 10L, "in01", null));

            // 403 network_zone_forbidden when workshop is unreachable returns null (allows offline operator bind).
            Assert.Null(await api.TryGetMeForStartupRestoreAsync());

            // When workshop becomes available, zone recovery succeeds and returns MeResponse.
            workshopAvailable = true;
            MeResponse? recovered = await api.TryGetMeForStartupRestoreAsync();
            Assert.NotNull(recovered);
            Assert.Equal(10L, recovered!.SessionId);
            Assert.Equal("workshop", api.PinnedSessionEndpoint?.Id);

            // TLS AuthenticationException MUST propagate rather than returning null.
            throwTlsOnMe = true;
            await Assert.ThrowsAsync<HttpRequestException>(() => api.TryGetMeForStartupRestoreAsync());
        }
    }
}
