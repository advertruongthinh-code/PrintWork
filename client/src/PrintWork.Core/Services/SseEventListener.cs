using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.Services
{
    public enum LiveConnectionState
    {
        Disconnected = 0,
        Connecting = 1,
        ConnectedSse = 2,
        ConnectedWs = 3,
    }

    public sealed class ServerHello
    {
        public ServerHello(string latestVersion, string minSupportedVersion)
        {
            LatestVersion = latestVersion;
            MinSupportedVersion = minSupportedVersion;
        }

        public string LatestVersion { get; }
        public string MinSupportedVersion { get; }
    }

    public sealed class SseEventListener : IDisposable
    {
        public static readonly int[] BackoffDelaysSeconds = { 2, 4, 8, 16, 30 };
        private const int MaxWebSocketPayloadBytes = 1024 * 1024;
        private static readonly TimeSpan WatchdogTimeout = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan SwitchCooldown = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan DropWindow = TimeSpan.FromSeconds(60);

        private enum StreamEnd
        {
            Closed,
            HandshakeRejected,
            Silent,
        }

        private readonly LocalConfigStore _configStore;
        private readonly ApiClient _apiClient;
        private readonly HttpMessageHandler? _customHandler;
        private readonly object _stateLock = new();
        private CancellationTokenSource? _cts;
        private Task? _runTask;
        private Task? _pollTask;
        private Task _stopping = Task.CompletedTask;
        private int _lifecycleVersion;
        private bool _disposed;
        private int _isConnectedLive;
        private int _pollSuspended;

        public SseEventListener(LocalConfigStore configStore, ApiClient apiClient, HttpMessageHandler? customHandler = null)
        {
            _configStore = configStore;
            _apiClient = apiClient;
            _customHandler = customHandler;
        }

        public event EventHandler<ServerEventMessage>? EventReceived;
        public event EventHandler<LiveConnectionState>? ConnectionStateChanged;
        public event EventHandler? FallbackPollRequested;
        public event EventHandler<string>? UpgradeRequired;
        public event EventHandler? DeploymentMismatch;
        public event EventHandler<string>? NetworkZoneRejected;

        /// <summary>Raised for the <c>server.hello</c> event the server sends first on every events connection.</summary>
        public event EventHandler<ServerHello>? ServerHelloReceived;

        public const string ServerHelloType = "server.hello";

        public static ServerHello? TryParseServerHello(string json)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("type", out JsonElement type) || type.ValueKind != JsonValueKind.String ||
                    type.GetString() != ServerHelloType ||
                    !root.TryGetProperty("latest_version", out JsonElement latest) || latest.ValueKind != JsonValueKind.String ||
                    !root.TryGetProperty("min_supported_version", out JsonElement min) || min.ValueKind != JsonValueKind.String)
                {
                    return null;
                }
                return new ServerHello(latest.GetString()!, min.GetString()!);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private bool HandleServerHello(ServerEventMessage message, Func<string> rawJson)
        {
            if (message.Type != ServerHelloType)
            {
                return false;
            }
            if (TryParseServerHello(rawJson()) is { } hello)
            {
                ServerHelloReceived?.Invoke(this, hello);
            }
            return true;
        }

        public void Start()
        {
            lock (_stateLock)
            {
                if (_cts is not null || _disposed || !_stopping.IsCompleted)
                {
                    return;
                }
                Interlocked.Exchange(ref _pollSuspended, 0);
                _cts = new CancellationTokenSource();
                CancellationToken token = _cts.Token;
                _runTask = Task.Run(() => RunLoopAsync(token), token);
                _pollTask = Task.Run(() => FallbackPollLoopAsync(token), token);
            }
        }

        public async Task RestartAsync()
        {
            string? bearer = _apiClient.BearerToken;
            int version;
            Task stopping;
            lock (_stateLock)
            {
                version = ++_lifecycleVersion;
                stopping = StopCoreAsync();
            }

            await stopping.ConfigureAwait(false);
            lock (_stateLock)
            {
                if (version == _lifecycleVersion && !string.IsNullOrWhiteSpace(bearer) &&
                    string.Equals(bearer, _apiClient.BearerToken, StringComparison.Ordinal))
                {
                    Start();
                }
            }
        }

        public Task StopAsync()
        {
            lock (_stateLock)
            {
                _lifecycleVersion++;
                return StopCoreAsync();
            }
        }

        private Task StopCoreAsync()
        {
            if (_cts is null)
            {
                return _stopping;
            }

            CancellationTokenSource cts = _cts;
            Task[] tasks = { _runTask!, _pollTask! };
            _cts = null;
            _runTask = null;
            _pollTask = null;
            _stopping = DrainAsync(cts, tasks);
            return _stopping;
        }

        private async Task DrainAsync(CancellationTokenSource cts, Task[] tasks)
        {
            try
            {
                cts.Cancel();
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Cancellation is normal when logging out or changing routes.
            }
            catch (Exception ex)
            {
                _configStore.LogWarning($"Event listener stop error: {ex.GetType().Name}");
            }
            finally
            {
                cts.Dispose();
                SetState(LiveConnectionState.Disconnected);
            }
        }

        public void Dispose()
        {
            lock (_stateLock)
            {
                _disposed = true;
                _lifecycleVersion++;
                _ = StopCoreAsync();
            }
        }

        public static ServerEventMessage? ParseSseLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith(":", StringComparison.Ordinal))
            {
                return null;
            }
            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                return null;
            }
            string payload = line.Substring(5).Trim();
            if (string.IsNullOrWhiteSpace(payload))
            {
                return null;
            }
            return JsonSerializer.Deserialize<ServerEventMessage>(payload, ApiClient.JsonOptions);
        }

        public static string ComputeWebSocketAccept(string secWebSocketKey)
        {
            const string magic = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
            using SHA1 sha1 = SHA1.Create();
            byte[] hash = sha1.ComputeHash(Encoding.ASCII.GetBytes(secWebSocketKey.Trim() + magic));
            return Convert.ToBase64String(hash);
        }

        public static async Task<(byte Opcode, bool Fin, byte[] Payload)?> ReadWebSocketFrameAsync(
            Stream stream,
            CancellationToken ct)
        {
            byte[] header = new byte[2];
            if (!await ReadExactAsync(stream, header, 0, 2, ct))
            {
                return null;
            }

            bool fin = (header[0] & 0x80) != 0;
            byte opcode = (byte)(header[0] & 0x0F);
            bool masked = (header[1] & 0x80) != 0;
            long len = header[1] & 0x7F;
            if (masked || (header[0] & 0x70) != 0 || (opcode >= 0x8 && (!fin || len > 125)))
            {
                throw new InvalidDataException("Invalid WebSocket server frame");
            }

            if (len == 126)
            {
                byte[] ext = new byte[2];
                if (!await ReadExactAsync(stream, ext, 0, 2, ct))
                {
                    return null;
                }
                len = (ext[0] << 8) | ext[1];
            }
            else if (len == 127)
            {
                byte[] ext = new byte[8];
                if (!await ReadExactAsync(stream, ext, 0, 8, ct))
                {
                    return null;
                }
                ulong rawLen = 0;
                for (int i = 0; i < 8; i++)
                {
                    rawLen = (rawLen << 8) | ext[i];
                }
                if (rawLen > (ulong)MaxWebSocketPayloadBytes)
                {
                    throw new InvalidDataException("WebSocket frame exceeds 1 MiB limit");
                }
                len = (long)rawLen;
            }

            if (len > MaxWebSocketPayloadBytes)
            {
                throw new InvalidDataException("WebSocket frame exceeds 1 MiB limit");
            }

            byte[] payload = new byte[(int)len];
            if (len > 0 && !await ReadExactAsync(stream, payload, 0, (int)len, ct))
            {
                return null;
            }

            return (opcode, fin, payload);
        }

        private async Task FallbackPollLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                if (!ct.IsCancellationRequested &&
                    Volatile.Read(ref _pollSuspended) == 0 &&
                    Volatile.Read(ref _isConnectedLive) == 0 &&
                    !string.IsNullOrWhiteSpace(_apiClient.BearerToken))
                {
                    FallbackPollRequested?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        private async Task RunLoopAsync(CancellationToken ct)
        {
            string mode = _configStore.LoadConfig().EventsTransport;
            bool useWs = string.Equals(mode, "ws", StringComparison.OrdinalIgnoreCase);
            bool auto = !useWs && !string.Equals(mode, "sse", StringComparison.OrdinalIgnoreCase);
            var watch = Stopwatch.StartNew();
            TimeSpan? lastDrop = null;
            TimeSpan? lastSwitch = null;
            bool tryAlternateImmediately = true;
            int attempt = 0;
            while (!ct.IsCancellationRequested && !string.IsNullOrWhiteSpace(_apiClient.BearerToken))
            {
                string? bearer = _apiClient.BearerToken;
                SetState(LiveConnectionState.Connecting);
                bool streamReady = false;
                Uri? uri = null;
                StreamEnd end = StreamEnd.Closed;
                bool verifiedOutcome = false;
                try
                {
                    using HttpRequestMessage request = await _apiClient.CreateEventRequestAsync(ct);
                    if (!string.Equals(bearer, request.Headers.Authorization?.Parameter, StringComparison.Ordinal) ||
                        !string.Equals(bearer, _apiClient.BearerToken, StringComparison.Ordinal))
                    {
                        break;
                    }
                    uri = request.RequestUri;
                    Guid? expectedDeployment = _apiClient.SessionDeploymentId;
                    long? sessionId = _apiClient.SessionId;
                    bool Receive(ServerEventMessage message)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!string.Equals(bearer, _apiClient.BearerToken, StringComparison.Ordinal))
                        {
                            throw new OperationCanceledException("Event session changed");
                        }

                        if (message.Type == "stream_ready")
                        {
                            if (expectedDeployment.HasValue &&
                                (!Guid.TryParse(message.DeploymentId, out Guid actual) || actual != expectedDeployment.Value))
                            {
                                throw new ApiException(HttpStatusCode.Conflict, "deployment_mismatch", "Event stream belongs to another deployment");
                            }
                            if (!streamReady)
                            {
                                streamReady = true;
                                attempt = 0;
                                tryAlternateImmediately = true;
                                SetState(useWs ? LiveConnectionState.ConnectedWs : LiveConnectionState.ConnectedSse);
                                Interlocked.Exchange(ref _pollSuspended, 0);
                                EventReceived?.Invoke(this, message);
                            }
                            return true;
                        }

                        if (!streamReady || string.IsNullOrEmpty(message.Type))
                        {
                            return false;
                        }

                        if (message.Type == "session_revoked")
                        {
                            if (message.SessionId.HasValue && (!sessionId.HasValue || sessionId == message.SessionId))
                            {
                                throw new ApiException(HttpStatusCode.Unauthorized, "session_revoked", "Event session revoked");
                            }
                            return false;
                        }

                        EventReceived?.Invoke(this, message);
                        return true;
                    }

                    using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    watchdog.CancelAfter(WatchdogTimeout);
                    try
                    {
                        end = useWs
                            ? await RunManagedWebSocketAsync(request, Receive, watchdog)
                            : await RunSseAsync(request, Receive, watchdog);
                        verifiedOutcome = true;
                    }
                    catch (Exception ex) when (watchdog.IsCancellationRequested &&
                        (ex is OperationCanceledException || ex is IOException || ex is ObjectDisposedException ||
                        ex is SocketException || ex is HttpRequestException || ex is AuthenticationException))
                    {
                        ct.ThrowIfCancellationRequested();
                        end = StreamEnd.Silent;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized || (int)ex.StatusCode == 426)
                {
                    HandleTerminalFailure(ex, bearer, ct);
                    break;
                }
                catch (ApiException ex) when (ex.ErrorCode == "deployment_mismatch")
                {
                    int previouslySuspended = Interlocked.Exchange(ref _pollSuspended, 1);
                    if (uri is not null)
                    {
                        _apiClient.MarkDeploymentMismatch(uri);
                    }
                    SetState(LiveConnectionState.Disconnected);
                    if (previouslySuspended == 0)
                    {
                        DeploymentMismatch?.Invoke(this, EventArgs.Empty);
                    }
                    // Retry only via a fresh, anonymous preflight on the same transport.
                    await DelayReconnectAsync(attempt++, ct);
                    continue;
                }
                catch (ApiException ex) when (ApiClient.IsNetworkZoneForbidden(ex))
                {
                    SetState(LiveConnectionState.Disconnected);
                    if (ct.IsCancellationRequested || !string.Equals(bearer, _apiClient.BearerToken, StringComparison.Ordinal))
                    {
                        break;
                    }
                    TrustedEndpoint? recovered;
                    try
                    {
                        recovered = await _apiClient.RecoverFromNetworkZoneForbiddenAsync(uri, ct);
                    }
                    catch (ApiException terminal) when (terminal.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        HandleTerminalFailure(terminal, bearer, ct);
                        break;
                    }
                    catch (ApiException terminal) when ((int)terminal.StatusCode == 426)
                    {
                        // ApiClient already requested the upgrade for the authenticated probe.
                        Interlocked.Exchange(ref _pollSuspended, 1);
                        break;
                    }
                    if (recovered is not null)
                    {
                        attempt = 0;
                        continue;
                    }
                    NetworkZoneRejected?.Invoke(this, ex.ServerMessage);
                    await DelayReconnectAsync(attempt++, ct);
                    continue;
                }
                catch (Exception ex)
                {
                    _configStore.LogWarning($"Event stream error ({(useWs ? "ws" : "sse")}): {ex.GetType().Name}");
                }

                if (verifiedOutcome)
                {
                    Interlocked.Exchange(ref _pollSuspended, 0);
                }
                SetState(LiveConnectionState.Disconnected);
                if (ct.IsCancellationRequested || !string.Equals(bearer, _apiClient.BearerToken, StringComparison.Ordinal))
                {
                    break;
                }

                TimeSpan now = watch.Elapsed;
                bool canSwitch = !lastSwitch.HasValue || now - lastSwitch.Value >= SwitchCooldown;
                bool droppedTwice = uri is not null && lastDrop.HasValue && now - lastDrop.Value <= DropWindow;
                if (uri is not null)
                {
                    lastDrop = now;
                }
                bool rejected = end == StreamEnd.HandshakeRejected;
                bool immediateRetry = rejected && tryAlternateImmediately;
                if (auto && (immediateRetry || (canSwitch && (rejected || end == StreamEnd.Silent || droppedTwice))))
                {
                    useWs = !useWs;
                    lastSwitch = now;
                    lastDrop = null;
                    tryAlternateImmediately = false;
                    if (immediateRetry)
                    {
                        continue;
                    }
                }
                await DelayReconnectAsync(attempt++, ct);
            }
            SetState(LiveConnectionState.Disconnected);
        }

        private static Task DelayReconnectAsync(int attempt, CancellationToken ct)
        {
            int seconds = BackoffDelaysSeconds[Math.Min(attempt, BackoffDelaysSeconds.Length - 1)];
            return Task.Delay(TimeSpan.FromSeconds(seconds), ct);
        }

        private void HandleTerminalFailure(ApiException error, string? bearer, CancellationToken ct)
        {
            Interlocked.Exchange(ref _pollSuspended, 1);
            if (ct.IsCancellationRequested || !string.Equals(bearer, _apiClient.BearerToken, StringComparison.Ordinal))
            {
                return;
            }
            if (error.StatusCode == HttpStatusCode.Unauthorized)
            {
                _apiClient.InvalidateSession(error.ErrorCode);
            }
            else
            {
                UpgradeRequired?.Invoke(this, "client_upgrade_required");
            }
        }

        private async Task<StreamEnd> RunSseAsync(
            HttpRequestMessage request,
            Func<ServerEventMessage, bool> receive,
            CancellationTokenSource watchdog)
        {
            CancellationToken ct = watchdog.Token;
            using HttpClient client = _apiClient.CreateEventHttpClient(_customHandler);
            client.Timeout = Timeout.InfiniteTimeSpan;
            request.Headers.Accept.ParseAdd("text/event-stream");
            using HttpResponseMessage response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.Forbidden && response.Content is not null)
            {
                string body = await response.Content.ReadAsStringAsync();
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(body);
                    string? errorCode = doc.RootElement.TryGetProperty("error_code", out var codeEl) ? codeEl.GetString() : null;
                    if (string.Equals(errorCode, "network_zone_forbidden", StringComparison.Ordinal))
                    {
                        string? message = doc.RootElement.TryGetProperty("message", out var msgEl) ? msgEl.GetString() : null;
                        throw new ApiException(HttpStatusCode.Forbidden, "network_zone_forbidden", message ?? "Network zone forbidden");
                    }
                }
                catch (System.Text.Json.JsonException)
                {
                }
            }
            ThrowTerminalStatus((int)response.StatusCode);
            if (response.StatusCode is HttpStatusCode.NotAcceptable or HttpStatusCode.BadGateway ||
                (response.StatusCode == HttpStatusCode.OK &&
                 !string.Equals(response.Content?.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase)))
            {
                return StreamEnd.HandshakeRejected;
            }
            if (response.StatusCode != HttpStatusCode.OK || response.Content is null)
            {
                return StreamEnd.Closed;
            }

            using CancellationTokenRegistration cancelRead = ct.Register(response.Dispose);
            using Stream stream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            bool ready = false;
            while (!ct.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync();
                if (line is null)
                {
                    break;
                }
                if (line.StartsWith(":", StringComparison.Ordinal))
                {
                    if (ready && line.Substring(1).Trim() == "keepalive")
                    {
                        watchdog.CancelAfter(WatchdogTimeout);
                    }
                    continue;
                }

                ServerEventMessage? message;
                try
                {
                    message = ParseSseLine(line);
                }
                catch (JsonException)
                {
                    continue;
                }
                if (message is not null && HandleServerHello(message, () => line.Substring(5)))
                {
                    continue;
                }
                if (message is not null && receive(message))
                {
                    ready = true;
                    watchdog.CancelAfter(WatchdogTimeout);
                }
            }
            ct.ThrowIfCancellationRequested();
            return StreamEnd.Closed;
        }

        private static void ThrowTerminalStatus(int status)
        {
            switch (status)
            {
                case 401:
                    throw new ApiException(HttpStatusCode.Unauthorized, "session_expired", "Event session unavailable");
                case 426:
                    throw new ApiException((HttpStatusCode)426, "client_upgrade_required", "Event session requires a client upgrade");
                case 409: // Deployment mismatch is the only conflict defined for GET /api/events.
                    throw new ApiException(HttpStatusCode.Conflict, "deployment_mismatch", "Event stream belongs to another deployment");
            }
        }

        private async Task<StreamEnd> RunManagedWebSocketAsync(
            HttpRequestMessage request,
            Func<ServerEventMessage, bool> receive,
            CancellationTokenSource watchdog)
        {
            CancellationToken ct = watchdog.Token;
            Uri uri = request.RequestUri ?? throw new InvalidOperationException("Event request has no endpoint");
            bool tls = uri.Scheme == Uri.UriSchemeHttps;
            TrustedEndpoint? endpoint = _apiClient.Routes.GetEndpoint(uri);
            if (tls ? endpoint is null : !uri.IsLoopback || uri.Scheme != Uri.UriSchemeHttp)
            {
                throw new InvalidOperationException("WebSocket endpoint is outside the trusted catalog");
            }

            using var tcp = new TcpClient();
            using CancellationTokenRegistration closeTcp = ct.Register(() => tcp.Dispose());
            await tcp.ConnectAsync(uri.Host, uri.Port);
            using Stream network = tcp.GetStream();
            using SslStream? ssl = endpoint is not null && tls
                ? new SslStream(
                    network,
                    leaveInnerStreamOpen: true,
                    (_, cert, chain, _) => _apiClient.ValidateRouteCertificate(endpoint, cert, chain))
                : null;
            if (ssl is not null)
            {
                await ssl.AuthenticateAsClientAsync(
                    endpoint!.ExpectedDnsName, null, SslProtocols.Tls12, checkCertificateRevocation: false);
            }
            Stream transport = ssl ?? network;

            byte[] keyBytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(keyBytes);
            }
            string wsKey = Convert.ToBase64String(keyBytes);
            var headers = new StringBuilder();
            headers.Append($"GET {uri.PathAndQuery} HTTP/1.1\r\n");
            headers.Append($"Host: {uri.Authority}\r\n");
            headers.Append("Upgrade: websocket\r\n");
            headers.Append("Connection: Upgrade\r\n");
            headers.Append($"Sec-WebSocket-Key: {wsKey}\r\n");
            headers.Append("Sec-WebSocket-Version: 13\r\n");
            foreach (var header in request.Headers)
            {
                string value = string.Join(", ", header.Value);
                if (value.Any(c => c < ' ' || c > '~'))
                {
                    throw new InvalidDataException("Invalid event request header");
                }
                headers.Append($"{header.Key}: {value}\r\n");
            }
            headers.Append("\r\n");

            byte[] handshakeBytes = Encoding.ASCII.GetBytes(headers.ToString());
            await transport.WriteAsync(handshakeBytes, 0, handshakeBytes.Length, ct);
            await transport.FlushAsync(ct);

            string rawResponseHeaders = await ReadHttpHeadersAsync(transport, ct);
            string[] responseLines = rawResponseHeaders.Split(new[] { "\r\n" }, StringSplitOptions.None);
            string[] statusParts = responseLines[0].Split(new[] { ' ' }, 3);
            if (statusParts.Length < 2 ||
                (statusParts[0] != "HTTP/1.1" && statusParts[0] != "HTTP/1.0") ||
                !int.TryParse(statusParts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int status))
            {
                return StreamEnd.Closed;
            }
            ThrowTerminalStatus(status);
            if (status == 403 &&
                request.Headers.Authorization?.Parameter is string bearer &&
                await _apiClient.ProbeAuthMeForZoneForbiddenAsync(uri, bearer, ct))
            {
                throw new ApiException(HttpStatusCode.Forbidden, "network_zone_forbidden", "Network zone forbidden");
            }
            if (status is 200 or 406 or 502)
            {
                return StreamEnd.HandshakeRejected;
            }
            if (status != 101 ||
                !HasResponseHeader(responseLines, "Upgrade", "websocket", StringComparison.OrdinalIgnoreCase) ||
                !HasResponseHeader(responseLines, "Connection", "Upgrade", StringComparison.OrdinalIgnoreCase) ||
                !HasResponseHeader(responseLines, "Sec-WebSocket-Accept", ComputeWebSocketAccept(wsKey), StringComparison.Ordinal))
            {
                return StreamEnd.Closed;
            }

            var messageBuffer = new List<byte>();
            bool readingText = false;
            bool ready = false;
            while (!ct.IsCancellationRequested)
            {
                (byte Opcode, bool Fin, byte[] Payload)? frame = await ReadWebSocketFrameAsync(transport, ct);
                if (!frame.HasValue)
                {
                    break;
                }

                (byte opcode, bool fin, byte[] payload) = frame.Value;
                if (opcode == 0x8)
                {
                    await SendMaskedFrameAsync(transport, 0x8, payload, ct);
                    break;
                }
                if (opcode == 0x9)
                {
                    if (ready)
                    {
                        watchdog.CancelAfter(WatchdogTimeout);
                    }
                    await SendMaskedFrameAsync(transport, 0xA, payload, ct);
                    continue;
                }
                if (opcode == 0xA)
                {
                    continue;
                }
                if ((!readingText && opcode != 0x1) || (readingText && opcode != 0x0))
                {
                    throw new InvalidDataException("Unexpected WebSocket data frame");
                }
                if (messageBuffer.Count + payload.Length > MaxWebSocketPayloadBytes)
                {
                    throw new InvalidDataException("WebSocket message exceeds 1 MiB limit");
                }
                messageBuffer.AddRange(payload);
                readingText = !fin;
                if (fin)
                {
                    byte[] text = messageBuffer.ToArray();
                    ServerEventMessage? message = JsonSerializer.Deserialize<ServerEventMessage>(text, ApiClient.JsonOptions);
                    messageBuffer.Clear();
                    if (message is not null && HandleServerHello(message, () => Encoding.UTF8.GetString(text)))
                    {
                        continue;
                    }
                    if (message is not null && receive(message))
                    {
                        ready = true;
                        watchdog.CancelAfter(WatchdogTimeout);
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            return StreamEnd.Closed;
        }

        private static bool HasResponseHeader(string[] lines, string name, string expected, StringComparison comparison)
        {
            foreach (string line in lines.Skip(1))
            {
                int colon = line.IndexOf(':');
                if (colon > 0 && string.Equals(line.Substring(0, colon), name, StringComparison.OrdinalIgnoreCase) &&
                    line.Substring(colon + 1).Split(',').Any(value => string.Equals(value.Trim(), expected, comparison)))
                {
                    return true;
                }
            }
            return false;
        }

        private void SetState(LiveConnectionState state)
        {
            int live = (state == LiveConnectionState.ConnectedSse || state == LiveConnectionState.ConnectedWs) ? 1 : 0;
            Interlocked.Exchange(ref _isConnectedLive, live);
            ConnectionStateChanged?.Invoke(this, state);
        }

        private static async Task<string> ReadHttpHeadersAsync(Stream stream, CancellationToken ct)
        {
            var bytes = new List<byte>();
            byte[] one = new byte[1];
            while (bytes.Count < 16384)
            {
                int n = await stream.ReadAsync(one, 0, 1, ct);
                if (n <= 0)
                {
                    break;
                }
                bytes.Add(one[0]);
                int count = bytes.Count;
                if (count >= 4 &&
                    bytes[count - 4] == '\r' &&
                    bytes[count - 3] == '\n' &&
                    bytes[count - 2] == '\r' &&
                    bytes[count - 1] == '\n')
                {
                    break;
                }
            }
            return Encoding.ASCII.GetString(bytes.ToArray());
        }

        private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
        {
            int total = 0;
            while (total < count)
            {
                int n = await stream.ReadAsync(buffer, offset + total, count - total, ct);
                if (n <= 0)
                {
                    return false;
                }
                total += n;
            }
            return true;
        }

        private static async Task SendMaskedFrameAsync(Stream stream, byte opcode, byte[] payload, CancellationToken ct)
        {
            byte[] mask = new byte[4];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(mask);
            }

            var frame = new List<byte>(6 + payload.Length)
            {
                (byte)(0x80 | (opcode & 0x0F)),
                (byte)(0x80 | Math.Min(payload.Length, 125)),
            };
            frame.AddRange(mask);
            for (int i = 0; i < Math.Min(payload.Length, 125); i++)
            {
                frame.Add((byte)(payload[i] ^ mask[i % 4]));
            }
            byte[] raw = frame.ToArray();
            await stream.WriteAsync(raw, 0, raw.Length, ct);
            await stream.FlushAsync(ct);
        }
    }
}
