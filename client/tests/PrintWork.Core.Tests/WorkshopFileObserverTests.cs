using System;
using System.Collections.Concurrent;
using System.IO;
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
        public async Task RealFileSystemWatcher_SingleRoot_IgnoresRsyncTempFiles_AndProbesDateAndManualSubfolders()
        {
            using var tmp = new TempDirScope();
            string sanXuatDir = Path.Combine(tmp.Path, "SanXuat");
            string dateDir = Path.Combine(sanXuatDir, "2026-12-25");
            string manualDir = Path.Combine(sanXuatDir, "Taimes");
            Directory.CreateDirectory(dateDir);
            Directory.CreateDirectory(manualDir);
            Directory.CreateDirectory(Path.Combine(sanXuatDir, "#recycle"));

            int probeCalls = 0;
            var watchingTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var readyEvents = new ConcurrentDictionary<long, WorkshopFileReadinessEventArgs>();
            var bothReadyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var observer = new WorkshopFileObserver(
                (root, relPath, _) =>
                {
                    Interlocked.Increment(ref probeCalls);
                    string candidate = Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar));
                    return Task.FromResult(File.Exists(candidate) ? LocalSmbCheckResult.Exists : LocalSmbCheckResult.Missing);
                },
                debounceWindow: TimeSpan.FromMilliseconds(100),
                fallbackPollInterval: TimeSpan.FromSeconds(30));

            observer.WatcherStateChanged += (_, e) =>
            {
                if (e.State == WorkshopWatcherState.Watching)
                {
                    watchingTcs.TrySetResult(true);
                }
            };
            observer.FileReadinessChanged += (_, e) =>
            {
                if (e.IsReady)
                {
                    readyEvents[e.OrderId] = e;
                    if (readyEvents.ContainsKey(101) && readyEvents.ContainsKey(102))
                    {
                        bothReadyTcs.TrySetResult(true);
                    }
                }
            };

            observer.Configure(DeploymentA, 10, "IN01", sanXuatDir);
            await WaitForAsync(watchingTcs.Task);
            observer.SetTrackedOrders(
                new[]
                {
                    new ObservedWorkshopOrder(101, "2026-12-25/PW-2026-000001_v1_banner.tif", 1, "gen-1", printerId: 1),
                    new ObservedWorkshopOrder(102, "Taimes/x.tif", 1, "gen-2", printerId: 2),
                },
                probeImmediately: false);

            // Rsync temp files, Office locks, and NAS system folders in subdirectories must never trigger a probe.
            string dateTemp = Path.Combine(dateDir, ".PW-2026-000001_v1_banner.tif.a1b2c3");
            string manualTemp = Path.Combine(manualDir, ".x.tif.999");
            File.WriteAllText(dateTemp, "partial");
            File.WriteAllText(manualTemp, "partial");
            File.WriteAllText(Path.Combine(dateDir, "PW-2026-000001.tif.tmp"), "tmp");
            File.WriteAllText(Path.Combine(manualDir, "x.tif.part"), "part");
            File.WriteAllText(Path.Combine(dateDir, "~$PW-2026-000001.tif"), "lock");
            File.WriteAllText(Path.Combine(sanXuatDir, "#recycle", "PW-2026-000001_v1_banner.tif"), "trash");

            await Task.Delay(450);
            Assert.Equal(0, Volatile.Read(ref probeCalls));
            Assert.Empty(readyEvents);

            // Final rsync renames in both date and manual subfolders trigger readiness.
            File.Move(dateTemp, Path.Combine(dateDir, "PW-2026-000001_v1_banner.tif"));
            File.Move(manualTemp, Path.Combine(manualDir, "x.tif"));

            await WaitForAsync(bothReadyTcs.Task, timeoutMs: 5000);

            WorkshopFileReadinessEventArgs evDate = readyEvents[101];
            Assert.Equal(DeploymentA, evDate.DeploymentId);
            Assert.Equal(10, evDate.SessionId);
            Assert.Equal("in01", evDate.Username);
            Assert.Equal(1, evDate.PrinterId);
            Assert.Equal("2026-12-25/PW-2026-000001_v1_banner.tif", evDate.FileRelPath);
            Assert.Equal(1, evDate.FileVersion);
            Assert.Equal("gen-1", evDate.FileGeneration);
            Assert.Equal(LocalSmbCheckResult.Exists, evDate.Result);
            Assert.True(evDate.IsReady);

            WorkshopFileReadinessEventArgs evManual = readyEvents[102];
            Assert.Equal(2, evManual.PrinterId);
            Assert.Equal("Taimes/x.tif", evManual.FileRelPath);
            Assert.Equal("gen-2", evManual.FileGeneration);
            Assert.True(evManual.IsReady);
        }

        [Fact]
        public async Task HealthyWatcher_DoesNotStartFallbackPoll_AndCoalescesBurst()
        {
            var fakeWatcher = new FakeWorkshopWatcher();
            var recordedDelays = new ConcurrentQueue<TimeSpan>();
            var watchingTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var readyTcs = new TaskCompletionSource<WorkshopFileReadinessEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            int probeCount = 0;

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

            observer.WatcherStateChanged += (_, e) =>
            {
                if (e.State == WorkshopWatcherState.Watching)
                {
                    watchingTcs.TrySetResult(true);
                }
            };
            observer.FileReadinessChanged += (_, e) => readyTcs.TrySetResult(e);

            observer.Configure(DeploymentA, 11, "in01", @"\\nas\SanXuat");
            await WaitForAsync(watchingTcs.Task);
            observer.SetTrackedOrders(
                new[] { new ObservedWorkshopOrder(201, "2026-12-25/job.tif", 1, "g1", printerId: 5) },
                probeImmediately: false);

            Assert.DoesNotContain(TimeSpan.FromSeconds(30), recordedDelays);

            for (int i = 0; i < 5; i++)
            {
                fakeWatcher.RaiseFileChanged(@"2026-12-25\job.tif");
            }

            await WaitForAsync(readyTcs.Task);
            Assert.Equal(1, Volatile.Read(ref probeCount));
            Assert.DoesNotContain(TimeSpan.FromSeconds(30), recordedDelays);
        }

        [Fact]
        public async Task BufferOverflowError_TransitionsToFaulted_PollsOn30sTick_RecoversAndStopsLoop()
        {
            var watcher1 = new FakeWorkshopWatcher();
            var watcher2 = new FakeWorkshopWatcher();
            int factoryCalls = 0;
            bool nasRecovered = false;

            var delayGate = new DelayGate(TimeSpan.FromSeconds(30));
            var stateEvents = new ConcurrentQueue<WorkshopWatcherStateChangedEventArgs>();
            var probes = new ConcurrentQueue<string>();
            var watching1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var faultedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var recoveredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var readyAfterRecovery = new TaskCompletionSource<WorkshopFileReadinessEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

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

            observer.WatcherStateChanged += (_, e) =>
            {
                stateEvents.Enqueue(e);
                if (e.State == WorkshopWatcherState.Watching)
                {
                    if (!watching1.Task.IsCompleted)
                    {
                        watching1.TrySetResult(true);
                    }
                    else
                    {
                        recoveredTcs.TrySetResult(true);
                    }
                }
                else if (e.State == WorkshopWatcherState.Faulted)
                {
                    faultedTcs.TrySetResult(true);
                }
            };
            observer.FileReadinessChanged += (_, e) =>
            {
                if (e.IsReady)
                {
                    readyAfterRecovery.TrySetResult(e);
                }
            };

            observer.Configure(DeploymentA, 12, "in01", @"\\nas\SanXuat");
            await WaitForAsync(watching1.Task);
            observer.SetTrackedOrders(
                new[] { new ObservedWorkshopOrder(301, "2026-12-25/banner.tif", 2, "g2") },
                probeImmediately: false);

            watcher1.RaiseError(new InternalBufferOverflowException("Buffer overflow"));
            await WaitForAsync(faultedTcs.Task);
            Assert.True(watcher1.IsDisposed);

            await delayGate.WaitForCallAsync(1);
            int probesBeforeTick1 = probes.Count;
            delayGate.ReleaseCall(1);

            await delayGate.WaitForCallAsync(2);
            Assert.True(probes.Count > probesBeforeTick1);

            nasRecovered = true;
            delayGate.ReleaseCall(2);

            await WaitForAsync(recoveredTcs.Task);
            await WaitForAsync(readyAfterRecovery.Task);
            Assert.True(watcher2.IsStarted);

            await Task.Delay(150);
            Assert.Equal(2, delayGate.CallCount);
            Assert.Contains(stateEvents, e => e.State == WorkshopWatcherState.Faulted);
            Assert.Contains(stateEvents, e => e.State == WorkshopWatcherState.Watching);
        }

        [Fact]
        public async Task MissingRootOnConfigure_StartsFaulted_PollsOn30sTick_RecoversWhenDirectoryAppears()
        {
            using var tmp = new TempDirScope();
            string missingRoot = Path.Combine(tmp.Path, "SanXuatMissing");
            var delayGate = new DelayGate(TimeSpan.FromSeconds(30));
            var faultedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var recoveredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var readyTcs = new TaskCompletionSource<WorkshopFileReadinessEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var observer = new WorkshopFileObserver(
                (root, relPath, _) =>
                {
                    string file = Path.Combine(root, relPath.Replace('/', Path.DirectorySeparatorChar));
                    return Task.FromResult(File.Exists(file) ? LocalSmbCheckResult.Exists : LocalSmbCheckResult.Missing);
                },
                debounceWindow: TimeSpan.FromMilliseconds(50),
                fallbackPollInterval: TimeSpan.FromSeconds(30),
                delay: delayGate.DelayAsync);

            observer.WatcherStateChanged += (_, e) =>
            {
                if (e.State == WorkshopWatcherState.Faulted)
                {
                    faultedTcs.TrySetResult(true);
                }
                else if (e.State == WorkshopWatcherState.Watching)
                {
                    recoveredTcs.TrySetResult(true);
                }
            };
            observer.FileReadinessChanged += (_, e) =>
            {
                if (e.IsReady)
                {
                    readyTcs.TrySetResult(e);
                }
            };

            observer.Configure(DeploymentA, 14, "in01", missingRoot);
            observer.SetTrackedOrders(
                new[] { new ObservedWorkshopOrder(401, "2026-12-25/PW-002_v1.tif", 1, "g1") },
                probeImmediately: false);

            await WaitForAsync(faultedTcs.Task);
            await delayGate.WaitForCallAsync(1);

            Directory.CreateDirectory(Path.Combine(missingRoot, "2026-12-25"));
            File.WriteAllText(Path.Combine(missingRoot, "2026-12-25", "PW-002_v1.tif"), "ready");
            delayGate.ReleaseCall(1);

            await WaitForAsync(recoveredTcs.Task);
            await WaitForAsync(readyTcs.Task);
            await Task.Delay(150);
            Assert.Equal(1, delayGate.CallCount);
        }

        [Theory]
        [InlineData("version")]
        [InlineData("generation")]
        [InlineData("relpath")]
        [InlineData("printerId")]
        [InlineData("removed")]
        [InlineData("sessionId")]
        [InlineData("deploymentId")]
        [InlineData("rootPath")]
        [InlineData("reset")]
        public async Task StaleProbeResults_AreDiscardedWhenOrderIdentityOrScopeChanges(string mutation)
        {
            var probeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseProbe = new TaskCompletionSource<LocalSmbCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var emitted = new ConcurrentQueue<WorkshopFileReadinessEventArgs>();

            using var observer = new WorkshopFileObserver(
                (root, _, _) =>
                {
                    if (root.EndsWith("SanXuatA", StringComparison.OrdinalIgnoreCase))
                    {
                        probeStarted.TrySetResult(true);
                        return releaseProbe.Task;
                    }

                    // Reconfiguring rootPath with the same scope triggers an immediate probe on the new root.
                    return Task.FromResult(LocalSmbCheckResult.Missing);
                },
                debounceWindow: TimeSpan.FromMilliseconds(20),
                fallbackPollInterval: TimeSpan.FromSeconds(30),
                delay: (span, ct) => Task.Delay(span, ct),
                watcherFactory: _ => new FakeWorkshopWatcher());

            observer.FileReadinessChanged += (_, e) => emitted.Enqueue(e);
            observer.Configure(DeploymentA, 20, "in01", @"\\nas\SanXuatA");
            observer.SetTrackedOrders(
                new[] { new ObservedWorkshopOrder(601, "2026-12-25/job.tif", 1, "gen-1", printerId: 1) },
                probeImmediately: false);

            Task probeTask = observer.ProbeNowAsync();
            await WaitForAsync(probeStarted.Task);

            switch (mutation)
            {
                case "version":
                    observer.SetTrackedOrders(
                        new[] { new ObservedWorkshopOrder(601, "2026-12-25/job.tif", 2, "gen-1", printerId: 1) },
                        probeImmediately: false);
                    break;
                case "generation":
                    observer.SetTrackedOrders(
                        new[] { new ObservedWorkshopOrder(601, "2026-12-25/job.tif", 1, "gen-2", printerId: 1) },
                        probeImmediately: false);
                    break;
                case "relpath":
                    observer.SetTrackedOrders(
                        new[] { new ObservedWorkshopOrder(601, "2026-12-25/job-new.tif", 1, "gen-1", printerId: 1) },
                        probeImmediately: false);
                    break;
                case "printerId":
                    observer.SetTrackedOrders(
                        new[] { new ObservedWorkshopOrder(601, "2026-12-25/job.tif", 1, "gen-1", printerId: 2) },
                        probeImmediately: false);
                    break;
                case "removed":
                    observer.SetTrackedOrders(Array.Empty<ObservedWorkshopOrder>(), probeImmediately: false);
                    break;
                case "sessionId":
                    observer.Configure(DeploymentA, 21, "in01", @"\\nas\SanXuatA");
                    break;
                case "deploymentId":
                    observer.Configure(DeploymentB, 20, "in01", @"\\nas\SanXuatA");
                    break;
                case "rootPath":
                    observer.Configure(DeploymentA, 20, "in01", @"\\nas\SanXuatB");
                    break;
                case "reset":
                    observer.Reset();
                    break;
            }

            releaseProbe.TrySetResult(LocalSmbCheckResult.Exists);
            await probeTask;

            if (mutation == "rootPath")
            {
                Assert.DoesNotContain(emitted, e => e.Result == LocalSmbCheckResult.Exists);
            }
            else
            {
                Assert.Empty(emitted);
            }
        }

        [Fact]
        public async Task TimedOut_Enables30sFallbackLoop_AndReprobesToExistsWithoutFileEvent()
        {
            var fakeWatcher = new FakeWorkshopWatcher();
            var delayGate = new DelayGate(TimeSpan.FromSeconds(30));
            var watchingTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstEventTcs = new TaskCompletionSource<WorkshopFileReadinessEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            var existsEventTcs = new TaskCompletionSource<WorkshopFileReadinessEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            int probeCalls = 0;

            using var observer = new WorkshopFileObserver(
                (_, _, _) =>
                {
                    int call = Interlocked.Increment(ref probeCalls);
                    return Task.FromResult(call == 1 ? LocalSmbCheckResult.TimedOut : LocalSmbCheckResult.Exists);
                },
                debounceWindow: TimeSpan.FromMilliseconds(20),
                fallbackPollInterval: TimeSpan.FromSeconds(30),
                delay: delayGate.DelayAsync,
                watcherFactory: _ => fakeWatcher);

            observer.WatcherStateChanged += (_, e) =>
            {
                if (e.State == WorkshopWatcherState.Watching)
                {
                    watchingTcs.TrySetResult(true);
                }
            };
            observer.FileReadinessChanged += (_, e) =>
            {
                firstEventTcs.TrySetResult(e);
                if (e.Result == LocalSmbCheckResult.Exists)
                {
                    existsEventTcs.TrySetResult(e);
                }
            };

            observer.Configure(DeploymentA, 30, "in01", @"\\nas\SanXuat");
            await WaitForAsync(watchingTcs.Task);
            observer.SetTrackedOrders(
                new[] { new ObservedWorkshopOrder(701, "2026-12-25/PW-2026-000001_v1_banner.tif", 1, "g1") },
                probeImmediately: false);

            await observer.ProbeNowAsync();
            await WaitForAsync(firstEventTcs.Task);
            Assert.Equal(LocalSmbCheckResult.TimedOut, (await firstEventTcs.Task).Result);

            await delayGate.WaitForCallAsync(1);
            delayGate.ReleaseCall(1);

            await WaitForAsync(existsEventTcs.Task);
            Assert.Equal(LocalSmbCheckResult.Exists, (await existsEventTcs.Task).Result);

            await Task.Delay(150);
            Assert.Equal(1, delayGate.CallCount);
        }

        [Fact]
        public async Task Configure_RootChangedWithSameScope_ProbesTrackedOrdersImmediatelyWithoutFileEvent()
        {
            var watcherA = new FakeWorkshopWatcher();
            var existsEventTcs = new TaskCompletionSource<WorkshopFileReadinessEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
            var watchingA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var observer = new WorkshopFileObserver(
                (root, _, _) => Task.FromResult(
                    root.EndsWith("SanXuatB", StringComparison.OrdinalIgnoreCase)
                        ? LocalSmbCheckResult.Exists
                        : LocalSmbCheckResult.Missing),
                debounceWindow: TimeSpan.FromMilliseconds(20),
                fallbackPollInterval: TimeSpan.FromSeconds(30),
                delay: (span, ct) => Task.Delay(span, ct),
                watcherFactory: root => root.EndsWith("SanXuatA", StringComparison.OrdinalIgnoreCase) ? watcherA : new FakeWorkshopWatcher());

            observer.WatcherStateChanged += (_, e) =>
            {
                if (e.State == WorkshopWatcherState.Watching)
                {
                    watchingA.TrySetResult(true);
                }
            };
            observer.FileReadinessChanged += (_, e) =>
            {
                if (e.Result == LocalSmbCheckResult.Exists)
                {
                    existsEventTcs.TrySetResult(e);
                }
            };

            observer.Configure(DeploymentA, 31, "in01", @"\\nas\SanXuatA");
            await WaitForAsync(watchingA.Task);
            observer.SetTrackedOrders(
                new[] { new ObservedWorkshopOrder(702, "Taimes/x.tif", 1, "g1") },
                probeImmediately: false);

            observer.Configure(DeploymentA, 31, "in01", @"\\nas\SanXuatB");
            Assert.True(watcherA.IsDisposed);

            await WaitForAsync(existsEventTcs.Task);
            Assert.Equal(LocalSmbCheckResult.Exists, (await existsEventTcs.Task).Result);
        }

        [Fact]
        public async Task NotifySmbReconnectedAsync_RecreatesHealthyWatcherAndProbes()
        {
            var watcher1 = new FakeWorkshopWatcher();
            var watcher2 = new FakeWorkshopWatcher();
            var watchingTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int factoryCalls = 0;
            int probeCalls = 0;

            using var observer = new WorkshopFileObserver(
                (_, _, _) =>
                {
                    Interlocked.Increment(ref probeCalls);
                    return Task.FromResult(LocalSmbCheckResult.Exists);
                },
                debounceWindow: TimeSpan.FromMilliseconds(20),
                fallbackPollInterval: TimeSpan.FromSeconds(30),
                delay: (span, ct) => Task.Delay(span, ct),
                watcherFactory: _ => Interlocked.Increment(ref factoryCalls) == 1 ? watcher1 : watcher2);

            observer.WatcherStateChanged += (_, e) =>
            {
                if (e.State == WorkshopWatcherState.Watching)
                {
                    watchingTcs.TrySetResult(true);
                }
            };

            observer.Configure(DeploymentA, 32, "in01", @"\\nas\SanXuat");
            await WaitForAsync(watchingTcs.Task);
            observer.SetTrackedOrders(
                new[] { new ObservedWorkshopOrder(703, "2026-12-25/PW-2026-000001_v1_banner.tif", 1, "g1") },
                probeImmediately: false);

            await observer.NotifySmbReconnectedAsync();

            Assert.True(watcher1.IsDisposed);
            Assert.True(watcher2.IsStarted);
            Assert.Equal(2, Volatile.Read(ref factoryCalls));
            Assert.True(Volatile.Read(ref probeCalls) >= 1);
        }

        [Fact]
        public async Task Configure_SlowWatcherFactory_ReturnsImmediatelyWithoutBlockingCaller()
        {
            using var factoryGate = new ManualResetEventSlim(false);
            var factoryExited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var watchingTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var observer = new WorkshopFileObserver(
                (_, _, _) => Task.FromResult(LocalSmbCheckResult.Exists),
                debounceWindow: TimeSpan.FromMilliseconds(20),
                fallbackPollInterval: TimeSpan.FromSeconds(30),
                delay: (span, ct) => Task.Delay(span, ct),
                watcherFactory: _ =>
                {
                    try
                    {
                        factoryGate.Wait(TimeSpan.FromSeconds(5));
                        return new FakeWorkshopWatcher();
                    }
                    finally
                    {
                        factoryExited.TrySetResult(true);
                    }
                });

            observer.WatcherStateChanged += (_, e) =>
            {
                if (e.State == WorkshopWatcherState.Watching)
                {
                    watchingTcs.TrySetResult(true);
                }
            };

            try
            {
                observer.Configure(DeploymentA, 33, "in01", @"\\nas\SanXuat");
                Assert.False(factoryExited.Task.IsCompleted); // the factory cannot end before the gate opens

                factoryGate.Set();
                await WaitForAsync(watchingTcs.Task);
            }
            finally
            {
                factoryGate.Set();
                await Task.WhenAny(factoryExited.Task, Task.Delay(1000));
            }
        }

        [Fact]
        public async Task Configure_FileArrivesBeforeWatcherStarts_IsStillFound()
        {
            using var probed = new ManualResetEventSlim(false);
            bool arrived = false;
            var found = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var observer = new WorkshopFileObserver(
                (_, _, _) =>
                {
                    LocalSmbCheckResult result = Volatile.Read(ref arrived) ? LocalSmbCheckResult.Exists : LocalSmbCheckResult.Missing;
                    probed.Set();
                    return Task.FromResult(result);
                },
                watcherFactory: _ =>
                {
                    probed.Wait(TimeSpan.FromMilliseconds(500)); // a check that runs beside the start looks before the file is there
                    Volatile.Write(ref arrived, true);
                    return new FakeWorkshopWatcher();
                });
            observer.FileReadinessChanged += (_, e) =>
            {
                if (e.IsReady)
                {
                    found.TrySetResult(true);
                }
            };
            observer.Configure(DeploymentA, 34, "in01", null);
            observer.SetTrackedOrders(new[] { new ObservedWorkshopOrder(703, "Taimes/x.tif", 1, "g1") });

            observer.Configure(DeploymentA, 34, "in01", @"\\nas\SanXuat");
            await WaitForAsync(found.Task);
        }

        [Fact]
        public async Task ResetAndDispose_Stop30sFallbackLoopAndDisposeWatcher()
        {
            var watcher1 = new FakeWorkshopWatcher();
            var watcher2 = new FakeWorkshopWatcher();
            int factoryCalls = 0;
            var delayGate = new DelayGate(TimeSpan.FromSeconds(30));
            var watching1 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var watching2 = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var observer = new WorkshopFileObserver(
                (_, _, _) => Task.FromResult(LocalSmbCheckResult.TimedOut),
                debounceWindow: TimeSpan.FromMilliseconds(20),
                fallbackPollInterval: TimeSpan.FromSeconds(30),
                delay: delayGate.DelayAsync,
                watcherFactory: _ => Interlocked.Increment(ref factoryCalls) == 1 ? watcher1 : watcher2);

            observer.WatcherStateChanged += (_, e) =>
            {
                if (e.State == WorkshopWatcherState.Watching)
                {
                    if (!watching1.Task.IsCompleted)
                    {
                        watching1.TrySetResult(true);
                    }
                    else
                    {
                        watching2.TrySetResult(true);
                    }
                }
            };

            // Reset stops active fallback loop and disposes watcher.
            observer.Configure(DeploymentA, 40, "in01", @"\\nas\SanXuat");
            await WaitForAsync(watching1.Task);
            observer.SetTrackedOrders(new[] { new ObservedWorkshopOrder(801, "2026-12-25/job.tif", 1) }, probeImmediately: false);
            await observer.ProbeNowAsync();
            await delayGate.WaitForCallAsync(1);

            observer.Reset();
            Assert.True(watcher1.IsDisposed);
            Assert.True(await delayGate.WaitForCanceledAsync(1));

            // Dispose stops active fallback loop and disposes watcher.
            observer.Configure(DeploymentA, 41, "in01", @"\\nas\SanXuat");
            await WaitForAsync(watching2.Task);
            observer.SetTrackedOrders(new[] { new ObservedWorkshopOrder(802, "Taimes/job.tif", 1) }, probeImmediately: false);
            await observer.ProbeNowAsync();
            await delayGate.WaitForCallAsync(2);

            observer.Dispose();
            Assert.True(watcher2.IsDisposed);
            Assert.True(await delayGate.WaitForCanceledAsync(2));
            await Task.Delay(100);
            Assert.Equal(2, delayGate.CallCount);
        }

        [Theory]
        [InlineData("2026-12-25/PW-2026-000001_v1_banner.tif", @"\\192.168.1.10\SanXuat\2026-12-25\PW-2026-000001_v1_banner.tif")]
        [InlineData("2026-11-22/PW-2026-000001_v1__CON.tif", @"\\192.168.1.10\SanXuat\2026-11-22\PW-2026-000001_v1__CON.tif")]
        [InlineData("Taimes/x.tif", @"\\192.168.1.10\SanXuat\Taimes\x.tif")]
        public async Task LocalSmbProbe_AcceptsDateAndManualPathsUnderSanXuat(string relPath, string expectedUnc)
        {
            const string root = @"\\192.168.1.10\SanXuat";
            Assert.Equal(expectedUnc, LocalSmbProbe.BuildUncPathUnderRoot(root, relPath));

            using var tmp = new TempDirScope();
            var probe = new LocalSmbProbe(new LocalConfigStore(tmp.Path));
            LocalSmbCheckResult result = await probe.ProbeFileUnderRootAsync(root, relPath, timeout: TimeSpan.Zero);
            Assert.NotEqual(LocalSmbCheckResult.InvalidPath, result);
            Assert.Equal(LocalSmbCheckResult.TimedOut, result);
        }

        [Theory]
        [InlineData(@"C:\SanXuat", "2026/PW-001.tif")]
        [InlineData(@"\\192.168.1.10\SanXuat", @"..\XuatFile\PW-001.tif")]
        [InlineData(@"\\192.168.1.10\SanXuat", "job/CON.tif")]
        [InlineData(@"\\192.168.1.10\SanXuat", "job/PW-001.rsync-tmp")]
        [InlineData(@"\\192.168.1.10\SanXuat", "#recycle/PW-001.tif")]
        [InlineData(@"\\192.168.1.10\SanXuat", "@eaDir/PW-001.tif")]
        [InlineData(@"\\192.168.1.10\SanXuat", "")]
        [InlineData(null, "PW-001.tif")]
        public async Task ProbeFileUnderRootAsync_RejectsInvalidPaths(string? rootUnc, string? relPath)
        {
            using var tmp = new TempDirScope();
            var probe = new LocalSmbProbe(new LocalConfigStore(tmp.Path));
            Assert.Equal(LocalSmbCheckResult.InvalidPath, await probe.ProbeFileUnderRootAsync(rootUnc, relPath));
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

        private static async Task WaitForAsync(Task task, int timeoutMs = 3000)
        {
            Task completed = await Task.WhenAny(task, Task.Delay(timeoutMs));
            Assert.Same(task, completed);
        }

        [Fact]
        public async Task FallbackLoop_ConcurrentTimeoutOnNewOrder_Keeps30sLoopRunningForAnotherTick()
        {
            var watcher = new FakeWorkshopWatcher();
            var delayGate = new DelayGate(TimeSpan.FromSeconds(30));
            var probeATick1Started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseProbeATick1 = new TaskCompletionSource<LocalSmbCheckResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var probeBTimedOut = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int probeACalls = 0;

            using var observer = new WorkshopFileObserver(
                async (_, relPath, _) =>
                {
                    if (relPath == "2026-12-25/PW-A_v1_a.tif")
                    {
                        int call = Interlocked.Increment(ref probeACalls);
                        if (call == 1)
                        {
                            return LocalSmbCheckResult.TimedOut;
                        }
                        if (call == 2)
                        {
                            probeATick1Started.TrySetResult(true);
                            return await releaseProbeATick1.Task;
                        }
                        return LocalSmbCheckResult.Exists;
                    }
                    probeBTimedOut.TrySetResult(true);
                    return LocalSmbCheckResult.TimedOut;
                },
                debounceWindow: TimeSpan.FromMilliseconds(20),
                fallbackPollInterval: TimeSpan.FromSeconds(30),
                delay: delayGate.DelayAsync,
                watcherFactory: _ => watcher);

            var watchingTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            observer.WatcherStateChanged += (_, e) =>
            {
                if (e.State == WorkshopWatcherState.Watching)
                {
                    watchingTcs.TrySetResult(true);
                }
            };

            observer.Configure(DeploymentA, 41, "in01", @"\\nas\SanXuat");
            await WaitForAsync(watchingTcs.Task);
            observer.SetTrackedOrders(
                new[] { new ObservedWorkshopOrder(901, "2026-12-25/PW-A_v1_a.tif", 1, "g1") },
                probeImmediately: false);

            // Initial probe for A times out -> starts 30s fallback loop (tick #1).
            await observer.ProbeNowAsync();
            await delayGate.WaitForCallAsync(1);
            delayGate.ReleaseCall(1);
            await WaitForAsync(probeATick1Started.Task);

            // While A's tick #1 probe is still in flight, add B whose probe times out.
            observer.SetTrackedOrders(
                new[]
                {
                    new ObservedWorkshopOrder(901, "2026-12-25/PW-A_v1_a.tif", 1, "g1"),
                    new ObservedWorkshopOrder(902, "2026-12-25/PW-B_v1_b.tif", 1, "g2"),
                },
                probeImmediately: true);
            await WaitForAsync(probeBTimedOut.Task);
            await Task.Delay(50);

            // Release A's tick #1 probe as Exists -> loop MUST schedule tick #2 for B's fresh timeout.
            releaseProbeATick1.TrySetResult(LocalSmbCheckResult.Exists);
            Task waitTick2 = delayGate.WaitForCallAsync(2);
            Task completed = await Task.WhenAny(waitTick2, Task.Delay(500));
            Assert.Same(waitTick2, completed);
        }

        [Fact]
        public async Task WatcherStateChanged_ThrowingOnFaulted_StillStarts30sLoopAndRecovers()
        {
            var recoveredWatcher = new FakeWorkshopWatcher();
            bool nasRecovered = false;
            var delayGate = new DelayGate(TimeSpan.FromSeconds(30));
            var recoveredTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var observer = new WorkshopFileObserver(
                (_, _, _) => Task.FromResult(LocalSmbCheckResult.Exists),
                debounceWindow: TimeSpan.FromMilliseconds(20),
                fallbackPollInterval: TimeSpan.FromSeconds(30),
                delay: delayGate.DelayAsync,
                watcherFactory: _ =>
                {
                    if (!nasRecovered)
                    {
                        throw new DirectoryNotFoundException("NAS down");
                    }
                    return recoveredWatcher;
                });

            observer.WatcherStateChanged += (_, e) =>
            {
                if (e.State == WorkshopWatcherState.Faulted)
                {
                    throw new InvalidOperationException("Subscriber failed on Faulted");
                }
                if (e.State == WorkshopWatcherState.Watching)
                {
                    recoveredTcs.TrySetResult(true);
                }
            };

            observer.Configure(DeploymentA, 42, "in01", @"\\nas\SanXuat");

            Task waitTick1 = delayGate.WaitForCallAsync(1);
            Task completedTick = await Task.WhenAny(waitTick1, Task.Delay(500));
            Assert.Same(waitTick1, completedTick);

            nasRecovered = true;
            delayGate.ReleaseCall(1);
            await WaitForAsync(recoveredTcs.Task);
            Assert.True(recoveredWatcher.IsStarted);
        }

        [Fact]
        public async Task FaultWatcher_RepeatedFailuresWhileFaulted_DoesNotReEmitFaultedEvery30s()
        {
            var delayGate = new DelayGate(TimeSpan.FromSeconds(30));
            int faultedEvents = 0;
            var firstFaulted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var observer = new WorkshopFileObserver(
                (_, _, _) => Task.FromResult(LocalSmbCheckResult.Missing),
                debounceWindow: TimeSpan.FromMilliseconds(20),
                fallbackPollInterval: TimeSpan.FromSeconds(30),
                delay: delayGate.DelayAsync,
                watcherFactory: _ => throw new DirectoryNotFoundException("NAS still offline"));

            observer.WatcherStateChanged += (_, e) =>
            {
                if (e.State == WorkshopWatcherState.Faulted)
                {
                    Interlocked.Increment(ref faultedEvents);
                    firstFaulted.TrySetResult(true);
                }
            };

            observer.Configure(DeploymentA, 43, "in01", @"\\nas\SanXuat");
            await WaitForAsync(firstFaulted.Task);
            await delayGate.WaitForCallAsync(1);
            delayGate.ReleaseCall(1);
            await delayGate.WaitForCallAsync(2);

            Assert.Equal(1, Volatile.Read(ref faultedEvents));
        }

        [Fact]
        public async Task PublicConstructor_WithLocalSmbProbe_RoutesToProbeFileUnderRootAsync()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            var probe = new LocalSmbProbe(store);
            var readiness = new TaskCompletionSource<WorkshopFileReadinessEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var observer = new WorkshopFileObserver(
                probe,
                debounceWindow: TimeSpan.FromMilliseconds(20),
                fallbackPollInterval: TimeSpan.FromSeconds(30));

            observer.FileReadinessChanged += (_, e) => readiness.TrySetResult(e);
            // Non-UNC root: ProbeFileUnderRootAsync returns InvalidPath, whereas CheckFileExistsAsync would return Unverified.
            observer.Configure(DeploymentA, 44, "in01", tmp.Path);
            observer.SetTrackedOrders(
                new[] { new ObservedWorkshopOrder(904, "2026-12-25/PW-2026-000904_v1_job.tif", 1, "g1") },
                probeImmediately: false);

            await observer.ProbeNowAsync();
            await WaitForAsync(readiness.Task);
            WorkshopFileReadinessEventArgs ev = await readiness.Task;
            Assert.Equal(LocalSmbCheckResult.InvalidPath, ev.Result);
        }

        private sealed class FakeWorkshopWatcher : IWorkshopDirectoryWatcher
        {
            public bool IsStarted { get; private set; }
            public bool IsDisposed { get; private set; }
            public event Action<string?>? FileChanged;
            public event Action<Exception?>? ErrorOccurred;

            public void Start() => IsStarted = true;

            public void RaiseFileChanged(string? relativePath) => FileChanged?.Invoke(relativePath);

            public void RaiseError(Exception? ex) => ErrorOccurred?.Invoke(ex);

            public void Dispose() => IsDisposed = true;
        }

        private sealed class DelayGate
        {
            private readonly TimeSpan _gatedInterval;
            private readonly ConcurrentDictionary<int, TaskCompletionSource<bool>> _waits = new();
            private readonly ConcurrentDictionary<int, TaskCompletionSource<bool>> _releases = new();
            private readonly ConcurrentDictionary<int, TaskCompletionSource<bool>> _canceled = new();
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
                TaskCompletionSource<bool> canceled = _canceled.GetOrAdd(
                    index,
                    _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));

                if (ct.CanBeCanceled)
                {
                    ct.Register(() =>
                    {
                        canceled.TrySetResult(true);
                        release.TrySetCanceled(ct);
                    });
                }
                return release.Task;
            }

            public async Task WaitForCallAsync(int callNumber) =>
                await WaitForAsync(_waits.GetOrAdd(
                    callNumber,
                    _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)).Task);

            public async Task<bool> WaitForCanceledAsync(int callNumber)
            {
                Task task = _canceled.GetOrAdd(
                    callNumber,
                    _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                return ReferenceEquals(await Task.WhenAny(task, Task.Delay(3000)), task);
            }

            public void ReleaseCall(int callNumber) =>
                _releases.GetOrAdd(
                    callNumber,
                    _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(true);
        }
    }
}
