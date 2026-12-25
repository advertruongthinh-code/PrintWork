using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Resources;
using PrintWork.Launcher;

namespace PrintWork.Desktop.Services
{
    internal enum HandoffOutcome
    {
        Committed,
        ChannelLost,
        TimedOut,
        Rejected,
    }

    /// <summary>
    /// Parent/replacer handoff of section 2: two anonymous pipes, one JSON line each way (ready, commit), with the
    /// Core PortableSwapService handoff and parent-exit timeouts. The replacer never copies before commit and before the verified parent exited.
    /// </summary>
    internal static class PortableUpdateHandoff
    {
        public const int ExitOk = 0;
        public const int ExitNoJournal = 3;
        public const int ExitLockBusy = 4;
        public const int ExitWrongParent = 5;
        public const int ExitNoCommit = 6;
        public const int ExitParentAlive = 7;
        public const int ExitSwapFailed = 8;
        public const int ExitNeedsIntervention = 9;
        /// <summary>Another program held a file of the run: the restarted Desktop finishes or undoes it from the journal.</summary>
        public const int ExitUnfinished = 10;

        /// <summary>Phase 1 set by App: close the Web host, its windows and the SSE listener before the replacer starts.</summary>
        internal static Func<Task>? BeforeHandoff { get; set; }

        /// <summary>Set by App: after phase 1 a failed handoff reopens the 426 screen (retry or exit) with this resource key as the reason.</summary>
        internal static Action<string>? HandoffFailed { get; set; }

        /// <summary>
        /// Startup entry, before the session mutex: under the update lock finishes or undoes unfinished runs (a run that
        /// is only prepared, when no other session may still hand it off), then deletes finished run folders unless another
        /// session is alive: it may run from the recovery copy inside one of them.
        /// Null when a replacer holds the lock; otherwise the runs this call left in needs_intervention.
        /// </summary>
        internal static IReadOnlyList<PortableSwapJournal>? RecoverAtStartup(string installRoot, PortableSwapService swap, bool otherSessionAlive)
        {
            using var updateLock = new Mutex(false, PortableSwapService.UpdateLockName(installRoot));
            try
            {
                if (!updateLock.WaitOne(0))
                {
                    return null;
                }
            }
            catch (AbandonedMutexException)
            {
                // A replacer died holding the lock; we own it now and its journal decides.
            }
            try
            {
                var intervention = new List<PortableSwapJournal>();
                foreach (PortableSwapJournal run in swap.FindRuns(installRoot).Where(run =>
                    run.CompletedPhase is PortableSwapPhase.Staged or PortableSwapPhase.OldRenamed or PortableSwapPhase.NewMoved or PortableSwapPhase.Verified ||
                    (run.CompletedPhase == PortableSwapPhase.None && !otherSessionAlive)))
                {
                    if (swap.Recover(run) == PortableSwapPhase.NeedsIntervention)
                    {
                        intervention.Add(run);
                    }
                }
                if (!otherSessionAlive)
                {
                    swap.CleanupFinishedRuns(installRoot);
                }
                return intervention;
            }
            finally
            {
                updateLock.ReleaseMutex();
            }
        }

        /// <summary>The Desktop exe the install selects when it is not this folder: a flat install after its first swap, an old folder, or a newer flat copy.</summary>
        internal static string? ActiveVersionElsewhere(string installRoot, string appDir)
        {
            string? active = PortableLayout.ResolveAppDirectory(installRoot);
            return active is null || string.Equals(Path.GetFullPath(active).TrimEnd('\\'), Path.GetFullPath(appDir).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase) ? null : Path.Combine(active, PortableLayout.AppExeName);
        }

