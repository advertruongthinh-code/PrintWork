using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class WorkshopFileObserverTests
    {
        private static readonly Guid DeploymentA = Guid.Parse("77dd6a1d-342f-4ae7-a534-b27334063f13");
        private static readonly Guid DeploymentB = Guid.Parse("88ee7b2e-4530-4bf8-b645-c38445174024");

        [Fact]
        public async Task RealFileSystemWatcher_IgnoresRsyncTempFiles_AndProbesRenamedFinalFile()
        {
            using var tmp = new TempDirScope();
            string printerDir = Path.Combine(tmp.Path, "Taimes");
            Directory.CreateDirectory(printerDir);
            Directory.CreateDirectory(Path.Combine(printerDir, "#recycle"));

            int probeCalls = 0;
            var readyTcs = new TaskCompletionSource<WorkshopFileReadinessEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var observer = new WorkshopFileObserver(
                (root, relPath, _) =>
                {
                    Interlocked.Increment(ref probeCalls);
                    string candidate = Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar));
                    return Task.FromResult(File.Exists(candidate) ? LocalSmbCheckResult.Exists : LocalSmbCheckResult.Missing);
                },
                debounceWindow: TimeSpan.FromMilliseconds(100),
                fallbackPollInterval: TimeSpan.FromSeconds(30));

            observer.FileReadinessChanged += (_, e) => readyTcs.TrySetResult(e);
            observer.Configure(
                new WorkshopObserverScope(DeploymentA, 10, "in01"),
                new Dictionary<string, string> { ["T1"] = printerDir });
            observer.SetTrackedOrders(
                new[] { new ObservedWorkshopOrder(101, "T1", "PW-001_v1.tif", 1, "gen-1") },
                probeImmediately: false);

            // Rsync temp files, Office lock files, and NAS system folders must never trigger a probe.
            string rsyncTemp = Path.Combine(printerDir, ".PW-001_v1.tif.a1b2c3");
            File.WriteAllText(rsyncTemp, "partial");
            File.WriteAllText(Path.Combine(printerDir, "PW-001.tif.tmp"), "tmp");
            File.WriteAllText(Path.Combine(printerDir, "PW-001.tif.part"), "part");
            File.WriteAllText(Path.Combine(printerDir, "~$PW-001.tif"), "lock");
            File.WriteAllText(Path.Combine(printerDir, "#recycle", "PW-001_v1.tif"), "trash");

            await Task.Delay(450);
            Assert.Equal(0, Volatile.Read(ref probeCalls));
            Assert.False(readyTcs.Task.IsCompleted);

            // Final rsync rename triggers a coalesced probe and emits readiness.
            string finalFile = Path.Combine(printerDir, "PW-001_v1.tif");
            File.Move(rsyncTemp, finalFile);

            Task completed = await Task.WhenAny(readyTcs.Task, Task.Delay(5000));
            Assert.Same(readyTcs.Task, completed);

            WorkshopFileReadinessEventArgs ev = await readyTcs.Task;
            Assert.Equal(101, ev.OrderId);
            Assert.Equal("T1", ev.PrinterKey);
            Assert.Equal("PW-001_v1.tif", ev.FileRelPath);
            Assert.Equal(1, ev.FileVersion);
            Assert.Equal("gen-1", ev.FileGeneration);
            Assert.Equal(LocalSmbCheckResult.Exists, ev.Result);
            Assert.True(ev.IsReady);
            Assert.Equal(1, Volatile.Read(ref probeCalls));
            Assert.False(observer.IsFallbackPollingActive);
        }

        [Fact]
        public async Task HealthyWatcher_DoesNotStartFallbackPoll_AndCoalescesBurst()
        {
            var fakeWatcher = new FakePrinterWatcher(@"\\nas\SanXuat\Taimes");
            var recordedDelays = new ConcurrentQueue<TimeSpan>();
            var probeCount = 0;
            var readyTcs = new TaskCompletionSource<WorkshopFileReadinessEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var observer = new WorkshopFileObserver(
                (_, _, _) =>
                {
                    Interlocked.Increment(ref probeCount);
                    return Task.FromResult(LocalSmbCheckResult.Exists);
                },
                debounceWindow: TimeSpan.FromMilliseconds(50),
                fallbackPollInterval: TimeSpan.FromSeconds(30),
                delay: (span, ct) =>
                {
                    recordedDelays.Enqueue(span);
                    return Task.Delay(span, ct);
                },
                watcherFactory: _ => fakeWatcher);

            observer.FileReadinessChanged += (_, e) => readyTcs.TrySetResult(e);
            observer.Configure(
                new WorkshopObserverScope(DeploymentA, 11, "in01"),
                new Dictionary<string, string> { ["T1"] = @"\\nas\SanXuat\Taimes" });
            observer.SetTrackedOrders(
                new[] { new ObservedWorkshopOrder(201, "T1", "job.tif", 1, "g1") },
                probeImmediately: false);

            Assert.Equal(WorkshopWatcherState.Watching, observer.GetWatcherStates()["T1"]);
            Assert.False(observer.IsFallbackPollingActive);
            Assert.DoesNotContain(TimeSpan.FromSeconds(30), recordedDelays);

            // Burst of 5 valid events coalesces into a single probe pass.
            for (int i = 0; i < 5; i++)
            {
                fakeWatcher.RaiseFileChanged(@"\\nas\SanXuat\Taimes\job.tif");
            }

            Task completed = await Task.WhenAny(readyTcs.Task, Task.Delay(3000));
            Assert.Same(readyTcs.Task, completed);
            Assert.Equal(1, Volatile.Read(ref probeCount));
            Assert.False(observer.IsFallbackPollingActive);
            Assert.DoesNotContain(TimeSpan.FromSeconds(30), recordedDelays);
        }

        [Fact]
        public async Task BufferOverflowError_TransitionsToFaulted_PollsOn30sTick_RecoversAndStopsLoop()
        {
            var watcher1 = new FakePrinterWatcher(@"\\nas\SanXuat\Taimes");
            var watcher2 = new FakePrinterWatcher(@"\\nas\SanXuat\Taimes");
            int factoryCalls = 0;
            bool nasRecovered = false;

            var delayGate = new DelayGate(TimeSpan.FromSeconds(30));
            var stateEvents = new ConcurrentQueue<WorkshopWatcherStateChangedEventArgs>();
            var probes = new ConcurrentQueue<string>();

            using var observer = new WorkshopFileObserver(
                (_, relPath, _) =>
                {
                    probes.Enqueue(relPath);
                    return Task.FromResult(nasRecovered ? LocalSmbCheckResult.Exists : LocalSmbCheckResult.Missing);
                },
                debounceWindow: TimeSpan.FromMilliseconds(20),
                fallbackPollInterval: TimeSpan.FromSeconds(30),
                delay: delayGate.DelayAsync,
                watcherFactory: _ =>
                {
                    int call = Interlocked.Increment(ref factoryCalls);
                    if (call == 1)
                    {
                        return watcher1;
                    }
                    if (!nasRecovered)
                    {
                        throw new IOException("NAS still unreachable");
                    }
                    return watcher2;
                });

            observer.WatcherStateChanged += (_, e) => stateEvents.Enqueue(e);
            observer.Configure(
                new WorkshopObserverScope(DeploymentA, 12, "in01"),
                new Dictionary<string, string> { ["T1"] = @"\\nas\SanXuat\Taimes" });
            observer.SetTrackedOrders(
                new[] { new ObservedWorkshopOrder(301, "T1", "banner.tif", 2, "g2") },
                probeImmediately: false);

            Assert.Equal(WorkshopWatcherState.Watching, observer.GetWatcherStates()["T1"]);
            Assert.False(observer.IsFallbackPollingActive);

            // Simulate buffer overflow.
            watcher1.RaiseError(new InternalBufferOverflowException("Buffer overflow"));

            Assert.True(watcher1.IsDisposed);
            Assert.Equal(WorkshopWatcherState.Faulted, observer.GetWatcherStates()["T1"]);
            Assert.True(observer.IsFallbackPollingActive);

            // Wait for tick #1 (30s fallback poll).
            await delayGate.WaitForCallAsync(1);
            int probesBeforeTick1 = probes.Count;
            delayGate.ReleaseCall(1);

            // Still faulted after tick #1, so tick #2 is scheduled and probe ran.
            await delayGate.WaitForCallAsync(2);
            Assert.Equal(WorkshopWatcherState.Faulted, observer.GetWatcherStates()["T1"]);
            Assert.True(observer.IsFallbackPollingActive);
            Assert.True(probes.Count > probesBeforeTick1);

            // Recover NAS and release tick #2 -> re-registers watcher, probes, stops 30s loop.
            var recoveredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            observer.WatcherStateChanged += (_, e) =>
            {
                if (e.State == WorkshopWatcherState.Watching)
                {
                    recoveredTcs.TrySetResult(true);
                }
            };
            var readyAfterRecovery = new TaskCompletionSource<WorkshopFileReadinessEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            observer.FileReadinessChanged += (_, e) =>
            {
                if (e.IsReady)
                {
                    readyAfterRecovery.TrySetResult(e);
                }
            };

            nasRecovered = true;
            delayGate.ReleaseCall(2);

            Task gotWatching = await Task.WhenAny(recoveredTcs.Task, Task.Delay(3000));
            Assert.Same(recoveredTcs.Task, gotWatching);
            Task gotReady = await Task.WhenAny(readyAfterRecovery.Task, Task.Delay(3000));
            Assert.Same(readyAfterRecovery.Task, gotReady);

            Assert.Equal(WorkshopWatcherState.Watching, observer.GetWatcherStates()["T1"]);
            Assert.False(observer.IsFallbackPollingActive);
            Assert.True(watcher2.IsStarted);
            await Task.Delay(100);
            Assert.Equal(2, delayGate.CallCount);
            Assert.Contains(stateEvents, e => e.State == WorkshopWatcherState.Faulted && e.PrinterKey == "T1");
            Assert.Contains(stateEvents, e => e.State == WorkshopWatcherState.Watching && e.PrinterKey == "T1");
        }

        [Fact]
        public async Task MissingRootOnStartup_StartsFaulted_AndRecoversOnReconnectAndOn30sTick()
        {
            using var tmp = new TempDirScope();
            string missingDirA = Path.Combine(tmp.Path, "PrinterA");
            var readyTcs = new TaskCompletionSource<WorkshopFileReadinessEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

            using (var observer = new WorkshopFileObserver(
                (root, relPath, _) =>
                {
                    string file = Path.Combine(root, relPath);
                    return Task.FromResult(File.Exists(file) ? LocalSmbCheckResult.Exists : LocalSmbCheckResult.Missing);
                },
                debounceWindow: TimeSpan.FromMilliseconds(50),
                fallbackPollInterval: TimeSpan.FromSeconds(30)))
            {
                observer.FileReadinessChanged += (_, e) =>
                {
                    if (e.IsReady)
                    {
                        readyTcs.TrySetResult(e);
                    }
                };
                observer.Configure(
                    new WorkshopObserverScope(DeploymentA, 13, "in01"),
                    new Dictionary<string, string> { ["PA"] = missingDirA });
                observer.SetTrackedOrders(
                    new[] { new ObservedWorkshopOrder(401, "PA", "PW-002_v1.tif", 1, "g1") },
                    probeImmediately: false);

                Assert.Equal(WorkshopWatcherState.Faulted, observer.GetWatcherStates()["PA"]);
                Assert.True(observer.IsFallbackPollingActive);

                Directory.CreateDirectory(missingDirA);
                File.WriteAllText(Path.Combine(missingDirA, "PW-002_v1.tif"), "ready");

                await observer.NotifySmbReconnectedAsync();

                Assert.Equal(WorkshopWatcherState.Watching, observer.GetWatcherStates()["PA"]);
                Assert.False(observer.IsFallbackPollingActive);
                Task gotReady = await Task.WhenAny(readyTcs.Task, Task.Delay(3000));
                Assert.Same(readyTcs.Task, gotReady);
            }

            // Also verify automatic recovery via the 30s fallback tick without NotifySmbReconnectedAsync.
            string missingDirB = Path.Combine(tmp.Path, "PrinterB");
            var delayGate = new DelayGate(TimeSpan.FromSeconds(30));
            using (var observer = new WorkshopFileObserver(
                (root, relPath, _) =>
                {
                    string file = Path.Combine(root, relPath);
                    return Task.FromResult(File.Exists(file) ? LocalSmbCheckResult.Exists : LocalSmbCheckResult.Missing);
                },
                debounceWindow: TimeSpan.FromMilliseconds(50),
                fallbackPollInterval: TimeSpan.FromSeconds(30),
                delay: delayGate.DelayAsync,
                watcherFactory: null))
            {
                observer.Configure(
                    new WorkshopObserverScope(DeploymentA, 14, "in01"),
                    new Dictionary<string, string> { ["PB"] = missingDirB });

                Assert.Equal(WorkshopWatcherState.Faulted, observer.GetWatcherStates()["PB"]);
                Assert.True(observer.IsFallbackPollingActive);

                await delayGate.WaitForCallAsync(1);
                var recoveredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                observer.WatcherStateChanged += (_, e) =>
                {
                    if (e.PrinterKey == "PB" && e.State == WorkshopWatcherState.Watching)
                    {
                        recoveredTcs.TrySetResult(true);
                    }
                };

                Directory.CreateDirectory(missingDirB);
                delayGate.ReleaseCall(1);

                Task gotWatching = await Task.WhenAny(recoveredTcs.Task, Task.Delay(3000));
                Assert.Same(recoveredTcs.Task, gotWatching);
                Assert.Equal(WorkshopWatcherState.Watching, observer.GetWatcherStates()["PB"]);
                Assert.False(observer.IsFallbackPollingActive);
            }
        }

        [Fact]
        public async Task ReconfigureRoot_DisposesOldWatcher_AndDropsOldRootEventsAndLateProbes()
        {
            var watcherA = new FakePrinterWatcher(@"\\nas\SanXuat\RootA");
            var watcherB = new FakePrinterWatcher(@"\\nas\SanXuat\RootB");
            var oldProbeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseOldProbe = new TaskCompletionSource<LocalSmbCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var events = new ConcurrentQueue<WorkshopFileReadinessEventArgs>();
            var probedRoots = new ConcurrentQueue<string>();

            using var observer = new WorkshopFileObserver(
                (root, _, _) =>
                {
                    probedRoots.Enqueue(root);
                    if (root.EndsWith("RootA", StringComparison.OrdinalIgnoreCase))
                    {
                        oldProbeStarted.TrySetResult(true);
                        return releaseOldProbe.Task;
                    }
                    return Task.FromResult(LocalSmbCheckResult.Exists);
                },
                debounceWindow: TimeSpan.FromMilliseconds(20),
                fallbackPollInterval: TimeSpan.FromSeconds(30),
                delay: (span, ct) => Task.Delay(span, ct),
                watcherFactory: root => root.EndsWith("RootA", StringComparison.OrdinalIgnoreCase) ? watcherA : watcherB);

            observer.FileReadinessChanged += (_, e) => events.Enqueue(e);
            var scope = new WorkshopObserverScope(DeploymentA, 15, "in01");
            observer.Configure(scope, new Dictionary<string, string> { ["T1"] = @"\\nas\SanXuat\RootA" });
            observer.SetTrackedOrders(
                new[] { new ObservedWorkshopOrder(501, "T1", "job.tif", 1, "g1") },
                probeImmediately: false);

            Task oldProbeTask = observer.ProbeNowAsync("T1");
            await oldProbeStarted.Task;

            // Reconfigure T1 from RootA to RootB.
            observer.Configure(scope, new Dictionary<string, string> { ["T1"] = @"\\nas\SanXuat\RootB" });
            Assert.True(watcherA.IsDisposed);

            // Late event from RootA watcher must be ignored.
            int rootACountBefore = probedRoots.Count(r => r.EndsWith("RootA", StringComparison.OrdinalIgnoreCase));
            watcherA.RaiseFileChanged(@"\\nas\SanXuat\RootA\job.tif");
            await Task.Delay(120);
            Assert.Equal(rootACountBefore, probedRoots.Count(r => r.EndsWith("RootA", StringComparison.OrdinalIgnoreCase)));

            // Late probe completion from RootA must NOT emit FileReadinessChanged.
            releaseOldProbe.TrySetResult(LocalSmbCheckResult.Exists);
            await oldProbeTask;
            Assert.Empty(events);

            // Events on RootB work normally.
            var rootBReady = new TaskCompletionSource<WorkshopFileReadinessEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            observer.FileReadinessChanged += (_, e) => rootBReady.TrySetResult(e);
            watcherB.RaiseFileChanged(@"\\nas\SanXuat\RootB\job.tif");
            Task gotB = await Task.WhenAny(rootBReady.Task, Task.Delay(3000));
            Assert.Same(rootBReady.Task, gotB);
            Assert.Contains(probedRoots, r => r.EndsWith("RootB", StringComparison.OrdinalIgnoreCase));
        }

        [Theory]
        [InlineData("version")]
        [InlineData("generation")]
        [InlineData("relpath")]
        [InlineData("untrack")]
        [InlineData("session")]
        [InlineData("deployment")]
        [InlineData("reset")]
        public async Task LateProbeResult_IsDiscardedWhenOrderOrScopeChanges(string mutation)
        {
            var probeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseProbe = new TaskCompletionSource<LocalSmbCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var emitted = new ConcurrentQueue<WorkshopFileReadinessEventArgs>();

            using var observer = new WorkshopFileObserver(
                (_, _, _) =>
                {
                    probeStarted.TrySetResult(true);
                    return releaseProbe.Task;
                },
                debounceWindow: TimeSpan.FromMilliseconds(20),
                fallbackPollInterval: TimeSpan.FromSeconds(30),
                delay: (span, ct) => Task.Delay(span, ct),
                watcherFactory: root => new FakePrinterWatcher(root));

            observer.FileReadinessChanged += (_, e) => emitted.Enqueue(e);
            var roots = new Dictionary<string, string> { ["T1"] = @"\\nas\SanXuat\Taimes" };
            observer.Configure(new WorkshopObserverScope(DeploymentA, 20, "in01"), roots);
            observer.SetTrackedOrders(
                new[] { new ObservedWorkshopOrder(601, "T1", "job.tif", 1, "gen-1") },
                probeImmediately: false);

            Task probeTask = observer.ProbeNowAsync("T1");
            await probeStarted.Task;

            switch (mutation)
            {
                case "version":
                    observer.TrackOrder(new ObservedWorkshopOrder(601, "T1", "job.tif", 2, "gen-1"), probeImmediately: false);
                    break;
                case "generation":
                    observer.TrackOrder(new ObservedWorkshopOrder(601, "T1", "job.tif", 1, "gen-2"), probeImmediately: false);
                    break;
                case "relpath":
                    observer.TrackOrder(new ObservedWorkshopOrder(601, "T1", "job-new.tif", 1, "gen-1"), probeImmediately: false);
                    break;
                case "untrack":
                    observer.UntrackOrder(601);
                    break;
                case "session":
                    observer.Configure(new WorkshopObserverScope(DeploymentA, 21, "in01"), roots);
                    break;
                case "deployment":
                    observer.Configure(new WorkshopObserverScope(DeploymentB, 20, "in01"), roots);
                    break;
                case "reset":
                    observer.Reset();
                    break;
            }

            releaseProbe.TrySetResult(LocalSmbCheckResult.Exists);
            await probeTask;

            Assert.Empty(emitted);
        }

        [Theory]
        [InlineData(null, true)]
        [InlineData("", true)]
        [InlineData("   ", true)]
        [InlineData(".banner.tif.a1b2c3", true)]
        [InlineData("._banner.tif", true)]
        [InlineData("~$banner.tif", true)]
        [InlineData("foo.tmp", true)]
        [InlineData("bar.part", true)]
        [InlineData("baz.rsync-tmp", true)]
        [InlineData("#recycle", true)]
        [InlineData("@eaDir", true)]
        [InlineData("$RECYCLE.BIN", true)]
        [InlineData("Thumbs.db", true)]
        [InlineData("desktop.ini", true)]
        [InlineData("2026-12-25/#recycle/PW-001.tif", true)]
        [InlineData("2026-12-25/@eaDir/PW-001.tif", true)]
        [InlineData("2026-12-25/.hidden/PW-001.tif", true)]
        [InlineData("2026-12-25/PW-001_v1.tif", false)]
        [InlineData("Taimes/banner.jpeg", false)]
        [InlineData("PW-001.pdf", false)]
        public void IsIgnoredRsyncTempName_ClassifiesNamesAndSegments(string? input, bool expectedIgnored)
        {
            Assert.Equal(expectedIgnored, LocalSmbProbe.IsIgnoredRsyncTempName(input));
        }

        [Theory]
        [InlineData(@"C:\SanXuat", "2026/PW-001.tif")]
        [InlineData(@"\\nas\SanXuat", @"..\XuatFile\PW-001.tif")]
        [InlineData(@"\\nas\SanXuat", "job/CON.tif")]
        [InlineData(@"\\nas\SanXuat", "job/PW-001.rsync-tmp")]
        [InlineData(@"\\nas\SanXuat", "#recycle/PW-001.tif")]
        [InlineData(@"\\nas\SanXuat", "@eaDir/PW-001.tif")]
        [InlineData(@"\\nas\SanXuat", "")]
        [InlineData(null, "PW-001.tif")]
        public async Task ProbeFileUnderRootAsync_RejectsInvalidPaths(string? rootUnc, string? relPath)
        {
            using var tmp = new TempDirScope();
            var probe = new LocalSmbProbe(new LocalConfigStore(tmp.Path));
            LocalSmbCheckResult result = await probe.ProbeFileUnderRootAsync(rootUnc, relPath);
            Assert.Equal(LocalSmbCheckResult.InvalidPath, result);
        }

        [Fact]
        public async Task ProbeFileUnderRootAsync_ReturnsTimedOutOnZeroBudgetForValidUncPath()
        {
            using var tmp = new TempDirScope();
            var probe = new LocalSmbProbe(new LocalConfigStore(tmp.Path));
            LocalSmbCheckResult result = await probe.ProbeFileUnderRootAsync(
                @"\\nas.invalid\SanXuat\Taimes",
                "2026-12-25/PW-001_v1.tif",
                timeout: TimeSpan.Zero);
            Assert.Equal(LocalSmbCheckResult.TimedOut, result);
        }

        private sealed class FakePrinterWatcher : IPrinterDirectoryWatcher
        {
            public FakePrinterWatcher(string rootPath)
            {
                RootPath = rootPath;
            }

            public string RootPath { get; }
            public bool IsStarted { get; private set; }
            public bool IsDisposed { get; private set; }
            public event Action<string?>? FileChanged;
            public event Action<Exception?>? ErrorOccurred;

            public void Start() => IsStarted = true;

            public void RaiseFileChanged(string? fullPath) => FileChanged?.Invoke(fullPath);

            public void RaiseError(Exception? ex) => ErrorOccurred?.Invoke(ex);

            public void Dispose() => IsDisposed = true;
        }

        private sealed class DelayGate
        {
            private readonly TimeSpan _gatedInterval;
            private readonly ConcurrentDictionary<int, TaskCompletionSource<bool>> _waits = new();
            private readonly ConcurrentDictionary<int, TaskCompletionSource<bool>> _releases = new();
            private int _callCount;

            public DelayGate(TimeSpan gatedInterval)
            {
                _gatedInterval = gatedInterval;
            }

            public int CallCount => Volatile.Read(ref _callCount);

            public Task DelayAsync(TimeSpan interval, CancellationToken ct)
            {
                if (interval != _gatedInterval)
                {
                    return Task.Delay(interval, ct);
                }

                int index = Interlocked.Increment(ref _callCount);
                _waits.GetOrAdd(index, _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously))
                    .TrySetResult(true);
                TaskCompletionSource<bool> release = _releases.GetOrAdd(
                    index,
                    _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));

                if (ct.CanBeCanceled)
                {
                    ct.Register(() => release.TrySetCanceled(ct));
                }
                return release.Task;
            }

            public async Task WaitForCallAsync(int callNumber)
            {
                TaskCompletionSource<bool> wait = _waits.GetOrAdd(
                    callNumber,
                    _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
                Task completed = await Task.WhenAny(wait.Task, Task.Delay(3000));
                Assert.Same(wait.Task, completed);
            }

            public void ReleaseCall(int callNumber)
            {
                _releases.GetOrAdd(
                    callNumber,
                    _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously))
                    .TrySetResult(true);
            }
        }
    }
}
