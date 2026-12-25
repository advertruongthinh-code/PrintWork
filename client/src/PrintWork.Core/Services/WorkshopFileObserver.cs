using System;
using System.Collections.Generic;
using System.IO;
using System.Security;
using System.Threading;
using System.Threading.Tasks;

namespace PrintWork.Core.Services
{
    public sealed class ObservedWorkshopOrder
    {
        public ObservedWorkshopOrder(long orderId, string fileRelPath, int fileVersion, string? fileGeneration = null, long? printerId = null)
        {
            if (string.IsNullOrWhiteSpace(fileRelPath)) throw new ArgumentException("File relative path must not be empty.", nameof(fileRelPath));
            OrderId = orderId;
            FileRelPath = fileRelPath.Trim();
            FileVersion = fileVersion;
            FileGeneration = fileGeneration;
            PrinterId = printerId;
        }

        public long OrderId { get; }
        public string FileRelPath { get; }
        public int FileVersion { get; }
        public string? FileGeneration { get; }
        public long? PrinterId { get; }

        internal bool HasSameFileIdentity(ObservedWorkshopOrder other) =>
            OrderId == other.OrderId && string.Equals(FileRelPath, other.FileRelPath, StringComparison.Ordinal) &&
            FileVersion == other.FileVersion && string.Equals(FileGeneration, other.FileGeneration, StringComparison.Ordinal) &&
            PrinterId == other.PrinterId;
    }

    public enum WorkshopWatcherState { Idle = 0, Watching = 1, Faulted = 2 }

    public sealed class WorkshopFileReadinessEventArgs : EventArgs
    {
        public WorkshopFileReadinessEventArgs(
            Guid deploymentId, long sessionId, string username, long orderId, long? printerId,
            string fileRelPath, int fileVersion, string? fileGeneration, LocalSmbCheckResult result)
        {
            DeploymentId = deploymentId; SessionId = sessionId; Username = username;
            OrderId = orderId; PrinterId = printerId; FileRelPath = fileRelPath;
            FileVersion = fileVersion; FileGeneration = fileGeneration; Result = result;
        }

        public Guid DeploymentId { get; }
        public long SessionId { get; }
        public string Username { get; }
        public long OrderId { get; }
        public long? PrinterId { get; }
        public string FileRelPath { get; }
        public int FileVersion { get; }
        public string? FileGeneration { get; }
        public LocalSmbCheckResult Result { get; }
        public bool IsReady => Result == LocalSmbCheckResult.Exists;
    }

    public sealed class WorkshopWatcherStateChangedEventArgs : EventArgs
    {
        public WorkshopWatcherStateChangedEventArgs(WorkshopWatcherState state, string? errorMessage)
        { State = state; ErrorMessage = errorMessage; }
        public WorkshopWatcherState State { get; }
        public string? ErrorMessage { get; }
    }

    internal interface IWorkshopDirectoryWatcher : IDisposable
    {
        event Action<string?>? FileChanged;
        event Action<Exception?>? ErrorOccurred;
        void Start();
    }

    /// <summary>
    /// Watches the single recursive workshop SanXuat root via FileSystemWatcher, ignores rsync temp files,
    /// coalesces bursts, verifies paths via LocalSmbProbe, and runs a 30-second fallback poll while faulted or timed out.
    /// </summary>
    public sealed class WorkshopFileObserver : IDisposable
    {
        public static readonly TimeSpan DefaultFallbackPollInterval = TimeSpan.FromSeconds(30);
        public static readonly TimeSpan DefaultDebounceWindow = TimeSpan.FromMilliseconds(250);

        private readonly Func<string, string, CancellationToken, Task<LocalSmbCheckResult>> _probeFileAsync;
        private readonly TimeSpan _debounceWindow;
        private readonly TimeSpan _fallbackPollInterval;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly Func<string, IWorkshopDirectoryWatcher> _watcherFactory;
        private readonly object _lock = new();
        private readonly Dictionary<long, ObservedWorkshopOrder> _orders = new();

