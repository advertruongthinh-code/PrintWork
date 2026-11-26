using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace PrintWork.Core.Services
{
    public interface IThumbnailTransport
    {
        Task<ThumbnailFetchResponse> GetDropzoneThumbnailAsync(
            string relPath,
            string thumbKey,
            string? view = null,
            string? ifNoneMatch = null,
            CancellationToken ct = default);

        Task<ThumbnailFetchResponse> GetOrderThumbnailAsync(
            long orderId,
            string thumbKey,
            int? version = null,
            string? view = null,
            string? ifNoneMatch = null,
            CancellationToken ct = default);
    }

    public sealed class ApiClientThumbnailTransport : IThumbnailTransport
    {
        private readonly ApiClient _apiClient;

        public ApiClientThumbnailTransport(ApiClient apiClient)
        {
            _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        }

        public Task<ThumbnailFetchResponse> GetDropzoneThumbnailAsync(
            string relPath,
            string thumbKey,
            string? view = null,
            string? ifNoneMatch = null,
            CancellationToken ct = default)
            => _apiClient.GetDropzoneThumbnailAsync(relPath, thumbKey, view, ifNoneMatch, ct);

        public Task<ThumbnailFetchResponse> GetOrderThumbnailAsync(
            long orderId,
            string thumbKey,
            int? version = null,
            string? view = null,
            string? ifNoneMatch = null,
            CancellationToken ct = default)
            => _apiClient.GetOrderThumbnailAsync(orderId, thumbKey, version, view, ifNoneMatch, ct);
    }

    public enum ThumbnailTargetKind
    {
        Dropzone = 0,
        Order = 1,
    }

    public enum ThumbnailPriority
    {
        Grid = 0,
        Detail = 1,
    }

    public enum ThumbnailLoadState
    {
        Ready = 0,
        Missing = 1,
        KeyChanged = 2,
        Unsupported = 3,
        Failed = 4,
        Unavailable = 5,
        Cancelled = 6,
    }

    public sealed class ThumbnailRequest
    {
        public ThumbnailRequest(
            string key,
            ThumbnailTargetKind kind,
            ThumbnailPriority priority,
            string? relPath = null,
            long? orderId = null,
            int? fileVersion = null)
        {
            Key = key;
            Kind = kind;
            Priority = priority;
            RelPath = relPath;
            OrderId = orderId;
            FileVersion = fileVersion;
        }

        public string Key { get; }
        public ThumbnailTargetKind Kind { get; }
        public ThumbnailPriority Priority { get; }
        public string? RelPath { get; }
        public long? OrderId { get; }
        public int? FileVersion { get; }
    }

    public sealed class ThumbnailResult
    {
        private ThumbnailResult(ThumbnailLoadState state, byte[]? bytes)
        {
            State = state;
            Bytes = bytes;
        }

        public ThumbnailLoadState State { get; }
        public byte[]? Bytes { get; }

        public static ThumbnailResult Ready(byte[] bytes) => new(ThumbnailLoadState.Ready, bytes);
        public static ThumbnailResult FromState(ThumbnailLoadState state) => new(state, null);
    }

    public sealed class ThumbnailFetchScheduler : IDisposable
    {
        public const int GridMaxConcurrency = 3;
        public const int DetailMaxConcurrency = 1;
        private const int MaxPollAttempts = 12;

        private readonly IThumbnailTransport _transport;
        private readonly ThumbnailByteCacheService _byteCache;
        private readonly Func<DateTimeOffset> _clock;
        private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
        private readonly SemaphoreSlim _gridSemaphore = new(GridMaxConcurrency, GridMaxConcurrency);
        private readonly SemaphoreSlim _detailSemaphore = new(DetailMaxConcurrency, DetailMaxConcurrency);
        private readonly Dictionary<string, FlightState> _inFlight = new(StringComparer.Ordinal);
        private readonly object _scopeLock = new();

        private CancellationTokenSource _scopeCts = new();
        private long _scopeGeneration;
        private DateTimeOffset _unavailableUntilUtc = DateTimeOffset.MinValue;
        private bool _disposed;

        public ThumbnailFetchScheduler(
            IThumbnailTransport transport,
            ThumbnailByteCacheService byteCache,
            Func<DateTimeOffset>? clock = null,
            Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _byteCache = byteCache ?? throw new ArgumentNullException(nameof(byteCache));
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _delayAsync = delayAsync ?? ((span, token) => Task.Delay(span, token));
        }

        public event EventHandler<ThumbnailRequest>? KeyChangedDetected;

        public void ResetScope(Guid? deploymentId, string? username)
        {
            CancellationTokenSource oldCts;
            lock (_scopeLock)
            {
                if (_disposed)
                {
                    return;
                }
                _scopeGeneration++;
                oldCts = _scopeCts;
                _scopeCts = new CancellationTokenSource();
                _unavailableUntilUtc = DateTimeOffset.MinValue;
                _inFlight.Clear();
            }

            try
            {
                oldCts.Cancel();
            }
            finally
            {
                oldCts.Dispose();
            }

            _byteCache.SetScope(deploymentId, username);
        }

        public async Task<ThumbnailResult> FetchAsync(ThumbnailRequest request, CancellationToken ct = default)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }
            if (string.IsNullOrWhiteSpace(request.Key) || !ThumbnailByteCacheService.IsValidKey(request.Key))
            {
                return ThumbnailResult.FromState(ThumbnailLoadState.Missing);
            }
            if (ct.IsCancellationRequested)
            {
                return ThumbnailResult.FromState(ThumbnailLoadState.Cancelled);
            }

            if (_byteCache.TryGet(request.Key, out byte[] cached))
            {
                return ThumbnailResult.Ready(cached);
            }

            if (IsUnavailableCircuitOpen())
            {
                return ThumbnailResult.FromState(ThumbnailLoadState.Unavailable);
            }

            FlightState flight;
            long generation;
            lock (_scopeLock)
            {
                if (_disposed)
                {
                    return ThumbnailResult.FromState(ThumbnailLoadState.Cancelled);
                }
                generation = _scopeGeneration;
                string flightKey = $"{generation}:{request.Priority}:{request.Key}";
                if (!_inFlight.TryGetValue(flightKey, out flight!))
                {
                    flight = new FlightState(flightKey, CancellationTokenSource.CreateLinkedTokenSource(_scopeCts.Token));
                    _inFlight[flightKey] = flight;
                    flight.ActiveWaiters++;
                    flight.Task = ExecuteSingleFlightAsync(flight, request, generation);
                }
                else
                {
                    flight.ActiveWaiters++;
                }
            }

            var cancelTcs = new TaskCompletionSource<ThumbnailResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration reg = ct.Register(
                () => cancelTcs.TrySetResult(ThumbnailResult.FromState(ThumbnailLoadState.Cancelled)));
            try
            {
                Task<ThumbnailResult> completed = await Task.WhenAny(flight.Task!, cancelTcs.Task).ConfigureAwait(false);
                return await completed.ConfigureAwait(false);
            }
            finally
            {
                bool shouldCancelFlight = false;
                lock (_scopeLock)
                {
                    flight.ActiveWaiters--;
                    if (flight.ActiveWaiters <= 0 && !flight.Task!.IsCompleted)
                    {
                        _inFlight.Remove(flight.FlightKey);
                        shouldCancelFlight = true;
                    }
                }
                if (shouldCancelFlight)
                {
                    try
                    {
                        flight.Cts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Flight already completed and disposed its CTS.
                    }
                }
            }
        }

        private async Task<ThumbnailResult> ExecuteSingleFlightAsync(
            FlightState flight,
            ThumbnailRequest request,
            long generation)
        {
            CancellationToken flightToken = flight.Cts.Token;
            try
            {
                SemaphoreSlim semaphore = request.Priority == ThumbnailPriority.Detail
                    ? _detailSemaphore
                    : _gridSemaphore;
                string? view = request.Priority == ThumbnailPriority.Detail ? "detail" : null;

                for (int attempt = 1; attempt <= MaxPollAttempts; attempt++)
                {
                    if (flightToken.IsCancellationRequested || IsScopeChanged(generation))
                    {
                        return ThumbnailResult.FromState(ThumbnailLoadState.Cancelled);
                    }
                    if (_byteCache.TryGet(request.Key, out byte[] cached))
                    {
                        return ThumbnailResult.Ready(cached);
                    }
                    if (IsUnavailableCircuitOpen())
                    {
                        return ThumbnailResult.FromState(ThumbnailLoadState.Unavailable);
                    }

                    await semaphore.WaitAsync(flightToken).ConfigureAwait(false);
                    ThumbnailFetchResponse resp;
                    try
                    {
                        if (flightToken.IsCancellationRequested || IsScopeChanged(generation))
                        {
                            return ThumbnailResult.FromState(ThumbnailLoadState.Cancelled);
                        }
                        resp = await SendTransportRequestAsync(request, view, flightToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        semaphore.Release();
                    }

                    switch (resp.Status)
                    {
                        case ThumbnailFetchStatus.Ok:
                            if (resp.Bytes.Length > 0 && !IsScopeChanged(generation))
                            {
                                _byteCache.Put(request.Key, resp.Bytes);
                                return ThumbnailResult.Ready(resp.Bytes);
                            }
                            return ThumbnailResult.FromState(ThumbnailLoadState.Failed);

                        case ThumbnailFetchStatus.Pending:
                        case ThumbnailFetchStatus.QueueFull:
                        {
                            if (attempt == MaxPollAttempts)
                            {
                                return ThumbnailResult.FromState(
                                    resp.Status == ThumbnailFetchStatus.QueueFull
                                        ? ThumbnailLoadState.Unavailable
                                        : ThumbnailLoadState.Failed);
                            }
                            int minDelaySecs = attempt <= 4 ? 2 : 8;
                            int delaySecs = Math.Max(resp.RetryAfterSeconds ?? 0, minDelaySecs);
                            await _delayAsync(TimeSpan.FromSeconds(delaySecs), flightToken).ConfigureAwait(false);
                            break;
                        }

                        case ThumbnailFetchStatus.Unavailable:
                        {
                            int breakerSecs = Math.Max(30, resp.RetryAfterSeconds ?? 0);
                            lock (_scopeLock)
                            {
                                _unavailableUntilUtc = _clock().AddSeconds(breakerSecs);
                            }
                            return ThumbnailResult.FromState(ThumbnailLoadState.Unavailable);
                        }

                        case ThumbnailFetchStatus.KeyChanged:
                            KeyChangedDetected?.Invoke(this, request);
                            return ThumbnailResult.FromState(ThumbnailLoadState.KeyChanged);

                        case ThumbnailFetchStatus.Missing:
                        case ThumbnailFetchStatus.Forbidden:
                            return ThumbnailResult.FromState(ThumbnailLoadState.Missing);

                        case ThumbnailFetchStatus.UnsupportedFormat:
                            return ThumbnailResult.FromState(ThumbnailLoadState.Unsupported);

                        case ThumbnailFetchStatus.DecodeFailed:
                        case ThumbnailFetchStatus.Error:
                        default:
                            return ThumbnailResult.FromState(ThumbnailLoadState.Failed);
                    }
                }

                return ThumbnailResult.FromState(ThumbnailLoadState.Failed);
            }
            catch (OperationCanceledException)
            {
                return ThumbnailResult.FromState(ThumbnailLoadState.Cancelled);
            }
            catch
            {
                return ThumbnailResult.FromState(ThumbnailLoadState.Failed);
            }
            finally
            {
                lock (_scopeLock)
                {
                    if (_inFlight.TryGetValue(flight.FlightKey, out FlightState? cur) && ReferenceEquals(cur, flight))
                    {
                        _inFlight.Remove(flight.FlightKey);
                    }
                }
                flight.Cts.Dispose();
            }
        }

        private sealed class FlightState
        {
            public FlightState(string flightKey, CancellationTokenSource cts)
            {
                FlightKey = flightKey;
                Cts = cts;
            }

            public string FlightKey { get; }
            public CancellationTokenSource Cts { get; }
            public int ActiveWaiters { get; set; }
            public Task<ThumbnailResult>? Task { get; set; }
        }

        private Task<ThumbnailFetchResponse> SendTransportRequestAsync(
            ThumbnailRequest request,
            string? view,
            CancellationToken ct)
        {
            if (request.Kind == ThumbnailTargetKind.Dropzone)
            {
                return _transport.GetDropzoneThumbnailAsync(
                    request.RelPath ?? string.Empty,
                    request.Key,
                    view,
                    null,
                    ct);
            }
            return _transport.GetOrderThumbnailAsync(
                request.OrderId ?? 0,
                request.Key,
                request.FileVersion,
                view,
                null,
                ct);
        }

        private bool IsScopeChanged(long generation)
        {
            lock (_scopeLock)
            {
                return _disposed || generation != _scopeGeneration;
            }
        }

        private bool IsUnavailableCircuitOpen()
        {
            lock (_scopeLock)
            {
                return _clock() < _unavailableUntilUtc;
            }
        }

        public void Dispose()
        {
            CancellationTokenSource cts;
            lock (_scopeLock)
            {
                if (_disposed)
                {
                    return;
                }
                _disposed = true;
                _scopeGeneration++;
                cts = _scopeCts;
                _inFlight.Clear();
            }

            try
            {
                cts.Cancel();
            }
            finally
            {
                cts.Dispose();
            }
            _gridSemaphore.Dispose();
            _detailSemaphore.Dispose();
        }
    }
}
