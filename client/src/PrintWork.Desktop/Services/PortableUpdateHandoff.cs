using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PrintWork.Desktop.Services
{
    /// <summary>What the replacer reads from UpdatesDirectory/&lt;run_id&gt;/journal.json before talking to its parent.</summary>
    internal sealed class HandoffJournal
    {
        public HandoffJournal(string nonce, string targetDir)
        {
            Nonce = nonce;
            TargetDir = targetDir;
        }

        public string Nonce { get; }
        public string TargetDir { get; }
    }

    internal enum HandoffOutcome
    {
        Committed,
        ChannelLost,
        TimedOut,
        Rejected,
    }

    /// <summary>
    /// Parent/replacer handoff of section 2: two anonymous pipes, one JSON line each way (ready, commit), 15 s for the
    /// handoff and 15 s for the parent to exit. The replacer never copies before commit and before the verified parent exited.
    /// </summary>
    internal static class PortableUpdateHandoff
    {
        public static readonly TimeSpan HandoffTimeout = TimeSpan.FromSeconds(15);
        public static readonly TimeSpan ParentExitTimeout = TimeSpan.FromSeconds(15);

        public const int ExitOk = 0;
        public const int ExitNoJournal = 3;
        public const int ExitLockBusy = 4;
        public const int ExitWrongParent = 5;
        public const int ExitNoCommit = 6;
        public const int ExitParentAlive = 7;
        public const int ExitSwapFailed = 8;

        /// <summary>Local\PrintWorkUpdate_ plus the first 16 hex chars of SHA-256 over the lower-cased target path.</summary>
        public static string UpdateLockName(string targetDir)
        {
            string normalized = Path.GetFullPath(targetDir).TrimEnd('\\').ToLowerInvariant();
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(normalized));
            var sb = new StringBuilder(@"Local\PrintWorkUpdate_");
            for (int i = 0; i < 8; i++)
            {
                sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        /// <summary>Normal startups call this before and after taking the session mutex; a held lock means a replace is running.</summary>
        public static bool IsUpdateLockHeld(string targetDir)
        {
            using var mutex = new Mutex(false, UpdateLockName(targetDir));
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

        /// <summary>Parent side: start the verified recovery copy, wait for a matching ready, then send commit.</summary>
        public static async Task<HandoffOutcome> RunParentAsync(string recoveryExe, string runId, string nonce)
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
            return await ParentExchangeAsync(reader, writer, runId, nonce, child.Id, child.StartTime.ToUniversalTime(), HandoffTimeout)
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
        /// Replacer entry (--apply-portable-update). Runs before any UI or session lock. <paramref name="swap"/> is the
        /// Core replace-and-restore step; it only runs after commit and after the verified parent exited.
        /// </summary>
        public static async Task<int> RunChildAsync(StartupOptions options, Func<string, HandoffJournal?> readJournal,
            Func<string, HandoffJournal, Task<bool>> swap)
        {
            HandoffJournal? journal = readJournal(options.RunId);
            if (journal is null)
            {
                return ExitNoJournal;
            }
            using var updateLock = new Mutex(false, UpdateLockName(journal.TargetDir));
            bool owned;
            try
            {
                owned = updateLock.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                owned = true;
            }
            if (!owned)
            {
                return ExitLockBusy;
            }
            try
            {
                using Process self = Process.GetCurrentProcess();
                using Process? parent = OpenVerifiedParent(self, journal.TargetDir);
                if (parent is null)
                {
                    return ExitWrongParent;
                }
                using var fromParent = new AnonymousPipeClientStream(PipeDirection.In, options.PipeIn);
                using var toParent = new AnonymousPipeClientStream(PipeDirection.Out, options.PipeOut);
                using var reader = new StreamReader(fromParent, new UTF8Encoding(false));
                using var writer = new StreamWriter(toParent, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                if (!await ChildExchangeAsync(reader, writer, options.RunId, journal.Nonce, self.Id,
                    self.StartTime.ToUniversalTime(), HandoffTimeout).ConfigureAwait(false))
                {
                    return ExitNoCommit;
                }
                if (!parent.WaitForExit((int)ParentExitTimeout.TotalMilliseconds) || !parent.HasExited)
                {
                    return ExitParentAlive;
                }
                return await swap(options.RunId, journal).ConfigureAwait(false) ? ExitOk : ExitSwapFailed;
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

        /// <summary>The parent must predate us and run from the journal's target directory; PID reuse fails the start-time check.</summary>
        private static Process? OpenVerifiedParent(Process self, string targetDir)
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
                string? parentExe = parent.MainModule?.FileName;
                if (parent.StartTime > self.StartTime || parentExe is null ||
                    !string.Equals(Path.GetFullPath(Path.GetDirectoryName(parentExe) ?? string.Empty).TrimEnd('\\'),
                        Path.GetFullPath(targetDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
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
