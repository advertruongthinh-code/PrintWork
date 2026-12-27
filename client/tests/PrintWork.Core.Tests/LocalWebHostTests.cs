using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using PrintWork.Core.Services;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class LocalWebHostTests : IDisposable
    {
        private readonly LocalWebHost _host;
        private readonly List<string> _apiCalls = new();
        private byte[] _lastBody = Array.Empty<byte>();

        public LocalWebHostTests()
        {
            var files = new Dictionary<string, byte[]>
            {
                ["login.html"] = Encoding.UTF8.GetBytes("<!DOCTYPE html><html><head><title>t</title></head><body></body></html>"),
                ["app.html"] = Encoding.UTF8.GetBytes("<html><head></head></html>"),
                ["css/printwork-shared-ui.css"] = Encoding.UTF8.GetBytes("body{}"),
                ["notes.txt"] = Encoding.UTF8.GetBytes("not allowlisted"),
            };
            _host = new LocalWebHost((r, _) =>
            {
                lock (_apiCalls)
                {
                    _apiCalls.Add(r.Method + " " + r.Path);
                    _lastBody = r.Body;
                }
                return Task.FromResult(LocalResponse.Json(200, new Dictionary<string, string> { ["ok"] = "1" }));
            }, files, "export const I18N = {};\n");
            _host.Start();
        }

        public void Dispose() => _host.Dispose();

        private string HostHeader => "127.0.0.1:" + _host.Port.ToString(CultureInfo.InvariantCulture);

        [Fact]
        public async Task Boot_code_sets_strict_cookie_redirects_and_works_once()
        {
            string window = _host.RegisterWindow();
            string path = new Uri(_host.CreateBootUrl(window)).PathAndQuery;

            RawResponse first = await SendAsync("GET " + path, "Host: " + HostHeader, "Sec-Fetch-Site: none");
            Assert.Equal(302, first.Status);
            Assert.Equal("/ui/" + window + "/", first.Header("Location"));
            Assert.Matches("^pw_local_session=[0-9a-f]{64}; HttpOnly; SameSite=Strict; Path=/$", first.Header("Set-Cookie"));
            Assert.Equal("no-referrer", first.Header("Referrer-Policy"));
            Assert.Equal("no-store", first.Header("Cache-Control"));

            RawResponse replay = await SendAsync("GET " + path, "Host: " + HostHeader);
            Assert.Equal(403, replay.Status);
        }

        [Theory]
        [InlineData("localhost")]
        [InlineData("127.0.0.1:1")]
        [InlineData("evil.example")]
        public async Task Wrong_host_is_rejected_on_every_path(string host)
        {
            RawResponse r = await SendAsync("GET /css/printwork-shared-ui.css", "Host: " + host);
            Assert.Equal(403, r.Status);
        }

        [Fact]
        public async Task Missing_or_repeated_host_is_rejected()
        {
            Assert.Equal(403, (await SendAsync("GET /css/printwork-shared-ui.css")).Status);
            Assert.Equal(403, (await SendAsync("GET /css/printwork-shared-ui.css", "Host: " + HostHeader, "Host: " + HostHeader)).Status);
        }

        [Fact]
        public async Task Page_needs_cookie_and_carries_csrf_window_document_metas_and_headers()
        {
            Session s = await BootAsync();
            Assert.Equal(401, (await SendAsync("GET /ui/" + s.Window + "/", "Host: " + HostHeader)).Status);

            RawResponse page = await SendAsync("GET /ui/" + s.Window + "/", "Host: " + HostHeader, s.CookieHeader);
            Assert.Equal(200, page.Status);
            Assert.Contains("<meta name=\"pw-window\" content=\"" + s.Window + "\">", page.Body);
            Assert.Matches("<meta name=\"pw-csrf\" content=\"[0-9a-f]{64}\">", page.Body);
            Assert.Matches("<meta name=\"pw-document\" content=\"[0-9a-f]{32}\">", page.Body);
            // The words for a page whose scripts are lost.
            string words = WebUtility.HtmlDecode(page.Body);
            Assert.Contains("<meta name=\"pw-load-failed\" content=\"" + DesktopLocalizationProvider.Instance.Get("Shell_ViewLoadFailed") + "\">", words);
            Assert.Contains("<meta name=\"pw-reload\" content=\"" + DesktopLocalizationProvider.Instance.Get("Office_Reload") + "\">", words);
            Assert.Contains("<html data-theme=\"light\">", page.Body);
            _host.DarkTheme = () => true;
            Assert.Contains("<html data-theme=\"dark\">", (await SendAsync("GET /ui/" + s.Window + "/", "Host: " + HostHeader, s.CookieHeader)).Body);
            string csp = page.Header("Content-Security-Policy");
            Assert.Contains("default-src 'self'", csp);
            Assert.Contains("frame-ancestors 'none'", csp);
            Assert.Contains("base-uri 'none'", csp);
            Assert.Contains("form-action 'none'", csp);
            Assert.Contains("object-src 'none'", csp);
            Assert.Equal("nosniff", page.Header("X-Content-Type-Options"));
            Assert.Equal("same-origin", page.Header("Cross-Origin-Opener-Policy"));
        }

        [Fact]
        public async Task Html_files_are_not_static_and_only_allowlisted_types_are_served()
        {
            Assert.Equal(404, (await SendAsync("GET /app.html", "Host: " + HostHeader)).Status);
            Assert.Equal(404, (await SendAsync("GET /login.html", "Host: " + HostHeader)).Status);
            Assert.Equal(404, (await SendAsync("GET /notes.txt", "Host: " + HostHeader)).Status);
            RawResponse css = await SendAsync("GET /css/printwork-shared-ui.css", "Host: " + HostHeader);
            Assert.Equal(200, css.Status);
            Assert.StartsWith("text/css", css.Header("Content-Type"));
            RawResponse i18n = await SendAsync("GET /local/i18n.js", "Host: " + HostHeader);
            Assert.StartsWith("application/javascript", i18n.Header("Content-Type"));
        }

        [Fact]
        public async Task Rest_get_needs_cookie_token_and_live_document()
        {
            Session s = await LoadPageAsync();
            Assert.Equal(200, (await SendAsync("GET /local/api/routes", s.ApiHeaders())).Status);
            Assert.Equal(401, (await SendAsync("GET /local/api/routes", s.ApiHeaders(cookie: false))).Status);
            Assert.Equal(403, (await SendAsync("GET /local/api/routes", s.ApiHeaders(token: null))).Status);
            Assert.Equal(403, (await SendAsync("GET /local/api/routes", s.ApiHeaders(token: new string('0', 64)))).Status);
            RawResponse stale = await SendAsync("GET /local/api/routes", s.ApiHeaders(document: new string('a', 32)));
            Assert.Equal(409, stale.Status);
            Assert.Contains("\"error_code\":\"stale_window\"", stale.Body);
            Assert.Contains("\"message\":\"Err_stale_window\"", stale.Body);
            Assert.Single(_apiCalls);
        }

        [Fact]
        public async Task Writes_need_exact_origin_and_reject_foreign_proof()
        {
            Session s = await LoadPageAsync();
            string origin = "Origin: " + _host.Origin;
            Assert.Equal(200, (await SendAsync("POST /local/api/auth/logout", s.ApiHeaders(extra: origin))).Status);
            Assert.Equal(403, (await SendAsync("POST /local/api/auth/logout", s.ApiHeaders())).Status);
            Assert.Equal(403, (await SendAsync("POST /local/api/auth/logout", s.ApiHeaders(extra: "Origin: null"))).Status);
            Assert.Equal(403, (await SendAsync("POST /local/api/auth/logout", s.ApiHeaders(extra: "Origin: http://127.0.0.1:1"))).Status);
            Assert.Equal(403, (await SendAsync("POST /local/api/auth/logout",
                s.ApiHeaders(extra: origin + "\r\nReferer: http://127.0.0.1:1/ui/x/"))).Status);
            Assert.Equal(403, (await SendAsync("POST /local/api/auth/logout",
                s.ApiHeaders(extra: origin + "\r\nSec-Fetch-Site: cross-site"))).Status);
            Assert.Equal(403, (await SendAsync("POST /local/api/auth/logout",
                s.ApiHeaders(extra: origin + "\r\nOrigin: " + _host.Origin))).Status);
            Assert.Single(_apiCalls);
        }

        [Fact]
        public async Task Framing_features_outside_the_minimal_parser_are_refused()
        {
            Session s = await LoadPageAsync();
            Assert.Equal(501, (await SendAsync("POST /local/api/auth/logout",
                s.ApiHeaders(extra: "Origin: " + _host.Origin + "\r\nTransfer-Encoding: chunked"))).Status);
            Assert.Equal(501, (await SendAsync("GET /local/api/routes", s.ApiHeaders(extra: "Upgrade: websocket"))).Status);
            Assert.Equal(405, (await SendAsync("OPTIONS /local/api/routes", s.ApiHeaders())).Status);
            Assert.Equal(431, (await SendAsync("GET /css/printwork-shared-ui.css",
                "Host: " + HostHeader, "X-Big: " + new string('x', LocalWebHost.MaxHeaderBytes))).Status);
            Assert.Empty(_apiCalls);
        }

        [Fact]
        public async Task Reload_issues_a_new_document_and_the_old_one_goes_stale()
        {
            Session s = await LoadPageAsync();
            RawResponse again = await SendAsync("GET /ui/" + s.Window + "/", "Host: " + HostHeader, s.CookieHeader, "Sec-Fetch-Site: same-origin");
            string newDocument = Meta(again.Body, "pw-document");
            Assert.NotEqual(s.Document, newDocument);
            Assert.Equal(409, (await SendAsync("GET /local/api/routes", s.ApiHeaders())).Status);
            Assert.Equal(200, (await SendAsync("GET /local/api/routes", s.ApiHeaders(document: newDocument))).Status);
            _host.InvalidateAllDocuments();
            Assert.Equal(409, (await SendAsync("GET /local/api/routes", s.ApiHeaders(document: newDocument))).Status);
        }

        [Fact]
        public async Task Lifecycle_stream_needs_same_origin_proof_and_sends_window_state()
        {
            Session s = await LoadPageAsync();
            string query = "GET " + LocalWebHost.LifecycleStreamPath + "?window=" + s.Window + "&document=" + s.Document;
            Assert.Equal(403, (await SendAsync(query, "Host: " + HostHeader, s.CookieHeader)).Status);
            Assert.Equal(401, (await SendAsync(query, "Host: " + HostHeader, "Sec-Fetch-Site: same-origin")).Status);

            using var client = new TcpClient("127.0.0.1", _host.Port);
            NetworkStream stream = client.GetStream();
            byte[] req = Encoding.ASCII.GetBytes(query + " HTTP/1.1\r\nHost: " + HostHeader + "\r\n" + s.CookieHeader +
                "\r\nSec-Fetch-Site: same-origin\r\n\r\n");
            await stream.WriteAsync(req, 0, req.Length);
            string text = await ReadUntilAsync(stream, "\"state\":\"open\"");
            Assert.StartsWith("HTTP/1.1 200", text);
            Assert.Contains("Content-Type: text/event-stream", text);
            Assert.Contains("event: local.window", text);

            // A reload replaces the document: the old stream is closed by the host.
            await SendAsync("GET /ui/" + s.Window + "/", "Host: " + HostHeader, s.CookieHeader);
            Assert.True(await ReadsToEndAsync(stream));
        }

        [Fact]
        public async Task Files_held_over_the_main_window_are_told_to_the_page_until_they_leave_or_are_dropped()
        {
            using var tmp = new TempDirScope();
            using var windows = new HostWindowManager(_host, new LocalConfigStore(tmp.Path), devTools: false);
            using var form = new NativeBridgeControllerTests.DropForm(); // never shown
            windows.SwitchPage(true);
            windows.AcceptDrops(form);
            Session s = await LoadPageAsync();
            using var client = new TcpClient("127.0.0.1", _host.Port);
            NetworkStream stream = client.GetStream();
            byte[] req = Encoding.ASCII.GetBytes("GET " + LocalWebHost.LifecycleStreamPath + "?window=" + s.Window + "&document=" + s.Document +
                " HTTP/1.1\r\nHost: " + HostHeader + "\r\n" + s.CookieHeader + "\r\nSec-Fetch-Site: same-origin\r\n\r\n");
            await stream.WriteAsync(req, 0, req.Length);
            await ReadUntilAsync(stream, "\"state\":\"open\"");

            string[] files = { @"Z:\b.pdf" };
            form.Hold(files);
            Assert.Contains("event: local.tray_drag", await ReadUntilAsync(stream, "\"over\":true"));
            form.EndHold();
            await ReadUntilAsync(stream, "\"over\":false");
            form.Drop(files);
            Assert.Contains("\"over\":true", await ReadUntilAsync(stream, "\"over\":false"));
        }

        [Fact]
        public async Task Connections_beyond_the_cap_are_closed_at_once()
        {
            var idle = new List<TcpClient>();
            try
            {
                for (int i = 0; i < LocalWebHost.MaxConnections; i++)
                {
                    idle.Add(new TcpClient("127.0.0.1", _host.Port));
                }
                await Task.Delay(300);
                using var extra = new TcpClient("127.0.0.1", _host.Port);
                Assert.True(await ReadsToEndAsync(extra.GetStream()));
            }
            finally
            {
                idle.ForEach(c => c.Close());
            }
            await Task.Delay(300);
            Assert.Equal(200, (await SendAsync("GET /css/printwork-shared-ui.css", "Host: " + HostHeader)).Status);
        }

        [Fact]
        public async Task Rejected_headers_are_answered_before_the_body_arrives()
        {
            Session s = await LoadPageAsync();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            RawResponse wrongHost = await SendRawAsync("POST /local/api/auth/logout HTTP/1.1\r\nHost: localhost\r\n" +
                "Content-Length: 1000\r\n\r\n");
            Assert.Equal(403, wrongHost.Status);
            RawResponse noCookie = await SendRawAsync("POST /local/api/auth/logout HTTP/1.1\r\n" +
                string.Join("\r\n", s.ApiHeaders(cookie: false, extra: "Origin: " + _host.Origin)) + "\r\nContent-Length: 1000\r\n\r\n");
            Assert.Equal(401, noCookie.Status);
            Assert.True(timer.Elapsed < LocalWebHost.RequestReadTimeout);
            Assert.Empty(_apiCalls);
        }

        [Fact]
        public async Task A_body_that_arrives_after_the_session_changed_never_reaches_the_bridge()
        {
            Session s = await LoadPageAsync();
            using var client = new TcpClient("127.0.0.1", _host.Port);
            NetworkStream stream = client.GetStream();
            byte[] head = Encoding.ASCII.GetBytes("POST /local/api/orders/7/cancel HTTP/1.1\r\n" +
                string.Join("\r\n", s.ApiHeaders(extra: "Origin: " + _host.Origin)) + "\r\nContent-Length: 7\r\n\r\n");
            await stream.WriteAsync(head, 0, head.Length);
            await Task.Delay(300); // the headers are accepted, the host waits for the body
            _host.InvalidateAllDocuments(); // account A signs out, B signs in
            await stream.WriteAsync(Encoding.ASCII.GetBytes("{\"a\":1}"), 0, 7);

            string reply = await ReadUntilAsync(stream, "stale_window");
            Assert.StartsWith("HTTP/1.1 409", reply);
            Assert.Contains("stale_window", reply);
            Assert.Empty(_apiCalls);
        }

        [Fact]
        public async Task Bodies_over_the_route_limit_are_refused_unread_and_small_json_reaches_the_bridge()
        {
            Session s = await LoadPageAsync();
            string headers = string.Join("\r\n", s.ApiHeaders(extra: "Origin: " + _host.Origin));
            RawResponse big = await SendRawAsync("POST /local/api/auth/logout HTTP/1.1\r\n" + headers +
                "\r\nContent-Length: " + (LocalWebHost.MaxJsonBodyBytes + 1).ToString(CultureInfo.InvariantCulture) + "\r\n\r\n");
            Assert.Equal(413, big.Status);
            Assert.Equal(413, (await SendRawAsync("GET /css/printwork-shared-ui.css HTTP/1.1\r\nHost: " + HostHeader +
                "\r\nContent-Length: 5\r\n\r\n")).Status);
            Assert.Empty(_apiCalls);

            RawResponse ok = await SendRawAsync("POST /local/api/auth/logout HTTP/1.1\r\n" + headers +
                "\r\nContent-Length: 7\r\n\r\n{\"a\":1}");
            Assert.Equal(200, ok.Status);
            Assert.Equal("{\"a\":1}", Encoding.UTF8.GetString(_lastBody));
        }

        [Fact]
        public async Task Image_get_needs_same_origin_proof_and_a_live_document_instead_of_the_token()
        {
            Session s = await LoadPageAsync();
            foreach (string path in new[] { "/local/api/orders/12/thumbnail", "/local/api/dropzone/files/thumbnail" })
            {
                string image = "GET " + path + "?v=k&window=" + s.Window + "&document=";
                Assert.Equal(200, (await SendAsync(image + s.Document, "Host: " + HostHeader, s.CookieHeader, "Sec-Fetch-Site: same-origin")).Status);
                Assert.Equal(200, (await SendAsync(image + s.Document, "Host: " + HostHeader, s.CookieHeader, "Referer: " + _host.Origin + "/ui/x/")).Status);
                Assert.Equal(403, (await SendAsync(image + s.Document, "Host: " + HostHeader, s.CookieHeader)).Status);
                Assert.Equal(403, (await SendAsync(image + s.Document, "Host: " + HostHeader, s.CookieHeader, "Sec-Fetch-Site: cross-site")).Status);
                Assert.Equal(401, (await SendAsync(image + s.Document, "Host: " + HostHeader, "Sec-Fetch-Site: same-origin")).Status);
                Assert.Equal(409, (await SendAsync(image + new string('a', 32), "Host: " + HostHeader, s.CookieHeader, "Sec-Fetch-Site: same-origin")).Status);
            }
            // Only images drop the token: the order itself does not.
            Assert.Equal(403, (await SendAsync("GET /local/api/orders/12?window=" + s.Window + "&document=" + s.Document,
                "Host: " + HostHeader, s.CookieHeader, "Sec-Fetch-Site: same-origin")).Status);
        }

        [Fact]
        public async Task Patch_and_delete_carry_the_same_write_checks()
        {
            Session s = await LoadPageAsync();
            string origin = "Origin: " + _host.Origin;
            foreach (string method in new[] { "PATCH", "DELETE" })
            {
                string line = method + " /local/api/orders/12";
                Assert.Equal(200, (await SendAsync(line, s.ApiHeaders(extra: origin))).Status);
                Assert.Equal(403, (await SendAsync(line, s.ApiHeaders())).Status);
                Assert.Equal(403, (await SendAsync(line, s.ApiHeaders(token: null, extra: origin))).Status);
                Assert.Equal(409, (await SendAsync(line, s.ApiHeaders(document: new string('a', 32), extra: origin))).Status);
            }
        }

        [Theory]
        [InlineData("POST", "/local/api/exports/xlsx", 256 * 1024)]
        [InlineData("POST", "/local/api/dropzone/files", 128 * 1024)]
        [InlineData("POST", "/local/api/orders/batch-draft", 128 * 1024)]
        [InlineData("POST", "/local/api/orders/batch/duplicate", 128 * 1024)]
        [InlineData("POST", "/local/api/orders/batch/complete", 64 * 1024)]
        [InlineData("GET", "/local/api/exports/xlsx", 0)]
        [InlineData("POST", "/local/api/reports/monthly/live/export", 256 * 1024)]
        [InlineData("PUT", "/local/api/admin/role-mapping", 1024 * 1024)]
        [InlineData("PUT", "/local/api/catalogs/printers/1/materials", 64 * 1024)]
        [InlineData("POST", "/local/api/reports/monthly/2026-12/finalize", 1024)]
        [InlineData("POST", "/local/api/reports/monthly/3/xlsx", 1024)]
        [InlineData("PUT", "/local/api/export-templates/0b6f0c4e-7d5a-4f0e-9a39-6f1f4c1f0a01", 64 * 1024)]
        [InlineData("POST", "/local/api/admin/sessions/3/revoke", 1024)]
        [InlineData("POST", "/local/api/admin/sessions/revoke-all", 1024)]
        [InlineData("POST", "/local/api/admin/sessions/batch-revoke", 64 * 1024)]
        [InlineData("POST", "/local/api/workshop/outbox/3/dismiss", 1024)]
        [InlineData("DELETE", "/local/api/catalogs/printers/1", 1024)]
        [InlineData("POST", "/local/api/archives/mock", 1024)]
        public void Each_route_has_its_own_body_limit(string method, string path, int limit) =>
            Assert.Equal(limit, LocalWebHost.BodyLimitFor(method, path));

        [Theory]
        [InlineData("cross-site")]
        [InlineData("same-site")]
        public async Task Statics_and_i18n_refuse_other_sites_and_carry_corp(string site)
        {
            foreach (string path in new[] { "/css/printwork-shared-ui.css", "/local/i18n.js" })
            {
                RawResponse ok = await SendAsync("GET " + path, "Host: " + HostHeader, "Sec-Fetch-Site: same-origin");
                Assert.Equal(200, ok.Status);
                Assert.Equal("same-origin", ok.Header("Cross-Origin-Resource-Policy"));
                Assert.Equal(403, (await SendAsync("GET " + path, "Host: " + HostHeader, "Sec-Fetch-Site: " + site)).Status);
            }
        }

        [Fact]
        public async Task Listener_and_accepted_sockets_are_not_inherited_by_child_processes()
        {
            Assert.True(GetHandleInformation(_host.ListenerSocket.Handle, out uint listenerFlags));
            Assert.Equal(0u, listenerFlags & 1);
            using var client = new TcpClient("127.0.0.1", _host.Port);
            for (int i = 0; i < 100 && _host.AcceptedClients.Count == 0; i++)
            {
                await Task.Delay(20);
            }
            TcpClient accepted = Assert.Single(_host.AcceptedClients);
            Assert.True(GetHandleInformation(accepted.Client.Handle, out uint acceptedFlags));
            Assert.Equal(0u, acceptedFlags & 1);
        }

        [Fact]
        public async Task Broadcasts_while_streams_open_never_get_ahead_of_the_response_head()
        {
            Session s = await LoadPageAsync();
            byte[] req = Encoding.ASCII.GetBytes("GET " + LocalWebHost.LifecycleStreamPath + "?window=" + s.Window + "&document=" + s.Document +
                " HTTP/1.1\r\nHost: " + HostHeader + "\r\n" + s.CookieHeader + "\r\nSec-Fetch-Site: same-origin\r\n\r\n");
            using var stop = new System.Threading.CancellationTokenSource();
            Task broadcaster = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    _host.Broadcast("local.refresh", new Dictionary<string, string> { ["scope"] = "orders" });
                }
            });
            try
            {
                for (int i = 0; i < 40; i++)
                {
                    using var client = new TcpClient("127.0.0.1", _host.Port);
                    NetworkStream stream = client.GetStream();
                    await stream.WriteAsync(req, 0, req.Length);
                    string text = await ReadUntilAsync(stream, "event: local.refresh");
                    Assert.StartsWith("HTTP/1.1 200", text);
                    Assert.True(text.IndexOf("\"state\":\"open\"", StringComparison.Ordinal) is int open and > 0 &&
                        open < text.IndexOf("event: local.refresh", StringComparison.Ordinal));
                }
            }
            finally
            {
                stop.Cancel();
                await broadcaster;
            }
        }

        [Fact]
        public async Task A_page_counts_as_open_while_its_stream_is_connected()
        {
            Session s = await LoadPageAsync();
            Assert.False(_host.HasOpenPage);
            using var client = new TcpClient("127.0.0.1", _host.Port);
            NetworkStream stream = client.GetStream();
            byte[] req = Encoding.ASCII.GetBytes("GET " + LocalWebHost.LifecycleStreamPath + "?window=" + s.Window + "&document=" + s.Document +
                " HTTP/1.1\r\nHost: " + HostHeader + "\r\n" + s.CookieHeader + "\r\nSec-Fetch-Site: same-origin\r\n\r\n");
            await stream.WriteAsync(req, 0, req.Length);
            for (int i = 0; i < 100 && !_host.HasOpenPage; i++)
            {
                await Task.Delay(20);
            }
            Assert.True(_host.HasOpenPage);
            _host.InvalidateAllDocuments();
            Assert.False(_host.HasOpenPage);
        }

        [Fact]
        public async Task Dispose_closes_the_listener_and_open_connections()
        {
            using var idle = new TcpClient("127.0.0.1", _host.Port);
            await Task.Delay(200);
            _host.Dispose();
            Assert.True(await ReadsToEndAsync(idle.GetStream()));
            Assert.ThrowsAny<SocketException>(() => new TcpClient("127.0.0.1", _host.Port).Dispose());
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetHandleInformation(IntPtr handle, out uint flags);

        [Fact]
        public void I18n_module_is_ascii_and_holds_the_resx_strings()
        {
            string js = LocalizationJsBuilder.Build();
            Assert.StartsWith("export const I18N = {", js);
            Assert.Contains("\"Tray_Exit\":", js);
            Assert.True(js.All(c => c < 128));
        }

        private async Task<Session> BootAsync()
        {
            string window = _host.RegisterWindow();
            RawResponse boot = await SendAsync("GET " + new Uri(_host.CreateBootUrl(window)).PathAndQuery, "Host: " + HostHeader);
            string cookie = boot.Header("Set-Cookie").Split(';')[0];
            return new Session(this, window, cookie, string.Empty, string.Empty);
        }

        private async Task<Session> LoadPageAsync()
        {
            Session s = await BootAsync();
            RawResponse page = await SendAsync("GET /ui/" + s.Window + "/", "Host: " + HostHeader, s.CookieHeader);
            return new Session(this, s.Window, s.Cookie, Meta(page.Body, "pw-csrf"), Meta(page.Body, "pw-document"));
        }

        private static string Meta(string html, string name) =>
            Regex.Match(html, "<meta name=\"" + name + "\" content=\"([0-9a-f]+)\">").Groups[1].Value;

        private Task<RawResponse> SendAsync(string requestLine, params string[] headers)
        {
            var sb = new StringBuilder(requestLine + " HTTP/1.1\r\n");
            foreach (string h in headers.Where(h => h.Length != 0))
            {
                sb.Append(h).Append("\r\n");
            }
            sb.Append("Content-Length: 0\r\n\r\n");
            return SendRawAsync(sb.ToString());
        }

        private async Task<RawResponse> SendRawAsync(string raw)
        {
            using var client = new TcpClient("127.0.0.1", _host.Port);
            NetworkStream stream = client.GetStream();
            byte[] bytes = Encoding.ASCII.GetBytes(raw);
            await stream.WriteAsync(bytes, 0, bytes.Length);
            string head = await ReadUntilAsync(stream, "\r\n\r\n");
            int split = head.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            var response = new RawResponse(head.Substring(0, split));
            int length = int.Parse(response.Header("Content-Length"), CultureInfo.InvariantCulture);
            var body = new StringBuilder(head.Substring(split + 4));
            var buffer = new byte[8192];
            while (Encoding.UTF8.GetByteCount(body.ToString()) < length)
            {
                int n = await stream.ReadAsync(buffer, 0, buffer.Length);
                if (n <= 0)
                {
                    break;
                }
                body.Append(Encoding.UTF8.GetString(buffer, 0, n));
            }
            response.Body = body.ToString();
            return response;
        }

        private static async Task<string> ReadUntilAsync(Stream stream, string marker)
        {
            var sb = new StringBuilder();
            var buffer = new byte[4096];
            Task timeout = Task.Delay(5000);
            while (!sb.ToString().Contains(marker))
            {
                Task<int> read = stream.ReadAsync(buffer, 0, buffer.Length);
                if (await Task.WhenAny(read, timeout) != read || read.Result <= 0)
                {
                    break;
                }
                sb.Append(Encoding.UTF8.GetString(buffer, 0, read.Result));
            }
            return sb.ToString();
        }

        private static async Task<bool> ReadsToEndAsync(Stream stream)
        {
            var buffer = new byte[4096];
            Task timeout = Task.Delay(5000);
            while (true)
            {
                Task<int> read = stream.ReadAsync(buffer, 0, buffer.Length);
                if (await Task.WhenAny(read, timeout) != read)
                {
                    return false;
                }
                try
                {
                    if (read.Result <= 0)
                    {
                        return true;
                    }
                }
                catch (AggregateException)
                {
                    return true;
                }
            }
        }

        private sealed class Session
        {
            private readonly LocalWebHostTests _owner;

            public Session(LocalWebHostTests owner, string window, string cookie, string token, string document)
            {
                _owner = owner;
                Window = window;
                Cookie = cookie;
                Token = token;
                Document = document;
            }

            public string Window { get; }
            public string Cookie { get; }
            public string Token { get; }
            public string Document { get; }
            public string CookieHeader => "Cookie: " + Cookie;

            public string[] ApiHeaders(bool cookie = true, string? token = "", string? document = null, string? extra = null)
            {
                var headers = new List<string> { "Host: " + _owner.HostHeader };
                if (cookie)
                {
                    headers.Add(CookieHeader);
                }
                if (token is not null)
                {
                    headers.Add(LocalWebHost.TokenHeader + ": " + (token.Length == 0 ? Token : token));
                }
                headers.Add(LocalWebHost.WindowHeader + ": " + Window);
                headers.Add(LocalWebHost.DocumentHeader + ": " + (document ?? Document));
                if (extra is not null)
                {
                    headers.Add(extra);
                }
                return headers.ToArray();
            }
        }

        private sealed class RawResponse
        {
            private readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);

            public RawResponse(string head)
            {
                string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                Status = int.Parse(lines[0].Split(' ')[1], CultureInfo.InvariantCulture);
                foreach (string line in lines.Skip(1))
                {
                    int colon = line.IndexOf(':');
                    _headers[line.Substring(0, colon)] = line.Substring(colon + 1).Trim();
                }
            }

            public int Status { get; }
            public string Body { get; set; } = string.Empty;

            public string Header(string name) => _headers.TryGetValue(name, out string? v) ? v : string.Empty;
        }
    }
}