        private Guid _deploymentId;
        private long _sessionId;
        private string? _username;
        private string? _rootPath;
        private IWorkshopDirectoryWatcher? _watcher;
        private WorkshopWatcherState _state;
        private bool _rootTimedOut;
        private CancellationTokenSource? _sessionCts;
        private CancellationTokenSource? _debounceCts;
        private CancellationTokenSource? _fallbackCts;
        private long _generation;
        private long _watcherSeq;
        private long _debounceVersion;
        private long _timeoutVersion;
        private bool _disposed;

        public WorkshopFileObserver(ILocalSmbProbe smbProbe, TimeSpan? debounceWindow = null, TimeSpan? fallbackPollInterval = null)
            : this(
                smbProbe is LocalSmbProbe concrete
                    ? (Func<string, string, CancellationToken, Task<LocalSmbCheckResult>>)((root, relPath, ct) =>
                        concrete.ProbeFileUnderRootAsync(root, relPath, null, ct))
                    : smbProbe is null
                        ? throw new ArgumentNullException(nameof(smbProbe))
                        : (_, relPath, ct) => smbProbe.CheckFileExistsAsync(relPath, null, ct),
                debounceWindow, fallbackPollInterval, delay: null, watcherFactory: null)
        { }

        internal WorkshopFileObserver(
            Func<string, string, CancellationToken, Task<LocalSmbCheckResult>> probeFileAsync,
            TimeSpan? debounceWindow = null,
            TimeSpan? fallbackPollInterval = null,
            Func<TimeSpan, CancellationToken, Task>? delay = null,
            Func<string, IWorkshopDirectoryWatcher>? watcherFactory = null)
        {
            _probeFileAsync = probeFileAsync ?? throw new ArgumentNullException(nameof(probeFileAsync));
            _debounceWindow = debounceWindow ?? DefaultDebounceWindow;
            _fallbackPollInterval = fallbackPollInterval ?? DefaultFallbackPollInterval;
            if (_debounceWindow < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(debounceWindow), "Debounce window cannot be negative.");
            if (_fallbackPollInterval <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(fallbackPollInterval), "Fallback poll interval must be positive.");
            _delay = delay ?? Task.Delay;
            _watcherFactory = watcherFactory ?? (root => new OsFileSystemWorkshopWatcher(root));
        }

        public event EventHandler<WorkshopFileReadinessEventArgs>? FileReadinessChanged;
        public event EventHandler<WorkshopWatcherStateChangedEventArgs>? WatcherStateChanged;

        public void Configure(Guid deploymentId, long sessionId, string username, string? rootPath)
        {
            if (deploymentId == Guid.Empty) throw new ArgumentException("Deployment ID must not be empty.", nameof(deploymentId));
            if (sessionId <= 0) throw new ArgumentOutOfRangeException(nameof(sessionId), "Session ID must be positive.");
            if (string.IsNullOrWhiteSpace(username)) throw new ArgumentException("Username must not be empty.", nameof(username));

            string normalizedUsername = username.Trim().ToLowerInvariant();
            string? normalizedRoot = NormalizeRootPath(rootPath);
            (IWorkshopDirectoryWatcher? Watcher, CancellationTokenSource? Session, CancellationTokenSource? Debounce, CancellationTokenSource? Fallback) old;
            CancellationToken sessionToken;
            long generation;
            List<ProbeSnapshot>? existingOrders = null;

            lock (_lock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(WorkshopFileObserver));
                bool scopeChanged = _deploymentId != deploymentId || _sessionId != sessionId ||
                    !string.Equals(_username, normalizedUsername, StringComparison.Ordinal);

                old = TeardownLocked(clearOrders: scopeChanged);
                _deploymentId = deploymentId;
                _sessionId = sessionId;
                _username = normalizedUsername;
                _rootPath = normalizedRoot;
                _sessionCts = new CancellationTokenSource();
                sessionToken = _sessionCts.Token;
                generation = ++_generation;
                if (normalizedRoot is not null && _orders.Count > 0) existingOrders = CollectSnapshotsLocked(null);
            }

