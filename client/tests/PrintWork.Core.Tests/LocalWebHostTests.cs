using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using PrintWork.Desktop.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class LocalWebHostTests : IDisposable
    {
        private readonly LocalWebHost _host;
        private readonly List<string> _apiCalls = new();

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

        private async Task<RawResponse> SendAsync(string requestLine, params string[] headers)
        {
            using var client = new TcpClient("127.0.0.1", _host.Port);
            NetworkStream stream = client.GetStream();
            var sb = new StringBuilder(requestLine + " HTTP/1.1\r\n");
            foreach (string h in headers.Where(h => h.Length != 0))
            {
                sb.Append(h).Append("\r\n");
            }
            sb.Append("Content-Length: 0\r\n\r\n");
            byte[] bytes = Encoding.ASCII.GetBytes(sb.ToString());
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
