using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class EventListenerTests
    {
        [Theory]
        [InlineData(401)]
        [InlineData(426)]
        public async Task TerminalHandshakeStopsReconnecting(int status)
        {
            using var fixture = new TempDirScope();
            var store = new LocalConfigStore(fixture.Path);
            int handshakes = 0;
            using var handler = new StubHttpHandler((_, _) =>
            {
                Interlocked.Increment(ref handshakes);
                return StubHttpHandler.JsonResponse((HttpStatusCode)status, "{}");
            });
            using var api = new ApiClient(store, "1.0.0-rc.1", handler);
            api.SetBearerToken("fixture-session");
            using var listener = new SseEventListener(store, api, handler);
            var terminal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            api.SessionInvalidated += (_, code) => terminal.TrySetResult(code);
            listener.UpgradeRequired += (_, code) => terminal.TrySetResult(code);

            listener.Start();
            try
            {
                Assert.Same(terminal.Task, await Task.WhenAny(terminal.Task, Task.Delay(2500)));
                Assert.Equal(status == 401 ? "session_expired" : "client_upgrade_required", await terminal.Task);
                await Task.Delay(TimeSpan.FromMilliseconds(2200));
                Assert.Equal(1, Volatile.Read(ref handshakes));
            }
            finally
            {
                await listener.StopAsync();
            }
        }

        [Fact]
        public async Task DeploymentMismatchReportsAndKeepsTheCurrentTransportDuringRecovery()
        {
            using var fixture = new TempDirScope();
            var store = new LocalConfigStore(fixture.Path);
            store.SaveConfig(new ClientConfig
            {
                ServerBaseUrl = "http://127.0.0.1:1",
                EventsTransport = "auto",
            });
            var secondHandshake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int handshakes = 0;
            using var handler = new StubHttpHandler((request, _) =>
            {
                if (request.RequestUri?.AbsolutePath == "/api/events" && Interlocked.Increment(ref handshakes) == 2)
                {
                    secondHandshake.TrySetResult(true);
                }

                return StubHttpHandler.JsonResponse(HttpStatusCode.Conflict, "{\"error_code\":\"deployment_mismatch\"}");
            });
            using var api = new ApiClient(store, "1.0.0-rc.1", handler);
            api.SetBearerToken("fixture-session");
            using var listener = new SseEventListener(store, api, handler);
            int mismatchNotices = 0;
            listener.DeploymentMismatch += (_, _) => Interlocked.Increment(ref mismatchNotices);

            listener.Start();
            try
            {
                Assert.Same(secondHandshake.Task, await Task.WhenAny(secondHandshake.Task, Task.Delay(5000)));
                Assert.Equal(1, Volatile.Read(ref mismatchNotices));
            }
            finally
            {
                await listener.StopAsync();
            }
        }

        [Fact]
        public async Task AStreamReadyFromAnotherDeploymentCannotPublishOrderEvents()
        {
            using var fixture = new TempDirScope();
            var store = new LocalConfigStore(fixture.Path);
            Guid deployment = Guid.NewGuid();
            TrustedEndpointCatalog catalog = TrustedEndpointCatalog.Parse(
                "{\"catalog_version\":1,\"endpoints\":[{\"id\":\"trusted\",\"label\":\"Test\"," +
                "\"origin\":\"https://trusted.example.test\",\"expected_dns_name\":\"trusted.example.test\"," +
                "\"expected_deployment_id\":\"" + deployment + "\",\"pins\":[]}]}");
            using var handler = new StubHttpHandler((request, _) => request.RequestUri?.AbsolutePath switch
            {
                "/api/health" => StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                    "{\"status\":\"ok\",\"deployment_id\":\"" + deployment + "\"}"),
                "/api/auth/login" => StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                    "{\"token\":\"fixture-session\",\"session_id\":42,\"deployment_id\":\"" + deployment + "\"}"),
                _ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"type\":\"orders_changed\",\"order_id\":10}\r\n\r\n" +
                        "data: {\"type\":\"stream_ready\",\"deployment_id\":\"" + Guid.NewGuid() + "\"}\r\n\r\n",
                        Encoding.UTF8, "text/event-stream"),
                },
            });
            using var api = new ApiClient(store, "1.0.0-rc.1", handler, catalog);
            await api.LoginAsync("operator", "fixture-password");
            using var listener = new SseEventListener(store, api, handler);
            var mismatch = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int eventsReceived = 0;
            listener.EventReceived += (_, _) => Interlocked.Increment(ref eventsReceived);
            listener.DeploymentMismatch += (_, _) => mismatch.TrySetResult(true);

            listener.Start();
            try
            {
                Assert.Same(mismatch.Task, await Task.WhenAny(mismatch.Task, Task.Delay(3000)));
                Assert.Equal(0, Volatile.Read(ref eventsReceived));
                Assert.Equal(deployment, api.SessionDeploymentId);
            }
            finally
            {
                await listener.StopAsync();
            }
        }

        [Fact]
        public async Task AutoRejectsHtmlSseResponseAndUsesWebSocketHandshake()
        {
            using var fixture = new TempDirScope();
            var store = new LocalConfigStore(fixture.Path);
            var server = new TcpListener(IPAddress.Loopback, 0);
            server.Start();
            try
            {
                int port = ((IPEndPoint)server.LocalEndpoint).Port;
                store.SaveConfig(new ClientConfig
                {
                    ServerBaseUrl = $"http://127.0.0.1:{port}",
                    EventsTransport = "auto",
                });
                using var handler = new StubHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html>proxy login</html>", Encoding.UTF8, "text/html"),
                });
                using var api = new ApiClient(store, "1.0.0-rc.1", handler);
                api.SetBearerToken("fixture-session");
                using var listener = new SseEventListener(store, api, handler);
                var terminal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                listener.UpgradeRequired += (_, code) => terminal.TrySetResult(code);

                listener.Start();
                try
                {
                    Task<TcpClient> accepted = server.AcceptTcpClientAsync();
                    Task timeout = Task.Delay(5000);
                    Assert.Same(accepted, await Task.WhenAny(accepted, timeout));
                    using TcpClient connection = await accepted;
                    using NetworkStream stream = connection.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                    Task<string?> firstLine = reader.ReadLineAsync();
                    Assert.Same(firstLine, await Task.WhenAny(firstLine, timeout));
                    Assert.Equal("GET /api/events HTTP/1.1", await firstLine);
                    byte[] upgrade = Encoding.ASCII.GetBytes("HTTP/1.1 426 Upgrade Required\r\nContent-Length: 0\r\n\r\n");
                    await stream.WriteAsync(upgrade, 0, upgrade.Length);
                    Assert.Same(terminal.Task, await Task.WhenAny(terminal.Task, timeout));
                    Assert.Equal("client_upgrade_required", await terminal.Task);
                }
                finally
                {
                    await listener.StopAsync();
                }
            }
            finally
            {
                server.Stop();
            }
        }
    }
}
