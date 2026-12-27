using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class NativeBridgeControllerTests
    {
        private const string Window = "0123456789abcdef0123456789abcdef";
        private const string Document = "fedcba9876543210fedcba9876543210";

        private readonly QaMockBackend _backend = new("1.0.0");
        private DateTime _now = new(2026, 12, 25, 8, 0, 0, DateTimeKind.Utc);
        private bool _documentAlive = true;
        private readonly NativeBridgeController _bridge;

        public NativeBridgeControllerTests()
        {
            _bridge = new NativeBridgeController(_backend, (_, _) => _documentAlive, () => _now);
        }

        [Theory]
        [InlineData(@"\\10.0.0.10\SanXuat", true)]
        [InlineData(@"\\NAS-HQ.adver-tt.local\XuatFile\", true)]
        [InlineData(@"\\192.168.1.10\SanXuat\2026", true)]
        [InlineData(@"\\evil.example\SanXuat", false)]
        [InlineData(@"\\10.0.0.10@SSL\DavWWWRoot\SanXuat", false)]
        [InlineData(@"\\10.0.0.10@443\SanXuat", false)]
        [InlineData(@"\\10.0.0.10\DavWWWRoot", false)]
        [InlineData(@"\\10.0.0.10", false)]
        [InlineData(@"\\10.0.0.10\SanXuat\..\XuatFile", false)]
        [InlineData(@"\\10.0.0.10\\SanXuat", false)]
        [InlineData(@"\\?\UNC\10.0.0.10\SanXuat", false)]
        [InlineData(@"C:\SanXuat", false)]
        public void Smb_roots_must_stay_on_the_allowed_nas_hosts(string root, bool accepted)
        {
            var hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "10.0.0.10", "192.168.1.10", "nas-hq.adver-tt.local" };
            Assert.Equal(accepted, CoreBridgeBackend.IsUncRoot(root, hosts));
        }

        [Fact]
        public void Settings_accept_hosts_of_the_approved_gpo_shares_and_refuse_others()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var api = new ApiClient(store, "1.0.0", new StubHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound)));
            var backend = new CoreBridgeBackend(api, store, new UpdateService(api, store), () => null, () => { },
                () => new[] { @"\\nas-hq.adver-tt.local\XuatFile" });
            SettingsView settings = backend.GetSettings();
            settings.ThemeMode = "light";

            settings.OfficeDropzoneUncRoot = @"\\nas-hq.adver-tt.local\XuatFile";
            Assert.Equal(settings.OfficeDropzoneUncRoot, backend.PutSettings(settings).OfficeDropzoneUncRoot);
            settings.WorkshopUncRoot = @"\\unknown.adver-tt.local\SanXuat";
            Assert.Equal("validation_failed", Assert.Throws<BridgeException>(() => backend.PutSettings(settings)).Code);
            Assert.NotEqual(settings.WorkshopUncRoot, store.LoadConfig().WorkshopUncRoot);
        }

        [Fact]
        public async Task Built_in_server_names_are_shown_with_accents_and_saved_back_unchanged()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var catalog = new ConfiguredEndpointCatalog(TrustedEndpointCatalog.Parse("{\"catalog_version\":1,\"endpoints\":[]}"), store);
            using var api = new ApiClient(store, "1.0.0", new StubHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.NotFound)), catalog);
            var backend = new CoreBridgeBackend(api, store, new UpdateService(api, store), () => null, () => { }, () => new string[0]);
            string[] stored = store.LoadUserEndpoints().Select(e => e.Label).ToArray();

            RoutesView shown = await backend.GetRoutesAsync(CancellationToken.None);
            string office = PrintWork.Desktop.Resources.DesktopLocalizationProvider.Instance.Get(LocalizationKeys.SettingsEndpointOffice);
            Assert.Equal(office, shown.Routes.Single(r => r.EndpointId == "lan-office").Label);
            Assert.DoesNotContain(shown.Routes, r => r.Label.Contains(new Uri(r.Origin).Host)); // the page shows the address next to it
            Assert.DoesNotContain(shown.Routes, r => stored.Contains(r.Label));

            List<RouteEdit> edits = shown.Routes.Select(r => new RouteEdit { EndpointId = r.EndpointId, Label = r.Label, Origin = r.Origin }).ToList();
            shown = await backend.PutRoutesAsync(shown.Revision, edits, CancellationToken.None);
            Assert.Equal(stored, store.LoadUserEndpoints().Select(e => e.Label));

            edits[0].Label = "NAS moi";
            shown = await backend.PutRoutesAsync(shown.Revision, edits, CancellationToken.None);
            Assert.Equal("NAS moi", store.LoadUserEndpoints()[0].Label);
            Assert.Equal("NAS moi", shown.Routes[0].Label);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task The_workshop_route_is_hidden_only_while_nothing_answers_there(bool answers)
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var catalog = new ConfiguredEndpointCatalog(TrustedEndpointCatalog.Parse("{\"catalog_version\":1,\"endpoints\":[]}"), store);
            using var api = new ApiClient(store, "1.0.0", new StubHttpHandler((r, _) => answers && r.RequestUri.Host == "192.168.1.10"
                ? StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"77dd6a1d-342f-4ae7-a534-b27334063f13\"}")
                : new HttpResponseMessage(HttpStatusCode.NotFound)), catalog);
            var backend = new CoreBridgeBackend(api, store, new UpdateService(api, store), () => null, () => { }, () => new string[0]);

            RouteView workshop = (await backend.GetRoutesAsync(CancellationToken.None)).Routes.Single(r => r.EndpointId == "lan-workshop");

            // A first-time PC still has to confirm the server, so the user must see the route.
            Assert.Equal(answers ? RouteStatus.PendingDeploymentConfirm : RouteStatus.Offline, workshop.Status);
            Assert.Equal(!answers, workshop.Hidden);
        }

        private const string ShippedDeployment = "0ce294a0-70ba-401f-848d-87b55d711189";
        private const string WrongDeployment = "fb96629e-184d-49ab-ac56-52d26d921e54";

        /// <summary>The real backend on the catalog the client ships; <paramref name="health"/> gives the id a host answers, null for no answer.</summary>
        private async Task WithShippedCatalogAsync(Func<string, string?> health, Func<ApiClient, NativeBridgeController, Task> act, string? extraServer = null, bool lastOnTunnel = false)
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var catalog = new ConfiguredEndpointCatalog(TrustedRouteTests.ShippedCatalog(), store);
            if (extraServer is not null)
            {
                store.SaveUserEndpoints(store.LoadUserEndpoints().Append(new UserEndpointEntry { Id = "custom", Label = "By hand", BaseUrl = extraServer }));
                catalog.Reload();
            }
            if (lastOnTunnel)
            {
                store.SaveConfig(new ClientConfig { SelectedEndpointId = "public-tunnel" });
            }
            string quick = lastOnTunnel ? "pw.truongthinhads.vn" : "10.0.0.10";
            var asked = new HashSet<string>();
            using var api = new ApiClient(store, "1.0.0", new UpdateRouteTests.RouteHandler(r =>
            {
                string host = r.RequestUri!.Host;
                bool first;
                lock (asked)
                {
                    first = asked.Add(host);
                }
                if (r.RequestUri.AbsolutePath == "/api/auth/login")
                {
                    return Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"token\":\"t\",\"session_id\":7,\"deployment_id\":\"" +
                        ShippedDeployment + "\",\"expires_at\":1,\"actor\":{\"username\":\"in01\",\"display_name\":\"QA\",\"role_code\":\"operator\"}}"));
                }
                if (r.RequestUri.AbsolutePath != "/api/health" || health(host) is not string id)
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }
                // The others are still on their way when this one has answered.
                return first && host != quick ? new TaskCompletionSource<HttpResponseMessage>().Task
                    : Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"" + id + "\"}"));
            }), catalog);
            var backend = new CoreBridgeBackend(api, store, new UpdateService(api, store), () => null, () => { }, () => new string[0]);
            await act(api, new NativeBridgeController(backend, (_, _) => true));
        }

        private static async Task<JsonElement> SendAsync(NativeBridgeController bridge, string method, string path, object? body)
        {
            LocalResponse response = await bridge.HandleAsync(Request(method, path, body, Document), CancellationToken.None);
            Assert.Equal(200, response.Status);
            return JsonDocument.Parse(response.Body).RootElement.Clone();
        }

        private static async Task<JsonElement> RouteAsync(NativeBridgeController bridge, string id) =>
            (await SendAsync(bridge, "GET", "/local/api/routes", null)).GetProperty("routes").EnumerateArray().Single(r => r.GetProperty("endpoint_id").GetString() == id);

        [Theory]
        [InlineData("lan-office")]
        [InlineData("public-tunnel")]
        public Task A_built_in_server_signs_in_without_any_question(string id) =>
            WithShippedCatalogAsync(_ => ShippedDeployment, async (_, bridge) =>
            {
                Assert.Equal("online", (await RouteAsync(bridge, id)).GetProperty("status").GetString());
                JsonElement ready = await SendAsync(bridge, "POST", "/local/api/auth/login", new { step = "probe", endpoint_id = id });
                Assert.Equal("ready", ready.GetProperty("status").GetString());
                JsonElement auth = await SendAsync(bridge, "POST", "/local/api/auth/login", new
                {
                    step = "credentials", endpoint_id = id, offer_id = ready.GetProperty("offer_id").GetString(), username = "in01", password = "x", remember = false,
                });
                Assert.Equal("authenticated", auth.GetProperty("status").GetString());
            });

        [Fact]
        public Task A_workshop_pc_whose_own_server_is_off_signs_in_through_the_remote_one() =>
            WithShippedCatalogAsync(host => host == "pw.truongthinhads.vn" ? ShippedDeployment : null, async (_, bridge) =>
            {
                // The route of the last sign-in, now off: it is the one Core keeps.
                Assert.Equal("offline", (await SendAsync(bridge, "POST", "/local/api/auth/login", new { step = "probe", endpoint_id = "lan-workshop" })).GetProperty("status").GetString());

                Assert.True((await RouteAsync(bridge, "lan-workshop")).GetProperty("hidden").GetBoolean());
                Assert.Equal("online", (await RouteAsync(bridge, "public-tunnel")).GetProperty("status").GetString());
                Assert.Equal("ready", (await SendAsync(bridge, "POST", "/local/api/auth/login", new { step = "probe", endpoint_id = "public-tunnel" })).GetProperty("status").GetString());
            });

        [Fact]
        public Task The_workshop_server_is_back_in_the_list_of_a_pc_that_moved_to_the_remote_one() =>
            WithShippedCatalogAsync(host => host == "10.0.0.10" ? null : ShippedDeployment, async (_, bridge) =>
            {
                JsonElement workshop = await RouteAsync(bridge, "lan-workshop");
                Assert.Equal("pending_deployment_confirm", workshop.GetProperty("status").GetString()); // not in the shipped catalog yet
                Assert.False(workshop.GetProperty("hidden").GetBoolean());
            }, lastOnTunnel: true);

        [Fact]
        public Task A_server_added_by_hand_still_asks_while_the_built_in_ones_answer() =>
            WithShippedCatalogAsync(_ => ShippedDeployment, async (_, bridge) =>
            {
                Assert.Equal("pending_deployment_confirm", (await RouteAsync(bridge, "custom")).GetProperty("status").GetString());
                JsonElement offer = await SendAsync(bridge, "POST", "/local/api/auth/login", new { step = "probe", endpoint_id = "custom" });
                Assert.Equal("pending_deployment_confirm", offer.GetProperty("status").GetString());
                JsonElement ready = await SendAsync(bridge, "POST", "/local/api/auth/login", new
                {
                    step = "confirm_deployment", endpoint_id = "custom", offer_id = offer.GetProperty("offer_id").GetString(), accept = true,
                });
                Assert.Equal("ready", ready.GetProperty("status").GetString());
            }, extraServer: "https://custom.example.test");

        [Fact]
        public Task A_wrong_built_in_server_is_blocked_and_the_list_carries_both_ids() =>
            WithShippedCatalogAsync(host => host == "10.0.0.10" ? WrongDeployment : null, async (_, bridge) =>
            {
                JsonElement route = await RouteAsync(bridge, "lan-office");
                Assert.Equal("deployment_mismatch", route.GetProperty("status").GetString());
                Assert.Equal(ShippedDeployment, route.GetProperty("expected_deployment_id").GetString());
                Assert.Equal(WrongDeployment, route.GetProperty("observed_deployment_id").GetString());
                JsonElement probe = await SendAsync(bridge, "POST", "/local/api/auth/login", new { step = "probe", endpoint_id = "lan-office" });
                Assert.Equal("deployment_mismatch", probe.GetProperty("status").GetString());
                Assert.False(probe.TryGetProperty("offer_id", out JsonElement _));
            });

        [Fact]
        public Task A_changed_certificate_is_in_the_list_and_a_missing_windows_root_is_named() =>
            WithShippedCatalogAsync(_ => null, async (api, bridge) =>
            {
                using RSA caKey = RSA.Create(2048);
                using X509Certificate2 ca = TrustedRouteTests.CreateInternalCa(caKey);
                using X509Certificate2 office = TrustedRouteTests.CreateLanLeaf("nas-adver-tt-hq.synology.me", ca, caKey);
                using X509Certificate2 first = TrustedRouteTests.CreateLanLeaf("10.1.2.3", ca, caKey);
                using X509Certificate2 second = TrustedRouteTests.CreateLanLeaf("10.1.2.3", ca, caKey);
                TrustedEndpoint Endpoint(string id) => api.Routes.Endpoints.Single(e => e.Id == id);

                // An ordinary user must not be asked about a certificate of a built-in server.
                Assert.False(api.ValidateRouteCertificate(Endpoint("lan-office"), office, null));
                Assert.Null(api.GetPendingLanCertificate(Endpoint("lan-office")));
                JsonElement route = await RouteAsync(bridge, "lan-office");
                Assert.Equal("offline", route.GetProperty("status").GetString());
                Assert.Equal("public_root", route.GetProperty("reason").GetString());

                Assert.False(api.ValidateRouteCertificate(Endpoint("custom"), first, null));
                Assert.True(api.ConfirmLanCertificate(Endpoint("custom"), CertificatePinValidator.ComputeCertificateSha256Hex(first)));
                Assert.False(api.ValidateRouteCertificate(Endpoint("custom"), second, null));
                route = await RouteAsync(bridge, "custom");
                Assert.Equal("lan_cert_mismatch", route.GetProperty("status").GetString());
                JsonElement certificate = route.GetProperty("certificate");
                Assert.Equal(CertificatePinValidator.ComputeCertificateSha256Hex(second), certificate.GetProperty("fingerprint").GetString());
                Assert.Equal(CertificatePinValidator.ComputeCertificateSha256Hex(first), certificate.GetProperty("previous_fingerprint").GetString());
                Assert.Equal("CN=nas-office-fixture", certificate.GetProperty("subject").GetString());
            }, extraServer: "https://10.1.2.3:8443");

        [Theory]
        [InlineData("1.1.0", "0.9.0", "checking preparing", "failed")]
        [InlineData("1.0.0", "0.9.0", "checking", "up_to_date")]
        [InlineData("1.1.0", "1.1.0", "checking required", "required")] // the gate of the 426 lock takes over, nothing starts by itself
        [InlineData(null, null, "checking", "manifest_error")]
        public async Task Update_now_after_a_reminder_of_the_server_reads_the_manifest_first(string? latest, string? min, string steps, string end)
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var api = new ApiClient(store, "1.0.0", new StubHttpHandler((r, _) => latest is not null && r.RequestUri.AbsolutePath == "/api/version"
                ? StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"latest_version\":\"" + latest + "\",\"min_supported_version\":\"" + min +
                    "\",\"filename\":\"PrintWork.zip\",\"download_url\":\"/downloads/PrintWork.zip\",\"sha256\":\"00\",\"signature\":\"AA==\"}")
                : new HttpResponseMessage(HttpStatusCode.NotFound)));
            var updates = new UpdateService(api, store);
            var backend = new CoreBridgeBackend(api, store, updates, () => null, () => { }, () => new string[0]);
            updates.ObserveServerHello(new ServerHello("1.1.0", "0.9.0"));
            Assert.Equal("optional_available", backend.GetUpdateStatus().State);
            var seen = new List<string>();
            backend.UpdateStatusChanged += s =>
            {
                lock (seen)
                {
                    seen.Add(s.State);
                }
            };

            backend.StartUpdate();

            for (int i = 0; i < 200 && backend.GetUpdateStatus().State != end; i++)
            {
                await Task.Delay(25);
            }
            Assert.Equal(end, backend.GetUpdateStatus().State);
            lock (seen)
            {
                Assert.Equal((steps + " " + end).Split(' ').Distinct(), seen.Distinct());
            }
        }

        [Theory]
        [InlineData("{\"endpoint_id\":\"slow\"}", 200, "optional_available", "slow.example.test")]
        [InlineData("{\"endpoint_id\":\"other\"}", 200, "optional_available", "other.example.test")] // its server was installed again: the update brings the new id
        [InlineData("{\"endpoint_id\":\"lan-workshop\"}", 200, "manifest_error", "")] // reachable, never confirmed
        [InlineData("{\"endpoint_id\":\"unknown\"}", 200, "manifest_error", "")]
        [InlineData("", 200, "optional_available", "fast.example.test")]
        [InlineData("{\"origin\":\"https://evil.example.test\"}", 400, "idle", "")]
        public async Task A_version_check_asks_the_chosen_server_only_when_it_is_built_in_or_confirmed(string body, int status, string state, string asked)
        {
            const string deployment = "77dd6a1d-342f-4ae7-a534-b27334063f13";
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            string Entry(string id) => "{\"id\":\"" + id + "\",\"label\":\"" + id + "\",\"origin\":\"https://" + id + ".example.test\",\"expected_dns_name\":\"" +
                id + ".example.test\",\"expected_deployment_id\":\"" + deployment + "\",\"pins\":[]}";
            var catalog = new ConfiguredEndpointCatalog(TrustedEndpointCatalog.Parse(
                "{\"catalog_version\":1,\"endpoints\":[" + Entry("fast") + "," + Entry("slow") + "," + Entry("other") + "]}"), store);
            var hosts = new List<string>();
            using var api = new ApiClient(store, "1.0.0", new UpdateRouteTests.RouteHandler(r =>
            {
                string host = r.RequestUri!.Host;
                if (r.RequestUri.AbsolutePath == "/api/version")
                {
                    hosts.Add(host);
                    return Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"latest_version\":\"1.1.0\",\"min_supported_version\":\"0.9.0\"}"));
                }
                if (body.Length == 0 && host is ("slow.example.test" or "other.example.test"))
                {
                    return new TaskCompletionSource<HttpResponseMessage>().Task; // no answer before the choice is made
                }
                return Task.FromResult(host is "fast.example.test" or "slow.example.test" ? StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"" + deployment + "\"}")
                    : host is "other.example.test" or "192.168.1.10" ? StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"fb96629e-184d-49ab-ac56-52d26d921e54\"}")
                    : new HttpResponseMessage(HttpStatusCode.NotFound));
            }), catalog);
            var backend = new CoreBridgeBackend(api, store, new UpdateService(api, store), () => null, () => { }, () => new string[0]);
            var bridge = new NativeBridgeController(backend, (_, _) => true, () => _now);

            LocalRequest request = Request("POST", "/local/api/update/check", null, Document);
            request.Body = Encoding.UTF8.GetBytes(body);

            LocalResponse response = await bridge.HandleAsync(request, CancellationToken.None);

            Assert.Equal(status, response.Status);
            Assert.Equal(state, backend.GetUpdateStatus().State);
            Assert.Equal(asked, string.Join(" ", hosts));
        }

        [Fact]
        public async Task First_login_on_office_lan_walks_certificate_deployment_then_credentials()
        {
            JsonElement probe = await LoginStepAsync(new { step = "probe", endpoint_id = "lan-office" }, 200);
            Assert.Equal("pending_lan_cert", probe.GetProperty("status").GetString());
            Assert.Equal(30000, probe.GetProperty("expires_in_ms").GetInt64());
            JsonElement cert = probe.GetProperty("certificate");
            Assert.Equal(64, cert.GetProperty("fingerprint").GetString()!.Length);
            foreach (string field in new[] { "subject", "issuer", "not_before", "not_after" })
            {
                Assert.False(string.IsNullOrEmpty(cert.GetProperty(field).GetString()), field);
            }
            Assert.Equal(JsonValueKind.Null, cert.GetProperty("previous_fingerprint").ValueKind);

            JsonElement deployment = await LoginStepAsync(new
            {
                step = "confirm_lan_cert", endpoint_id = "lan-office", offer_id = probe.GetProperty("offer_id").GetString(), accept = true,
            }, 200);
            Assert.Equal("pending_deployment_confirm", deployment.GetProperty("status").GetString());
            Assert.True(Guid.TryParse(deployment.GetProperty("deployment_id").GetString(), out _));

            JsonElement ready = await LoginStepAsync(new
            {
                step = "confirm_deployment", endpoint_id = "lan-office", offer_id = deployment.GetProperty("offer_id").GetString(), accept = true,
            }, 200);
            Assert.Equal("ready", ready.GetProperty("status").GetString());

            JsonElement auth = await LoginStepAsync(new
            {
                step = "credentials", endpoint_id = "lan-office", offer_id = ready.GetProperty("offer_id").GetString(),
                username = "qa.office", password = "secret", remember = false,
            }, 200);
            Assert.Equal("authenticated", auth.GetProperty("status").GetString());
            Assert.Equal("coordinator", auth.GetProperty("user").GetProperty("role").GetString());
        }

        [Fact]
        public async Task Offer_is_single_use()
        {
            string offer = await ReadyOfferAsync();
            var credentials = new { step = "credentials", endpoint_id = "public-tunnel", offer_id = offer, username = "qa.office", password = "x", remember = false };
            await LoginStepAsync(credentials, 200);
            JsonElement replay = await LoginStepAsync(credentials, 409);
            Assert.Equal("stale_offer", replay.GetProperty("error_code").GetString());
        }

        [Fact]
        public async Task Expired_offer_restarts_at_probe()
        {
            string offer = await ReadyOfferAsync();
            _now += NativeBridgeController.OfferLifetime + TimeSpan.FromSeconds(1);
            await LoginStepAsync(new { step = "credentials", endpoint_id = "public-tunnel", offer_id = offer, username = "qa.office", password = "x", remember = false }, 409);
        }

        [Fact]
        public async Task Offer_from_another_document_or_route_is_stale()
        {
            string offer = await ReadyOfferAsync();
            var credentials = new { step = "credentials", endpoint_id = "public-tunnel", offer_id = offer, username = "qa.office", password = "x", remember = false };
            await SendAsync("POST", "/local/api/auth/login", credentials, 409, document: "00000000000000000000000000000000");

            string second = await ReadyOfferAsync();
            await LoginStepAsync(new { step = "credentials", endpoint_id = "lan-office", offer_id = second, username = "qa.office", password = "x", remember = false }, 409);

            string third = await ReadyOfferAsync();
            _documentAlive = false;
            await LoginStepAsync(new { step = "credentials", endpoint_id = "public-tunnel", offer_id = third, username = "qa.office", password = "x", remember = false }, 409);
        }

        [Fact]
        public async Task Fields_of_another_step_or_missing_fields_are_rejected()
        {
            await LoginStepAsync(new { step = "probe", endpoint_id = "public-tunnel", password = "leak" }, 400);
            await LoginStepAsync(new { step = "probe" }, 400);
            await LoginStepAsync(new { step = "credentials", endpoint_id = "public-tunnel", offer_id = "x", username = "a", password = "b" }, 400);
            await LoginStepAsync(new { step = "teleport", endpoint_id = "public-tunnel" }, 400);
            await LoginStepAsync(new { step = "confirm_lan_cert", endpoint_id = "lan-office", offer_id = "x", accept = "yes" }, 400);
        }

        [Fact]
        public async Task Declining_a_confirmation_cancels_without_trusting()
        {
            JsonElement probe = await LoginStepAsync(new { step = "probe", endpoint_id = "lan-office" }, 200);
            JsonElement cancelled = await LoginStepAsync(new
            {
                step = "confirm_lan_cert", endpoint_id = "lan-office", offer_id = probe.GetProperty("offer_id").GetString(), accept = false,
            }, 200);
            Assert.Equal("cancelled", cancelled.GetProperty("status").GetString());
            JsonElement again = await LoginStepAsync(new { step = "probe", endpoint_id = "lan-office" }, 200);
            Assert.Equal("pending_lan_cert", again.GetProperty("status").GetString());
        }

        [Fact]
        public async Task Server_error_codes_pass_through_unchanged()
        {
            string offer = await ReadyOfferAsync();
            JsonElement zone = await LoginStepAsync(new
            {
                step = "credentials", endpoint_id = "public-tunnel", offer_id = offer, username = "qa.workshop", password = "x", remember = false,
            }, 403);
            Assert.Equal("network_zone_forbidden", zone.GetProperty("error_code").GetString());
            Assert.Equal("Err_network_zone_forbidden", zone.GetProperty("message").GetString());
        }

        [Fact]
        public async Task Routes_put_checks_revision_and_drops_pending_offers()
        {
            JsonElement routes = await SendAsync("GET", "/local/api/routes", null, 200);
            string revision = routes.GetProperty("revision").GetString()!;
            Assert.Equal(3, routes.GetProperty("routes").GetArrayLength());
            Assert.True(routes.GetProperty("routes")[2].GetProperty("hidden").GetBoolean());

            string offer = await ReadyOfferAsync();
            var body = new
            {
                expected_revision = revision,
                routes = new[]
                {
                    new { endpoint_id = "public-tunnel", label = "Remote", origin = "https://pw.truongthinhads.vn" },
                    new { endpoint_id = "lan-office", label = "Office", origin = "https://10.0.0.10:8443" },
                    new { endpoint_id = "lan-workshop", label = "Workshop", origin = "https://192.168.1.10:8443" },
                },
            };
            JsonElement saved = await SendAsync("PUT", "/local/api/routes", body, 200);
            Assert.Equal("public-tunnel", saved.GetProperty("routes")[0].GetProperty("endpoint_id").GetString());
            JsonElement stale = await SendAsync("PUT", "/local/api/routes", body, 409);
            Assert.Equal("stale_routes", stale.GetProperty("error_code").GetString());
            await LoginStepAsync(new { step = "credentials", endpoint_id = "public-tunnel", offer_id = offer, username = "qa.office", password = "x", remember = false }, 409);
        }

        [Fact]
        public async Task Qa_mock_adds_renames_and_deletes_servers_like_core()
        {
            string revision = (await SendAsync("GET", "/local/api/routes", null, 200)).GetProperty("revision").GetString()!;
            var added = new { endpoint_id = "custom-1", label = "New", origin = "https://new.adver-tt.local:8443" };
            var office = new { endpoint_id = "lan-office", label = "Office 2", origin = "https://10.0.0.10:8443" };

            JsonElement saved = await SendAsync("PUT", "/local/api/routes", new { expected_revision = revision, routes = new[] { added, office } }, 200);

            JsonElement read = await SendAsync("GET", "/local/api/routes", null, 200);
            Assert.Equal(new[] { "custom-1:New", "lan-office:Office 2" }, read.GetProperty("routes").EnumerateArray()
                .Select(r => r.GetProperty("endpoint_id").GetString() + ":" + r.GetProperty("label").GetString()));
            revision = saved.GetProperty("revision").GetString()!;
            await SendAsync("PUT", "/local/api/routes", new { expected_revision = revision, routes = new[] { added, added } }, 400);
            await SendAsync("PUT", "/local/api/routes", new { expected_revision = revision, routes = new[] { added }.Take(0) }, 400);
        }

        [Fact]
        public async Task Settings_round_trip_three_unc_roots_and_reject_bad_theme()
        {
            JsonElement settings = await SendAsync("GET", "/local/api/settings", null, 200);
            Assert.Equal(@"\\10.0.0.10\SanXuat", settings.GetProperty("office_sanxuat_unc_root").GetString());
            var update = new
            {
                workshop_unc_root = @"\\192.168.1.10\SanXuat",
                office_dropzone_unc_root = @"\\10.0.0.10\XuatFile",
                office_sanxuat_unc_root = @"\\10.0.0.10\SanXuat",
                theme_mode = "dark",
            };
            Assert.Equal("dark", (await SendAsync("PUT", "/local/api/settings", update, 200)).GetProperty("theme_mode").GetString());
            await SendAsync("PUT", "/local/api/settings", new
            {
                update.workshop_unc_root, update.office_dropzone_unc_root, update.office_sanxuat_unc_root, theme_mode = "neon",
            }, 400);
        }

        [Fact]
        public async Task Unknown_path_is_404_and_wrong_method_is_405()
        {
            await SendAsync("GET", "/local/api/nope", null, 404);
            await SendAsync("DELETE", "/local/api/routes", null, 405);
        }

        [Fact]
        public async Task Update_lock_allows_only_the_update_view()
        {
            var locked = new NativeBridgeController(new LockedBackend(_backend), (_, _) => true);
            LocalResponse blocked = await locked.HandleAsync(Request("GET", "/local/api/routes", null, Document), CancellationToken.None);
            Assert.Equal(426, blocked.Status);
            LocalResponse status = await locked.HandleAsync(Request("GET", "/local/api/update/status", null, Document), CancellationToken.None);
            Assert.Equal(200, status.Status);
        }

        [Theory]
        [InlineData(new string[0], true)]
        [InlineData(new[] { "--minimized" }, true)]
        [InlineData(new[] { "--webui" }, true)]
        [InlineData(new[] { "--qa", "--mock", "--headless", "--qa-scenario=office-2000" }, true)]
        [InlineData(new[] { "--ui-smoke", "out" }, true)]
        [InlineData(new[] { "--webui", "--legacy-wpf" }, false)]
        [InlineData(new[] { "--mock" }, false)]
        [InlineData(new[] { "--headless" }, false)]
        [InlineData(new[] { "--qa-actor=coordinator" }, false)]
        [InlineData(new[] { "--qa", "--qa-scenario=office-2000" }, false)]
        [InlineData(new[] { "--qa", "--qa-actor=coord-1" }, false)]
        [InlineData(new[] { "--qa", "--mock", "--headless", "--qa-actor=coord-1" }, true)]
        [InlineData(new[] { "--ui-smoke", "out", "--qa" }, false)]
        [InlineData(new[] { "--qa", "--mock", "--minimized", "--headless" }, false)]
        [InlineData(new[] { "--apply-portable-update", "--run-id", "0123456789abcdef0123456789abcdef", "--pipe-in", "1", "--pipe-out", "2", "--webui" }, false)]
        [InlineData(new[] { "--apply-portable-update", "--run-id", "../../etc", "--pipe-in", "1", "--pipe-out", "2" }, false)]
        [InlineData(new[] { "--apply-portable-update", "--run-id", "0123456789abcdef0123456789abcdef", "--pipe-in", "1", "--pipe-out", "2" }, true)]
        [InlineData(new[] { "--minimized", "--minimized" }, false)]
        [InlineData(new[] { "--target", "C:\\" }, false)]
        public void Startup_flags_follow_the_exit_code_2_rules(string[] args, bool valid)
        {
            Assert.Equal(valid, StartupOptions.TryParse(args, out _, out string error));
            Assert.Equal(valid, error.Length == 0);
        }

        [Fact]
        public void Web_ui_is_opt_in_until_the_3a_gate()
        {
            Assert.Equal(UiSurface.Wpf, HostWindowManager.DefaultUiSurface);
            Assert.True(StartupOptions.TryParse(new[] { "--webui" }, out StartupOptions web, out _));
            Assert.Equal(UiSurface.Web, web.Surface);
            Assert.True(StartupOptions.TryParse(new string[0], out StartupOptions plain, out _));
            Assert.Equal(UiSurface.Wpf, plain.Surface);
            Assert.True(HostWindowManager.IsWin7(new Version(6, 1, 7601)));
            Assert.False(HostWindowManager.IsWin7(new Version(6, 2, 9200)));
        }

        [Fact]
        public async Task WebView2_failing_after_the_window_opened_reports_a_failure_not_a_close_by_the_user()
        {
            using var tmp = new TempDirScope();
            using var host = new LocalWebHost((_, _) => Task.FromResult(LocalResponse.NoContent()), new Dictionary<string, byte[]>(), string.Empty);
            using var windows = new HostWindowManager(host, new LocalConfigStore(tmp.Path), devTools: false);
            var failures = new List<string>();
            int closedByUser = 0;
            windows.WebWindowFailed += failures.Add;
            windows.WebWindowClosedByUser += () => closedByUser++;
            using var form = new System.Windows.Forms.Form(); // never shown
            var browser = new TaskCompletionSource<bool>();

            Task run = windows.RunWindow(form, host.RegisterWindow(), () => browser.Task);
            Assert.Empty(failures);
            browser.SetException(new System.Runtime.InteropServices.COMException("browser gone"));
            await run;

            Assert.Equal(new[] { LocalizationKeys.HostWebView2Failed }, failures);
            Assert.Equal(0, closedByUser);
            Assert.True(form.IsDisposed);

            // A window the program closed first stays silent.
            using var second = new System.Windows.Forms.Form();
            var late = new TaskCompletionSource<bool>();
            run = windows.RunWindow(second, host.RegisterWindow(), () => late.Task);
            windows.Close();
            late.SetException(new System.Runtime.InteropServices.COMException("closed"));
            await run;
            Assert.Single(failures);
        }

        [Fact]
        public async Task The_open_window_grows_for_the_main_page_and_shrinks_back_for_the_login_page()
        {
            using var tmp = new TempDirScope();
            using var host = new LocalWebHost((_, _) => Task.FromResult(LocalResponse.NoContent()), new Dictionary<string, byte[]>(), string.Empty);
            using var windows = new HostWindowManager(host, new LocalConfigStore(tmp.Path), devTools: false);
            using var form = new System.Windows.Forms.Form(); // never shown
            var browser = new TaskCompletionSource<bool>();
            Task run = windows.RunWindow(form, host.RegisterWindow(), () => browser.Task);

            windows.SwitchPage(main: false);
            System.Drawing.Size login = form.Size;
            Assert.False(form.MaximizeBox);
            windows.SwitchPage(main: true);
            Assert.True(form.MaximizeBox);
            Assert.True(form.Width > login.Width && form.Height > login.Height);
            windows.SwitchPage(main: false);
            Assert.Equal(login, form.Size);
            browser.SetResult(true);
            await run;
        }

        [Fact]
        public async Task Closing_the_window_hides_it_while_signed_in_and_only_the_program_destroys_it()
        {
            using var tmp = new TempDirScope();
            using var host = new LocalWebHost((_, _) => Task.FromResult(LocalResponse.NoContent()), new Dictionary<string, byte[]>(), string.Empty);
            bool signedIn = true;
            using var windows = new HostWindowManager(host, new LocalConfigStore(tmp.Path), devTools: false) { HideOnClose = () => signedIn };
            using var form = new QuietForm();
            var browser = new TaskCompletionSource<bool>();
            Task run = windows.RunWindow(form, host.RegisterWindow(), () => browser.Task);
            windows.Activate();
            Assert.True(form.Asked);

            form.Close(); // what the X button does
            Assert.False(form.IsDisposed);
            Assert.False(form.Asked);
            windows.Activate();
            Assert.True(form.Asked);

            windows.Close();
            Assert.True(form.IsDisposed);

            // Without a session the X button closes the login window for real.
            signedIn = false;
            using var login = new QuietForm();
            Task second = windows.RunWindow(login, host.RegisterWindow(), () => browser.Task);
            login.Close();
            Assert.True(login.IsDisposed);
            browser.SetResult(true);
            await Task.WhenAll(run, second);
        }

        [Fact]
        public async Task A_slow_failed_logout_touches_neither_the_next_session_nor_its_page()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var asked = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var api = new ApiClient(store, "1.0.0", new StubHttpHandler((r, _) =>
            {
                Assert.Equal("/api/auth/logout", r.RequestUri.AbsolutePath);
                Assert.Equal("tokA", r.Headers.Authorization.Parameter);
                asked.Set();
                release.Wait(TimeSpan.FromSeconds(30));
                throw new HttpRequestException("connection lost");
            }));
            Guid deployment = Guid.NewGuid();
            api.SetBearerToken("tokA", deployment, 1);
            using var host = new LocalWebHost((_, _) => Task.FromResult(LocalResponse.NoContent()), new Dictionary<string, byte[]>(), string.Empty);
            var steps = new List<string>();

            Task leaving = PrintWork.Desktop.App.LeaveSessionAsync(() => steps.Add("clear"), () => steps.Add("login"), () => Task.Run(() => api.LogoutAsync()));
            Assert.True(asked.Wait(TimeSpan.FromSeconds(30)));
            // The login window is there while the server still thinks about it.
            Assert.Equal(new[] { "clear", "login" }, steps);
            Assert.False(leaving.IsCompleted);

            api.SetBearerToken("tokB", deployment, 2);
            release.Set();
            await leaving;
            Assert.Equal("tokB", api.BearerToken);
            Assert.Equal(2, steps.Count);
        }

        /// <summary>Has a window handle but never appears on screen; Asked is the last requested visibility.</summary>
        internal sealed class QuietForm : System.Windows.Forms.Form
        {
            public QuietForm() => CreateHandle();

            public bool Asked { get; private set; }

            protected override void SetVisibleCore(bool value)
            {
                Asked = value;
                base.SetVisibleCore(false);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Files_dropped_on_the_main_window_reach_the_host_with_full_paths(bool main)
        {
            using var tmp = new TempDirScope();
            using var host = new LocalWebHost((_, _) => Task.FromResult(LocalResponse.NoContent()), new Dictionary<string, byte[]>(), string.Empty);
            using var windows = new HostWindowManager(host, new LocalConfigStore(tmp.Path), devTools: false);
            using var form = new DropForm(); // never shown
            var dropped = new List<string>();
            windows.FilesDropped += dropped.AddRange;
            windows.SwitchPage(main);
            windows.AcceptDrops(form);
            string[] files = { @"\\nas\XuatFile\a.tif", @"Z:\b.pdf" };

            Assert.Equal(main ? System.Windows.Forms.DragDropEffects.Copy : System.Windows.Forms.DragDropEffects.None, form.Drop(files));
            Assert.Equal(main ? files : new string[0], dropped);
        }

        internal sealed class DropForm : System.Windows.Forms.Form
        {
            public System.Windows.Forms.DragDropEffects Drop(string[] files)
            {
                System.Windows.Forms.DragEventArgs e = Hold(files);
                OnDragDrop(e);
                return e.Effect;
            }

            public void EndHold() => OnDragLeave(EventArgs.Empty);

            public System.Windows.Forms.DragEventArgs Hold(string[] files)
            {
                var e = new System.Windows.Forms.DragEventArgs(new System.Windows.Forms.DataObject(System.Windows.Forms.DataFormats.FileDrop, files),
                    0, 0, 0, System.Windows.Forms.DragDropEffects.Copy, System.Windows.Forms.DragDropEffects.None);
                OnDragEnter(e);
                return e;
            }
        }

        [Theory]
        [InlineData("coordinator", true)]
        [InlineData("manager", true)]
        [InlineData("operator", true)]
        [InlineData("operator", false)]
        public async Task After_a_real_login_the_window_serves_the_app_page_unless_a_wpf_shell_is_open(string role, bool web)
        {
            const string deployment = "77dd6a1d-342f-4ae7-a534-b27334063f13";
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            TrustedEndpointCatalog catalog = TrustedEndpointCatalog.Parse(
                "{\"catalog_version\":1,\"endpoints\":[{\"id\":\"trusted\",\"label\":\"Test\",\"origin\":\"https://trusted.example.test\"," +
                "\"expected_dns_name\":\"trusted.example.test\",\"expected_deployment_id\":\"" + deployment + "\",\"pins\":[]}]}");
            using var api = new ApiClient(store, "1.0.0", new StubHttpHandler((r, _) => r.RequestUri.AbsolutePath switch
            {
                "/api/health" => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"" + deployment + "\"}"),
                "/api/auth/login" => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"token\":\"t\",\"session_id\":7,\"deployment_id\":\"" + deployment +
                    "\",\"expires_at\":1,\"actor\":{\"username\":\"ha.lt\",\"display_name\":\"QA\",\"role_code\":\"" + role + "\"}}"),
                "/api/version" => StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"latest_version\":\"1.1.0\",\"min_supported_version\":\"0.9.0\"}"),
                _ => StubHttpHandler.JsonResponse(HttpStatusCode.NotFound, "{\"error_code\":\"not_found\",\"message\":\"x\"}"),
            }), catalog);
            RememberedSession? session = null;
            bool wpfShell = false;
            using var thumbs = new ThumbnailFetchScheduler(new ApiClientThumbnailTransport(api), new ThumbnailByteCacheService(store));
            using var delivery = new WorkshopDeliveryService(api, store, new StubSmbProbe());
            var office = new OfficeBridge(api, store, () => session?.Session.Actor, new AlertCatchUpService(api),
                new OfficeDuplicateBatchService(api, store), thumbs, PrintWork.Desktop.Resources.DesktopLocalizationProvider.Instance,
                new OfficeNative { WatchedRoot = _ => tmp.Path }, workshop: delivery);
            var backend = new CoreBridgeBackend(api, store, new UpdateService(api, store), () => session, () => { }, () => new string[0], office);
            backend.Authenticated += (s, _) =>
            {
                session = s;
                wpfShell = !PrintWork.Desktop.App.UsesWebShell(s.Session.Actor, webWindow: web);
                if (!wpfShell)
                {
                    office.OpenWorkshop();
                }
            };
            using LocalWebHost host = PrintWork.Desktop.App.CreateWebHost(backend, () => wpfShell, new StartupOptions());
            host.Start();
            string window = host.RegisterWindow();
            using var http = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = new Uri(host.Origin) };

            // The boot URL redirects to /ui/{window_id}/ with the local session cookie.
            string page = await http.GetStringAsync(host.CreateBootUrl(window));
            Assert.Contains("js/login.js", page);
            string Meta(string name) => System.Text.RegularExpressions.Regex.Match(page, "<meta name=\"" + name + "\" content=\"([^\"]*)\">").Groups[1].Value;
            async Task<JsonElement> LoginAsync(object body)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/local/api/auth/login")
                {
                    Content = new StringContent(JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json"),
                };
                request.Headers.Add("Origin", host.Origin);
                request.Headers.ExpectContinue = false;
                request.Headers.Add(LocalWebHost.TokenHeader, Meta("pw-csrf"));
                request.Headers.Add(LocalWebHost.WindowHeader, window);
                request.Headers.Add(LocalWebHost.DocumentHeader, Meta("pw-document"));
                using HttpResponseMessage response = await http.SendAsync(request);
                string text = await response.Content.ReadAsStringAsync();
                Assert.True(response.IsSuccessStatusCode, text);
                return JsonDocument.Parse(text).RootElement.Clone();
            }
            JsonElement probe = await LoginAsync(new { step = "probe", endpoint_id = "trusted" });
            await LoginAsync(new
            {
                step = "credentials", endpoint_id = "trusted", offer_id = probe.GetProperty("offer_id").GetString(), username = "ha.lt", password = "fixture", remember = false,
            });

            // Signing in checks for a new version, in the background.
            for (int i = 0; i < 100 && backend.GetUpdateStatus().State != "optional_available"; i++)
            {
                await Task.Delay(20);
            }
            Assert.Equal("optional_available", backend.GetUpdateStatus().State);

            page = await http.GetStringAsync("/ui/" + window + "/");
            Assert.Equal(web, page.Contains("id=\"ordersTableWrap\""));
            Assert.Equal(!web, wpfShell);
            // Logout: the same address shows the login page again.
            session = null;
            wpfShell = false;
            Assert.Contains("js/login.js", await http.GetStringAsync("/ui/" + window + "/"));
        }

        [Theory]
        [InlineData("\"C:\\Program Files\\Google\\Chrome\\Application\\chrome.exe\" --single-argument %1", @"C:\Program Files\Google\Chrome\Application\chrome.exe")]
        [InlineData(@"C:\CocCoc\browser.exe -- ""%1""", @"C:\CocCoc\browser.exe")]
        [InlineData("\"C:\\x\\chrome.exe", null)]
        [InlineData("rundll32.dll,OpenURL %1", null)]
        [InlineData(null, null)]
        public void Default_browser_command_yields_only_the_executable(string? command, string? exe)
        {
            Assert.Equal(exe, HostWindowManager.ExeFromCommand(command));
        }

        [Fact]
        public void Default_browser_needs_the_chromium_version_folder()
        {
            using var tmp = new TempDirScope();
            string exe = System.IO.Path.Combine(tmp.Path, "browser.exe");
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(tmp.Path, "109.0.5414.120"));
            Assert.True(HostWindowManager.HasChromiumLayout(exe, "109.0.5414.120"));
            Assert.False(HostWindowManager.HasChromiumLayout(exe, "115.0.2"));
            Assert.False(HostWindowManager.HasChromiumLayout(exe, null));
        }

        [Fact]
        public void App_profile_preferences_turn_off_password_saving_and_keep_other_settings()
        {
            using var tmp = new TempDirScope();
            string prefs = System.IO.Path.Combine(tmp.Path, "Default", "Preferences");
            HostWindowManager.DisablePasswordManager(tmp.Path);
            System.IO.File.WriteAllText(prefs, "{\"profile\":{\"name\":\"x\",\"password_manager_enabled\":true},\"browser\":{\"a\":1}}");

            HostWindowManager.DisablePasswordManager(tmp.Path);

            JsonElement root = JsonDocument.Parse(System.IO.File.ReadAllText(prefs)).RootElement;
            Assert.False(root.GetProperty("credentials_enable_service").GetBoolean());
            Assert.False(root.GetProperty("profile").GetProperty("password_manager_enabled").GetBoolean());
            Assert.Equal("x", root.GetProperty("profile").GetProperty("name").GetString());
            Assert.False(root.GetProperty("autofill").GetProperty("profile_enabled").GetBoolean());
            Assert.Equal(1, root.GetProperty("browser").GetProperty("a").GetInt32());
        }

        [Fact]
        public async Task Changed_lan_certificate_shows_both_fingerprints_and_offers_nothing_to_confirm()
        {
            var bridge = new NativeBridgeController(new QaMockBackend("1.0.0", "cert-mismatch"), (_, _) => true, () => _now);
            LocalResponse response = await bridge.HandleAsync(Request("POST", "/local/api/auth/login",
                new { step = "probe", endpoint_id = "lan-office" }, Document), CancellationToken.None);
            JsonElement probe = JsonDocument.Parse(response.Body).RootElement;
            Assert.Equal("lan_cert_mismatch", probe.GetProperty("status").GetString());
            JsonElement cert = probe.GetProperty("certificate");
            Assert.Equal(64, cert.GetProperty("fingerprint").GetString()!.Length);
            Assert.Equal(64, cert.GetProperty("previous_fingerprint").GetString()!.Length);
            Assert.NotEqual(cert.GetProperty("fingerprint").GetString(), cert.GetProperty("previous_fingerprint").GetString());
            Assert.False(probe.TryGetProperty("offer_id", out JsonElement _));
        }

        private async Task<string> ReadyOfferAsync()
        {
            JsonElement ready = await LoginStepAsync(new { step = "probe", endpoint_id = "public-tunnel" }, 200);
            Assert.Equal("ready", ready.GetProperty("status").GetString());
            return ready.GetProperty("offer_id").GetString()!;
        }

        private Task<JsonElement> LoginStepAsync(object body, int expectedStatus) =>
            SendAsync("POST", "/local/api/auth/login", body, expectedStatus);

        private async Task<JsonElement> SendAsync(string method, string path, object? body, int expectedStatus, string document = Document)
        {
            LocalResponse response = await _bridge.HandleAsync(Request(method, path, body, document), CancellationToken.None);
            Assert.Equal(expectedStatus, response.Status);
            return response.Body.Length == 0 ? default : JsonDocument.Parse(response.Body).RootElement.Clone();
        }

        private static LocalRequest Request(string method, string path, object? body, string document) =>
            new(method, path, new Dictionary<string, string>(), new List<KeyValuePair<string, string>>(),
                body is null ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body)))
            {
                WindowId = Window,
                DocumentId = document,
            };

        private sealed class LockedBackend : IBridgeBackend
        {
            private readonly IBridgeBackend _inner;

            public LockedBackend(IBridgeBackend inner) => _inner = inner;

            public event Action<UpdateStatusView>? UpdateStatusChanged
            {
                add => _inner.UpdateStatusChanged += value;
                remove => _inner.UpdateStatusChanged -= value;
            }

            public string RoutesRevision => _inner.RoutesRevision;
            public bool IsUpdateRequired => true;
            public OfficeBridge? Office => _inner.Office;
            public Task<RoutesView> GetRoutesAsync(CancellationToken ct) => _inner.GetRoutesAsync(ct);
            public Task<RoutesView> PutRoutesAsync(string expectedRevision, IReadOnlyList<RouteEdit> routes, CancellationToken ct) => _inner.PutRoutesAsync(expectedRevision, routes, ct);
            public Task<ProbeOutcome> ProbeAsync(string endpointId, CancellationToken ct) => _inner.ProbeAsync(endpointId, ct);
            public bool ConfirmLanCertificate(string endpointId, string fingerprint) => _inner.ConfirmLanCertificate(endpointId, fingerprint);
            public bool ConfirmDeployment(string endpointId, Guid deploymentId) => _inner.ConfirmDeployment(endpointId, deploymentId);
            public Task<AuthResult> LoginAsync(string endpointId, string username, string password, bool remember, CancellationToken ct) => _inner.LoginAsync(endpointId, username, password, remember, ct);
            public Task<AuthResult?> ResumeAsync(CancellationToken ct) => _inner.ResumeAsync(ct);
            public Task LogoutAsync(CancellationToken ct) => _inner.LogoutAsync(ct);
            public Task<AuthResult?> GetMeAsync(CancellationToken ct) => _inner.GetMeAsync(ct);
            public SettingsView GetSettings() => _inner.GetSettings();
            public SettingsView PutSettings(SettingsView settings) => _inner.PutSettings(settings);
            public UpdateStatusView GetUpdateStatus() => _inner.GetUpdateStatus();
            public Task<UpdateStatusView> CheckForUpdateAsync(CancellationToken ct, string? endpointId = null) => _inner.CheckForUpdateAsync(ct, endpointId);
            public UpdateStatusView StartUpdate(string? endpointId = null) => _inner.StartUpdate(endpointId);
            public void RequestExit() => _inner.RequestExit();
        }
    }
}
