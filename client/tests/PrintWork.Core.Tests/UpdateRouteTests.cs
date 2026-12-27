using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop;
using PrintWork.Desktop.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    /// <summary>Which server a version check and a package download reach, and how they end when it goes silent.</summary>
    public sealed class UpdateRouteTests : IDisposable
    {
        private const string Deployment = "77dd6a1d-342f-4ae7-a534-b27334063f13";
        private const string Other = "fb96629e-184d-49ab-ac56-52d26d921e54";
        private readonly TempDirScope _tmp = new();
        private readonly List<string> _asked = new();
        private readonly LocalConfigStore _store;

        public UpdateRouteTests()
        {
            _store = new LocalConfigStore(Path.Combine(_tmp.Path, "data"));
            Directory.CreateDirectory(Path.Combine(_tmp.Path, "app"));
            File.WriteAllText(Path.Combine(_tmp.Path, "app", "PrintWork.Desktop.exe"), "x");
        }

        public void Dispose() => _tmp.Dispose();

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_faster_server_of_another_deployment_is_not_asked_while_a_matching_one_answers(bool dataRouteLost)
        {
            using ApiClient api = Api(path => null);
            var updates = new UpdateService(api, _store);
            await api.RefreshRoutesAsync();
            if (dataRouteLost)
            {
                api.MarkDeploymentMismatch(new Uri("https://good.example.test"));
            }

            UpdateEvaluationResult result = await updates.CheckForUpdatesAsync();

            Assert.Equal(UpdateEvaluationStatus.SoftUpdateAvailable, result.Status);
            Assert.False(updates.IsMandatoryLocked);
            Assert.Equal(new[] { "good /api/version" }, _asked);
        }

        [Fact]
        public async Task A_server_of_another_deployment_is_left_as_soon_as_a_matching_one_answers_again()
        {
            bool goodIsDown = true;
            using ApiClient api = Api(path => null, id => id == "good" && goodIsDown);
            await api.RefreshRoutesAsync();
            Assert.Null(api.Routes.State.ActiveDataEndpoint);
            goodIsDown = false;

            Assert.Equal("1.1.0", (await api.GetVersionAsync()).LatestVersion);
        }

        [Theory]
        [InlineData("refused")]
        [InlineData("silent")]
        [InlineData("500")]
        [InlineData("521")] // Cloudflare: the server behind it is down
        [InlineData("530")] // Cloudflare: the tunnel is stopped
        public async Task A_check_leaves_an_active_route_that_no_longer_answers_for_a_live_one_of_the_same_deployment(string down)
        {
            bool goodIsDown = false;
            var asked = new List<string>();
            using var handler = new RouteHandler(request =>
            {
                string id = request.RequestUri!.Host.Split('.')[0], path = request.RequestUri.AbsolutePath;
                lock (asked)
                {
                    asked.Add(id + " " + path);
                }
                if (id == "fast" || (id == "good" && goodIsDown))
                {
                    return down == "silent" ? new TaskCompletionSource<HttpResponseMessage>().Task
                        : int.TryParse(down, out int code) ? Task.FromResult(new HttpResponseMessage((HttpStatusCode)code) { Content = new StringContent("error page") })
                        : throw new HttpRequestException("down");
                }
                return Task.FromResult(StubHttpHandler.JsonResponse(HttpStatusCode.OK, path == "/api/health" ? "{\"deployment_id\":\"" + Deployment + "\"}" : Manifest("good")));
            });
            using var api = new ApiClient(_store, "1.0.0", handler, Catalog()) { VersionTimeLimit = TimeSpan.FromSeconds(9) };
            var updates = new UpdateService(api, _store);
            await api.RefreshRoutesAsync();
            api.Routes.PinDataEndpoint(Route(api, "good"));
            asked.Clear();

            await updates.CheckForUpdatesAsync();
            Assert.Equal(new[] { "good /api/version" }, asked); // a healthy route is not probed again
            goodIsDown = true;

            UpdateEvaluationResult result = await updates.CheckForUpdatesAsync();

            Assert.Equal("SoftUpdateAvailable stale", result.Status + " " + result.Manifest?.Endpoint?.Id);
            Assert.Equal("stale", api.Routes.State.ActiveDataEndpoint?.Id);
        }

        [Theory]
        [InlineData("", true)]
        [InlineData("", false)]
        [InlineData("good", true)]
        [InlineData("good", false)]
        public async Task A_server_confirmed_for_another_deployment_neither_locks_nor_updates_this_one(string selected, bool wasActive)
        {
            bool down = !wasActive;
            _store.SaveConfig(new ClientConfig { SelectedEndpointId = selected });
            using ApiClient api = Api(path => path == "fast /api/version" ? StubHttpHandler.JsonResponse(HttpStatusCode.OK, Manifest("stale")) : null,
                id => id == "stale" || (id == "good" && down)); // "fast" asks for 9.0.0 at least
            var updates = new UpdateService(api, _store);
            int locks = 0;
            updates.MandatoryUpdateRequired += (_, _) => locks++; // closes the workshop screen
            await api.RefreshRoutesAsync();
            Assert.Equal(wasActive ? "good" : null, api.Routes.State.ActiveDataEndpoint?.Id);
            down = true;

            Assert.Equal(UpdateEvaluationStatus.ManifestUnavailable, (await updates.CheckForUpdatesAsync()).Status);
            Assert.False(updates.IsMandatoryLocked);
            Assert.Equal(0, locks);

            // The same under a lock of its own deployment: the gate must not take the package of the other one.
            var backend = new CoreBridgeBackend(api, _store, updates, () => null, () => { }, () => new string[0]);
            updates.MarkUpgradeRequired();
            backend.StartUpdate();
            for (int i = 0; i < 200 && backend.GetUpdateStatus().ErrorKey is null; i++)
            {
                await Task.Delay(25);
            }
            Assert.Equal("required Err_manifest_unavailable", backend.GetUpdateStatus().State + " " + backend.GetUpdateStatus().ErrorKey);
            Assert.DoesNotContain(_asked, a => a.StartsWith("fast "));
        }

        [Fact]
        public async Task A_first_start_finds_the_update_as_soon_as_its_server_is_confirmed()
        {
            _store.SaveUserEndpoints(new[] { new UserEndpointEntry { Id = "new", Label = "new", BaseUrl = "https://new.example.test" } });
            _store.SaveConfig(new ClientConfig { SelectedEndpointId = "new" });
            using var handler = new StubHttpHandler((r, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                r.RequestUri!.AbsolutePath == "/api/health" ? "{\"deployment_id\":\"" + Other + "\"}" : Manifest("stale")));
            using var api = new ApiClient(_store, "1.0.0", handler, new ConfiguredEndpointCatalog(TrustedEndpointCatalog.Parse("{\"catalog_version\":1,\"endpoints\":[]}"), _store));
            var updates = new UpdateService(api, _store);

            Assert.Equal(UpdateEvaluationStatus.ManifestUnavailable, (await updates.CheckForUpdatesAsync()).Status);
            Assert.NotNull(api.ConfirmDeployment(api.Routes.State.Probes.Single()));

            Assert.Equal(UpdateEvaluationStatus.MandatoryUpdateRequired, (await updates.CheckForUpdatesAsync()).Status);
        }

        [Theory]
        [InlineData("")]
        [InlineData("stale")]
        public async Task A_confirmed_route_whose_server_changed_its_deployment_id_still_brings_the_update(string selected)
        {
            _store.SaveConfig(new ClientConfig { SelectedEndpointId = selected });
            using ApiClient api = Api(path => null, id => id != "stale");

            Assert.Equal("stale", (await api.GetVersionAsync()).Endpoint?.Id);
        }

        [Fact]
        public async Task A_chosen_built_in_route_brings_the_update_after_its_server_was_installed_again()
        {
            using ApiClient api = Api(path => null);
            CoreBridgeBackend backend = Backend(api);

            await backend.CheckForUpdateAsync(CancellationToken.None, "stale"); // the page always names the chosen route

            Assert.Equal("required 9.0.0 ", backend.GetUpdateStatus().State + " " + backend.GetUpdateStatus().LatestVersion + " " + backend.GetUpdateStatus().ErrorKey);
        }

        [Fact]
        public async Task A_chosen_route_added_by_hand_brings_no_update_once_its_server_changed_its_id()
        {
            _store.SaveUserEndpoints(new[] { new UserEndpointEntry { Id = "new", Label = "new", BaseUrl = "https://new.example.test" } });
            string id = Deployment;
            using var api = new ApiClient(_store, "1.0.0", new StubHttpHandler((r, _) => StubHttpHandler.JsonResponse(HttpStatusCode.OK,
                r.RequestUri!.AbsolutePath == "/api/health" ? "{\"deployment_id\":\"" + id + "\"}" : Manifest("good"))),
                new ConfiguredEndpointCatalog(TrustedRouteTests.ShippedCatalog(), _store));
            await Assert.ThrowsAsync<HttpRequestException>(() => api.GetVersionAsync(default, Route(api, "new"))); // not confirmed yet
            Assert.NotNull(api.ConfirmDeployment((await api.RefreshRoutesAsync()).Probes.Single()));
            Assert.Equal("1.1.0", (await api.GetVersionAsync(default, Route(api, "new"))).LatestVersion);

            id = Other;

            await Assert.ThrowsAsync<HttpRequestException>(() => api.GetVersionAsync(default, Route(api, "new")));
        }

        [Theory]
        [InlineData(true, "failed", "fast /api/version, good /api/version, good /api/updates/PrintWork.zip")]
        [InlineData(false, "optional_available", "fast /api/version, good /api/version")]
        public async Task A_route_chosen_during_a_check_of_another_one_is_asked_afterwards(bool start, string end, string asked)
        {
            using var inVersion = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using ApiClient api = Api(path =>
            {
                if (path == "fast /api/version")
                {
                    inVersion.Set();
                    release.Wait(5000);
                }
                return null;
            });
            CoreBridgeBackend backend = Backend(api);
            var seen = new List<string>();
            backend.UpdateStatusChanged += s =>
            {
                lock (seen)
                {
                    seen.Add(s.State + " " + s.LatestVersion);
                }
            };
            Task check = Task.Run(() => backend.CheckForUpdateAsync(CancellationToken.None, "fast"));
            Assert.True(inVersion.Wait(5000));

            _ = start ? backend.StartUpdate("good") : await backend.CheckForUpdateAsync(CancellationToken.None, "good");
            release.Set();
            await check;

            await EndsIn(backend, end);
            lock (_asked)
            {
                Assert.Equal(asked, string.Join(", ", _asked));
            }
            lock (seen)
            {
                Assert.DoesNotContain("optional_available 1.2.0", seen); // the answer of the other route
            }
        }

        [Fact]
        public async Task A_later_check_of_another_server_does_not_move_the_download()
        {
            using ApiClient api = Api(path => null);
            var updates = new UpdateService(api, _store) { AppDirectory = Path.Combine(_tmp.Path, "app") };
            ReleaseManifestResponse manifest = await api.GetVersionAsync(default, Route(api, "good"));
            await api.GetVersionAsync(default, Route(api, "fast"));

            await Assert.ThrowsAsync<ApiException>(() => updates.PreparePortableUpdateAsync(manifest)); // 404, there is no package

            Assert.Equal("good /api/updates/PrintWork.zip", _asked.Last());
        }

        [Theory]
        [InlineData("/api/version", false, "manifest_error")]
        [InlineData("/api/version", true, "manifest_error")]
        [InlineData("/api/updates/PrintWork.zip", false, "failed")]
        [InlineData("/api/updates/PrintWork.zip", true, "failed")]
        [InlineData("/api/updates/PrintWork.zip", true, "failed", "502 Bad Gateway")]
        public async Task A_server_that_goes_silent_ends_the_update_with_a_timeout(string silentPath, bool afterSomeBytes, string end, string status = "200 OK")
        {
            using var server = new SilentServer(silentPath, afterSomeBytes, Manifest("good")) { Status = status };
            using var api = new ApiClient(_store, "1.0.0", server, Catalog());
            api.VersionTimeLimit = TimeSpan.FromSeconds(2);
            api.DownloadStallLimit = TimeSpan.FromSeconds(1);
            CoreBridgeBackend backend = Backend(api);

            backend.StartUpdate("good");

            await EndsIn(backend, end);
            Assert.Equal("Update_Timeout", backend.GetUpdateStatus().ErrorKey);
            Assert.Equal(end == "failed", backend.GetUpdateStatus().CanRetry);
        }

        [Fact]
        public async Task A_slow_download_that_keeps_moving_is_not_cut_off()
        {
            using var server = new SilentServer("/none", false, Manifest("good"), TimeSpan.FromMilliseconds(600));
            using var api = new ApiClient(_store, "1.0.0", server, Catalog());
            api.DownloadStallLimit = TimeSpan.FromSeconds(5);
            string package = Path.Combine(_tmp.Path, "package.zip");

            ReleaseManifestResponse manifest = await api.GetVersionAsync(default, Route(api, "good"));
            await api.DownloadUpdateToFileAsync(manifest.DownloadUrl, package, endpoint: manifest.Endpoint);

            Assert.Equal(10, new FileInfo(package).Length); // one byte each 600 ms: the last one after 5.4 s, over the limit; a busy PC may add 4 s to a pause
        }

        [Fact]
        public async Task The_lock_with_a_manifest_that_cannot_be_read_names_the_error_and_offers_a_retry()
        {
            using ApiClient api = Api(path => path.EndsWith("/api/version") ? new HttpResponseMessage(HttpStatusCode.BadGateway) : null);
            var updates = new UpdateService(api, _store);
            var backend = new CoreBridgeBackend(api, _store, updates, () => null, () => { }, () => new string[0]);
            await backend.CheckForUpdateAsync(CancellationToken.None);
            Assert.Equal("manifest_error", backend.GetUpdateStatus().State);

            updates.MarkUpgradeRequired();
            Assert.Equal("required", backend.GetUpdateStatus().State);
            Assert.Null(backend.GetUpdateStatus().ErrorKey); // the one of the earlier check

            backend.StartUpdate();
            for (int i = 0; i < 200 && backend.GetUpdateStatus().ErrorKey is null; i++)
            {
                await Task.Delay(25);
            }
            UpdateStatusView status = backend.GetUpdateStatus();
            Assert.Equal("required Err_manifest_unavailable True", status.State + " " + status.ErrorKey + " " + status.CanRetry);
        }

        [Fact]
        public async Task A_lock_that_the_answering_server_has_no_newer_version_for_says_why_nothing_starts()
        {
            bool goodIsDown = true;
            using ApiClient api = Api(path => path == "good /api/version"
                ? StubHttpHandler.JsonResponse(HttpStatusCode.OK, Manifest("good").Replace("1.1.0", "1.0.0")) : null, id => id == "fast" || (id == "good" && goodIsDown));
            CoreBridgeBackend backend = Backend(api);
            await backend.CheckForUpdateAsync(CancellationToken.None);
            Assert.Equal("required 9.0.0 ", backend.GetUpdateStatus().State + " " + backend.GetUpdateStatus().LatestVersion + " " + backend.GetUpdateStatus().ErrorKey);
            goodIsDown = false;

            backend.StartUpdate();
            for (int i = 0; i < 200 && backend.GetUpdateStatus().LatestVersion != "1.0.0"; i++)
            {
                await Task.Delay(25);
            }

            UpdateStatusView status = backend.GetUpdateStatus();
            Assert.Equal("required Update_DowngradeBlocked True", status.State + " " + status.ErrorKey + " " + status.CanRetry);
        }

        [Theory]
        [InlineData(true)] // while the server answers
        [InlineData(false)] // before it is asked
        public async Task A_click_overtaken_by_the_lock_leaves_the_gate_waiting_and_nothing_running(bool asked)
        {
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            void Hold()
            {
                held.Set();
                release.Wait(5000);
            }
            using ApiClient api = Api(path =>
            {
                if (asked && path == "good /api/version")
                {
                    Hold();
                }
                return null;
            });
            var updates = new UpdateService(api, _store);
            var backend = new CoreBridgeBackend(api, _store, updates, () => null, () => { }, () => new string[0]);
            var seen = new ConcurrentQueue<string>();
            backend.UpdateStatusChanged += s =>
            {
                seen.Enqueue(s.State);
                if (!asked && !held.IsSet)
                {
                    Hold();
                }
            };
            Task check = Task.Run(() => backend.CheckForUpdateAsync(CancellationToken.None));
            Assert.True(held.Wait(5000));

            updates.MarkUpgradeRequired();
            await Task.Run(() => backend.StartUpdate()); // on a thread of the pool, as the host does
            release.Set();
            await check;

            Assert.Equal("required", backend.GetUpdateStatus().State);
            Assert.True(backend.GetUpdateStatus().CanRetry);
            Assert.DoesNotContain("preparing", seen);
            Assert.DoesNotContain(_asked, a => a.Contains("/api/updates/"));
        }

        [Theory]
        [InlineData(true, false, "preparing", false)] // the download goes on without the window
        [InlineData(true, false, "handing_off", false)]
        [InlineData(true, false, "failed", true)]
        [InlineData(true, false, "optional_available", true)]
        [InlineData(true, true, "failed", false)] // a session, the gate or an installer took over
        [InlineData(false, false, "failed", false)] // the window is still there
        public void The_process_ends_with_the_sign_in_window_or_with_the_update_that_outlived_it(bool closed, bool stillNeeded, string state, bool ends) =>
            Assert.Equal(ends, App.EndsAfterLoginClosed(closed, stillNeeded, state));

        private static async Task EndsIn(CoreBridgeBackend backend, string state)
        {
            for (int i = 0; i < 400 && backend.GetUpdateStatus().State != state; i++)
            {
                await Task.Delay(25);
            }
            Assert.Equal(state, backend.GetUpdateStatus().State);
        }

        private CoreBridgeBackend Backend(ApiClient api) => new(api, _store,
            new UpdateService(api, _store) { AppDirectory = Path.Combine(_tmp.Path, "app") }, () => null, () => { }, () => new string[0]);

        private static TrustedEndpoint Route(ApiClient api, string id) => api.Routes.Endpoints.First(e => e.Id == id);

        private ConfiguredEndpointCatalog Catalog()
        {
            string Entry(string id) => "{\"id\":\"" + id + "\",\"label\":\"" + id + "\",\"origin\":\"https://" + id + ".example.test\",\"expected_dns_name\":\"" +
                id + ".example.test\",\"expected_deployment_id\":\"" + (id == "fast" ? Other : Deployment) + "\",\"pins\":[]}";
            return new ConfiguredEndpointCatalog(TrustedEndpointCatalog.Parse(
                "{\"catalog_version\":1,\"endpoints\":[" + Entry("good") + "," + Entry("stale") + "," + Entry("fast") + "]}"), _store);
        }

        private static string Manifest(string id) => "{\"latest_version\":\"" + (id == "stale" ? "9.0.0" : id == "fast" ? "1.2.0" : "1.1.0") +
            "\",\"min_supported_version\":\"" + (id == "stale" ? "9.0.0" : "0.9.0") +
            "\",\"filename\":\"PrintWork.zip\",\"download_url\":\"/api/updates/PrintWork.zip\",\"sha256\":\"00\",\"signature\":\"AA==\"}";

        /// <summary>"stale" was confirmed as the deployment of "good", answers as another one now and is the first to answer. "fast" belongs to a third.</summary>
        private ApiClient Api(Func<string, HttpResponseMessage?> answer, Func<string, bool>? isDown = null) => new(_store, "1.0.0", new StubHttpHandler((r, _) =>
        {
            string id = r.RequestUri!.Host.Split('.')[0];
            string path = r.RequestUri.AbsolutePath;
            if (id is not ("good" or "stale" or "fast") || isDown?.Invoke(id) == true)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (path == "/api/health")
            {
                Thread.Sleep(id == "stale" ? 0 : 150);
                return StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"deployment_id\":\"" + (id == "good" ? Deployment : Other) + "\"}");
            }
            lock (_asked)
            {
                _asked.Add(id + " " + path);
            }
            return answer(id + " " + path) ?? (path == "/api/version" ? StubHttpHandler.JsonResponse(HttpStatusCode.OK, Manifest(id))
                : StubHttpHandler.JsonResponse(HttpStatusCode.NotFound, "{}"));
        }), Catalog());

        internal sealed class RouteHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _answer;

            public RouteHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> answer) => _answer = answer;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => _answer(request);
        }

        /// <summary>The real network stack of net48 against a loopback server that keeps the connection open and says nothing more.</summary>
        private sealed class SilentServer : DelegatingHandler
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly string _silentPath;
            private readonly bool _afterSomeBytes;
            private readonly string _manifest;
            private readonly TimeSpan _pause;
            private readonly List<TcpClient> _open = new();

            /// <summary>Of the silent path.</summary>
            public string Status { get; set; } = "200 OK";

            public SilentServer(string silentPath, bool afterSomeBytes, string manifest, TimeSpan pause = default) : base(new HttpClientHandler { UseProxy = false })
            {
                (_silentPath, _afterSomeBytes, _manifest, _pause) = (silentPath, afterSomeBytes, manifest, pause);
                _listener.Start();
                _ = Task.Run(async () =>
                {
                    while (true)
                    {
                        TcpClient client = await _listener.AcceptTcpClientAsync();
                        lock (_open)
                        {
                            _open.Add(client);
                        }
                        _ = Task.Run(() => AnswerAsync(client.GetStream()));
                    }
                });
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                request.RequestUri = new Uri("http://127.0.0.1:" + ((IPEndPoint)_listener.LocalEndpoint).Port + request.RequestUri!.AbsolutePath);
                return base.SendAsync(request, ct);
            }

            private async Task AnswerAsync(NetworkStream stream)
            {
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
                string path = (await reader.ReadLineAsync()).Split(' ')[1];
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync()))
                {
                }
                string body = path == "/api/health" ? "{\"deployment_id\":\"" + Deployment + "\"}" : path == "/api/version" ? _manifest : "0123456789";
                if (path == _silentPath && !_afterSomeBytes)
                {
                    return;
                }
                await WriteAsync("HTTP/1.1 " + (path == _silentPath ? Status : "200 OK") + "\r\nContent-Type: application/json\r\nConnection: close\r\nContent-Length: " + body.Length + "\r\n\r\n");
                if (path == _silentPath)
                {
                    await WriteAsync(body.Substring(0, 3));
                    return;
                }
                foreach (string part in _pause == default || !path.StartsWith("/api/updates/") ? new[] { body } : body.Select(c => c.ToString()).ToArray())
                {
                    await WriteAsync(part);
                    await Task.Delay(_pause);
                }

                Task WriteAsync(string text) => stream.WriteAsync(Encoding.ASCII.GetBytes(text), 0, text.Length);
            }

            protected override void Dispose(bool disposing)
            {
                _listener.Stop();
                lock (_open)
                {
                    _open.ForEach(c => c.Close());
                }
                base.Dispose(disposing);
            }
        }
    }
}
