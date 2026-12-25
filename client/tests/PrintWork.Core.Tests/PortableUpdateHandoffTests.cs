using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Services;
using PrintWork.Desktop.Services;
using PrintWork.Launcher;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class PortableUpdateHandoffTests
    {
        private const string RunId = "0123456789abcdef0123456789abcdef";
        private const string Nonce = "aa55aa55aa55aa55aa55aa55aa55aa55aa55aa55aa55aa55aa55aa55aa55aa55";
        private static readonly DateTime ChildStart = new(2026, 12, 25, 1, 2, 3, DateTimeKind.Utc);
        private static readonly TimeSpan Short = TimeSpan.FromSeconds(2); // loaded CI hosts missed a 500 ms read window

        [Fact]
        public async Task Matching_ready_gets_commit()
        {
            using var channel = new Channel();
            Task<bool> child = PortableUpdateHandoff.ChildExchangeAsync(channel.ChildReader, channel.ChildWriter, RunId, Nonce, 4242, ChildStart, Short);
            HandoffOutcome parent = await PortableUpdateHandoff.ParentExchangeAsync(channel.ParentReader, channel.ParentWriter, RunId, Nonce, 4242, ChildStart, Short);
            Assert.Equal(HandoffOutcome.Committed, parent);
            Assert.True(await child);
        }

        [Theory]
        [InlineData(RunId, "bb", 4242)]
        [InlineData("ffffffffffffffffffffffffffffffff", Nonce, 4242)]
        [InlineData(RunId, Nonce, 1)]
        public async Task Mismatched_ready_is_rejected_and_the_child_never_gets_commit(string childRunId, string childNonce, int childPid)
        {
            using var channel = new Channel();
            Task<bool> child = PortableUpdateHandoff.ChildExchangeAsync(channel.ChildReader, channel.ChildWriter, childRunId, childNonce, childPid, ChildStart, Short);
            HandoffOutcome parent = await PortableUpdateHandoff.ParentExchangeAsync(channel.ParentReader, channel.ParentWriter, RunId, Nonce, 4242, ChildStart, Short);
            Assert.Equal(HandoffOutcome.Rejected, parent);
            Assert.False(await child);
        }

        [Fact]
        public async Task Child_started_at_another_time_is_rejected()
        {
            using var channel = new Channel();
            Task<bool> child = PortableUpdateHandoff.ChildExchangeAsync(channel.ChildReader, channel.ChildWriter, RunId, Nonce, 4242, ChildStart.AddMinutes(1), Short);
            Assert.Equal(HandoffOutcome.Rejected,
                await PortableUpdateHandoff.ParentExchangeAsync(channel.ParentReader, channel.ParentWriter, RunId, Nonce, 4242, ChildStart, Short));
            Assert.False(await child);
        }

        [Fact]
        public async Task Silent_child_times_out()
        {
            using var channel = new Channel();
            Assert.Equal(HandoffOutcome.TimedOut,
                await PortableUpdateHandoff.ParentExchangeAsync(channel.ParentReader, channel.ParentWriter, RunId, Nonce, 4242, ChildStart, Short));
        }

        [Fact]
        public async Task Child_that_drops_the_pipe_is_a_lost_channel()
        {
            using var channel = new Channel();
            channel.CloseChild();
            Assert.Equal(HandoffOutcome.ChannelLost,
                await PortableUpdateHandoff.ParentExchangeAsync(channel.ParentReader, channel.ParentWriter, RunId, Nonce, 4242, ChildStart, Short));
        }

        [Fact]
        public async Task Child_without_commit_gives_up_after_the_timeout()
        {
            using var channel = new Channel();
            bool committed = await PortableUpdateHandoff.ChildExchangeAsync(channel.ChildReader, channel.ChildWriter, RunId, Nonce, 4242, ChildStart, Short);
            Assert.False(committed);
            Assert.Contains("\"type\":\"ready\"", await channel.ParentReader.ReadLineAsync());
        }

        [Fact]
        public void Held_update_lock_blocks_a_normal_start()
        {
            string dir = Path.Combine(Path.GetTempPath(), "pw-lock-" + Guid.NewGuid().ToString("N"));
            Assert.False(PortableUpdateHandoff.IsUpdateLockHeld(dir));
            using var held = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            var holder = new Thread(() =>
            {
                using var m = new Mutex(true, PortableSwapService.UpdateLockName(dir));
                held.Set();
                release.Wait();
                m.ReleaseMutex();
            });
            holder.Start();
            held.Wait();
            try
            {
                Assert.True(PortableUpdateHandoff.IsUpdateLockHeld(dir));
            }
            finally
            {
                release.Set();
                holder.Join();
            }
            Assert.False(PortableUpdateHandoff.IsUpdateLockHeld(dir));
        }

        [Fact]
        public async Task Child_flow_over_real_pipes_holds_the_update_lock_on_one_thread_through_the_swap()
        {
            string dir = Path.Combine(Path.GetTempPath(), "pw-child-" + Guid.NewGuid().ToString("N"));
            var journal = new PortableSwapJournal { RunId = RunId, TargetDir = dir, Nonce = Nonce };
            using var toChild = new AnonymousPipeServerStream(PipeDirection.Out);
            using var fromChild = new AnonymousPipeServerStream(PipeDirection.In);
            Assert.True(StartupOptions.TryParse(new[] { "--apply-portable-update", "--run-id", RunId,
                "--pipe-in", toChild.GetClientHandleAsString(), "--pipe-out", fromChild.GetClientHandleAsString() }, out StartupOptions options, out _));
            bool heldDuringSwap = false;
            int code = -1;
            Exception? error = null;
            // The replacer's main thread: the pipe reads complete on pool threads, the lock must still be released here.
            var child = new Thread(() =>
            {
                try
                {
                    code = PortableUpdateHandoff.RunLocked(options, journal, 4242, ChildStart, () => true, (_, _) =>
                    {
                        heldDuringSwap = Task.Run(() => PortableUpdateHandoff.IsUpdateLockHeld(dir)).Result;
                        return PortableSwapPhase.Done;
                    });
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            });
            child.Start();
            using (var reader = new StreamReader(fromChild, new UTF8Encoding(false), false, 1024, leaveOpen: true))
            using (var writer = new StreamWriter(toChild, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true, NewLine = "\n" })
            {
                Assert.Equal(HandoffOutcome.Committed,
                    await PortableUpdateHandoff.ParentExchangeAsync(reader, writer, RunId, Nonce, 4242, ChildStart, Short));
                child.Join();
            }
            // The child closed its handles; the server copies are the same OS handles and must not be closed twice.
            toChild.ClientSafePipeHandle.SetHandleAsInvalid();
            fromChild.ClientSafePipeHandle.SetHandleAsInvalid();

            Assert.Null(error);
            Assert.Equal(PortableUpdateHandoff.ExitOk, code);
            Assert.True(heldDuringSwap);
            Assert.False(PortableUpdateHandoff.IsUpdateLockHeld(dir));
        }

        [Fact]
        public void Replacer_without_a_journal_stops_before_any_lock_or_copy()
        {
            Assert.True(StartupOptions.TryParse(new[] { "--apply-portable-update", "--run-id", RunId, "--pipe-in", "1", "--pipe-out", "2" },
                out StartupOptions options, out _));
            bool swapped = false;
            int code = PortableUpdateHandoff.RunChild(options, (_, _) => null, (_, _) =>
            {
                swapped = true;
                return PortableSwapPhase.Done;
            });
            // The test host is not a Desktop parent: it stops at the parent or journal check, never at the swap.
            Assert.Contains(code, new[] { PortableUpdateHandoff.ExitNoJournal, PortableUpdateHandoff.ExitWrongParent });
            Assert.False(swapped);
        }

        [Fact]
        public void Launcher_and_core_start_current_then_previous_and_ignore_unsafe_names()
        {
            string root = Path.Combine(Path.GetTempPath(), "pw-launch-" + Guid.NewGuid().ToString("N"));
            string data = root + "-data";
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "app-1.4.0"));
                File.WriteAllText(Path.Combine(root, "app-1.4.0", LauncherTarget.DesktopExe), string.Empty);
                Directory.CreateDirectory(Path.Combine(root, "app-1.5.0"));
                File.WriteAllText(Path.Combine(root, "app-1.5.0", LauncherTarget.DesktopExe), string.Empty);

                Assert.Null(LauncherTarget.Resolve(root, data));
                // The pointer Core PortableSwapService writes; launcher and Core must pick the same folder from it.
                WritePointer(root, Encoding.UTF8.GetString(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                    new PortableLayout.CurrentPointer { Current = "app-1.5.0", Previous = "app-1.4.0" })));
                Assert.Equal(Path.Combine(root, "app-1.5.0", LauncherTarget.DesktopExe), LauncherTarget.Resolve(root, data));
                Assert.Equal(Path.Combine(root, "app-1.5.0"), PortableLayout.ResolveAppDirectory(root));

                File.Delete(Path.Combine(root, "app-1.5.0", LauncherTarget.DesktopExe));
                Assert.Equal(Path.Combine(root, "app-1.4.0", LauncherTarget.DesktopExe), LauncherTarget.Resolve(root, data));
                Assert.Equal(Path.Combine(root, "app-1.4.0"), PortableLayout.ResolveAppDirectory(root));
                Assert.Equal(PortableLayout.CurrentFileName, LauncherTarget.PointerFile);
                Assert.Equal(PortableLayout.AppExeName, LauncherTarget.DesktopExe);

                WritePointer(root, "{\"format_version\":1,\"current\":\"..\\\\app-1.4.0\",\"previous\":\"C:\\\\Windows\"}");
                Assert.Null(LauncherTarget.Resolve(root, data));
                WritePointer(root, "{\"format_version\":2,\"current\":\"app-1.4.0\"}");
                Assert.Null(LauncherTarget.Resolve(root, data));
                WritePointer(root, "not json");
                Assert.Null(LauncherTarget.Resolve(root, data));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void Launcher_reads_the_backup_pointer_then_a_flat_desktop_then_the_recovery_copy_of_this_folder()
        {
            using var tmp = new TempDirScope();
            string root = Path.Combine(tmp.Path, "PrintWork");
            string data = Path.Combine(tmp.Path, "data");
            Directory.CreateDirectory(Path.Combine(root, "app-1.5.0-rc.1"));
            File.WriteAllText(Path.Combine(root, "app-1.5.0-rc.1", LauncherTarget.DesktopExe), string.Empty);
            WritePointer(root, "{ broken");
            File.WriteAllText(Path.Combine(root, LauncherTarget.PointerFile + ".bak"),
                "{\"format_version\":1,\"current\":\"app-1.5.0-rc.1\",\"previous\":null}");
            Assert.Equal(Path.Combine(root, "app-1.5.0-rc.1", LauncherTarget.DesktopExe), LauncherTarget.Resolve(root, data));
            Assert.Equal(Path.Combine(root, "app-1.5.0-rc.1"), PortableLayout.ResolveAppDirectory(root));

            Directory.Delete(Path.Combine(root, "app-1.5.0-rc.1"), recursive: true);
            Assert.Null(LauncherTarget.Resolve(root, data));
            string run = Path.Combine(data, "updates", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(run, "recovery"));
            File.WriteAllText(Path.Combine(run, "recovery", LauncherTarget.DesktopExe), string.Empty);
            File.WriteAllText(Path.Combine(run, "journal.json"), System.Text.Json.JsonSerializer.Serialize(new PortableSwapJournal { TargetDir = root }));
            Assert.Equal(Path.Combine(run, "recovery", LauncherTarget.DesktopExe), LauncherTarget.Resolve(root, data));
            Assert.Null(LauncherTarget.Resolve(root + "-other", data));

            File.WriteAllText(Path.Combine(root, LauncherTarget.DesktopExe), string.Empty);
            Assert.Equal(Path.Combine(root, LauncherTarget.DesktopExe), LauncherTarget.Resolve(root, data));
        }

        [Theory]
        [InlineData("app-1.4.0", true)]
        [InlineData("app-0.9.12-rc.3", true)]
        [InlineData("app-1.4.0+build.7", true)]
        [InlineData("app-data", false)]
        [InlineData("app-1.4", false)]
        [InlineData("app-..", false)]
        [InlineData("app-1.4.0\\x", false)]
        public void Launcher_and_core_accept_the_same_version_folder_names(string name, bool accepted)
        {
            Assert.Equal(PortableLayout.AppDirPattern, LauncherTarget.AppFolderPattern);
            Assert.Equal(accepted, PortableLayout.IsAppDirName(name));
            Assert.Equal(accepted, System.Text.RegularExpressions.Regex.IsMatch(name, LauncherTarget.AppFolderPattern));
        }

        [Theory]
        [InlineData(new[] { "--minimized" }, "--minimized")]
        [InlineData(new[] { "--ui-smoke", @"C:\out dir" }, "--ui-smoke \"C:\\out dir\"")]
        [InlineData(new[] { "a\"b", @"C:\x\ " }, "\"a\\\"b\" \"C:\\x\\ \"")]
        [InlineData(new[] { "" }, "\"\"")]
        public void Launcher_forwards_arguments_unchanged(string[] args, string expected)
        {
            Assert.Equal(expected, LauncherTarget.JoinArguments(args));
        }

        private static void WritePointer(string root, string json) =>
            File.WriteAllText(Path.Combine(root, LauncherTarget.PointerFile), json, new UTF8Encoding(false));

        /// <summary>Two in-process anonymous pipes, the same transport RunParentAsync hands to the replacer.</summary>
        private sealed class Channel : IDisposable
        {
            private readonly AnonymousPipeServerStream _toChild = new(PipeDirection.Out);
            private readonly AnonymousPipeServerStream _fromChild = new(PipeDirection.In);
            private readonly AnonymousPipeClientStream _childIn;
            private readonly AnonymousPipeClientStream _childOut;

            public Channel()
            {
                _childIn = new AnonymousPipeClientStream(PipeDirection.In, _toChild.ClientSafePipeHandle);
                _childOut = new AnonymousPipeClientStream(PipeDirection.Out, _fromChild.ClientSafePipeHandle);
                ParentReader = new StreamReader(_fromChild, new UTF8Encoding(false));
                ParentWriter = new StreamWriter(_toChild, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                ChildReader = new StreamReader(_childIn, new UTF8Encoding(false));
                ChildWriter = new StreamWriter(_childOut, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            }

            public StreamReader ParentReader { get; }
            public StreamWriter ParentWriter { get; }
            public StreamReader ChildReader { get; }
            public StreamWriter ChildWriter { get; }

            public void CloseChild()
            {
                ChildWriter.Dispose();
                _toChild.DisposeLocalCopyOfClientHandle();
                _fromChild.DisposeLocalCopyOfClientHandle();
            }

            public void Dispose()
            {
                foreach (IDisposable d in new IDisposable[] { ChildWriter, ChildReader, ParentWriter, ParentReader, _childIn, _childOut, _toChild, _fromChild })
                {
                    try
                    {
                        d.Dispose();
                    }
                    catch (IOException)
                    {
                        // Broken pipe on teardown is expected in the lost-channel case.
                    }
                }
            }
        }
    }
}
