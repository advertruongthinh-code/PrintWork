using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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
        private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(500);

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
        public void Owner_approved_timeouts_are_15_seconds_each()
        {
            Assert.Equal(TimeSpan.FromSeconds(15), PortableUpdateHandoff.HandoffTimeout);
            Assert.Equal(TimeSpan.FromSeconds(15), PortableUpdateHandoff.ParentExitTimeout);
        }

        [Fact]
        public void Update_lock_name_is_stable_per_install_folder()
        {
            string name = PortableUpdateHandoff.UpdateLockName(@"C:\PrintWork\app-1.5.0");
            Assert.Matches(@"^Local\\PrintWorkUpdate_[0-9a-f]{16}$", name);
            Assert.Equal(name, PortableUpdateHandoff.UpdateLockName(@"c:\printwork\APP-1.5.0\"));
            Assert.NotEqual(name, PortableUpdateHandoff.UpdateLockName(@"C:\PrintWork\app-1.4.0"));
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
                using var m = new Mutex(true, PortableUpdateHandoff.UpdateLockName(dir));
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
        public async Task Replacer_without_a_journal_stops_before_any_lock_or_copy()
        {
            Assert.True(StartupOptions.TryParse(new[] { "--apply-portable-update", "--run-id", RunId, "--pipe-in", "1", "--pipe-out", "2" },
                out StartupOptions options, out _));
            bool swapped = false;
            int code = await PortableUpdateHandoff.RunChildAsync(options, _ => null, (_, _) =>
            {
                swapped = true;
                return Task.FromResult(true);
            });
            Assert.Equal(PortableUpdateHandoff.ExitNoJournal, code);
            Assert.False(swapped);
        }

        [Fact]
        public void Launcher_starts_current_then_recovery_and_ignores_unsafe_names()
        {
            string root = Path.Combine(Path.GetTempPath(), "pw-launch-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(Path.Combine(root, "app-1.4.0"));
                File.WriteAllText(Path.Combine(root, "app-1.4.0", LauncherTarget.DesktopExe), string.Empty);
                Directory.CreateDirectory(Path.Combine(root, "app-1.5.0"));
                File.WriteAllText(Path.Combine(root, "app-1.5.0", LauncherTarget.DesktopExe), string.Empty);

                Assert.Null(LauncherTarget.Resolve(root));
                WritePointer(root, "{\"format_version\":1,\"current\":\"app-1.5.0\",\"recovery\":\"app-1.4.0\"}");
                Assert.Equal(Path.Combine(root, "app-1.5.0", LauncherTarget.DesktopExe), LauncherTarget.Resolve(root));

                File.Delete(Path.Combine(root, "app-1.5.0", LauncherTarget.DesktopExe));
                Assert.Equal(Path.Combine(root, "app-1.4.0", LauncherTarget.DesktopExe), LauncherTarget.Resolve(root));

                WritePointer(root, "{\"format_version\":1,\"current\":\"..\\\\app-1.4.0\",\"recovery\":\"C:\\\\Windows\"}");
                Assert.Null(LauncherTarget.Resolve(root));
                WritePointer(root, "{\"format_version\":2,\"current\":\"app-1.4.0\"}");
                Assert.Null(LauncherTarget.Resolve(root));
                WritePointer(root, "not json");
                Assert.Null(LauncherTarget.Resolve(root));
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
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
