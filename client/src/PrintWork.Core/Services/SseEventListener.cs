using System;
using System.Collections.Generic;
using System.IO;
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

    public sealed class SseEventListener : IDisposable
    {
        public static readonly int[] BackoffDelaysSeconds = { 2, 5, 15, 30 };
        private const int MaxWebSocketPayloadBytes = 1024 * 1024;
        private static readonly TimeSpan WatchdogTimeout = TimeSpan.FromSeconds(65);

        private readonly LocalConfigStore _configStore;
        private readonly ApiClient _apiClient;
        private readonly HttpMessageHandler? _customHandler;
        private readonly object _stateLock = new();
        private CancellationTokenSource? _cts;
        private Task? _runTask;
        private Task? _pollTask;
        private int _isConnectedLive;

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

        public void Start()
        {
            lock (_stateLock)
            {
                if (_cts is not null)
                {
                    return;
                }
                _cts = new CancellationTokenSource();
                CancellationToken token = _cts.Token;
                _runTask = Task.Run(() => RunLoopAsync(token), token);
                _pollTask = Task.Run(() => FallbackPollLoopAsync(token), token);
            }
        }

        public async Task StopAsync()
        {
            CancellationTokenSource? cts;
            Task? runTask;
            Task? pollTask;
            lock (_stateLock)
            {
                cts = _cts;
                runTask = _runTask;
                pollTask = _pollTask;
                _cts = null;
                _runTask = null;
                _pollTask = null;
            }
            if (cts is null)
            {
                return;
            }
            cts.Cancel();
            try
            {
                if (runTask is not null)
                {
                    await runTask;
                }
            }
            catch
            {
                // Ignore cancellation exceptions on stop.
            }
            try
            {
                if (pollTask is not null)
                {
                    await pollTask;
                }
            }
            catch
            {
                // Ignore cancellation exceptions on stop.
            }
            cts.Dispose();
            SetState(LiveConnectionState.Disconnected);
        }

        public void Dispose()
        {
            CancellationTokenSource? cts;
            lock (_stateLock)
            {
                cts = _cts;
                _cts = null;
                _runTask = null;
                _pollTask = null;
            }
            cts?.Cancel();
            cts?.Dispose();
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

            byte[]? maskKey = null;
            if (masked)
            {
                maskKey = new byte[4];
                if (!await ReadExactAsync(stream, maskKey, 0, 4, ct))
                {
                    return null;
                }
            }

            byte[] payload = new byte[(int)len];
            if (len > 0 && !await ReadExactAsync(stream, payload, 0, (int)len, ct))
            {
                return null;
            }

            if (masked && maskKey is not null)
            {
                for (int i = 0; i < payload.Length; i++)
                {
                    payload[i] ^= maskKey[i % 4];
                }
            }

            return (opcode, fin, payload);
        }

        private async Task FallbackPollLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                if (Volatile.Read(ref _isConnectedLive) == 0)
                {
                    FallbackPollRequested?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        private async Task RunLoopAsync(CancellationToken ct)
        {
            int attempt = 0;
            bool forceWsNext = false;

            while (!ct.IsCancellationRequested)
            {
                ClientConfig cfg = _configStore.LoadConfig();
                bool useWs = forceWsNext || string.Equals(cfg.EventsTransport, "ws", StringComparison.OrdinalIgnoreCase);

                SetState(LiveConnectionState.Connecting);
                bool wasConnected = false;

                try
                {
                    if (useWs)
                    {
                        wasConnected = await RunManagedWebSocketAsync(cfg, ct);
                    }
                    else
                    {
                        (bool connected, bool fallbackWs) = await RunSseAsync(ct);
                        wasConnected = connected;
                        if (fallbackWs)
                        {
                            forceWsNext = true;
                            attempt = 0;
                            continue;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _configStore.LogWarning($"Event stream error ({(useWs ? "ws" : "sse")}): {ex.Message}");
                }

                SetState(LiveConnectionState.Disconnected);
                if (ct.IsCancellationRequested || string.IsNullOrWhiteSpace(_apiClient.BearerToken))
                {
                    break;
                }

                if (wasConnected)
                {
                    attempt = 0;
                }

                int delaySecs = BackoffDelaysSeconds[Math.Min(attempt, BackoffDelaysSeconds.Length - 1)];
                attempt++;
                await Task.Delay(TimeSpan.FromSeconds(delaySecs), ct);
            }
        }

        private async Task<(bool Connected, bool FallbackToWs)> RunSseAsync(CancellationToken ct)
        {
            using HttpClient sseClient = _customHandler is null
                ? new HttpClient(CertificatePinValidator.CreatePinnedHandler(_configStore), disposeHandler: true)
                {
                    Timeout = Timeout.InfiniteTimeSpan,
                }
                : new HttpClient(_customHandler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

            using HttpRequestMessage req = _apiClient.CreateAuthorizedRequest(HttpMethod.Get, "/api/events");
            req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");

            using HttpResponseMessage resp = await sseClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)resp.StatusCode == 426)
            {
                UpgradeRequired?.Invoke(this, "client_upgrade_required");
                return (false, false);
            }
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                _apiClient.InvalidateSession("session_expired");
                return (false, false);
            }
            if (resp.StatusCode == HttpStatusCode.NotAcceptable || resp.StatusCode == HttpStatusCode.UpgradeRequired)
            {
                return (false, true);
            }
            resp.EnsureSuccessStatusCode();

            SetState(LiveConnectionState.ConnectedSse);
            using Stream stream = await resp.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            using CancellationTokenRegistration cancelReg = ct.Register(() =>
            {
                try { resp.Dispose(); } catch { }
            });

            while (!ct.IsCancellationRequested)
            {
                Task<string?> readTask = reader.ReadLineAsync();
                Task watchdog = Task.Delay(WatchdogTimeout, ct);
                Task done = await Task.WhenAny(readTask, watchdog);
                if (done != readTask)
                {
                    ct.ThrowIfCancellationRequested();
                    throw new TimeoutException("SSE keepalive watchdog expired");
                }

                string? line = await readTask;
                if (line is null)
                {
                    break;
                }

                try
                {
                    ServerEventMessage? msg = ParseSseLine(line);
                    if (msg is not null)
                    {
                        EventReceived?.Invoke(this, msg);
                    }
                }
                catch (Exception ex)
                {
                    _configStore.LogWarning($"Failed to parse SSE line: {ex.Message}");
                }
            }

            return (true, false);
        }

        private async Task<bool> RunManagedWebSocketAsync(ClientConfig cfg, CancellationToken ct)
        {
            var baseUri = new Uri(cfg.ServerBaseUrl);
            bool useTls = string.Equals(baseUri.Scheme, "https", StringComparison.OrdinalIgnoreCase);
            int port = baseUri.IsDefaultPort ? (useTls ? 443 : 80) : baseUri.Port;

            using var tcp = new TcpClient();
            using CancellationTokenRegistration tcpReg = ct.Register(() =>
            {
                try { tcp.Close(); } catch { }
            });

            Task connectTask = tcp.ConnectAsync(baseUri.Host, port);
            Task connectCompleted = await Task.WhenAny(connectTask, Task.Delay(TimeSpan.FromSeconds(15), ct));
            if (connectCompleted != connectTask)
            {
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException("WebSocket TCP connect timed out");
            }
            await connectTask;

            Stream transport = tcp.GetStream();
            if (useTls)
            {
                var ssl = new SslStream(
                    transport,
                    leaveInnerStreamOpen: false,
                    (_, cert, _, errors) => CertificatePinValidator.ValidateCertificate(baseUri.Authority, cfg, cert, errors));
                await ssl.AuthenticateAsClientAsync(baseUri.Host, null, SslProtocols.Tls12, checkCertificateRevocation: false);
                transport = ssl;
            }

            using (transport)
            using (ct.Register(() =>
            {
                try { transport.Dispose(); } catch { }
            }))
            {
                byte[] keyBytes = new byte[16];
                using (var rng = RandomNumberGenerator.Create())
                {
                    rng.GetBytes(keyBytes);
                }
                string wsKey = Convert.ToBase64String(keyBytes);

                var sb = new StringBuilder();
                sb.Append("GET /api/events HTTP/1.1\r\n");
                sb.Append($"Host: {baseUri.Authority}\r\n");
                sb.Append("Upgrade: websocket\r\n");
                sb.Append("Connection: Upgrade\r\n");
                sb.Append($"Sec-WebSocket-Key: {wsKey}\r\n");
                sb.Append("Sec-WebSocket-Version: 13\r\n");
                sb.Append($"X-PrintWork-Client-Version: {_apiClient.ClientVersion}\r\n");
                if (!string.IsNullOrWhiteSpace(cfg.DeviceId))
                {
                    sb.Append($"X-PrintWork-Device-Id: {cfg.DeviceId.Trim()}\r\n");
                }
                if (!string.IsNullOrWhiteSpace(_apiClient.BearerToken))
                {
                    sb.Append($"Authorization: Bearer {_apiClient.BearerToken}\r\n");
                }
                sb.Append("\r\n");

                byte[] handshakeBytes = Encoding.ASCII.GetBytes(sb.ToString());
                await transport.WriteAsync(handshakeBytes, 0, handshakeBytes.Length, ct);
                await transport.FlushAsync(ct);

                string statusAndHeaders = await ReadHttpHeadersAsync(transport, ct);
                if (statusAndHeaders.StartsWith("HTTP/1.1 426", StringComparison.OrdinalIgnoreCase))
                {
                    UpgradeRequired?.Invoke(this, "client_upgrade_required");
                    return false;
                }
                if (statusAndHeaders.StartsWith("HTTP/1.1 401", StringComparison.OrdinalIgnoreCase))
                {
                    _apiClient.InvalidateSession("session_expired");
                    return false;
                }
                if (!statusAndHeaders.Contains(" 101 "))
                {
                    throw new IOException("WebSocket handshake rejected: " + statusAndHeaders.Split('\r')[0]);
                }

                string expectedAccept = ComputeWebSocketAccept(wsKey);
                if (!statusAndHeaders.Contains(expectedAccept))
                {
                    throw new IOException("Invalid Sec-WebSocket-Accept header");
                }

                SetState(LiveConnectionState.ConnectedWs);
                var messageBuffer = new List<byte>();

                while (!ct.IsCancellationRequested)
                {
                    Task<(byte Opcode, bool Fin, byte[] Payload)?> readTask = ReadWebSocketFrameAsync(transport, ct);
                    Task watchdog = Task.Delay(WatchdogTimeout, ct);
                    Task done = await Task.WhenAny(readTask, watchdog);
                    if (done != readTask)
                    {
                        ct.ThrowIfCancellationRequested();
                        throw new TimeoutException("WebSocket keepalive watchdog expired");
                    }

                    (byte Opcode, bool Fin, byte[] Payload)? frame = await readTask;
                    if (!frame.HasValue)
                    {
                        break;
                    }

                    byte opcode = frame.Value.Opcode;
                    if (opcode == 0x8)
                    {
                        await SendMaskedFrameAsync(transport, 0x8, Array.Empty<byte>(), ct);
                        break;
                    }
                    if (opcode == 0x9)
                    {
                        await SendMaskedFrameAsync(transport, 0xA, frame.Value.Payload, ct);
                        continue;
                    }
                    if (opcode == 0xA)
                    {
                        continue;
                    }

                    if (opcode == 0x1 || opcode == 0x0)
                    {
                        if (messageBuffer.Count + frame.Value.Payload.Length > MaxWebSocketPayloadBytes)
                        {
                            throw new InvalidDataException("WebSocket message exceeds 1 MiB limit");
                        }
                        messageBuffer.AddRange(frame.Value.Payload);
                        if (frame.Value.Fin)
                        {
                            string json = Encoding.UTF8.GetString(messageBuffer.ToArray());
                            messageBuffer.Clear();
                            ServerEventMessage? parsed = JsonSerializer.Deserialize<ServerEventMessage>(json, ApiClient.JsonOptions);
                            if (parsed is not null)
                            {
                                EventReceived?.Invoke(this, parsed);
                            }
                        }
                    }
                }
            }

            return true;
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