            Cleanup(old);
            if (normalizedRoot is null) return;
            RunBackground(() => { RegisterWatcher(generation, normalizedRoot, sessionToken, forceReplace: false); return Task.CompletedTask; });
            if (existingOrders is { Count: > 0 }) RunBackground(() => ProbeSnapshotsAsync(existingOrders, sessionToken, CancellationToken.None));
        }

        public void SetTrackedOrders(IEnumerable<ObservedWorkshopOrder> orders, bool probeImmediately = true)
        {
            if (orders is null) throw new ArgumentNullException(nameof(orders));
            List<ProbeSnapshot>? toProbe = null;
            CancellationToken sessionToken = default;

            lock (_lock)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(WorkshopFileObserver));
                var nextOrders = new Dictionary<long, ObservedWorkshopOrder>();
                var changedIds = new HashSet<long>();
                foreach (ObservedWorkshopOrder order in orders)
                {
                    if (order is null) continue;
                    nextOrders[order.OrderId] = order;
                    if (!_orders.TryGetValue(order.OrderId, out ObservedWorkshopOrder? existing) || !existing.HasSameFileIdentity(order))
                        changedIds.Add(order.OrderId);
                }

                _orders.Clear();
                foreach (KeyValuePair<long, ObservedWorkshopOrder> pair in nextOrders) _orders[pair.Key] = pair.Value;
                if (probeImmediately && _rootPath is not null && _sessionCts is not null && changedIds.Count > 0)
                {
                    sessionToken = _sessionCts.Token;
                    toProbe = CollectSnapshotsLocked(changedIds);
                }
            }

            if (toProbe is { Count: > 0 }) RunBackground(() => ProbeSnapshotsAsync(toProbe, sessionToken, CancellationToken.None));
        }

        public Task ProbeNowAsync(CancellationToken ct = default)
        {
            List<ProbeSnapshot> snapshots;
            CancellationToken sessionToken;
            lock (_lock)
            {
                if (_disposed || _rootPath is null || _sessionCts is null || _orders.Count == 0) return Task.CompletedTask;
                sessionToken = _sessionCts.Token;
                snapshots = CollectSnapshotsLocked(null);
            }
            return ProbeSnapshotsAsync(snapshots, sessionToken, ct);
        }

        public async Task NotifySmbReconnectedAsync(CancellationToken ct = default)
        {
            long generation;
            string rootPath;
            CancellationToken sessionToken;
            lock (_lock)
            {
                if (_disposed || _rootPath is null || _sessionCts is null) return;
                generation = _generation; rootPath = _rootPath; sessionToken = _sessionCts.Token;
            }
            await Task.Run(() => RegisterWatcher(generation, rootPath, sessionToken, forceReplace: true), ct).ConfigureAwait(false);
            await ProbeNowAsync(ct).ConfigureAwait(false);
        }

        public void Reset() => ClearState(markDisposed: false);
        public void Dispose() => ClearState(markDisposed: true);

        private void ClearState(bool markDisposed)
        {
            (IWorkshopDirectoryWatcher? Watcher, CancellationTokenSource? Session, CancellationTokenSource? Debounce, CancellationTokenSource? Fallback) old;
            lock (_lock)
            {
                if (_disposed) return;
                if (markDisposed) _disposed = true;
                old = TeardownLocked(clearOrders: true);
                _deploymentId = Guid.Empty; _sessionId = 0; _username = null; _rootPath = null; _generation++;
            }
            Cleanup(old);
        }

        private void RegisterWatcher(long generation, string rootPath, CancellationToken sessionToken, bool forceReplace)
        {
            IWorkshopDirectoryWatcher? oldWatcher = null;
            long seq;
            lock (_lock)
            {
                if (_disposed || _generation != generation || !string.Equals(_rootPath, rootPath, StringComparison.OrdinalIgnoreCase)) return;
                if (forceReplace) { oldWatcher = _watcher; _watcher = null; }
                seq = ++_watcherSeq;
            }
            SafeDispose(oldWatcher);

            IWorkshopDirectoryWatcher? watcher = null;
            try
            {
                watcher = _watcherFactory(rootPath);
                IWorkshopDirectoryWatcher captured = watcher;
                captured.FileChanged += relPath => OnWatcherFileChanged(generation, captured, relPath);
                captured.ErrorOccurred += ex => OnWatcherError(generation, captured, ex);
            }
            catch (Exception ex) when (IsRecoverableWatcherException(ex))
            {
                SafeDispose(watcher);
                FaultWatcher(generation, seq, expectedWatcher: null, sessionToken, ex.Message);
                return;
            }

            bool installed = false;
            lock (_lock)
            {
                if (!_disposed && _generation == generation && _watcherSeq == seq)
                { oldWatcher = _watcher; _watcher = watcher; _state = WorkshopWatcherState.Watching; installed = true; }
            }
            if (!installed) { SafeDispose(watcher); return; }
            SafeDispose(oldWatcher);

            try { watcher.Start(); }
            catch (Exception ex) when (IsRecoverableWatcherException(ex))
            {
                SafeDispose(watcher);
                FaultWatcher(generation, seq, expectedWatcher: watcher, sessionToken, ex.Message);
                return;
            }

            CancellationTokenSource? fallbackToCancel = null;
            bool emitWatching = false;
            lock (_lock)
            {
                if (!_disposed && _generation == generation && ReferenceEquals(_watcher, watcher))
                {
                    emitWatching = true;
                    if (!_rootTimedOut) { fallbackToCancel = _fallbackCts; _fallbackCts = null; }
                }
            }
            CancelQuietly(fallbackToCancel);
            if (emitWatching) RaiseSafely(WatcherStateChanged, new WorkshopWatcherStateChangedEventArgs(WorkshopWatcherState.Watching, null));
        }

        private void FaultWatcher(long generation, long seq, IWorkshopDirectoryWatcher? expectedWatcher, CancellationToken sessionToken, string? error)
        {
            CancellationTokenSource? newFallback = null;
            bool emit = false;
            lock (_lock)
            {
                bool matches = expectedWatcher is not null ? ReferenceEquals(_watcher, expectedWatcher) : _watcherSeq == seq;
                if (!_disposed && _generation == generation && matches)
                { emit = _state != WorkshopWatcherState.Faulted; _watcher = null; _state = WorkshopWatcherState.Faulted; newFallback = EnsureFallbackLoopLocked(); }
            }
            if (newFallback is not null) RunBackground(() => RunFallbackLoopAsync(generation, sessionToken, newFallback));
            if (emit) RaiseSafely(WatcherStateChanged, new WorkshopWatcherStateChangedEventArgs(WorkshopWatcherState.Faulted, error));
        }

        private void OnWatcherFileChanged(long generation, IWorkshopDirectoryWatcher source, string? relativePath)
        {
            CancellationTokenSource? oldDebounce;
            CancellationTokenSource debounceCts;
            CancellationToken sessionToken;
            long debounceVersion;
            lock (_lock)
            {
                if (_disposed || _generation != generation || !ReferenceEquals(_watcher, source) || _sessionCts is null) return;
                if (LocalSmbProbe.IsIgnoredRsyncTempName(relativePath)) return;
                sessionToken = _sessionCts.Token;
                oldDebounce = _debounceCts;
                debounceCts = new CancellationTokenSource();
                debounceVersion = ++_debounceVersion;
                _debounceCts = debounceCts;
            }
            CancelQuietly(oldDebounce);
            RunBackground(() => DebouncedProbeAsync(generation, debounceVersion, sessionToken, debounceCts));
        }

        private async Task DebouncedProbeAsync(long generation, long debounceVersion, CancellationToken sessionToken, CancellationTokenSource debounceCts)
        {
            List<ProbeSnapshot>? snapshots = null;
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, debounceCts.Token);
                if (_debounceWindow > TimeSpan.Zero) await _delay(_debounceWindow, linked.Token).ConfigureAwait(false);
                lock (_lock)
                {
                    if (_disposed || _generation != generation || !ReferenceEquals(_debounceCts, debounceCts) || _debounceVersion != debounceVersion) return;
                    _debounceCts = null;
                    snapshots = CollectSnapshotsLocked(null);
                }
            }
            catch (OperationCanceledException) { return; }
            finally { debounceCts.Dispose(); }

            if (snapshots is { Count: > 0 }) await ProbeSnapshotsAsync(snapshots, sessionToken, CancellationToken.None).ConfigureAwait(false);
        }

        private void OnWatcherError(long generation, IWorkshopDirectoryWatcher source, Exception? ex)
        {
            IWorkshopDirectoryWatcher? brokenWatcher;
            CancellationTokenSource? oldDebounce;
            CancellationTokenSource? newFallback;
            CancellationToken sessionToken;
            List<ProbeSnapshot>? immediateSnapshots = null;
            lock (_lock)
            {
                if (_disposed || _generation != generation || !ReferenceEquals(_watcher, source) || _sessionCts is null) return;
                brokenWatcher = _watcher; _watcher = null; _watcherSeq++;
                oldDebounce = _debounceCts; _debounceCts = null; _debounceVersion++;
                _state = WorkshopWatcherState.Faulted;
                sessionToken = _sessionCts.Token;
                newFallback = EnsureFallbackLoopLocked();
                if (_rootPath is not null && _orders.Count > 0) immediateSnapshots = CollectSnapshotsLocked(null);
            }
            CancelQuietly(oldDebounce);
            SafeDispose(brokenWatcher);
            if (immediateSnapshots is { Count: > 0 }) RunBackground(() => ProbeSnapshotsAsync(immediateSnapshots, sessionToken, CancellationToken.None));
            if (newFallback is not null) RunBackground(() => RunFallbackLoopAsync(generation, sessionToken, newFallback));
            RaiseSafely(WatcherStateChanged, new WorkshopWatcherStateChangedEventArgs(WorkshopWatcherState.Faulted, ex?.Message));
        }

        private async Task RunFallbackLoopAsync(long generation, CancellationToken sessionToken, CancellationTokenSource fallbackCts)
        {
            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, fallbackCts.Token);
                while (!linked.Token.IsCancellationRequested)
                {
                    await _delay(_fallbackPollInterval, linked.Token).ConfigureAwait(false);
                    if (linked.Token.IsCancellationRequested) break;

                    bool needsWatcher;
                    string? rootPath;
                    List<ProbeSnapshot> snapshots;
                    long timeoutVersion;
                    lock (_lock)
                    {
                        if (_disposed || _generation != generation || _rootPath is null) break;
                        needsWatcher = _state != WorkshopWatcherState.Watching || _watcher is null;
                        rootPath = _rootPath;
                        snapshots = CollectSnapshotsLocked(null);
                        timeoutVersion = _timeoutVersion;
                    }

                    if (needsWatcher && rootPath is not null) RegisterWatcher(generation, rootPath, sessionToken, forceReplace: false);
                    // Unlinked from fallbackCts so RegisterWatcher canceling fallbackCts on recovery still runs this probe.
                    bool hadTimeout = snapshots.Count > 0 && await ProbeSnapshotsAsync(snapshots, sessionToken, CancellationToken.None).ConfigureAwait(false);

                    lock (_lock)
                    {
                        if (_disposed || _generation != generation || !ReferenceEquals(_fallbackCts, fallbackCts)) break;
                        if (_state == WorkshopWatcherState.Watching && !hadTimeout && _timeoutVersion == timeoutVersion)
                        { _rootTimedOut = false; _fallbackCts = null; break; }
                    }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                lock (_lock) { if (ReferenceEquals(_fallbackCts, fallbackCts)) _fallbackCts = null; }
                fallbackCts.Dispose();
            }
        }

        private async Task<bool> ProbeSnapshotsAsync(List<ProbeSnapshot> snapshots, CancellationToken sessionToken, CancellationToken callerCt)
        {
            if (snapshots.Count == 0) return false;
            bool hadTimeout = false;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(sessionToken, callerCt);
            foreach (ProbeSnapshot s in snapshots)
            {
                if (linked.Token.IsCancellationRequested) return hadTimeout;
                LocalSmbCheckResult result;
                try { result = await _probeFileAsync(s.RootPath, s.Order.FileRelPath, linked.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (linked.Token.IsCancellationRequested) { return hadTimeout; }

                CancellationTokenSource? newFallback = null;
                bool isCurrent;
                lock (_lock)
                {
                    isCurrent = !_disposed && _generation == s.Generation && _deploymentId == s.DeploymentId &&
                        _sessionId == s.SessionId && string.Equals(_username, s.Username, StringComparison.Ordinal) &&
                        string.Equals(_rootPath, s.RootPath, StringComparison.OrdinalIgnoreCase) &&
                        _orders.TryGetValue(s.Order.OrderId, out ObservedWorkshopOrder? cur) && cur.HasSameFileIdentity(s.Order);
                    if (isCurrent && result == LocalSmbCheckResult.TimedOut)
                    { hadTimeout = true; _rootTimedOut = true; _timeoutVersion++; newFallback = EnsureFallbackLoopLocked(); }
                }
                if (!isCurrent) continue;
                if (newFallback is not null) RunBackground(() => RunFallbackLoopAsync(s.Generation, sessionToken, newFallback));

                RaiseSafely(FileReadinessChanged, new WorkshopFileReadinessEventArgs(
                    s.DeploymentId, s.SessionId, s.Username, s.Order.OrderId, s.Order.PrinterId,
                    s.Order.FileRelPath, s.Order.FileVersion, s.Order.FileGeneration, result));
            }
            return hadTimeout;
        }

        private void RaiseSafely<T>(EventHandler<T>? handler, T args)
        {
            try { handler?.Invoke(this, args); }
            catch (Exception) { } // Isolate subscriber errors so watcher recovery and polling continue.
        }

        private List<ProbeSnapshot> CollectSnapshotsLocked(HashSet<long>? orderIdFilter)
        {
            var snapshots = new List<ProbeSnapshot>();
            if (_rootPath is null || _username is null) return snapshots;
            foreach (ObservedWorkshopOrder order in _orders.Values)
            {
                if (orderIdFilter is null || orderIdFilter.Contains(order.OrderId))
                    snapshots.Add(new ProbeSnapshot(_deploymentId, _sessionId, _username, _generation, _rootPath, order));
            }
            return snapshots;
        }

        private (IWorkshopDirectoryWatcher?, CancellationTokenSource?, CancellationTokenSource?, CancellationTokenSource?) TeardownLocked(bool clearOrders)
        {
            var old = (_watcher, _sessionCts, _debounceCts, _fallbackCts);
            _watcher = null; _watcherSeq++; _state = WorkshopWatcherState.Idle; _rootTimedOut = false;
            _debounceCts = null; _debounceVersion++; _fallbackCts = null; _sessionCts = null;
            if (clearOrders) _orders.Clear();
            return old;
        }

        private CancellationTokenSource? EnsureFallbackLoopLocked() =>
            _disposed || _sessionCts is null || _fallbackCts is not null ? null : (_fallbackCts = new CancellationTokenSource());

        private static string? NormalizeRootPath(string? rawRoot)
        {
            if (string.IsNullOrWhiteSpace(rawRoot)) return null;
            string trimmed = rawRoot!.Trim();
            if (trimmed.Length >= 2 && trimmed.Length <= 3 && trimmed[1] == ':') return trimmed;
            string normalized = trimmed.TrimEnd('\\', '/');
            return normalized.Length == 0 ? null : normalized;
        }

        private static bool IsRecoverableWatcherException(Exception ex) =>
            ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException ||
            ex is NotSupportedException || ex is SecurityException;

        private static void Cleanup((IWorkshopDirectoryWatcher? Watcher, CancellationTokenSource? Session, CancellationTokenSource? Debounce, CancellationTokenSource? Fallback) old)
        {
            CancelQuietly(old.Fallback); CancelQuietly(old.Debounce); CancelQuietly(old.Session); SafeDispose(old.Watcher);
        }

        private static void CancelQuietly(CancellationTokenSource? cts)
        {
            if (cts is null) return;
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        private static void SafeDispose(IDisposable? disposable)
        {
            if (disposable is null) return;
            try { disposable.Dispose(); } catch (Exception) { } // Faulted FileSystemWatcher can fail on SMB disconnect.
        }

        private static void RunBackground(Func<Task> work) =>
            _ = Task.Run(async () =>
            {
                try { await work().ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (Exception) { } // Avoid unobserved exceptions from background watcher/poll tasks.
            });

        private readonly struct ProbeSnapshot
        {
            public ProbeSnapshot(Guid deploymentId, long sessionId, string username, long generation, string rootPath, ObservedWorkshopOrder order)
            { DeploymentId = deploymentId; SessionId = sessionId; Username = username; Generation = generation; RootPath = rootPath; Order = order; }
            public Guid DeploymentId { get; }
            public long SessionId { get; }
            public string Username { get; }
            public long Generation { get; }
            public string RootPath { get; }
            public ObservedWorkshopOrder Order { get; }
        }

        private sealed class OsFileSystemWorkshopWatcher : IWorkshopDirectoryWatcher
        {
            private readonly FileSystemWatcher _watcher;
            private int _disposed;

            public OsFileSystemWorkshopWatcher(string rootPath)
            {
                if (!Directory.Exists(rootPath)) throw new DirectoryNotFoundException($"Workshop root directory does not exist: {rootPath}");
                _watcher = new FileSystemWatcher(rootPath)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                };
                _watcher.Created += OnFsEvent;
                _watcher.Changed += OnFsEvent;
                _watcher.Renamed += OnRenamed;
                _watcher.Error += OnError;
            }

            public event Action<string?>? FileChanged;
            public event Action<Exception?>? ErrorOccurred;
            public void Start() { if (Volatile.Read(ref _disposed) == 0) _watcher.EnableRaisingEvents = true; }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                _watcher.Created -= OnFsEvent; _watcher.Changed -= OnFsEvent; _watcher.Renamed -= OnRenamed; _watcher.Error -= OnError;
                try { _watcher.EnableRaisingEvents = false; } catch (ObjectDisposedException) { }
                _watcher.Dispose();
            }

            // NTFS emits directory Changed events (no extension) when child temp files change under IncludeSubdirectories.
            private void RaiseIfFileEvent(string? relativePath)
            {
                if (Volatile.Read(ref _disposed) == 0 && !string.IsNullOrEmpty(Path.GetExtension(relativePath)))
                    FileChanged?.Invoke(relativePath);
            }

            private void OnFsEvent(object sender, FileSystemEventArgs e) => RaiseIfFileEvent(e.Name);
            private void OnRenamed(object sender, RenamedEventArgs e) => RaiseIfFileEvent(e.Name);
            private void OnError(object sender, ErrorEventArgs e) { if (Volatile.Read(ref _disposed) == 0) ErrorOccurred?.Invoke(e.GetException()); }
        }
    }
}
