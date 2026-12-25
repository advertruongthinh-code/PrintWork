using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading;
using System.Threading.Tasks;

namespace PrintWork.Core.Services
{
    public sealed class WorkshopObserverScope : IEquatable<WorkshopObserverScope>
    {
        public WorkshopObserverScope(Guid deploymentId, long sessionId, string username)
        {
            if (deploymentId == Guid.Empty)
            {
                throw new ArgumentException("Deployment ID must not be empty.", nameof(deploymentId));
            }
            if (sessionId <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sessionId), "Session ID must be positive.");
            }
            if (string.IsNullOrWhiteSpace(username))
            {
                throw new ArgumentException("Username must not be empty.", nameof(username));
            }

            DeploymentId = deploymentId;
            SessionId = sessionId;
            Username = username.Trim().ToLowerInvariant();
        }

        public Guid DeploymentId { get; }
        public long SessionId { get; }
        public string Username { get; }

        public bool Equals(WorkshopObserverScope? other)
        {
            return other is not null &&
                DeploymentId == other.DeploymentId &&
                SessionId == other.SessionId &&
                string.Equals(Username, other.Username, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj) => Equals(obj as WorkshopObserverScope);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = DeploymentId.GetHashCode();
                hash = (hash * 397) ^ SessionId.GetHashCode();
                hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(Username);
                return hash;
            }
        }
    }

    public sealed class ObservedWorkshopOrder
    {
        public ObservedWorkshopOrder(
            long orderId,
            string printerKey,
            string fileRelPath,
            int fileVersion,
            string? fileGeneration = null)
        {
            if (string.IsNullOrWhiteSpace(printerKey))
            {
                throw new ArgumentException("Printer key must not be empty.", nameof(printerKey));
            }
            if (string.IsNullOrWhiteSpace(fileRelPath))
            {
                throw new ArgumentException("File relative path must not be empty.", nameof(fileRelPath));
            }

            OrderId = orderId;
            PrinterKey = printerKey.Trim();
            FileRelPath = fileRelPath.Trim();
            FileVersion = fileVersion;
            FileGeneration = fileGeneration;
        }

        public long OrderId { get; }
        public string PrinterKey { get; }
        public string FileRelPath { get; }
        public int FileVersion { get; }
        public string? FileGeneration { get; }

        internal bool HasSameFileIdentity(ObservedWorkshopOrder other)
        {
            return OrderId == other.OrderId &&
                string.Equals(PrinterKey, other.PrinterKey, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(FileRelPath, other.FileRelPath, StringComparison.Ordinal) &&
                FileVersion == other.FileVersion &&
                string.Equals(FileGeneration, other.FileGeneration, StringComparison.Ordinal);
        }
    }

    public enum WorkshopWatcherState
    {
        Idle = 0,
        Watching = 1,
        Faulted = 2,
    }

    public sealed class WorkshopFileReadinessEventArgs : EventArgs
    {
        public WorkshopFileReadinessEventArgs(
            WorkshopObserverScope scope,
            long orderId,
            string printerKey,
            string fileRelPath,
            int fileVersion,
            string? fileGeneration,
            LocalSmbCheckResult result)
        {
            Scope = scope;
            OrderId = orderId;
            PrinterKey = printerKey;
            FileRelPath = fileRelPath;
            FileVersion = fileVersion;
            FileGeneration = fileGeneration;
            Result = result;
        }

        public WorkshopObserverScope Scope { get; }
        public long OrderId { get; }
        public string PrinterKey { get; }
        public string FileRelPath { get; }
        public int FileVersion { get; }
        public string? FileGeneration { get; }
        public LocalSmbCheckResult Result { get; }
        public bool IsReady => Result == LocalSmbCheckResult.Exists;
    }

    public sealed class WorkshopWatcherStateChangedEventArgs : EventArgs
    {
        public WorkshopWatcherStateChangedEventArgs(string printerKey, WorkshopWatcherState state, string? errorMessage)
        {
            PrinterKey = printerKey;
            State = state;
            ErrorMessage = errorMessage;
        }

        public string PrinterKey { get; }
        public WorkshopWatcherState State { get; }
        public string? ErrorMessage { get; }
    }

    internal interface IPrinterDirectoryWatcher : IDisposable
    {
        string RootPath { get; }
        event Action<string?>? FileChanged;
        event Action<Exception?>? ErrorOccurred;
        void Start();
    }

    /// <summary>
    /// Watches configured workshop printer directories via FileSystemWatcher, ignores rsync temp files,
    /// coalesces bursts, verifies paths via LocalSmbProbe, and runs a 30-second fallback poll only while
    /// at least one watcher is faulted.
    /// </summary>
    public sealed class WorkshopFileObserver : IDisposable
    {
        public static readonly TimeSpan DefaultFallbackPollInterval = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan DefaultDebounceWindow = TimeSpan.FromMilliseconds(250);

        private readonly Func<string, string, CancellationToken, Task<LocalSmbCheckResult>> _probeFileAsync;
        private readonly TimeSpan _debounceWindow;
        private readonly TimeSpan _fallbackPollInterval;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly Func<string, IPrinterDirectoryWatcher> _watcherFactory;

        private readonly object _lock = new();
        private readonly Dictionary<string, RootEntry> _roots = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<long, ObservedWorkshopOrder> _orders = new();

        private WorkshopObserverScope? _scope;
        private ScopedCts? _sessionCts;
        private CancellationTokenSource? _fallbackCts;
        private bool _fallbackLoopActive;
        private long _generation;
        private bool _disposed;

        public WorkshopFileObserver(
            ILocalSmbProbe smbProbe,
            TimeSpan? debounceWindow = null,
            TimeSpan? fallbackPollInterval = null)
            : this(
                smbProbe is LocalSmbProbe concrete
                    ? (Func<string, string, CancellationToken, Task<LocalSmbCheckResult>>)((root, relPath, ct) =>
                        concrete.ProbeFileUnderRootAsync(root, relPath, null, ct))
                    : (smbProbe is null
                        ? throw new ArgumentNullException(nameof(smbProbe))
                        : (_, relPath, ct) => smbProbe.CheckFileExistsAsync(relPath, null, ct)),
                debounceWindow,
                fallbackPollInterval,
                delay: null,
                watcherFactory: null)
        {
        }

        public WorkshopFileObserver(
            Func<string, string, CancellationToken, Task<LocalSmbCheckResult>> probeFileAsync,
            TimeSpan? debounceWindow = null,
            TimeSpan? fallbackPollInterval = null,
            Func<TimeSpan, CancellationToken, Task>? delay = null)
            : this(probeFileAsync, debounceWindow, fallbackPollInterval, delay, watcherFactory: null)
        {
        }

        internal WorkshopFileObserver(
            Func<string, string, CancellationToken, Task<LocalSmbCheckResult>> probeFileAsync,
            TimeSpan? debounceWindow,
            TimeSpan? fallbackPollInterval,
            Func<TimeSpan, CancellationToken, Task>? delay,
            Func<string, IPrinterDirectoryWatcher>? watcherFactory)
        {
            _probeFileAsync = probeFileAsync ?? throw new ArgumentNullException(nameof(probeFileAsync));
            _debounceWindow = debounceWindow ?? DefaultDebounceWindow;
            _fallbackPollInterval = fallbackPollInterval ?? DefaultFallbackPollInterval;
            if (_debounceWindow < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(debounceWindow), "Debounce window cannot be negative.");
            }
            if (_fallbackPollInterval <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(fallbackPollInterval), "Fallback poll interval must be positive.");
            }

            _delay = delay ?? Task.Delay;
            _watcherFactory = watcherFactory ?? (root => new OsFileSystemPrinterWatcher(root));
        }

        public event EventHandler<WorkshopFileReadinessEventArgs>? FileReadinessChanged;
        public event EventHandler<WorkshopWatcherStateChangedEventArgs>? WatcherStateChanged;

        public bool IsFallbackPollingActive
        {
            get
            {
                lock (_lock)
                {
                    return !_disposed && _fallbackLoopActive;
                }
            }
        }

        public IReadOnlyDictionary<string, WorkshopWatcherState> GetWatcherStates()
        {
            lock (_lock)
            {
                var snapshot = new Dictionary<string, WorkshopWatcherState>(StringComparer.OrdinalIgnoreCase);
                foreach (RootEntry entry in _roots.Values)
                {
                    snapshot[entry.PrinterKey] = entry.State;
                }
                return snapshot;
            }
        }

        public void Configure(WorkshopObserverScope scope, IReadOnlyDictionary<string, string> printerRoots)
        {
            if (scope is null)
            {
                throw new ArgumentNullException(nameof(scope));
            }
            if (printerRoots is null)
            {
                throw new ArgumentNullException(nameof(printerRoots));
            }

            List<IPrinterDirectoryWatcher> oldWatchers;
            ScopedCts? oldSessionCts;
            CancellationTokenSource? oldFallbackCts;
            CancellationTokenSource? newFallbackCts = null;
            long generation;
            var stateEvents = new List<WorkshopWatcherStateChangedEventArgs>();
            var toStart = new List<(RootEntry Entry, IPrinterDirectoryWatcher Watcher)>();

            var validRoots = new List<KeyValuePair<string, string>>();
            foreach (KeyValuePair<string, string> pair in printerRoots)
            {
                if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
                {
                    string normalizedRoot = NormalizeRootPath(pair.Value);
                    if (normalizedRoot.Length > 0)
                    {
                        validRoots.Add(new KeyValuePair<string, string>(pair.Key.Trim(), normalizedRoot));
                    }
                }
            }

            lock (_lock)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(WorkshopFileObserver));
                }

                (oldWatchers, oldSessionCts, oldFallbackCts) = TeardownLocked(clearOrders: !scope.Equals(_scope));
                _scope = scope;
                _sessionCts = new ScopedCts();
                generation = ++_generation;

                foreach (KeyValuePair<string, string> pair in validRoots)
                {
                    _roots[pair.Key] = new RootEntry(pair.Key, pair.Value);
                }
            }

            CancelAndDisposeOld(oldWatchers, oldSessionCts, oldFallbackCts);

            bool hasFaulted = false;
            foreach (KeyValuePair<string, string> pair in validRoots)
            {
                IPrinterDirectoryWatcher? watcher = null;
                string? errorMessage = null;
                try
                {
                    watcher = _watcherFactory(pair.Value);
                    IPrinterDirectoryWatcher captured = watcher;
                    captured.FileChanged += path => OnWatcherFileChanged(generation, pair.Key, captured, path);
                    captured.ErrorOccurred += ex => OnWatcherError(generation, pair.Key, captured, ex);
                }
                catch (Exception ex) when (IsRecoverableWatcherException(ex))
                {
                    errorMessage = ex.Message;
                    SafeDispose(watcher);
                    watcher = null;
                }

                bool registered = false;
                lock (_lock)
                {
                    if (!_disposed && _generation == generation && _roots.TryGetValue(pair.Key, out RootEntry? entry))
                    {
                        if (watcher is not null)
                        {
                            entry.Watcher = watcher;
                            entry.State = WorkshopWatcherState.Watching;
                            toStart.Add((entry, watcher));
                            registered = true;
                        }
                        else
                        {
                            entry.State = WorkshopWatcherState.Faulted;
                            hasFaulted = true;
                            stateEvents.Add(new WorkshopWatcherStateChangedEventArgs(pair.Key, WorkshopWatcherState.Faulted, errorMessage));
                        }
                    }
                }

                if (!registered && watcher is not null)
                {
                    SafeDispose(watcher);
                }
            }

            foreach ((RootEntry entry, IPrinterDirectoryWatcher watcher) in toStart)
            {
                try
                {
                    watcher.Start();
                    lock (_lock)
                    {
                        if (!_disposed && _generation == generation && ReferenceEquals(entry.Watcher, watcher))
                        {
                            stateEvents.Add(new WorkshopWatcherStateChangedEventArgs(entry.PrinterKey, WorkshopWatcherState.Watching, null));
                        }
                    }
                }
                catch (Exception ex) when (IsRecoverableWatcherException(ex))
                {
                    SafeDispose(watcher);
                    lock (_lock)
                    {
                        if (!_disposed && _generation == generation && ReferenceEquals(entry.Watcher, watcher))
                        {
                            entry.Watcher = null;
                            entry.State = WorkshopWatcherState.Faulted;
                            hasFaulted = true;
                            stateEvents.Add(new WorkshopWatcherStateChangedEventArgs(entry.PrinterKey, WorkshopWatcherState.Faulted, ex.Message));
                        }
                    }
                }
            }

            ScopedCts? loopSessionCts = null;
            if (hasFaulted)
            {
                lock (_lock)
                {
                    if (!_disposed && _generation == generation && !_fallbackLoopActive && HasFaultedRootLocked())
                    {
                        newFallbackCts = StartFallbackLoopLocked(out loopSessionCts);
                    }
                }
            }

            EmitStateChanges(stateEvents);

            if (newFallbackCts is not null && loopSessionCts is not null)
            {
                RunBackground(() => RunFallbackLoopAsync(generation, loopSessionCts, newFallbackCts));
            }
        }

        public void SetTrackedOrders(IEnumerable<ObservedWorkshopOrder> orders, bool probeImmediately = true)
        {
            if (orders is null)
            {
                throw new ArgumentNullException(nameof(orders));
            }

            List<ProbeSnapshot>? toProbe = null;
            ScopedCts? sessionCts = null;

            lock (_lock)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(WorkshopFileObserver));
                }

                var nextOrders = new Dictionary<long, ObservedWorkshopOrder>();
                var changedOrderIds = new HashSet<long>();
                foreach (ObservedWorkshopOrder order in orders)
                {
                    if (order is null)
                    {
                        continue;
                    }

                    nextOrders[order.OrderId] = order;
                    if (!_orders.TryGetValue(order.OrderId, out ObservedWorkshopOrder? existing) ||
                        !existing.HasSameFileIdentity(order))
                    {
                        changedOrderIds.Add(order.OrderId);
                    }
                }

                _orders.Clear();
                foreach (KeyValuePair<long, ObservedWorkshopOrder> pair in nextOrders)
                {
                    _orders[pair.Key] = pair.Value;
                }

                if (probeImmediately && _scope is not null && changedOrderIds.Count > 0 && _sessionCts is not null && _sessionCts.TryAcquire())
                {
                    sessionCts = _sessionCts;
                    toProbe = CollectSnapshotsLocked(null, changedOrderIds);
                    if (toProbe.Count == 0)
                    {
                        sessionCts.Release();
                        sessionCts = null;
                    }
                }
            }

            if (toProbe is not null && sessionCts is not null)
            {
                RunBackground(() => ProbeSnapshotsAndReleaseAsync(toProbe, sessionCts, CancellationToken.None));
            }
        }

        public void TrackOrder(ObservedWorkshopOrder order, bool probeImmediately = true)
        {
            if (order is null)
            {
                throw new ArgumentNullException(nameof(order));
            }

            List<ProbeSnapshot>? toProbe = null;
            ScopedCts? sessionCts = null;

            lock (_lock)
            {
                if (_disposed)
                {
                    throw new ObjectDisposedException(nameof(WorkshopFileObserver));
                }

                bool changed = !_orders.TryGetValue(order.OrderId, out ObservedWorkshopOrder? existing) ||
                    !existing.HasSameFileIdentity(order);
                _orders[order.OrderId] = order;

                if (probeImmediately && changed && _scope is not null && _sessionCts is not null && _sessionCts.TryAcquire())
                {
                    sessionCts = _sessionCts;
                    toProbe = CollectSnapshotsLocked(null, new HashSet<long> { order.OrderId });
                    if (toProbe.Count == 0)
                    {
                        sessionCts.Release();
                        sessionCts = null;
                    }
                }
            }

            if (toProbe is not null && sessionCts is not null)
            {
                RunBackground(() => ProbeSnapshotsAndReleaseAsync(toProbe, sessionCts, CancellationToken.None));
            }
        }

        public void UntrackOrder(long orderId)
        {
            lock (_lock)
            {
                _orders.Remove(orderId);
            }
        }

        public async Task ProbeNowAsync(string? printerKey = null, CancellationToken ct = default)
        {
            List<ProbeSnapshot> snapshots;
            ScopedCts? sessionCts = null;
            HashSet<string>? keyFilter = null;
            if (printerKey is not null)
            {
                if (string.IsNullOrWhiteSpace(printerKey))
                {
                    return;
                }
                keyFilter = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { printerKey.Trim() };
            }

            lock (_lock)
            {
                if (_disposed || _scope is null || _sessionCts is null || !_sessionCts.TryAcquire())
                {
                    return;
                }

                sessionCts = _sessionCts;
                snapshots = CollectSnapshotsLocked(keyFilter, orderIdFilter: null);
            }

            await ProbeSnapshotsAndReleaseAsync(snapshots, sessionCts, ct).ConfigureAwait(false);
        }

        public async Task NotifySmbReconnectedAsync(CancellationToken ct = default)
        {
            long generation;
            lock (_lock)
            {
                if (_disposed || _scope is null)
                {
                    return;
                }

                generation = _generation;
            }

            await TryRecoverFaultedWatchersAsync(generation, probeAffectedRoots: false, ct).ConfigureAwait(false);
            await ProbeNowAsync(printerKey: null, ct).ConfigureAwait(false);
        }

        public void Reset()
        {
            List<IPrinterDirectoryWatcher> oldWatchers;
            ScopedCts? oldSessionCts;
            CancellationTokenSource? oldFallbackCts;

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                (oldWatchers, oldSessionCts, oldFallbackCts) = TeardownLocked(clearOrders: true);
                _scope = null;
                _generation++;
            }

            CancelAndDisposeOld(oldWatchers, oldSessionCts, oldFallbackCts);
        }

        public void Dispose()
        {
            List<IPrinterDirectoryWatcher> oldWatchers;
            ScopedCts? oldSessionCts;
            CancellationTokenSource? oldFallbackCts;

            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                (oldWatchers, oldSessionCts, oldFallbackCts) = TeardownLocked(clearOrders: true);
                _scope = null;
                _generation++;
            }

            CancelAndDisposeOld(oldWatchers, oldSessionCts, oldFallbackCts);
        }

        private void OnWatcherFileChanged(long generation, string printerKey, IPrinterDirectoryWatcher source, string? fullPath)
        {
            string rootPath;
            CancellationTokenSource? debounceCts = null;
            CancellationTokenSource? oldDebounceCts;
            ScopedCts? sessionCts = null;
            long debounceVersion;

            lock (_lock)
            {
                if (_disposed || _generation != generation ||
                    !_roots.TryGetValue(printerKey, out RootEntry? entry) ||
                    !ReferenceEquals(entry.Watcher, source))
                {
                    return;
                }

                rootPath = entry.RootPath;
                if (LocalSmbProbe.IsIgnoredRsyncTempName(GetRelativeOrFileName(rootPath, fullPath)))
                {
                    return;
                }

                if (_sessionCts is null || !_sessionCts.TryAcquire())
                {
                    return;
                }

                sessionCts = _sessionCts;
                oldDebounceCts = entry.DebounceCts;
                debounceCts = new CancellationTokenSource();
                debounceVersion = ++entry.DebounceVersion;
                entry.DebounceCts = debounceCts;
            }

            CancelQuietly(oldDebounceCts);
            RunBackground(() => DebouncedProbeAsync(generation, printerKey, debounceVersion, sessionCts, debounceCts));
        }

        private async Task DebouncedProbeAsync(
            long generation,
            string printerKey,
            long debounceVersion,
            ScopedCts sessionCts,
            CancellationTokenSource debounceCts)
        {
            List<ProbeSnapshot>? snapshots = null;
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token, debounceCts.Token);
                if (_debounceWindow > TimeSpan.Zero)
                {
                    await _delay(_debounceWindow, linked.Token).ConfigureAwait(false);
                }

                lock (_lock)
                {
                    if (_disposed || _generation != generation ||
                        !_roots.TryGetValue(printerKey, out RootEntry? entry) ||
                        !ReferenceEquals(entry.DebounceCts, debounceCts) ||
                        entry.DebounceVersion != debounceVersion)
                    {
                        return;
                    }

                    entry.DebounceCts = null;
                    if (sessionCts.TryAcquire())
                    {
                        snapshots = CollectSnapshotsLocked(
                            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { printerKey },
                            orderIdFilter: null);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                debounceCts.Dispose();
                sessionCts.Release();
            }

            if (snapshots is not null)
            {
                await ProbeSnapshotsAndReleaseAsync(snapshots, sessionCts, CancellationToken.None).ConfigureAwait(false);
            }
        }

        private void OnWatcherError(long generation, string printerKey, IPrinterDirectoryWatcher source, Exception? ex)
        {
            IPrinterDirectoryWatcher? brokenWatcher;
            CancellationTokenSource? oldDebounceCts;
            CancellationTokenSource? newFallbackCts = null;
            ScopedCts? loopSessionCts = null;
            ScopedCts? immediateProbeCts = null;
            List<ProbeSnapshot>? immediateSnapshots = null;

            lock (_lock)
            {
                if (_disposed || _generation != generation ||
                    !_roots.TryGetValue(printerKey, out RootEntry? entry) ||
                    !ReferenceEquals(entry.Watcher, source))
                {
                    return;
                }

                brokenWatcher = entry.Watcher;
                entry.Watcher = null;
                oldDebounceCts = entry.DebounceCts;
                entry.DebounceCts = null;
                entry.DebounceVersion++;
                entry.State = WorkshopWatcherState.Faulted;

                if (!_fallbackLoopActive)
                {
                    newFallbackCts = StartFallbackLoopLocked(out loopSessionCts);
                }

                if (_scope is not null && _sessionCts is not null && _sessionCts.TryAcquire())
                {
                    immediateProbeCts = _sessionCts;
                    immediateSnapshots = CollectSnapshotsLocked(
                        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { printerKey },
                        orderIdFilter: null);
                    if (immediateSnapshots.Count == 0)
                    {
                        immediateProbeCts.Release();
                        immediateProbeCts = null;
                    }
                }
            }

            CancelQuietly(oldDebounceCts);
            SafeDispose(brokenWatcher);
            EmitStateChanges(new[]
            {
                new WorkshopWatcherStateChangedEventArgs(printerKey, WorkshopWatcherState.Faulted, ex?.Message),
            });

            if (immediateSnapshots is not null && immediateProbeCts is not null)
            {
                RunBackground(() => ProbeSnapshotsAndReleaseAsync(immediateSnapshots, immediateProbeCts, CancellationToken.None));
            }

            if (newFallbackCts is not null && loopSessionCts is not null)
            {
                RunBackground(() => RunFallbackLoopAsync(generation, loopSessionCts, newFallbackCts));
            }
        }

        private async Task RunFallbackLoopAsync(long generation, ScopedCts sessionCts, CancellationTokenSource fallbackCts)
        {
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token, fallbackCts.Token);
                while (!linked.Token.IsCancellationRequested)
                {
                    await _delay(_fallbackPollInterval, linked.Token).ConfigureAwait(false);
                    if (linked.Token.IsCancellationRequested)
                    {
                        break;
                    }

                    await TryRecoverFaultedWatchersAsync(generation, probeAffectedRoots: true, linked.Token).ConfigureAwait(false);

                    lock (_lock)
                    {
                        if (_disposed || _generation != generation || !HasFaultedRootLocked())
                        {
                            if (ReferenceEquals(_fallbackCts, fallbackCts))
                            {
                                _fallbackLoopActive = false;
                                _fallbackCts = null;
                            }
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when all faulted watchers recover or the observer resets/disposes.
            }
            finally
            {
                lock (_lock)
                {
                    if (ReferenceEquals(_fallbackCts, fallbackCts))
                    {
                        _fallbackLoopActive = false;
                        _fallbackCts = null;
                    }
                }
                fallbackCts.Dispose();
                sessionCts.Release();
            }
        }

        private async Task TryRecoverFaultedWatchersAsync(long generation, bool probeAffectedRoots, CancellationToken ct)
        {
            var faulted = new List<(string PrinterKey, string RootPath)>();
            lock (_lock)
            {
                if (_disposed || _generation != generation)
                {
                    return;
                }

                foreach (RootEntry entry in _roots.Values)
                {
                    if (entry.State == WorkshopWatcherState.Faulted)
                    {
                        faulted.Add((entry.PrinterKey, entry.RootPath));
                    }
                }

                if (faulted.Count == 0)
                {
                    StopFallbackLoopLocked();
                    return;
                }
            }

            var affectedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stateEvents = new List<WorkshopWatcherStateChangedEventArgs>();
            CancellationTokenSource? fallbackToCancel = null;

            foreach ((string printerKey, string rootPath) in faulted)
            {
                ct.ThrowIfCancellationRequested();
                affectedKeys.Add(printerKey);

                IPrinterDirectoryWatcher? watcher = null;
                try
                {
                    watcher = _watcherFactory(rootPath);
                    IPrinterDirectoryWatcher captured = watcher;
                    captured.FileChanged += path => OnWatcherFileChanged(generation, printerKey, captured, path);
                    captured.ErrorOccurred += ex => OnWatcherError(generation, printerKey, captured, ex);
                }
                catch (Exception ex) when (IsRecoverableWatcherException(ex))
                {
                    SafeDispose(watcher);
                    continue;
                }

                bool installed = false;
                lock (_lock)
                {
                    if (!_disposed && _generation == generation &&
                        _roots.TryGetValue(printerKey, out RootEntry? entry) &&
                        string.Equals(entry.RootPath, rootPath, StringComparison.OrdinalIgnoreCase) &&
                        entry.State == WorkshopWatcherState.Faulted)
                    {
                        entry.Watcher = watcher;
                        entry.State = WorkshopWatcherState.Watching;
                        installed = true;
                    }
                }

                if (!installed)
                {
                    SafeDispose(watcher);
                    continue;
                }

                try
                {
                    watcher.Start();
                    lock (_lock)
                    {
                        if (!_disposed && _generation == generation &&
                            _roots.TryGetValue(printerKey, out RootEntry? entry) &&
                            ReferenceEquals(entry.Watcher, watcher))
                        {
                            stateEvents.Add(new WorkshopWatcherStateChangedEventArgs(printerKey, WorkshopWatcherState.Watching, null));
                            if (!HasFaultedRootLocked() && fallbackToCancel is null)
                            {
                                fallbackToCancel = StopFallbackLoopLocked();
                            }
                        }
                    }
                }
                catch (Exception ex) when (IsRecoverableWatcherException(ex))
                {
                    SafeDispose(watcher);
                    lock (_lock)
                    {
                        if (!_disposed && _generation == generation &&
                            _roots.TryGetValue(printerKey, out RootEntry? entry) &&
                            ReferenceEquals(entry.Watcher, watcher))
                        {
                            entry.Watcher = null;
                            entry.State = WorkshopWatcherState.Faulted;
                        }
                    }
                }
            }

            CancelQuietly(fallbackToCancel);
            EmitStateChanges(stateEvents);

            if (probeAffectedRoots && affectedKeys.Count > 0)
            {
                List<ProbeSnapshot> snapshots;
                ScopedCts? sessionCts = null;
                lock (_lock)
                {
                    if (_disposed || _generation != generation || _sessionCts is null || !_sessionCts.TryAcquire())
                    {
                        return;
                    }
                    sessionCts = _sessionCts;
                    snapshots = CollectSnapshotsLocked(affectedKeys, orderIdFilter: null);
                }

                await ProbeSnapshotsAndReleaseAsync(snapshots, sessionCts, CancellationToken.None).ConfigureAwait(false);
            }
        }

        private async Task ProbeSnapshotsAndReleaseAsync(
            List<ProbeSnapshot> snapshots,
            ScopedCts sessionCts,
            CancellationToken callerCt)
        {
            try
            {
                if (snapshots.Count == 0)
                {
                    return;
                }

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionCts.Token, callerCt);
                foreach (ProbeSnapshot snapshot in snapshots)
                {
                    if (linked.Token.IsCancellationRequested)
                    {
                        return;
                    }

                    LocalSmbCheckResult result;
                    try
                    {
                        result = await _probeFileAsync(snapshot.RootPath, snapshot.Order.FileRelPath, linked.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (linked.Token.IsCancellationRequested)
                    {
                        return;
                    }

                    if (!IsSnapshotStillCurrent(snapshot))
                    {
                        continue;
                    }

                    FileReadinessChanged?.Invoke(
                        this,
                        new WorkshopFileReadinessEventArgs(
                            snapshot.Scope,
                            snapshot.Order.OrderId,
                            snapshot.PrinterKey,
                            snapshot.Order.FileRelPath,
                            snapshot.Order.FileVersion,
                            snapshot.Order.FileGeneration,
                            result));
                }
            }
            finally
            {
                sessionCts.Release();
            }
        }

        private bool IsSnapshotStillCurrent(ProbeSnapshot snapshot)
        {
            lock (_lock)
            {
                return !_disposed &&
                    _generation == snapshot.Generation &&
                    _scope is not null &&
                    _scope.Equals(snapshot.Scope) &&
                    _roots.TryGetValue(snapshot.PrinterKey, out RootEntry? currentRoot) &&
                    string.Equals(currentRoot.RootPath, snapshot.RootPath, StringComparison.OrdinalIgnoreCase) &&
                    _orders.TryGetValue(snapshot.Order.OrderId, out ObservedWorkshopOrder? currentOrder) &&
                    currentOrder.HasSameFileIdentity(snapshot.Order);
            }
        }

        private List<ProbeSnapshot> CollectSnapshotsLocked(HashSet<string>? keyFilter, HashSet<long>? orderIdFilter)
        {
            var snapshots = new List<ProbeSnapshot>();
            if (_scope is null)
            {
                return snapshots;
            }

            foreach (ObservedWorkshopOrder order in _orders.Values)
            {
                if (orderIdFilter is not null && !orderIdFilter.Contains(order.OrderId))
                {
                    continue;
                }
                if (keyFilter is not null && !keyFilter.Contains(order.PrinterKey))
                {
                    continue;
                }
                if (_roots.TryGetValue(order.PrinterKey, out RootEntry? root))
                {
                    snapshots.Add(new ProbeSnapshot(_scope, _generation, root.PrinterKey, root.RootPath, order));
                }
            }

            return snapshots;
        }

        private (List<IPrinterDirectoryWatcher> Watchers, ScopedCts? SessionCts, CancellationTokenSource? FallbackCts)
            TeardownLocked(bool clearOrders)
        {
            var watchers = new List<IPrinterDirectoryWatcher>();
            foreach (RootEntry entry in _roots.Values)
            {
                if (entry.Watcher is not null)
                {
                    watchers.Add(entry.Watcher);
                    entry.Watcher = null;
                }
                CancelQuietly(entry.DebounceCts);
                entry.DebounceCts = null;
                entry.DebounceVersion++;
            }
            _roots.Clear();

            if (clearOrders)
            {
                _orders.Clear();
            }

            CancellationTokenSource? oldFallback = StopFallbackLoopLocked();
            ScopedCts? oldSession = _sessionCts;
            _sessionCts = null;
            return (watchers, oldSession, oldFallback);
        }

        private CancellationTokenSource? StartFallbackLoopLocked(out ScopedCts? loopSessionCts)
        {
            if (_sessionCts is null || !_sessionCts.TryAcquire())
            {
                loopSessionCts = null;
                return null;
            }

            loopSessionCts = _sessionCts;
            _fallbackLoopActive = true;
            _fallbackCts = new CancellationTokenSource();
            return _fallbackCts;
        }

        private CancellationTokenSource? StopFallbackLoopLocked()
        {
            _fallbackLoopActive = false;
            CancellationTokenSource? old = _fallbackCts;
            _fallbackCts = null;
            return old;
        }

        private bool HasFaultedRootLocked() => _roots.Values.Any(entry => entry.State == WorkshopWatcherState.Faulted);

        private void EmitStateChanges(IEnumerable<WorkshopWatcherStateChangedEventArgs> events)
        {
            foreach (WorkshopWatcherStateChangedEventArgs ev in events)
            {
                WatcherStateChanged?.Invoke(this, ev);
            }
        }

        private static string GetRelativeOrFileName(string rootPath, string? fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
            {
                return string.Empty;
            }

            string candidate = fullPath!.Trim();
            string normalizedRoot = NormalizeRootPath(rootPath);
            if (normalizedRoot.Length > 0 &&
                candidate.Length > normalizedRoot.Length &&
                candidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) &&
                (candidate[normalizedRoot.Length] == '\\' || candidate[normalizedRoot.Length] == '/'))
            {
                return candidate.Substring(normalizedRoot.Length + 1);
            }

            return Path.IsPathRooted(candidate) ? Path.GetFileName(candidate) : candidate;
        }

        private static string NormalizeRootPath(string rawRoot)
        {
            string trimmed = rawRoot.Trim();
            if (trimmed.Length <= 3 && trimmed.Length >= 2 && trimmed[1] == ':')
            {
                return trimmed;
            }
            return trimmed.TrimEnd('\\', '/');
        }

        private static bool IsRecoverableWatcherException(Exception ex)
        {
            return ex is IOException ||
                ex is UnauthorizedAccessException ||
                ex is ArgumentException ||
                ex is NotSupportedException ||
                ex is SecurityException;
        }

        private static void CancelAndDisposeOld(
            List<IPrinterDirectoryWatcher> oldWatchers,
            ScopedCts? oldSessionCts,
            CancellationTokenSource? oldFallbackCts)
        {
            CancelQuietly(oldFallbackCts);
            oldSessionCts?.CancelAndRelease();
            foreach (IPrinterDirectoryWatcher watcher in oldWatchers)
            {
                SafeDispose(watcher);
            }
        }

        private static void CancelQuietly(CancellationTokenSource? cts)
        {
            if (cts is null)
            {
                return;
            }
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The owning async task already exited and disposed this token source.
            }
        }

        private static void SafeDispose(IDisposable? disposable)
        {
            if (disposable is null)
            {
                return;
            }
            try
            {
                disposable.Dispose();
            }
            catch (Exception)
            {
                // Disposing a faulted FileSystemWatcher can fail after SMB disconnect.
            }
        }

        private static void RunBackground(Func<Task> work)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await work().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected on Configure, Reset, or Dispose.
                }
                catch (Exception)
                {
                    // Avoid unobserved exceptions from background watcher/poll tasks.
                }
            });
        }

        private readonly struct ProbeSnapshot
        {
            public ProbeSnapshot(
                WorkshopObserverScope scope,
                long generation,
                string printerKey,
                string rootPath,
                ObservedWorkshopOrder order)
            {
                Scope = scope;
                Generation = generation;
                PrinterKey = printerKey;
                RootPath = rootPath;
                Order = order;
            }

            public WorkshopObserverScope Scope { get; }
            public long Generation { get; }
            public string PrinterKey { get; }
            public string RootPath { get; }
            public ObservedWorkshopOrder Order { get; }
        }

        private sealed class RootEntry
        {
            public RootEntry(string printerKey, string rootPath)
            {
                PrinterKey = printerKey;
                RootPath = rootPath;
                State = WorkshopWatcherState.Idle;
            }

            public string PrinterKey { get; }
            public string RootPath { get; }
            public WorkshopWatcherState State { get; set; }
            public IPrinterDirectoryWatcher? Watcher { get; set; }
            public CancellationTokenSource? DebounceCts { get; set; }
            public long DebounceVersion { get; set; }
        }

        // Defers CancellationTokenSource.Dispose until every in-flight probe/delay finishes (avoids ObjectDisposedException on net48).
        private sealed class ScopedCts
        {
            private readonly CancellationTokenSource _cts = new();
            private int _activeUsers = 1;

            public CancellationToken Token => _cts.Token;

            public bool TryAcquire()
            {
                while (true)
                {
                    int current = Volatile.Read(ref _activeUsers);
                    if (current == 0)
                    {
                        return false;
                    }
                    if (Interlocked.CompareExchange(ref _activeUsers, current + 1, current) == current)
                    {
                        return true;
                    }
                }
            }

            public void CancelAndRelease()
            {
                _cts.Cancel();
                Release();
            }

            public void Release()
            {
                if (Interlocked.Decrement(ref _activeUsers) == 0)
                {
                    _cts.Dispose();
                }
            }
        }

        private sealed class OsFileSystemPrinterWatcher : IPrinterDirectoryWatcher
        {
            private readonly FileSystemWatcher _watcher;
            private int _disposed;

            public OsFileSystemPrinterWatcher(string rootPath)
            {
                if (!Directory.Exists(rootPath))
                {
                    throw new DirectoryNotFoundException($"Printer directory does not exist: {rootPath}");
                }

                RootPath = rootPath;
                _watcher = new FileSystemWatcher(rootPath)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName |
                        NotifyFilters.LastWrite |
                        NotifyFilters.Size |
                        NotifyFilters.CreationTime,
                };
                _watcher.Created += OnFsEvent;
                _watcher.Changed += OnFsEvent;
                _watcher.Renamed += OnRenamed;
                _watcher.Error += OnError;
            }

            public string RootPath { get; }
            public event Action<string?>? FileChanged;
            public event Action<Exception?>? ErrorOccurred;

            public void Start()
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }
                _watcher.EnableRaisingEvents = true;
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                _watcher.Created -= OnFsEvent;
                _watcher.Changed -= OnFsEvent;
                _watcher.Renamed -= OnRenamed;
                _watcher.Error -= OnError;
                try
                {
                    _watcher.EnableRaisingEvents = false;
                }
                catch (ObjectDisposedException)
                {
                    // Already disposed.
                }
                _watcher.Dispose();
            }

            private void OnFsEvent(object sender, FileSystemEventArgs e)
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    FileChanged?.Invoke(e.FullPath);
                }
            }

            private void OnRenamed(object sender, RenamedEventArgs e)
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    FileChanged?.Invoke(e.FullPath);
                }
            }

            private void OnError(object sender, ErrorEventArgs e)
            {
                if (Volatile.Read(ref _disposed) == 0)
                {
                    ErrorOccurred?.Invoke(e.GetException());
                }
            }
        }
    }
}
