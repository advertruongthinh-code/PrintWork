using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class ApiClientVersionGateTests
    {
        [Fact]
        public async Task ApiClient_Attaches_ZeroTouch_DeviceId_And_ClientVersion_Headers()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveConfig(new ClientConfig
            {
                ServerBaseUrl = "https://printwork.example.local",
                DeviceId = "pc-rip-01",
            });

            using var handler = new StubHttpHandler((_, _) =>
                StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"items\":[],\"next_cursor\":null}"));
            using var client = new ApiClient(store, "1.0.0-rc.1", handler);

            await client.ListOrdersAsync(new OrderListQuery());

            Assert.Single(handler.Requests);
            Assert.Equal("pc-rip-01", handler.Requests[0].DeviceIdHeader);
            Assert.Equal("1.0.0-rc.1", handler.Requests[0].ClientVersionHeader);
        }

        [Fact]
        public void LocalConfigStore_Sanitizes_DeviceId_And_Blocks_NonLoopback_PlainHttp()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            Assert.False(string.IsNullOrWhiteSpace(store.LoadConfig().DeviceId));
            Assert.True(LocalConfigStore.TryNormalizeBaseUrl("http://127.0.0.1:8080/", out string localUrl));
            Assert.Equal("http://127.0.0.1:8080", localUrl);
            Assert.False(LocalConfigStore.TryNormalizeBaseUrl("http://printwork.example.local", out _));
        }

        [Fact]
        public void TryNormalizeBaseUrl_Normalizes_Bare_Hostnames_And_Loopback_Safely()
        {
            Assert.True(LocalConfigStore.TryNormalizeBaseUrl("printwork.nas-adver-tt-hq.synology.me", out string synology));
            Assert.Equal("https://printwork.nas-adver-tt-hq.synology.me", synology);

            Assert.True(LocalConfigStore.TryNormalizeBaseUrl("printwork.nas-adver-tt-hq.synology.me:8443/", out string synologyPort));
            Assert.Equal("https://printwork.nas-adver-tt-hq.synology.me:8443", synologyPort);

            Assert.True(LocalConfigStore.TryNormalizeBaseUrl("  HTTPS://PrintWork.Nas-Adver-TT-HQ.Synology.Me/ ", out string mixedCase));
            Assert.Equal("https://printwork.nas-adver-tt-hq.synology.me", mixedCase);

            Assert.True(LocalConfigStore.TryNormalizeBaseUrl("127.0.0.1:18080", out string ipv4Loop));
            Assert.Equal("http://127.0.0.1:18080", ipv4Loop);

            Assert.True(LocalConfigStore.TryNormalizeBaseUrl("localhost:18080", out string hostLoop));
            Assert.Equal("http://localhost:18080", hostLoop);

            Assert.True(LocalConfigStore.TryNormalizeBaseUrl("[::1]:18080", out string ipv6Loop));
            Assert.Equal("http://[::1]:18080", ipv6Loop);

            Assert.True(LocalConfigStore.TryNormalizeBaseUrl("https://localhost:8443", out string httpsLoop));
            Assert.Equal("https://localhost:8443", httpsLoop);

            Assert.True(LocalConfigStore.TryNormalizeBaseUrl("192.168.1.50:8443", out string lanIp));
            Assert.Equal("https://192.168.1.50:8443", lanIp);

            string[] rejected =
            {
                "http://printwork.example.local",
                "ftp://printwork.example.local",
                "javascript:alert(1)",
                "mailto:user@example.com",
                "user:pass@printwork.local",
                @"\\192.168.1.10\SanXuat",
                "printwork.local?a=1",
                "printwork.local#hash",
                "not a url",
                "/relative",
            };
            foreach (string bad in rejected)
            {
                Assert.False(LocalConfigStore.TryNormalizeBaseUrl(bad, out _), $"Expected rejection for: {bad}");
            }
        }

        [Fact]
        public async Task LoginViewModel_Saves_Normalized_Bare_Host_And_Reloads_External_Settings()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) =>
                StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{}"));
            using var api = new ApiClient(store, "1.0.0-rc.1", handler);
            var updateService = new UpdateService(api, store);
            var loc = new TestLocalizationProvider();

            var vm = new LoginViewModel(api, store, updateService, loc);
            vm.ServerBaseUrl = "printwork.nas-adver-tt-hq.synology.me";
            vm.SaveConnectionConfig();
            Assert.Equal("https://printwork.nas-adver-tt-hq.synology.me", vm.ServerBaseUrl);
            Assert.Equal("https://printwork.nas-adver-tt-hq.synology.me", store.LoadConfig().ServerBaseUrl);

            // External SettingsDialog save updates persisted config; ReloadConnectionConfig syncs LoginViewModel.
            var external = store.LoadConfig();
            external.ServerBaseUrl = "127.0.0.1:18080";
            store.SaveConfig(external);
            vm.ReloadConnectionConfig();
            Assert.Equal("http://127.0.0.1:18080", vm.ServerBaseUrl);

            // Invalid URL triggers localized error key.
            vm.ServerBaseUrl = "http://printwork.example.local";
            vm.Username = "dieuphoi01";
            LoginResponse? resp = await vm.LoginAsync("secret");
            Assert.Null(resp);
            Assert.Equal($"loc:{LocalizationKeys.LoginInvalidServerUrl}", vm.ErrorMessage);
        }

        [Fact]
        public async Task Http426_Triggers_UpgradeRequired_Event_And_Throws_ApiException()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) =>
                StubHttpHandler.JsonResponse((HttpStatusCode)426, "{\"error_code\":\"client_upgrade_required\",\"message\":\"upgrade\"}"));
            using var client = new ApiClient(store, "0.9.0", handler);

            bool eventFired = false;
            client.UpgradeRequired += (_, _) => eventFired = true;

            ApiException ex = await Assert.ThrowsAsync<ApiException>(() => client.GetMeAsync());
            Assert.Equal(426, (int)ex.StatusCode);
            Assert.Equal("client_upgrade_required", ex.ErrorCode);
            Assert.True(eventFired);
        }

        [Fact]
        public async Task SessionRevoked_401_Clears_Bearer_And_Raises_SessionInvalidated()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using var handler = new StubHttpHandler((_, _) =>
                StubHttpHandler.JsonResponse(HttpStatusCode.Unauthorized, "{\"error_code\":\"session_revoked\",\"message\":\"revoked\"}"));
            using var client = new ApiClient(store, "1.0.0", handler);
            client.SetBearerToken("tok-abc");

            string? invalidatedCode = null;
            client.SessionInvalidated += (_, c) => invalidatedCode = c;

            await Assert.ThrowsAsync<ApiException>(() => client.GetMeAsync());
            Assert.Equal("session_revoked", invalidatedCode);
            Assert.Null(client.BearerToken);
        }

        [Fact]
        public void Sse_And_Rfc6455_Helpers_Follow_Protocol()
        {
            Assert.Null(SseEventListener.ParseSseLine(": keepalive"));
            ServerEventMessage? ev = SseEventListener.ParseSseLine(
                "data: {\"type\":\"order_urgent_alert\",\"order_id\":7,\"target_username\":\"in01\",\"alert_kind\":\"file_replaced\"}");
            Assert.NotNull(ev);
            Assert.Equal("order_urgent_alert", ev!.Type);
            Assert.Equal(7L, ev.OrderId);
            Assert.Equal("file_replaced", ev.AlertKind);

            // RFC 6455 section 1.3 standard Sec-WebSocket-Accept vector
            Assert.Equal("s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", SseEventListener.ComputeWebSocketAccept("dGhlIHNhbXBsZSBub25jZQ=="));
            Assert.Equal(new[] { 2, 5, 15, 30 }, SseEventListener.BackoffDelaysSeconds);
        }

        [Fact]
        public async Task Rfc6455_FrameReader_Decodes_Server_Text_Frame()
        {
            byte[] payload = Encoding.UTF8.GetBytes("{\"type\":\"orders_changed\"}");
            byte[] frame = new byte[2 + payload.Length];
            frame[0] = 0x81; // FIN + Text
            frame[1] = (byte)payload.Length;
            payload.CopyTo(frame, 2);

            using var ms = new MemoryStream(frame);
            (byte Opcode, bool Fin, byte[] Payload)? decoded = await SseEventListener.ReadWebSocketFrameAsync(ms, CancellationToken.None);
            Assert.True(decoded.HasValue);
            Assert.Equal(1, decoded!.Value.Opcode);
            Assert.True(decoded.Value.Fin);
            Assert.Equal("{\"type\":\"orders_changed\"}", Encoding.UTF8.GetString(decoded.Value.Payload));
        }
    }
}
