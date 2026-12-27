using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Services
{
    /// <summary>One parsed HTTP/1.1 request handed to the bridge after every section 1 check passed.</summary>
    internal sealed class LocalRequest
    {
        public LocalRequest(string method, string path, IReadOnlyDictionary<string, string> query,
            IReadOnlyList<KeyValuePair<string, string>> headers, byte[] body)
        {
            Method = method;
            Path = path;
            Query = query;
            Headers = headers;
            Body = body;
        }

        public string Method { get; }
        public string Path { get; }
        public IReadOnlyDictionary<string, string> Query { get; }
        public IReadOnlyList<KeyValuePair<string, string>> Headers { get; }
        public byte[] Body { get; internal set; }
        public string WindowId { get; internal set; } = string.Empty;
        public string DocumentId { get; internal set; } = string.Empty;

        public List<string> HeaderValues(string name)
        {
            var values = new List<string>();
            foreach (KeyValuePair<string, string> h in Headers)
            {
                if (string.Equals(h.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    values.Add(h.Value);
                }
            }
            return values;
        }
    }

    internal sealed class LocalResponse
    {
        public LocalResponse(int status, string contentType, byte[] body)
        {
            Status = status;
            ContentType = contentType;
            Body = body;
        }

        public int Status { get; }
        public string ContentType { get; }
        public byte[] Body { get; }
        public List<KeyValuePair<string, string>> ExtraHeaders { get; } = new();

        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        };

        public static LocalResponse Json(int status, object payload) =>
            new(status, "application/json; charset=utf-8", JsonSerializer.SerializeToUtf8Bytes(payload, payload.GetType(), JsonOptions));

        // Every /local/api error carries error_code and an Err_* key the page resolves through /local/i18n.js.
        public static LocalResponse Error(int status, string errorCode) =>
            Json(status, new Dictionary<string, string> { ["error_code"] = errorCode, ["message"] = "Err_" + errorCode });

        public static LocalResponse NoContent() => new(204, string.Empty, Array.Empty<byte>());
    }

    /// <summary>
    /// Loopback HTTP/1.1 host on one TcpListener(127.0.0.1:0). Runs the section 1 request matrix before routing:
    /// exact Host, Origin/Referer/Sec-Fetch-Site same-origin proof, local session cookie, CSRF header, window/document lease.
    /// </summary>
    internal sealed class LocalWebHost : IDisposable
    {
        public const int MaxConnections = 32;
        public const int MaxHeaderBytes = 16 * 1024;
        public const int MaxJsonBodyBytes = 64 * 1024;
        /// <summary>100 dropzone paths of about 250 UTF-16 units at 3 UTF-8 bytes each, or 2,000 rows to duplicate at about 45 bytes.</summary>
        public const int MaxPathListBodyBytes = 128 * 1024;
        /// <summary>Excel export: 2,000 {id, revision} pairs of about 40 bytes, 2,000 selected IDs and the 21 column keys.</summary>
        public const int MaxExportBodyBytes = 256 * 1024;
        /// <summary>The server's own cap of role-mapping.json (up to 4,096 entries).</summary>
        public const int MaxRoleMappingBodyBytes = 1024 * 1024;
        /// <summary>Actions that name their target in the path: an empty body or "{}". A closed month adds 15 columns and as many sort levels, about 600 bytes.</summary>
        public const int MaxActionBodyBytes = 1024;
        public static readonly TimeSpan RequestReadTimeout = TimeSpan.FromSeconds(10);
        public static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);
        public static readonly TimeSpan BootCodeLifetime = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan SseHeartbeat = TimeSpan.FromSeconds(20);

        public const string SessionCookieName = "pw_local_session";
        public const string TokenHeader = "X-PrintWork-Local-Token";
        public const string WindowHeader = "X-PrintWork-Window";
        public const string DocumentHeader = "X-PrintWork-Document";
        public const string LifecycleStreamPath = "/local/api/lifecycle/stream";
        public const string LifecycleClosePath = "/local/api/lifecycle/close";

        private const string Csp = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; " +
            "connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'; object-src 'none'";

        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop = new();
        private readonly SemaphoreSlim _slots = new(MaxConnections, MaxConnections);
        private readonly Func<LocalRequest, CancellationToken, Task<LocalResponse>> _apiHandler;
        private readonly IReadOnlyDictionary<string, byte[]> _staticFiles;
        private readonly IReadOnlyDictionary<string, byte[]> _pages;
        private readonly byte[] _i18nJs;
        private readonly string _sessionSecret = NewSecretHex();
        private readonly string _csrfToken = NewSecretHex();
        private readonly ConcurrentDictionary<string, (string WindowId, DateTime ExpiresUtc)> _bootCodes = new(StringComparer.Ordinal);
        private readonly object _windowsLock = new();
        private readonly Dictionary<string, WindowLease> _windows = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<TcpClient, byte> _clients = new();
        private int _disposed;

        public LocalWebHost(
            Func<LocalRequest, CancellationToken, Task<LocalResponse>> apiHandler,
            IReadOnlyDictionary<string, byte[]> webFiles,
            string i18nJs)
        {
            _apiHandler = apiHandler;
            var statics = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var pages = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, byte[]> file in webFiles)
            {
                if (file.Key.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                {
                    pages[file.Key] = file.Value;
                }
                else if (MimeFor(file.Key) is not null)
                {
                    statics["/" + file.Key] = file.Value;
                }
            }
            _staticFiles = statics;
            _pages = pages;
            _i18nJs = Encoding.UTF8.GetBytes(i18nJs);
            _listener = new TcpListener(IPAddress.Loopback, 0);
        }

        public int Port { get; private set; }
        public string Origin => "http://127.0.0.1:" + Port.ToString(CultureInfo.InvariantCulture);

        /// <summary>Embedded HTML served at /ui/{window_id}/; Lat 1 serves login.html, Lat 2 switches by session.</summary>
        public Func<string, string> PageSelector { get; set; } = _ => "login.html";

        /// <summary>--qa only: pages carry pw-qa (performance marks) and, on synthetic data, pw-today (the dataset's fixed day).</summary>
        public bool QaPages { get; set; }
        public DateTime? QaToday { get; set; }

        /// <summary>The saved theme, resolved. Pages carry it from their first byte, before their script can ask for the settings.</summary>
        public Func<bool> DarkTheme { get; set; } = () => false;

        /// <summary>A page connected its lifecycle stream: state events it missed while loading can be sent again.</summary>
        public event Action? StreamOpened;

        /// <summary>A page is connected right now.</summary>
        // shortcut: a closed Chrome window counts until a write to it fails (heartbeat 20 s), read lifecycle/close when that matters on Win7.
        public bool HasOpenPage
        {
            get
            {
                lock (_windowsLock)
                {
                    return _windows.Values.Any(w => w.Stream is { IsClosed: false });
                }
            }
        }

        public static IReadOnlyDictionary<string, byte[]> LoadEmbeddedWebFiles(Assembly assembly)
        {
            var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (string name in assembly.GetManifestResourceNames())
            {
                string normalized = name.Replace('\\', '/');
                if (!normalized.StartsWith("WebUI/", StringComparison.Ordinal))
                {
                    continue;
                }
                using Stream? s = assembly.GetManifestResourceStream(name);
                if (s is null)
                {
                    continue;
                }
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                files[normalized.Substring("WebUI/".Length)] = ms.ToArray();
            }
            return files;
        }

        public void Start()
        {
            _listener.Start(MaxConnections);
            MakeNonInheritable(_listener.Server);
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoopAsync();
        }

        public string RegisterWindow()
        {
            string id = Guid.NewGuid().ToString("N");
            lock (_windowsLock)
            {
                _windows[id] = new WindowLease();
            }
            return id;
        }

        public void UnregisterWindow(string windowId)
        {
            WindowLease? lease;
            lock (_windowsLock)
            {
                if (!_windows.TryGetValue(windowId, out lease))
                {
                    return;
                }
                _windows.Remove(windowId);
            }
            lease.Stream?.Close();
        }

        /// <summary>One-shot boot URL for a registered window; the code lives 30 s and is removed on first use.</summary>
        public string CreateBootUrl(string windowId)
        {
            DateTime now = DateTime.UtcNow;
            foreach (KeyValuePair<string, (string WindowId, DateTime ExpiresUtc)> old in _bootCodes)
            {
                if (old.Value.ExpiresUtc < now)
                {
                    _bootCodes.TryRemove(old.Key, out _);
                }
            }
            string code = NewSecretHex();
            _bootCodes[code] = (windowId, now + BootCodeLifetime);
            return Origin + "/boot?code=" + code;
        }

        public bool IsCurrentDocument(string windowId, string documentId)
        {
            lock (_windowsLock)
            {
                return _windows.TryGetValue(windowId, out WindowLease? lease) &&
                    lease.DocumentId is not null && FixedEquals(lease.DocumentId, documentId);
            }
        }

        /// <summary>Login or logout: every loaded document becomes stale and its stream closes; pages reload in place.</summary>
        public void InvalidateAllDocuments()
        {
            var streams = new List<SseStream>();
            lock (_windowsLock)
            {
                foreach (WindowLease lease in _windows.Values)
                {
                    lease.DocumentId = null;
                    lease.Held.Clear(); // another account may be next
                    if (lease.Stream is not null)
                    {
                        streams.Add(lease.Stream);
                        lease.Stream = null;
                    }
                }
            }
            foreach (SseStream s in streams)
            {
                s.Close();
            }
        }

        /// <summary>A window without a stream, whose page is still loading, gets the event as soon as its stream opens.</summary>
        public void Broadcast(string eventName, object payload)
        {
            string frame = "event: " + eventName + "\ndata: " +
                JsonSerializer.Serialize(payload, payload.GetType(), LocalResponse.JsonOptions) + "\n\n";
            List<SseStream> streams;
            lock (_windowsLock)
            {
                streams = new List<SseStream>();
                foreach (WindowLease lease in _windows.Values)
                {
                    if (lease.Stream is not null)
                    {
                        streams.Add(lease.Stream);
                        continue;
                    }
                    // shortcut: a window that was closed keeps its newest 500 events, unregister it on close when more than one can pile up.
                    if (lease.Held.Count == 500)
                    {
                        lease.Held.RemoveAt(0);
                    }
                    lease.Held.Add(frame);
                }
            }
            foreach (SseStream s in streams)
            {
                _ = s.WriteAsync(frame);
            }
        }

        /// <summary>
        /// Stop API (update handoff, exit): closes the listener, every SSE stream and every accepted socket before it returns,
        /// so no port or socket handle outlives the host. Idempotent.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            _stop.Cancel();
            _listener.Stop();
            InvalidateAllDocuments();
            foreach (TcpClient client in _clients.Keys)
            {
                client.Close();
            }
        }

        /// <summary>Test hook for the listener handle flags.</summary>
        internal Socket ListenerSocket => _listener.Server;

        /// <summary>Test hook for the handle flags of accepted connections.</summary>
        internal ICollection<TcpClient> AcceptedClients => _clients.Keys;

        /// <summary>.NET Framework sockets are inheritable: clear the flag so Chrome, Explorer or the update replacer never hold one.</summary>
        internal static bool MakeNonInheritable(Socket socket) =>
            NativeMethods.SetHandleInformation(socket.Handle, NativeMethods.HandleFlagInherit, 0);

        private static class NativeMethods
        {
            internal const uint HandleFlagInherit = 1;

            [DllImport("kernel32.dll", SetLastError = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            [return: MarshalAs(UnmanagedType.Bool)]
            internal static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (Exception) when (_stop.IsCancellationRequested)
                {
                    return;
                }
                catch (SocketException)
                {
                    continue;
                }

                MakeNonInheritable(client.Client);
                if (!_slots.Wait(0))
                {
                    // Over the cap: refuse fast so a page opening many slow sockets cannot starve REST.
                    client.Close();
                    continue;
                }
                _clients[client] = 0;
                if (_stop.IsCancellationRequested)
                {
                    // Dispose ran between accept and registration and did not see this socket.
                    client.Close();
                }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await ServeConnectionAsync(client).ConfigureAwait(false);
                    }
                    finally
                    {
                        client.Close();
                        _clients.TryRemove(client, out _);
                        _slots.Release();
                    }
                });
            }
        }

        private async Task ServeConnectionAsync(TcpClient client)
        {
            client.NoDelay = true;
            NetworkStream stream = client.GetStream();
            var reader = new RequestReader(stream, client);
            while (!_stop.IsCancellationRequested)
            {
                ParsedRequest? parsed;
                DateTime deadline;
                try
                {
                    if (!await reader.WaitForDataAsync(IdleTimeout, _stop.Token).ConfigureAwait(false))
                    {
                        return;
                    }
                    deadline = DateTime.UtcNow + RequestReadTimeout;
                    parsed = await reader.ReadHeadAsync(deadline, _stop.Token).ConfigureAwait(false);
                }
                catch (HttpFramingException ex)
                {
                    await WriteResponseAsync(stream, LocalResponse.Error(ex.Status, ex.Code), close: true).ConfigureAwait(false);
                    await DrainAsync(client, stream).ConfigureAwait(false);
                    return;
                }
                catch (Exception)
                {
                    return;
                }
                if (parsed is null)
                {
                    return;
                }

                bool sse = parsed.Method == "GET" && parsed.Path == LifecycleStreamPath;
                // Host, cookie and Origin are judged on the headers alone: a rejected request never gets its body read.
                LocalResponse? rejection = CheckRequest(parsed, out LocalRequest request);
                if (rejection is null && parsed.ContentLength > BodyLimitFor(parsed.Method, parsed.Path))
                {
                    rejection = LocalResponse.Error(413, "payload_too_large");
                }
                if (rejection is not null && parsed.ContentLength > 0)
                {
                    await WriteResponseAsync(stream, rejection, close: true).ConfigureAwait(false);
                    await DrainAsync(client, stream).ConfigureAwait(false);
                    return;
                }
                if (rejection is null)
                {
                    byte[]? body;
                    try
                    {
                        body = await reader.ReadBodyAsync(parsed.ContentLength, deadline, _stop.Token).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        return;
                    }
                    if (body is null)
                    {
                        return;
                    }
                    request.Body = body;
                    if (sse)
                    {
                        await ServeLifecycleStreamAsync(stream, request).ConfigureAwait(false);
                        return;
                    }
                    if (parsed.Path.StartsWith("/local/api/", StringComparison.Ordinal) && !IsCurrentDocument(request.WindowId, request.DocumentId))
                    {
                        // The body may take seconds: a page whose session ended meanwhile must not write as the next account.
                        rejection = LocalResponse.Error(409, "stale_window");
                    }
                }

                LocalResponse response;
                try
                {
                    response = rejection ?? await RouteAsync(request).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    response = LocalResponse.Error(500, "internal_error");
                }
                // No pipelining: bytes already queued behind this request mean the client is not a browser page.
                bool close = reader.HasBufferedBytes;
                await WriteResponseAsync(stream, response, close).ConfigureAwait(false);
                if (close)
                {
                    return;
                }
            }
        }

        /// <summary>Closing with unread request bytes sends a TCP reset that can eat the error reply; read them away for up to 1 s.</summary>
        private static async Task DrainAsync(TcpClient client, NetworkStream stream)
        {
            try
            {
                client.Client.Shutdown(SocketShutdown.Send);
                var sink = new byte[4096];
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                using (cts.Token.Register(client.Close))
                {
                    while (await stream.ReadAsync(sink, 0, sink.Length).ConfigureAwait(false) > 0)
                    {
                    }
                }
            }
            catch (Exception)
            {
                // Peer gone or drain window over.
            }
        }

        /// <summary>Section 1 matrix. Returns null when the request may be routed.</summary>
        private LocalResponse? CheckRequest(ParsedRequest p, out LocalRequest request)
        {
            request = new LocalRequest(p.Method, p.Path, p.Query, p.Headers, Array.Empty<byte>());
            List<string> hosts = request.HeaderValues("Host");
            if (hosts.Count != 1 || !string.Equals(hosts[0], "127.0.0.1:" + Port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                return LocalResponse.Error(403, "local_origin_rejected");
            }
            if (request.HeaderValues("Transfer-Encoding").Count != 0 || request.HeaderValues("Expect").Count != 0 ||
                request.HeaderValues("Upgrade").Count != 0)
            {
                return LocalResponse.Error(501, "not_implemented");
            }

            List<string> origins = request.HeaderValues("Origin");
            List<string> referers = request.HeaderValues("Referer");
            List<string> fetchSites = request.HeaderValues("Sec-Fetch-Site");
            if (origins.Count > 1 || referers.Count > 1 || fetchSites.Count > 1 ||
                (origins.Count == 1 && !string.Equals(origins[0], Origin, StringComparison.Ordinal)) ||
                (referers.Count == 1 && !IsSameOriginUrl(referers[0])))
            {
                return LocalResponse.Error(403, "local_origin_rejected");
            }
            string? fetchSite = fetchSites.Count == 1 ? fetchSites[0] : null;

            bool isApi = p.Path.StartsWith("/local/api/", StringComparison.Ordinal);
            if (!isApi)
            {
                if (p.Method != "GET")
                {
                    return LocalResponse.Error(405, "method_not_allowed");
                }
                // Navigations arrive as "none" (host-opened) or "same-origin"; statics and i18n load same-origin.
                // Any other site, another 127.0.0.1 port ("same-site") included, is refused.
                return fetchSite is null or "none" or "same-origin" ? null : LocalResponse.Error(403, "local_origin_rejected");
            }

            if (p.Method is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE"))
            {
                return LocalResponse.Error(405, "method_not_allowed");
            }
            if (!HasSessionCookie(request))
            {
                return LocalResponse.Error(401, "local_session_invalid");
            }
            if (fetchSite is not null && fetchSite != "same-origin")
            {
                return LocalResponse.Error(403, "local_origin_rejected");
            }

            if (p.Method == "GET" && (p.Path == LifecycleStreamPath || OfficeBridge.IsImagePath(p.Path)))
            {
                // EventSource and img cannot send headers: require Sec-Fetch-Site, else a verified Origin or Referer.
                if (fetchSite is null && origins.Count == 0 && referers.Count == 0)
                {
                    return LocalResponse.Error(403, "local_origin_rejected");
                }
                request.WindowId = p.Query.TryGetValue("window", out string? w) ? w : string.Empty;
                request.DocumentId = p.Query.TryGetValue("document", out string? d) ? d : string.Empty;
            }
            else
            {
                if (p.Method != "GET" && origins.Count != 1)
                {
                    return LocalResponse.Error(403, "local_origin_rejected");
                }
                List<string> tokens = request.HeaderValues(TokenHeader);
                if (tokens.Count != 1 || !FixedEquals(tokens[0], _csrfToken))
                {
                    return LocalResponse.Error(403, "local_origin_rejected");
                }
                List<string> windows = request.HeaderValues(WindowHeader);
                List<string> documents = request.HeaderValues(DocumentHeader);
                request.WindowId = windows.Count == 1 ? windows[0] : string.Empty;
                request.DocumentId = documents.Count == 1 ? documents[0] : string.Empty;
            }
            return IsCurrentDocument(request.WindowId, request.DocumentId) ? null : LocalResponse.Error(409, "stale_window");
        }

        private async Task<LocalResponse> RouteAsync(LocalRequest r)
        {
            if (r.Path == "/boot")
            {
                return ExchangeBootCode(r);
            }
            if (r.Path.StartsWith("/ui/", StringComparison.Ordinal))
            {
                return ServeUi(r);
            }
            if (r.Path == "/local/i18n.js")
            {
                return new LocalResponse(200, "application/javascript; charset=utf-8", _i18nJs);
            }
            if (r.Path == LifecycleClosePath)
            {
                if (r.Method != "POST")
                {
                    return LocalResponse.Error(405, "method_not_allowed");
                }
                // pagehide also fires on reload, so this hint never ends a session; Lat 1 only acknowledges it.
                return LocalResponse.NoContent();
            }
            if (r.Path.StartsWith("/local/api/", StringComparison.Ordinal))
            {
                return await _apiHandler(r, _stop.Token).ConfigureAwait(false);
            }
            return ServeStatic(r.Path);
        }

        private LocalResponse ExchangeBootCode(LocalRequest r)
        {
            if (!r.Query.TryGetValue("code", out string? code) || !_bootCodes.TryRemove(code, out var boot) ||
                boot.ExpiresUtc < DateTime.UtcNow)
            {
                return LocalResponse.Error(403, "local_session_invalid");
            }
            lock (_windowsLock)
            {
                if (!_windows.ContainsKey(boot.WindowId))
                {
                    return LocalResponse.Error(403, "local_session_invalid");
                }
            }
            var response = new LocalResponse(302, string.Empty, Array.Empty<byte>());
            response.ExtraHeaders.Add(new("Location", "/ui/" + boot.WindowId + "/"));
            response.ExtraHeaders.Add(new("Set-Cookie", SessionCookieName + "=" + _sessionSecret + "; HttpOnly; SameSite=Strict; Path=/"));
            response.ExtraHeaders.Add(new("Referrer-Policy", "no-referrer"));
            return response;
        }

        private LocalResponse ServeUi(LocalRequest r)
        {
            string rest = r.Path.Substring("/ui/".Length);
            int slash = rest.IndexOf('/');
            if (slash < 0)
            {
                return LocalResponse.Error(404, "not_found");
            }
            string windowId = rest.Substring(0, slash);
            string sub = rest.Substring(slash + 1);
            if (sub.Length != 0)
            {
                return ServeStatic("/" + sub);
            }
            if (!HasSessionCookie(r))
            {
                return LocalResponse.Error(401, "local_session_invalid");
            }
            if (!_pages.TryGetValue(PageSelector(windowId), out byte[]? html))
            {
                return LocalResponse.Error(404, "not_found");
            }

            string documentId = Guid.NewGuid().ToString("N");
            SseStream? superseded;
            lock (_windowsLock)
            {
                if (!_windows.TryGetValue(windowId, out WindowLease? lease))
                {
                    return LocalResponse.Error(404, "not_found");
                }
                // Each served document (first load, F5, login/logout reload) gets a fresh lease; the old one is dead.
                lease.DocumentId = documentId;
                superseded = lease.Stream;
                lease.Stream = null;
            }
            superseded?.Close();

            string text = Encoding.UTF8.GetString(html);
            int head = text.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
            if (head < 0)
            {
                return LocalResponse.Error(500, "internal_error");
            }
            string metas = "<meta name=\"pw-csrf\" content=\"" + _csrfToken + "\">" +
                "<meta name=\"pw-window\" content=\"" + windowId + "\">" +
                "<meta name=\"pw-document\" content=\"" + documentId + "\">" +
                TextMeta("pw-load-failed", LocalizationKeys.ShellViewLoadFailed) + TextMeta("pw-reload", LocalizationKeys.OfficeReload) + // js/load-guard.js
                (QaPages ? "<meta name=\"pw-qa\" content=\"1\">" : string.Empty) +
                (QaToday is DateTime day ? "<meta name=\"pw-today\" content=\"" + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "\">" : string.Empty);
            text = text.Insert(head + "<head>".Length, metas).Replace("<html", "<html data-theme=\"" + (DarkTheme() ? "dark" : "light") + "\"");
            return new LocalResponse(200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(text));
        }

        private static string TextMeta(string name, string key) =>
            "<meta name=\"" + name + "\" content=\"" + WebUtility.HtmlEncode(DesktopLocalizationProvider.Instance.Get(key)) + "\">";

        private LocalResponse ServeStatic(string path)
        {
            return _staticFiles.TryGetValue(path, out byte[]? bytes) && MimeFor(path) is string mime
                ? new LocalResponse(200, mime, bytes)
                : LocalResponse.Error(404, "not_found");
        }

        private async Task ServeLifecycleStreamAsync(NetworkStream network, LocalRequest r)
        {
            var sse = new SseStream(network);
            var head = new StringBuilder();
            head.Append("HTTP/1.1 200 OK\r\nContent-Type: text/event-stream; charset=utf-8\r\nConnection: close\r\n");
            AppendSecurityHeaders(head);
            head.Append("\r\n");
            // The stream is published only after its head: a Broadcast must never write ahead of "HTTP/1.1 200".
            if (!await sse.WriteAsync(head.ToString() + "retry: 3000\n\nevent: local.window\ndata: {\"state\":\"open\"}\n\n").ConfigureAwait(false))
            {
                return;
            }
            SseStream? superseded = null;
            bool current;
            lock (_windowsLock)
            {
                // CheckRequest saw a live document; a reload since then makes this stream stale before it is published.
                current = _windows.TryGetValue(r.WindowId, out WindowLease? lease) && lease.DocumentId == r.DocumentId;
                if (current)
                {
                    // One stream per document: a reconnect replaces the previous socket.
                    superseded = lease!.Stream;
                    lease.Stream = sse;
                    // Under the lock, so that nothing broadcast from now on gets ahead of them.
                    _ = sse.WriteAsync(string.Concat(lease.Held));
                    lease.Held.Clear();
                }
            }
            if (!current)
            {
                sse.Close();
                return;
            }
            superseded?.Close();
            StreamOpened?.Invoke();
            try
            {
                while (!sse.IsClosed && !_stop.IsCancellationRequested)
                {
                    await Task.WhenAny(Task.Delay(SseHeartbeat, _stop.Token), sse.Closed).ConfigureAwait(false);
                    if (!sse.IsClosed && !await sse.WriteAsync(": ping\n\n").ConfigureAwait(false))
                    {
                        break;
                    }
                }
            }
            finally
            {
                sse.Close();
                lock (_windowsLock)
                {
                    if (_windows.TryGetValue(r.WindowId, out WindowLease? lease) && ReferenceEquals(lease.Stream, sse))
                    {
                        lease.Stream = null;
                    }
                }
            }
        }

        private static void AppendSecurityHeaders(StringBuilder sb)
        {
            sb.Append("Content-Security-Policy: ").Append(Csp).Append("\r\n");
            sb.Append("X-Content-Type-Options: nosniff\r\n");
            sb.Append("Cache-Control: no-store\r\n");
            sb.Append("Cross-Origin-Opener-Policy: same-origin\r\n");
            sb.Append("Cross-Origin-Resource-Policy: same-origin\r\n");
        }

        private static async Task WriteResponseAsync(Stream stream, LocalResponse response, bool close)
        {
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(response.Status.ToString(CultureInfo.InvariantCulture)).Append(' ')
                .Append(ReasonPhrase(response.Status)).Append("\r\n");
            if (response.ContentType.Length != 0)
            {
                sb.Append("Content-Type: ").Append(response.ContentType).Append("\r\n");
            }
            sb.Append("Content-Length: ").Append(response.Body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            AppendSecurityHeaders(sb);
            bool hasReferrerPolicy = false;
            foreach (KeyValuePair<string, string> h in response.ExtraHeaders)
            {
                hasReferrerPolicy |= string.Equals(h.Key, "Referrer-Policy", StringComparison.OrdinalIgnoreCase);
                sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
            }
            if (!hasReferrerPolicy)
            {
                sb.Append("Referrer-Policy: same-origin\r\n");
            }
            sb.Append(close ? "Connection: close\r\n" : "Connection: keep-alive\r\n");
            sb.Append("\r\n");
            byte[] head = Encoding.ASCII.GetBytes(sb.ToString());
            try
            {
                await stream.WriteAsync(head, 0, head.Length).ConfigureAwait(false);
                if (response.Body.Length != 0)
                {
                    await stream.WriteAsync(response.Body, 0, response.Body.Length).ConfigureAwait(false);
                }
                await stream.FlushAsync().ConfigureAwait(false);
            }
            catch (IOException)
            {
                // Client went away; nothing to report.
            }
            catch (ObjectDisposedException)
            {
                // Socket closed by timeout or shutdown.
            }
        }

        private bool HasSessionCookie(LocalRequest r)
        {
            foreach (string header in r.HeaderValues("Cookie"))
            {
                foreach (string part in header.Split(';'))
                {
                    string pair = part.Trim();
                    if (pair.StartsWith(SessionCookieName + "=", StringComparison.Ordinal) &&
                        FixedEquals(pair.Substring(SessionCookieName.Length + 1), _sessionSecret))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private bool IsSameOriginUrl(string value)
        {
            return Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
                uri.Scheme == Uri.UriSchemeHttp && uri.UserInfo.Length == 0 &&
                string.Equals(uri.Host, "127.0.0.1", StringComparison.Ordinal) && uri.Port == Port;
        }

        internal static bool FixedEquals(string a, string b)
        {
            byte[] x = Encoding.UTF8.GetBytes(a);
            byte[] y = Encoding.UTF8.GetBytes(b);
            int diff = x.Length ^ y.Length;
            for (int i = 0; i < x.Length && i < y.Length; i++)
            {
                diff |= x[i] ^ y[i];
            }
            return diff == 0;
        }

        private static string NewSecretHex()
        {
            byte[] bytes = new byte[32];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(bytes);
            }
            var sb = new StringBuilder(64);
            foreach (byte b in bytes)
            {
                sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        /// <summary>Only /local/api writes carry a body, small JSON unless the route is listed here; pages, statics and GETs take none.</summary>
        internal static int BodyLimitFor(string method, string path) =>
            method == "GET" || !path.StartsWith("/local/api/", StringComparison.Ordinal) ? 0 : path switch
            {
                "/local/api/exports/xlsx" or "/local/api/reports/monthly/live/export" => MaxExportBodyBytes,
                "/local/api/admin/role-mapping" => MaxRoleMappingBodyBytes,
                "/local/api/admin/sessions/revoke-all" => MaxActionBodyBytes,
                "/local/api/dropzone/files" or "/local/api/dropzone/files/remove" or "/local/api/orders/batch-draft" or
                    "/local/api/orders/batch/duplicate" => MaxPathListBodyBytes,
                _ when method == "DELETE" || path.StartsWith("/local/api/archives/", StringComparison.Ordinal) ||
                    path.EndsWith("/finalize", StringComparison.Ordinal) || path.EndsWith("/xlsx", StringComparison.Ordinal) ||
                    path.EndsWith("/revoke", StringComparison.Ordinal) || path.EndsWith("/dismiss", StringComparison.Ordinal) => MaxActionBodyBytes,
                _ => MaxJsonBodyBytes,
            };

        private static string? MimeFor(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return ext switch
            {
                ".css" => "text/css; charset=utf-8",
                ".js" => "application/javascript; charset=utf-8",
                ".svg" => "image/svg+xml",
                ".png" => "image/png",
                ".ico" => "image/x-icon",
                ".woff2" => "font/woff2",
                _ => null,
            };
        }

        private static string ReasonPhrase(int status) => status switch
        {
            200 => "OK",
            201 => "Created",
            202 => "Accepted",
            204 => "No Content",
            302 => "Found",
            400 => "Bad Request",
            401 => "Unauthorized",
            403 => "Forbidden",
            404 => "Not Found",
            405 => "Method Not Allowed",
            409 => "Conflict",
            413 => "Payload Too Large",
            422 => "Unprocessable Entity",
            426 => "Upgrade Required",
            431 => "Request Header Fields Too Large",
            501 => "Not Implemented",
            502 => "Bad Gateway",
            503 => "Service Unavailable",
            _ => "Status",
        };

        private sealed class WindowLease
        {
            public string? DocumentId { get; set; }
            public SseStream? Stream { get; set; }
            public List<string> Held { get; } = new();
        }

        private sealed class SseStream
        {
            private readonly Stream _stream;
            private readonly SemaphoreSlim _writeLock = new(1, 1);
            private readonly TaskCompletionSource<bool> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public SseStream(Stream stream) => _stream = stream;

            public bool IsClosed => _closed.Task.IsCompleted;
            public Task Closed => _closed.Task;

            public async Task<bool> WriteAsync(string text)
            {
                if (IsClosed)
                {
                    return false;
                }
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                await _writeLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    await _stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    await _stream.FlushAsync().ConfigureAwait(false);
                    return true;
                }
                catch (Exception)
                {
                    Close();
                    return false;
                }
                finally
                {
                    _writeLock.Release();
                }
            }

            public void Close()
            {
                if (_closed.TrySetResult(true))
                {
                    _stream.Dispose();
                }
            }
        }

        private sealed class ParsedRequest
        {
            public string Method { get; set; } = string.Empty;
            public string Path { get; set; } = string.Empty;
            public Dictionary<string, string> Query { get; } = new(StringComparer.Ordinal);
            public List<KeyValuePair<string, string>> Headers { get; } = new();
            public int ContentLength { get; set; }
        }

        private sealed class HttpFramingException : Exception
        {
            public HttpFramingException(int status, string code)
                : base(code)
            {
                Status = status;
                Code = code;
            }

            public int Status { get; }
            public string Code { get; }
        }

        /// <summary>Minimal HTTP/1.1 reader: Content-Length bodies only, header block capped at 16 KB; the caller sets the body limit.</summary>
        private sealed class RequestReader
        {
            private readonly Stream _stream;
            private readonly TcpClient _client;
            private readonly byte[] _buffer = new byte[MaxHeaderBytes + 1];
            private int _start;
            private int _end;
            private int _scan;

            public RequestReader(Stream stream, TcpClient client)
            {
                _stream = stream;
                _client = client;
            }

            public bool HasBufferedBytes => _end > _start;

            public async Task<bool> WaitForDataAsync(TimeSpan timeout, CancellationToken stop)
            {
                return HasBufferedBytes || await FillAsync(timeout, stop).ConfigureAwait(false);
            }

            public async Task<ParsedRequest?> ReadHeadAsync(DateTime deadline, CancellationToken stop)
            {
                int headerEnd;
                while ((headerEnd = IndexOfHeaderEnd()) < 0)
                {
                    if (_end - _start >= MaxHeaderBytes)
                    {
                        throw new HttpFramingException(431, "header_too_large");
                    }
                    if (!await FillAsync(Remaining(deadline), stop).ConfigureAwait(false))
                    {
                        return null;
                    }
                }

                string head = Encoding.ASCII.GetString(_buffer, _start, headerEnd - _start);
                _start = headerEnd + 4;
                var request = new ParsedRequest();
                string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                string[] requestLine = lines[0].Split(' ');
                if (requestLine.Length != 3 || requestLine[2] != "HTTP/1.1" || requestLine[0].Length == 0 ||
                    !requestLine[1].StartsWith("/", StringComparison.Ordinal))
                {
                    throw new HttpFramingException(400, "bad_request");
                }
                request.Method = requestLine[0];
                string target = requestLine[1];
                int q = target.IndexOf('?');
                request.Path = q < 0 ? target : target.Substring(0, q);
                if (q >= 0)
                {
                    foreach (string pair in target.Substring(q + 1).Split('&'))
                    {
                        int eq = pair.IndexOf('=');
                        if (eq > 0)
                        {
                            request.Query[Uri.UnescapeDataString(pair.Substring(0, eq))] = Uri.UnescapeDataString(pair.Substring(eq + 1));
                        }
                    }
                }
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon <= 0 || char.IsWhiteSpace(lines[i][0]))
                    {
                        throw new HttpFramingException(400, "bad_request");
                    }
                    request.Headers.Add(new(lines[i].Substring(0, colon).Trim(), lines[i].Substring(colon + 1).Trim()));
                }

                int length = 0;
                var lengths = request.Headers.FindAll(h => string.Equals(h.Key, "Content-Length", StringComparison.OrdinalIgnoreCase));
                if (lengths.Count > 1 || (lengths.Count == 1 &&
                    !int.TryParse(lengths[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out length)))
                {
                    throw new HttpFramingException(400, "bad_request");
                }
                request.ContentLength = length;
                return request;
            }

            /// <summary>Reads a body the caller already checked against the route limit; null when the deadline passes first.</summary>
            public async Task<byte[]?> ReadBodyAsync(int length, DateTime deadline, CancellationToken stop)
            {
                var body = new byte[length];
                int copied = 0;
                while (copied < length)
                {
                    if (!HasBufferedBytes && !await FillAsync(Remaining(deadline), stop).ConfigureAwait(false))
                    {
                        return null;
                    }
                    int n = Math.Min(length - copied, _end - _start);
                    Buffer.BlockCopy(_buffer, _start, body, copied, n);
                    _start += n;
                    copied += n;
                }
                return body;
            }

            private static TimeSpan Remaining(DateTime deadline)
            {
                TimeSpan left = deadline - DateTime.UtcNow;
                return left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }

            /// <summary>Resumes where the last scan stopped, so a header sent byte by byte costs linear time.</summary>
            private int IndexOfHeaderEnd()
            {
                int i = Math.Max(_scan, _start);
                for (; i + 3 < _end; i++)
                {
                    if (_buffer[i] == '\r' && _buffer[i + 1] == '\n' && _buffer[i + 2] == '\r' && _buffer[i + 3] == '\n')
                    {
                        return i;
                    }
                }
                _scan = i;
                return -1;
            }

            private async Task<bool> FillAsync(TimeSpan timeout, CancellationToken stop)
            {
                if (timeout <= TimeSpan.Zero)
                {
                    return false;
                }
                if (_start == _end)
                {
                    _start = _end = _scan = 0;
                }
                else if (_end == _buffer.Length)
                {
                    Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                    _end -= _start;
                    _scan = Math.Max(0, _scan - _start);
                    _start = 0;
                }
                // NetworkStream on .NET Framework ignores the token, so the timeout closes the socket instead.
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
                cts.CancelAfter(timeout);
                using (cts.Token.Register(() => _client.Close()))
                {
                    int read;
                    try
                    {
                        read = await _stream.ReadAsync(_buffer, _end, _buffer.Length - _end).ConfigureAwait(false);
                    }
                    catch (Exception) when (cts.IsCancellationRequested)
                    {
                        return false;
                    }
                    if (read <= 0)
                    {
                        return false;
                    }
                    _end += read;
                    return true;
                }
            }
        }
    }
}
