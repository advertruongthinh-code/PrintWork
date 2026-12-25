using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class RealHttpConnectionTests
    {
        private static int GetFreeLoopbackPort()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            try
            {
                return ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            finally
            {
                probe.Stop();
            }
        }

        [Fact]
        public async Task RealTcp_ApiClient_And_Sse_Complete_Health_Login_Orders_And_LiveEvent()
        {
            int port = GetFreeLoopbackPort();
            string baseUrl = $"http://127.0.0.1:{port}";

            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveConfig(new ClientConfig
            {
                ServerBaseUrl = baseUrl,
                DeviceId = "pc-e2e-01",
            });

            string? capturedDeviceHeader = null;
            string? capturedVersionHeader = null;
            string? capturedOrdersAuth = null;

            using var listener = new HttpListener();
            listener.Prefixes.Add(baseUrl + "/");
            listener.Start();

            using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task serverLoop = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested && listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        ctx = await listener.GetContextAsync();
                    }
                    catch
                    {
                        break;
                    }

                    _ = Task.Run(async () =>
                    {
                        string path = ctx.Request.Url?.AbsolutePath ?? "/";
                        if (path == "/api/health")
                        {
                            await WriteJsonAsync(ctx.Response, 200, "{\"status\":\"ok\",\"db_ok\":true,\"manifest_ok\":true,\"server_version\":\"1.0.0-rc.1\"}");
                            return;
                        }
                        if (path == "/api/auth/login")
                        {
                            capturedDeviceHeader = ctx.Request.Headers["X-PrintWork-Device-Id"];
                            capturedVersionHeader = ctx.Request.Headers["X-PrintWork-Client-Version"];
                            await WriteJsonAsync(
                                ctx.Response,
                                200,
                                "{\"token\":\"real-tcp-tok\",\"expires_at\":1800000000000,\"actor\":{\"username\":\"in01\",\"display_name\":\"In 01\",\"role_code\":\"operator\"}}");
                            return;
                        }
                        if (path == "/api/orders")
                        {
                            capturedOrdersAuth = ctx.Request.Headers["Authorization"];
                            await WriteJsonAsync(
                                ctx.Response,
                                200,
                                "{\"items\":[{\"id\":77,\"code\":\"PW-2026-000077\",\"customer_name\":\"Real TCP Customer\",\"assignee_username\":\"coord1\",\"assignee_display_name\":\"Coord One\",\"performer_username\":\"in01\",\"performer_display_name\":\"In 01\",\"printer_id\":1,\"printer_name\":\"Taimes\",\"material_id\":10,\"material_name\":\"Hiflex\",\"width_mm\":1000,\"height_mm\":2000,\"quantity\":1,\"area_mm2\":2000000,\"dim_unit\":\"mm\",\"area_unit\":\"m2\",\"file_version\":1,\"status\":\"pending\",\"revision\":1,\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}}],\"next_cursor\":null}");
                            return;
                        }
                        if (path == "/api/events")
                        {
                            ctx.Response.StatusCode = 200;
                            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
                            using var writer = new StreamWriter(ctx.Response.OutputStream, new UTF8Encoding(false), 1024, leaveOpen: true);
                            await writer.WriteAsync(": connected\n\n");
                            await writer.WriteAsync("data: {\"type\":\"stream_ready\",\"deployment_id\":\"77dd6a1d-342f-4ae7-a534-b27334063f13\"}\n\n");
                            await writer.WriteAsync("data: {\"type\":\"orders_changed\",\"order_id\":77}\n\n");
                            await writer.FlushAsync();
                            try
                            {
                                await Task.Delay(Timeout.Infinite, serverCts.Token);
                            }
                            catch (OperationCanceledException)
                            {
                                // Server shutting down at end of test.
                            }
                            try
                            {
                                ctx.Response.Close();
                            }
                            catch
                            {
                                // Ignore cleanup close error.
                            }
                            return;
                        }

                        await WriteJsonAsync(ctx.Response, 404, "{\"error_code\":\"catalog_item_not_found\",\"message\":\"not found\"}");
                    });
                }
            });

            using var localTransport = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            using var api = new ApiClient(store, "1.0.0-rc.1", localTransport);
            using var sse = new SseEventListener(store, api);

            var connectedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var eventTcs = new TaskCompletionSource<ServerEventMessage>(TaskCreationOptions.RunContinuationsAsynchronously);

            sse.ConnectionStateChanged += (_, st) =>
            {
                if (st == LiveConnectionState.ConnectedSse)
                {
                    connectedTcs.TrySetResult(true);
                }
            };
            sse.EventReceived += (_, ev) =>
            {
                if (ev.Type == "orders_changed")
                {
                    eventTcs.TrySetResult(ev);
                }
            };

            try
            {
                HealthResponse health = await api.GetHealthAsync(serverCts.Token);
                Assert.Equal("ok", health.Status);

                LoginResponse login = await api.LoginAsync("in01", "secret", serverCts.Token);
                Assert.Equal("real-tcp-tok", login.Token);
                Assert.Equal("operator", login.Actor.RoleCode);
                Assert.Equal("pc-e2e-01", capturedDeviceHeader);
                Assert.Equal("1.0.0-rc.1", capturedVersionHeader);

                OrderListResponse orders = await api.ListOrdersAsync(new OrderListQuery(), serverCts.Token);
                Assert.Single(orders.Items);
                Assert.Equal("PW-2026-000077", orders.Items[0].Code);
                Assert.Equal("Bearer real-tcp-tok", capturedOrdersAuth);

                sse.Start();
                Task timeoutTask = Task.Delay(TimeSpan.FromSeconds(5), serverCts.Token);
                Task completedConn = await Task.WhenAny(connectedTcs.Task, timeoutTask);
                Assert.Same(connectedTcs.Task, completedConn);

                Task completedEv = await Task.WhenAny(eventTcs.Task, timeoutTask);
                Assert.Same(eventTcs.Task, completedEv);
                ServerEventMessage received = await eventTcs.Task;
                Assert.Equal(77L, received.OrderId);
            }
            finally
            {
                serverCts.Cancel();
                await sse.StopAsync();
                listener.Stop();
                listener.Close();
                try
                {
                    await serverLoop;
                }
                catch
                {
                    // Ignore listener teardown cancellation.
                }
            }
        }

        [Fact]
        public async Task RealTcp_Unreachable_Port_Returns_Localized_NetUnreachable_And_Logs_Error()
        {
            int closedPort = GetFreeLoopbackPort();
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveConfig(new ClientConfig
            {
                ServerBaseUrl = $"http://127.0.0.1:{closedPort}",
            });

            using var localTransport = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            using var api = new ApiClient(store, "1.0.0-rc.1", localTransport);
            var updateService = new UpdateService(api, store);
            var loc = new TestLocalizationProvider();
            var vm = new LoginViewModel(api, store, updateService, loc)
            {
                Username = "in01",
            };

            LoginResponse? resp = await vm.LoginAsync("secret");
            Assert.Null(resp);
            Assert.Contains(LocalizationKeys.NetUnreachable, vm.ErrorMessage, StringComparison.Ordinal);
            Assert.Contains($"127.0.0.1:{closedPort}", vm.ErrorMessage, StringComparison.Ordinal);
            Assert.DoesNotContain("An error occurred while sending the request.", vm.ErrorMessage, StringComparison.Ordinal);

            string[] logFiles = Directory.GetFiles(store.LogsDirectory, "printwork-*.log");
            Assert.NotEmpty(logFiles);
            string logText = File.ReadAllText(logFiles[0]);
            Assert.Contains("Login failed for server", logText, StringComparison.Ordinal);
            Assert.DoesNotContain("secret", logText, StringComparison.Ordinal);
        }

        [Fact]
        public void TranslateException_Maps_Timeout_Dns_Tls_And_Generic_Http_Errors()
        {
            var loc = new TestLocalizationProvider();
            const string url = "https://printwork.nas-adver-tt-hq.synology.me";

            string timeoutMsg = ViewModelHelpers.TranslateException(new TaskCanceledException("timed out"), loc, url);
            Assert.StartsWith($"loc:{LocalizationKeys.NetTimeout}:", timeoutMsg, StringComparison.Ordinal);
            Assert.Contains(url, timeoutMsg, StringComparison.Ordinal);

            var dnsEx = new HttpRequestException(
                "An error occurred while sending the request.",
                new WebException("Remote name could not be resolved", WebExceptionStatus.NameResolutionFailure));
            string dnsMsg = ViewModelHelpers.TranslateException(dnsEx, loc, url);
            Assert.StartsWith($"loc:{LocalizationKeys.NetDnsFailed}:", dnsMsg, StringComparison.Ordinal);

            var tlsWebEx = new HttpRequestException(
                "An error occurred while sending the request.",
                new WebException("Trust failure", WebExceptionStatus.TrustFailure));
            Assert.StartsWith($"loc:{LocalizationKeys.NetTlsFailed}:", ViewModelHelpers.TranslateException(tlsWebEx, loc, url), StringComparison.Ordinal);

            var tlsAuthEx = new HttpRequestException(
                "An error occurred while sending the request.",
                new AuthenticationException("TLS failed"));
            Assert.StartsWith($"loc:{LocalizationKeys.NetTlsFailed}:", ViewModelHelpers.TranslateException(tlsAuthEx, loc, url), StringComparison.Ordinal);

            var genericEx = new HttpRequestException(
                "An error occurred while sending the request.",
                new IOException("broken pipe"));
            string genericMsg = ViewModelHelpers.TranslateException(genericEx, loc, url);
            Assert.StartsWith($"loc:{LocalizationKeys.NetGeneric}:", genericMsg, StringComparison.Ordinal);
            Assert.Contains("broken pipe", genericMsg, StringComparison.Ordinal);
        }

        [Fact]
        public async Task RealTcp_AdminPut_Passes_Body_ErrorCode_Through_For_Conflict_Drift_And_SessionRevoked()
        {
            int port = GetFreeLoopbackPort();
            string baseUrl = $"http://127.0.0.1:{port}";

            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            store.SaveConfig(new ClientConfig
            {
                ServerBaseUrl = baseUrl,
                DeviceId = "pc-put-err-01",
            });

            using var listener = new HttpListener();
            listener.Prefixes.Add(baseUrl + "/");
            listener.Start();

            int putAttempt = 0;
            using var serverCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task serverLoop = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested && listener.IsListening)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        ctx = await listener.GetContextAsync();
                    }
                    catch
                    {
                        break;
                    }

                    _ = Task.Run(async () =>
                    {
                        string path = ctx.Request.Url?.AbsolutePath ?? "/";
                        if (path == "/api/auth/login")
                        {
                            await WriteJsonAsync(
                                ctx.Response,
                                200,
                                "{\"token\":\"mgr-put-tok\",\"expires_at\":1800000000000,\"actor\":{\"username\":\"boss\",\"display_name\":\"Boss\",\"role_code\":\"manager\"}}");
                            return;
                        }
                        if (ctx.Request.HttpMethod == "PUT" && path == "/api/admin/settings")
                        {
                            int n = Interlocked.Increment(ref putAttempt);
                            if (n == 1)
                            {
                                await WriteJsonAsync(
                                    ctx.Response,
                                    409,
                                    "{\"error_code\":\"revision_conflict\",\"message\":\"role mapping revision changed\"}");
                                return;
                            }
                            if (n == 2)
                            {
                                await WriteJsonAsync(
                                    ctx.Response,
                                    409,
                                    "{\"error_code\":\"role_mapping_drift\",\"message\":\"role mapping file drifted on disk\"}");
                                return;
                            }
                            await WriteJsonAsync(
                                ctx.Response,
                                401,
                                "{\"error_code\":\"session_revoked\",\"message\":\"session lacks valid AD SIDs\"}");
                            return;
                        }

                        await WriteJsonAsync(ctx.Response, 404, "{\"error_code\":\"catalog_item_not_found\",\"message\":\"not found\"}");
                    });
                }
            });

            using var localTransport = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            using var api = new ApiClient(store, "1.0.0-rc.1", localTransport);
            string? invalidatedCode = null;
            api.SessionInvalidated += (_, code) => invalidatedCode = code;

            try
            {
                LoginResponse login = await api.LoginAsync("boss", "secret", serverCts.Token);
                Assert.Equal("mgr-put-tok", login.Token);
                Assert.Equal("mgr-put-tok", api.BearerToken);

                ApiException revEx = await Assert.ThrowsAsync<ApiException>(
                    () => api.PutAdminSettingsAsync(7, serverCts.Token));
                Assert.Equal(HttpStatusCode.Conflict, revEx.StatusCode);
                Assert.Equal("revision_conflict", revEx.ErrorCode);
                Assert.Equal("mgr-put-tok", api.BearerToken);
                Assert.Null(invalidatedCode);

                ApiException driftEx = await Assert.ThrowsAsync<ApiException>(
                    () => api.PutAdminSettingsAsync(7, serverCts.Token));
                Assert.Equal(HttpStatusCode.Conflict, driftEx.StatusCode);
                Assert.Equal("role_mapping_drift", driftEx.ErrorCode);
                Assert.Contains("role_mapping_drift", ServerCodes.ErrorCodes);
                Assert.Equal("Err_role_mapping_drift", LocalizationKeys.ErrorKey(driftEx.ErrorCode));
                Assert.Equal("mgr-put-tok", api.BearerToken);
                Assert.Null(invalidatedCode);

                ApiException revokedEx = await Assert.ThrowsAsync<ApiException>(
                    () => api.PutAdminSettingsAsync(7, serverCts.Token));
                Assert.Equal(HttpStatusCode.Unauthorized, revokedEx.StatusCode);
                Assert.Equal("session_revoked", revokedEx.ErrorCode);
                Assert.Null(api.BearerToken);
                Assert.Equal("session_revoked", invalidatedCode);
            }
            finally
            {
                serverCts.Cancel();
                listener.Stop();
                listener.Close();
                try
                {
                    await serverLoop;
                }
                catch
                {
                    // Ignore listener teardown cancellation.
                }
            }
        }

        private static async Task WriteJsonAsync(HttpListenerResponse resp, int statusCode, string json)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            resp.StatusCode = statusCode;
            resp.ContentType = "application/json; charset=utf-8";
            resp.ContentLength64 = bytes.Length;
            await resp.OutputStream.WriteAsync(bytes, 0, bytes.Length);
            resp.OutputStream.Close();
        }
    }
}