        /// <summary>Starts a Desktop exe with this process's arguments unchanged.</summary>
        internal static void StartDesktop(string exe, IEnumerable<string> args)
        {
            using Process? _ = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                Arguments = LauncherTarget.JoinArguments(args),
                WorkingDirectory = Path.GetDirectoryName(exe) ?? string.Empty,
            });
        }

        /// <summary>Normal startups call this before and after taking the session mutex; a held lock means a replace is running.</summary>
        public static bool IsUpdateLockHeld(string installRoot)
        {
            using var mutex = new Mutex(false, PortableSwapService.UpdateLockName(installRoot));
            try
            {
                if (!mutex.WaitOne(0))
                {
                    return true;
                }
            }
            catch (AbandonedMutexException)
            {
                // A replacer died holding the lock; we own it now and startup recovery decides from the journal.
            }
            mutex.ReleaseMutex();
            return false;
        }

        /// <summary>
        /// One update flow for the WPF gate and the Web bridge: an .exe installer runs as before, a Portable .zip is
        /// prepared by Core, then handed to the verified recovery copy. Nothing in the install folder changes here.
        /// Phase 1 (with the WebView2 browser exit) and the wait for ready share one handoff limit.
        /// </summary>
        public static async Task<(bool Success, string? ErrorKey)> StartAsync(UpdateService updates, LocalConfigStore store,
            ReleaseManifestResponse manifest, Action exitForUpdate, IProgress<double>? progress, CancellationToken ct, TimeSpan? handoffLimit = null)
        {
            if (!manifest.Filename.Trim().EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                return await updates.DownloadVerifyAndLaunchInstallerAsync(manifest, exitForUpdate, progress, ct);
            }
            (PreparedPortableUpdate? prepared, string? errorKey) = await updates.PreparePortableUpdateAsync(manifest, progress, ct);
            if (prepared is null)
            {
                return (false, errorKey);
            }
            bool closedForHandoff = false;
            // Every failure ends below: the Web host and SSE may already be closed, so the 426 screen must come back.
            try
            {
                ct.ThrowIfCancellationRequested();
                TimeSpan limit = handoffLimit ?? PortableSwapService.HandoffTimeout;
                var spent = Stopwatch.StartNew();
                if (BeforeHandoff is not null)
                {
                    closedForHandoff = true;
                    Task closing = BeforeHandoff();
                    if (await Task.WhenAny(closing, Task.Delay(limit)) != closing)
                    {
                        throw new TimeoutException("The Web host or its browser did not close in time.");
                    }
                    await closing;
                }
                TimeSpan left = limit - spent.Elapsed;
                HandoffOutcome outcome = left <= TimeSpan.Zero ? HandoffOutcome.TimedOut
                    : await RunParentAsync(Path.Combine(prepared.RecoveryDirectory, PortableLayout.AppExeName),
                        prepared.RunId, prepared.Journal.Nonce, left);
                if (outcome == HandoffOutcome.Committed)
                {
                    exitForUpdate();
                    return (true, null);
                }
                store.LogWarning($"Portable update handoff ended without commit: {outcome}");
            }
            catch (Exception ex)
            {
                store.LogWarning($"Portable update handoff failed: {ex.GetType().Name}");
            }
            try
            {
                // Not handed over: mark the run rolled back so the replacer never copies and startup cleanup removes it.
                new PortableSwapService(store).Recover(prepared.Journal);
            }
            catch (Exception ex)
            {
                store.LogWarning($"Portable update run was not rolled back: {ex.GetType().Name}");
            }
            if (closedForHandoff)
            {
                HandoffFailed?.Invoke(LocalizationKeys.UpdateHandoffFailed);
            }
            return (false, LocalizationKeys.UpdateHandoffFailed);
        }

        /// <summary>Parent side: start the verified recovery copy, wait for a matching ready, then send commit.</summary>
        private static async Task<HandoffOutcome> RunParentAsync(string recoveryExe, string runId, string nonce, TimeSpan timeout)
        {
            using var toChild = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            using var fromChild = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            var psi = new ProcessStartInfo(recoveryExe)
            {
                UseShellExecute = false,
                Arguments = "--apply-portable-update --run-id " + runId +
                    " --pipe-in " + toChild.GetClientHandleAsString() + " --pipe-out " + fromChild.GetClientHandleAsString(),
                WorkingDirectory = Path.GetDirectoryName(recoveryExe) ?? string.Empty,
            };
            using Process child = Process.Start(psi) ?? throw new InvalidOperationException("Replacer did not start.");
            toChild.DisposeLocalCopyOfClientHandle();
            fromChild.DisposeLocalCopyOfClientHandle();
            using var reader = new StreamReader(fromChild, new UTF8Encoding(false));
            using var writer = new StreamWriter(toChild, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            return await ParentExchangeAsync(reader, writer, runId, nonce, child.Id, child.StartTime.ToUniversalTime(), timeout)
                .ConfigureAwait(false);
        }

        internal static async Task<HandoffOutcome> ParentExchangeAsync(TextReader fromChild, TextWriter toChild,
            string runId, string nonce, int childPid, DateTime childStartUtc, TimeSpan timeout)
        {
            (bool timedOut, string? line) = await ReadLineAsync(fromChild, timeout).ConfigureAwait(false);
            if (line is null)
            {
                return timedOut ? HandoffOutcome.TimedOut : HandoffOutcome.ChannelLost;
            }
            if (!TryParse(line, out JsonElement msg) || Str(msg, "type") != "ready" || Str(msg, "run_id") != runId ||
                !LocalWebHost.FixedEquals(Str(msg, "nonce") ?? string.Empty, nonce) ||
                !msg.TryGetProperty("child_pid", out JsonElement pid) || pid.ValueKind != JsonValueKind.Number ||
                pid.GetInt32() != childPid ||
                !DateTime.TryParse(Str(msg, "child_start_utc"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out DateTime start) ||
                Math.Abs((start - childStartUtc).TotalSeconds) > 1)
            {
                return HandoffOutcome.Rejected;
            }
            try
            {
                await toChild.WriteLineAsync(JsonSerializer.Serialize(new { type = "commit", run_id = runId, nonce })).ConfigureAwait(false);
                await toChild.FlushAsync().ConfigureAwait(false);
            }
            catch (IOException)
            {
                return HandoffOutcome.ChannelLost;
            }
            return HandoffOutcome.Committed;
        }

        /// <summary>
        /// Replacer entry (--apply-portable-update). Runs before any UI or session lock. The target is the verified
        /// parent's install root and must match the journal; <paramref name="swap"/> runs only after commit and after
        /// that parent exited. Done, rolled back or unfinished restarts through the fixed launcher once the lock is released;
        /// a failure after commit tells the user what to do.
        /// </summary>
        public static int RunChild(StartupOptions options, Func<string, string> installRootOf,
            Func<string, string, PortableSwapJournal?> readJournal, Func<string, string, PortableSwapPhase> swap)
        {
            using Process self = Process.GetCurrentProcess();
            using Process? parent = OpenParent(self);
            string? parentExe = ParentExe(parent);
            if (parent is null || parentExe is null)
            {
                return ExitWrongParent;
            }
            string target = installRootOf(Path.GetDirectoryName(parentExe) ?? string.Empty);
            PortableSwapJournal? journal = readJournal(options.RunId, target);
            if (journal is null)
            {
                return ExitNoJournal;
            }
            int code = RunLocked(options, journal, self.Id, self.StartTime.ToUniversalTime(),
                () => parent.WaitForExit((int)PortableSwapService.ParentExitTimeout.TotalMilliseconds) && parent.HasExited, swap);
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            (string? noticeKey, bool restart) = AfterReplace(code, parent.HasExited);
            if (noticeKey is not null)
            {
                System.Windows.MessageBox.Show(loc.Format(noticeKey, journal.TargetDir), loc.Get(LocalizationKeys.AppTitle),
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
            }
            if (restart)
            {
                string? exe = new[]
                {
                    Path.Combine(journal.TargetDir, PortableLayout.LauncherFileName),
                    PortableLayout.ResolveAppDirectory(journal.TargetDir) is string dir ? Path.Combine(dir, PortableLayout.AppExeName) : null,
                    Path.Combine(journal.TargetDir, PortableLayout.AppExeName),
                }.FirstOrDefault(File.Exists);
                if (exe is not null)
                {
                    StartDesktop(exe, Array.Empty<string>());
                }
            }
            return code;
        }

        /// <summary>What the replacer does after an exit code: the message to show, if any, and whether it starts the launcher.</summary>
        internal static (string? NoticeKey, bool Restart) AfterReplace(int code, bool parentExited) => code switch
        {
            ExitOk or ExitUnfinished => (null, true),
            ExitSwapFailed => (LocalizationKeys.UpdateNotApplied, true),
            ExitNoCommit when parentExited => (LocalizationKeys.UpdateNotApplied, true),
            ExitParentAlive => (LocalizationKeys.UpdateParentStillRunning, false),
            ExitNeedsIntervention => (LocalizationKeys.UpdateNeedsIntervention, false),
            _ => (null, false),
        };

        /// <summary>
        /// Lock, ready/commit, parent exit and swap on the calling thread only: a Mutex must be released by the thread
        /// that acquired it, so nothing here may resume on another thread.
        /// </summary>
        internal static int RunLocked(StartupOptions options, PortableSwapJournal journal, int selfPid, DateTime selfStartUtc,
            Func<bool> parentExited, Func<string, string, PortableSwapPhase> swap)
        {
            using var updateLock = new Mutex(false, PortableSwapService.UpdateLockName(journal.TargetDir));
            try
            {
                if (!updateLock.WaitOne(0))
                {
                    return ExitLockBusy;
                }
            }
            catch (AbandonedMutexException)
            {
                // A replacer died holding the lock; we own it now.
            }
            try
            {
                using var fromParent = new AnonymousPipeClientStream(PipeDirection.In, options.PipeIn);
                using var toParent = new AnonymousPipeClientStream(PipeDirection.Out, options.PipeOut);
                using var reader = new StreamReader(fromParent, new UTF8Encoding(false));
                using var writer = new StreamWriter(toParent, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                if (!ChildExchangeAsync(reader, writer, options.RunId, journal.Nonce, selfPid, selfStartUtc, PortableSwapService.HandoffTimeout)
                    .GetAwaiter().GetResult())
                {
                    return ExitNoCommit;
                }
                if (!parentExited())
                {
                    return ExitParentAlive;
                }
                return swap(options.RunId, journal.TargetDir) switch
                {
                    PortableSwapPhase.Done => ExitOk,
                    PortableSwapPhase.RolledBack => ExitSwapFailed,
                    PortableSwapPhase.NeedsIntervention => ExitNeedsIntervention,
                    _ => ExitUnfinished,
                };
            }
            finally
            {
                updateLock.ReleaseMutex();
            }
        }

        internal static async Task<bool> ChildExchangeAsync(TextReader fromParent, TextWriter toParent,
            string runId, string nonce, int childPid, DateTime childStartUtc, TimeSpan timeout)
        {
            try
            {
                await toParent.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    type = "ready",
                    run_id = runId,
                    nonce,
                    child_pid = childPid,
                    child_start_utc = childStartUtc.ToString("o", CultureInfo.InvariantCulture),
                })).ConfigureAwait(false);
                await toParent.FlushAsync().ConfigureAwait(false);
            }
            catch (IOException)
            {
                return false;
            }
            (_, string? line) = await ReadLineAsync(fromParent, timeout).ConfigureAwait(false);
            return line is not null && TryParse(line, out JsonElement msg) && Str(msg, "type") == "commit" &&
                Str(msg, "run_id") == runId && LocalWebHost.FixedEquals(Str(msg, "nonce") ?? string.Empty, nonce);
        }

        private static async Task<(bool TimedOut, string? Line)> ReadLineAsync(TextReader reader, TimeSpan timeout)
        {
            Task<string?> read = reader.ReadLineAsync()!;
            if (await Task.WhenAny(read, Task.Delay(timeout)).ConfigureAwait(false) != read)
            {
                return (true, null);
            }
            try
            {
                return (false, await read.ConfigureAwait(false));
            }
            catch (IOException)
            {
                return (false, null);
            }
        }

        private static bool TryParse(string line, out JsonElement element)
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(line);
                element = doc.RootElement.Clone();
                return element.ValueKind == JsonValueKind.Object;
            }
            catch (JsonException)
            {
                element = default;
                return false;
            }
        }

        private static string? Str(JsonElement element, string name) =>
            element.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        /// <summary>The parent must predate us; PID reuse fails the start-time check. Its folder decides the target.</summary>
        private static Process? OpenParent(Process self)
        {
            Process? parent = null;
            try
            {
                var info = new ProcessBasicInformation();
                if (NtQueryInformationProcess(self.Handle, 0, ref info, Marshal.SizeOf(info), out _) != 0)
                {
                    return null;
                }
                parent = Process.GetProcessById(info.InheritedFromUniqueProcessId.ToInt32());
                if (parent.StartTime > self.StartTime)
                {
                    parent.Dispose();
                    return null;
                }
                return parent;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
            {
                parent?.Dispose();
                return null;
            }
        }

        private static string? ParentExe(Process? parent)
        {
            try
            {
                return parent?.MainModule?.FileName;
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                return null;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessBasicInformation
        {
            public IntPtr Reserved1;
            public IntPtr PebBaseAddress;
            public IntPtr Reserved2a;
            public IntPtr Reserved2b;
            public IntPtr UniqueProcessId;
            public IntPtr InheritedFromUniqueProcessId;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(IntPtr processHandle, int processInformationClass,
            ref ProcessBasicInformation processInformation, int processInformationLength, out int returnLength);
    }
}
