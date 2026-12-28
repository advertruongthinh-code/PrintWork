using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Resources;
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
        private static readonly TimeSpan Short = TimeSpan.FromSeconds(2); // only where running out of time is the expected answer
        private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30); // loaded CI hosts can take over 2 s to answer

        [Fact]
        public async Task Matching_ready_gets_commit()
        {
            using var channel = new Channel();
            Task<bool> child = PortableUpdateHandoff.ChildExchangeAsync(channel.ChildReader, channel.ChildWriter, RunId, Nonce, 4242, ChildStart, Guard);
            HandoffOutcome parent = await PortableUpdateHandoff.ParentExchangeAsync(channel.ParentReader, channel.ParentWriter, RunId, Nonce, 4242, ChildStart, Guard);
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
            Task<bool> child = PortableUpdateHandoff.ChildExchangeAsync(channel.ChildReader, channel.ChildWriter, childRunId, childNonce, childPid, ChildStart, Guard);
            HandoffOutcome parent = await PortableUpdateHandoff.ParentExchangeAsync(channel.ParentReader, channel.ParentWriter, RunId, Nonce, 4242, ChildStart, Guard);
            Assert.Equal(HandoffOutcome.Rejected, parent);
            channel.ParentWriter.Dispose(); // the child reads all that was sent, then the end of the pipe
            Assert.False(await child);
        }

        [Fact]
        public async Task Child_started_at_another_time_is_rejected()
        {
            using var channel = new Channel();
            Task<bool> child = PortableUpdateHandoff.ChildExchangeAsync(channel.ChildReader, channel.ChildWriter, RunId, Nonce, 4242, ChildStart.AddMinutes(1), Guard);
            Assert.Equal(HandoffOutcome.Rejected,
                await PortableUpdateHandoff.ParentExchangeAsync(channel.ParentReader, channel.ParentWriter, RunId, Nonce, 4242, ChildStart, Guard));
            channel.ParentWriter.Dispose();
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
                await PortableUpdateHandoff.ParentExchangeAsync(channel.ParentReader, channel.ParentWriter, RunId, Nonce, 4242, ChildStart, Guard));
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
            bool heldDuringSwap = false;

            int code = await RunReplacerAsync(new PortableSwapJournal { RunId = RunId, TargetDir = dir, Nonce = Nonce }, (_, _) =>
            {
                heldDuringSwap = Task.Run(() => PortableUpdateHandoff.IsUpdateLockHeld(dir)).Result;
                return PortableSwapPhase.Done;
            });

            Assert.Equal(PortableUpdateHandoff.ExitOk, code);
            Assert.True(heldDuringSwap);
            Assert.False(PortableUpdateHandoff.IsUpdateLockHeld(dir));
        }

        /// <summary>Runs the replacer side over real pipes, with this test as the parent that commits.</summary>
        internal static async Task<int> RunReplacerAsync(PortableSwapJournal journal, Func<string, string, PortableSwapPhase> swap)
        {
            using var toChild = new AnonymousPipeServerStream(PipeDirection.Out);
            using var fromChild = new AnonymousPipeServerStream(PipeDirection.In);
            Assert.True(StartupOptions.TryParse(new[] { "--apply-portable-update", "--run-id", journal.RunId,
                "--pipe-in", toChild.GetClientHandleAsString(), "--pipe-out", fromChild.GetClientHandleAsString() }, out StartupOptions options, out _));
            int code = -1;
            Exception? error = null;
            // The replacer's main thread: the pipe reads complete on pool threads, the lock must still be released here.
            var child = new Thread(() =>
            {
                try
                {
                    code = PortableUpdateHandoff.RunLocked(options, journal, 4242, ChildStart, () => true, swap);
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
                    await PortableUpdateHandoff.ParentExchangeAsync(reader, writer, journal.RunId, journal.Nonce, 4242, ChildStart, Guard));
                child.Join();
            }
            // The child closed its handles; the server copies are the same OS handles and must not be closed twice.
            toChild.ClientSafePipeHandle.SetHandleAsInvalid();
            fromChild.ClientSafePipeHandle.SetHandleAsInvalid();

            Assert.Null(error);
            return code;
        }

        [Fact]
        public void Replacer_without_a_journal_stops_before_any_lock_or_copy()
        {
            Assert.True(StartupOptions.TryParse(new[] { "--apply-portable-update", "--run-id", RunId, "--pipe-in", "1", "--pipe-out", "2" },
                out StartupOptions options, out _));
            bool swapped = false;
            int code = PortableUpdateHandoff.RunChild(options, dir => dir, (_, _) => null, (_, _) =>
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
        [InlineData("1.2.0", "app-1.1.0", true)]
        [InlineData("1.1.0", "app-1.1.0", false)]
        [InlineData("1.0.0", "app-1.1.0", false)]
        [InlineData("1.1.0", "app-1.1.0-rc.2", true)]
        [InlineData("1.1.0-rc.10", "app-1.1.0-rc.9", true)]
        [InlineData("1.1.0-rc.1", "app-1.1.0", false)]
        [InlineData("1.10.0+build.7", "app-1.9.0", true)]
        [InlineData("not-a-version", "app-1.1.0", false)]
        public void A_flat_desktop_wins_only_when_strictly_newer_than_current_and_never_loops(string flatVersion, string current, bool flatWins)
        {
            using var tmp = new TempDirScope();
            string root = Path.Combine(tmp.Path, "PrintWork");
            string app = Path.Combine(root, current);
            string flatExe = Path.Combine(root, LauncherTarget.DesktopExe);
            string appExe = Path.Combine(app, LauncherTarget.DesktopExe);
            Directory.CreateDirectory(app);
            File.WriteAllText(appExe, string.Empty);
            TestExe.Build(flatExe, flatVersion);
            WritePointer(root, "{\"format_version\":1,\"current\":\"" + current + "\",\"previous\":null}");

            Assert.Equal(flatWins ? flatExe : appExe, LauncherTarget.Resolve(root, tmp.Path));
            Assert.Equal(flatWins ? root : app, PortableLayout.ResolveAppDirectory(root));
            // The loser hands over to the winner and the winner stays: no restart loop.
            Assert.Equal(flatWins ? null : appExe, PortableUpdateHandoff.ActiveVersionElsewhere(root, root));
            Assert.Equal(flatWins ? flatExe : null, PortableUpdateHandoff.ActiveVersionElsewhere(root, app));
        }

        [Fact]
        public void Intervention_text_names_the_pointer_files_to_delete_for_a_same_version_repair()
        {
            string text = DesktopLocalizationProvider.Instance.Format(LocalizationKeys.UpdateNeedsIntervention, @"C:\PrintWork");
            Assert.Contains(@"C:\PrintWork", text);
            Assert.Contains("current.json ", text);
            Assert.Contains("current.json.bak", text);
        }

        [Fact]
        public async Task Com_error_while_closing_reaches_HandoffFailed_once_and_rolls_the_run_back()
        {
            using var fx = new StartFixture(TestExe.ReadyThenCommit);
            var result = await fx.StartAsync(() => throw new COMException("WebView2"));
            fx.AssertFailedOnce(result);
            Assert.Equal(PortableSwapPhase.RolledBack, fx.Run().CompletedPhase);
            Assert.False(fx.ReplacerStarted);
        }

        [Fact]
        public async Task Failing_rollback_still_reaches_HandoffFailed_once()
        {
            using var fx = new StartFixture(TestExe.ReadyThenCommit);
            FileStream? held = null;
            try
            {
                var result = await fx.StartAsync(() =>
                {
                    held = new FileStream(Path.Combine(fx.RunDirectory, "journal.json"), FileMode.Open, FileAccess.Read, FileShare.None);
                    throw new COMException("WebView2");
                });
                fx.AssertFailedOnce(result);
            }
            finally
            {
                held?.Dispose();
            }
        }

        [Fact]
        public async Task Browser_that_never_exits_cancels_the_run_without_starting_the_replacer()
        {
            using var fx = new StartFixture(TestExe.ReadyThenCommit);
            using var host = new LocalWebHost((_, _) => Task.FromResult(LocalResponse.NoContent()), new Dictionary<string, byte[]>(), string.Empty);
            using var windows = new HostWindowManager(host, fx.Store, devTools: false);
            windows.TrackBrowser(Task.CompletedTask);
            Assert.True(windows.CloseForHandoff().IsCompleted);
            windows.TrackBrowser(new TaskCompletionSource<bool>().Task);

            var result = await fx.StartAsync(windows.CloseForHandoff, TimeSpan.FromMilliseconds(300));

            fx.AssertFailedOnce(result);
            Assert.Equal(PortableSwapPhase.RolledBack, fx.Run().CompletedPhase);
            Assert.False(fx.ReplacerStarted);
        }

        [Fact]
        public async Task Replacer_that_exits_without_ready_reaches_HandoffFailed_once()
        {
            using var fx = new StartFixture(string.Empty);
            fx.AssertFailedOnce(await fx.StartAsync(() => Task.CompletedTask));
            Assert.Equal(PortableSwapPhase.RolledBack, fx.Run().CompletedPhase);
        }

        [Fact]
        public async Task Committed_handoff_closes_first_then_exits_without_a_failure()
        {
            using var fx = new StartFixture(TestExe.ReadyThenCommit);
            bool startedBeforeClose = true;
            var result = await fx.StartAsync(() =>
            {
                startedBeforeClose = fx.ReplacerStarted;
                return Task.CompletedTask;
            });
            Assert.Equal((true, (string?)null), result);
            Assert.False(startedBeforeClose);
            Assert.Equal(1, fx.Exits);
            Assert.Empty(fx.Failures);
            Assert.Equal(PortableSwapPhase.None, fx.Run().CompletedPhase);
            string commit = Path.Combine(fx.RunDirectory, "commit.txt");
            for (int i = 0; i < 100 && !(File.Exists(commit) && new FileInfo(commit).Length != 0); i++)
            {
                await Task.Delay(50);
            }
            Assert.Contains("\"type\":\"commit\"", File.ReadAllText(commit));
        }

        [Fact]
        public async Task Update_from_a_recovery_copy_targets_the_root_in_its_journal()
        {
            using var fx = new StartFixture(string.Empty);
            var swap = new PortableSwapService(fx.Store);
            PortableSwapJournal old = swap.BeginRun(fx.Root, new PortablePackageInfo { Version = "0.9.0" }, new PortablePackageInfo { Version = "1.0.0" });
            fx.Updates.AppDirectory = swap.PrepareRecoveryCopy(old, fx.Root)!;
            File.Delete(Path.Combine(fx.Root, PortableLayout.AppExeName));

            var (prepared, error) = await fx.Updates.PreparePortableUpdateAsync(fx.Manifest);

            Assert.Null(error);
            Assert.Equal(fx.Root, prepared!.InstallRoot);
            Assert.NotEqual(old.RunId, prepared.RunId);
            Assert.True(File.Exists(Path.Combine(prepared.RecoveryDirectory, PortableLayout.AppExeName)));
        }

        [Fact]
        public void Gate_shows_the_reason_of_a_failed_update_and_tries_an_unreadable_manifest_again()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            string? latest = null;
            Action? during = null;
            using var api = new ApiClient(store, "1.0.0", new StubHttpHandler((r, _) =>
            {
                during!();
                return latest is null || r.RequestUri!.AbsolutePath != "/api/version" ? new HttpResponseMessage(HttpStatusCode.BadGateway)
                    : StubHttpHandler.JsonResponse(HttpStatusCode.OK, "{\"latest_version\":\"" + latest + "\",\"min_supported_version\":\"" + latest + "\",\"filename\":\"PrintWork.zip\"}");
            }));
            string? shown = null;
            var steps = new List<string>();
            Exception? error = null;
            var ui = new Thread(() =>
            {
                try
                {
                    // Built but never shown: no window opens, so the test raises Loaded itself. One test, because a process has one Application.
                    PrintWork.Desktop.App.CreateForInteractiveAudit();
                    var gate = new PrintWork.Desktop.Views.UpdateGateWindow(api, new UpdateService(api, store), store, null, () => { },
                        failureKey: LocalizationKeys.UpdateHandoffFailed);
                    var status = (System.Windows.Controls.TextBlock)gate.FindName("StatusText");
                    var button = (System.Windows.Controls.Button)gate.FindName("UpdateBtn");
                    shown = status.Text;
                    during = () => gate.Dispatcher.Invoke(() => steps.Add(button.IsEnabled + " " + status.Text));

                    var handlers = new HandlerContext();
                    SynchronizationContext.SetSynchronizationContext(handlers);
                    void Step(System.Windows.RoutedEvent raised)
                    {
                        System.Windows.UIElement target = raised == System.Windows.FrameworkElement.LoadedEvent ? gate : button;
                        handlers.RunToEnd(() => target.RaiseEvent(new System.Windows.RoutedEventArgs(raised)));
                        string label = ((System.Windows.Controls.StackPanel)button.Content).Children.OfType<System.Windows.Controls.TextBlock>().Single().Text;
                        steps.Add(button.IsEnabled + " " + label + ": " + status.Text);
                    }
                    Step(System.Windows.FrameworkElement.LoadedEvent);
                    Step(System.Windows.Controls.Primitives.ButtonBase.ClickEvent);
                    latest = "1.1.0";
                    Step(System.Windows.Controls.Primitives.ButtonBase.ClickEvent);
                    latest = "1.0.0"; // another server answers now: the button must not go on with the manifest it has
                    Step(System.Windows.Controls.Primitives.ButtonBase.ClickEvent);
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            });
            ui.SetApartmentState(ApartmentState.STA);
            ui.IsBackground = true;
            ui.Start();
            Assert.True(ui.Join(TimeSpan.FromMinutes(5)), "a handler of the gate never ended");
            Assert.Null(error);
            string T(string key) => DesktopLocalizationProvider.Instance.Get(key);
            Assert.Equal(T(LocalizationKeys.UpdateHandoffFailed), shown);
            string unreadable = "True " + T(LocalizationKeys.UpdateRetry) + ": " + T("Err_manifest_unavailable");
            string ready = "True " + T(LocalizationKeys.BtnDownloadAndUpdate) + ": ";
            string checking = "False " + T(LocalizationKeys.UpdateChecking);
            Assert.Equal(new[]
            {
                "False " + shown, unreadable, checking, unreadable, checking, ready, checking, ready + T(LocalizationKeys.UpdateDowngradeBlocked),
            }, steps);

            string appCs = File.ReadAllText(Path.Combine(DesktopSource(), "App.xaml.cs"));
            Assert.Contains("HandoffFailed = failureKey => Dispatcher.BeginInvoke(new Action(() => OpenUpdateGate(null, failureKey)))", appCs);
            Assert.Contains("ExitForUpdateInstaller, failureKey: failureKey)", appCs);
        }

        /// <summary>Pumps the UI thread until the async void handler itself ends: its answer comes over the thread pool, which other tests can keep busy for seconds.</summary>
        private sealed class HandlerContext : SynchronizationContext
        {
            private readonly System.Windows.Threading.Dispatcher _ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            private System.Windows.Threading.DispatcherFrame _frame = new();

            public void RunToEnd(Action raise)
            {
                _frame = new System.Windows.Threading.DispatcherFrame();
                raise();
                System.Windows.Threading.Dispatcher.PushFrame(_frame);
            }

            public override void Post(SendOrPostCallback d, object? state) => _ui.BeginInvoke(d, state);

            // Queued, so an exception the handler posted just before is thrown first.
            public override void OperationCompleted() => _ui.BeginInvoke(new Action(() => _frame.Continue = false));
        }

        private static string DesktopSource()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            while (!Directory.Exists(Path.Combine(dir, "client", "src", "PrintWork.Desktop")))
            {
                dir = Path.GetDirectoryName(dir)!;
            }
            return Path.Combine(dir, "client", "src", "PrintWork.Desktop");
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

        /// <summary>A flat install, a signed package served by a stub and a compiled stand-in for the replacer.</summary>
        private sealed class StartFixture : IDisposable
        {
            private readonly TempDirScope _tmp = new();
            private readonly ApiClient _api;

            public StartFixture(string replacerBody)
            {
                Store = new LocalConfigStore(Path.Combine(_tmp.Path, "data"));
                Root = Path.Combine(_tmp.Path, "PrintWork");
                TestExe.Build(Path.Combine(Root, PortableLayout.AppExeName), "1.0.0", replacerBody);
                using var ms = new MemoryStream();
                using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    using var writer = new StreamWriter(archive.CreateEntry(PortableLayout.AppExeName).Open());
                    writer.Write("v1.1.0");
                }
                byte[] zip = ms.ToArray();
                ms.Position = 0;
                string sha = UpdateService.ComputeStreamSha256Hex(ms);
                using var rsa = new RSACryptoServiceProvider(3072, new CspParameters(24)) { PersistKeyInCsp = false };
                Manifest = new ReleaseManifestResponse
                {
                    LatestVersion = "1.1.0",
                    MinSupportedVersion = "1.0.0",
                    Filename = "PrintWork-Portable-1.1.0-x64.zip",
                    DownloadUrl = "/api/updates/PrintWork-Portable-1.1.0-x64.zip",
                    Sha256 = sha,
                    Signature = Convert.ToBase64String(rsa.SignData(Encoding.UTF8.GetBytes("1.1.0:" + sha), CryptoConfig.MapNameToOID("SHA256")!)),
                };
                _api = new ApiClient(Store, "1.0.0",
                    new StubHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zip) }));
                Updates = new UpdateService(_api, Store) { AppDirectory = Root, PublicKeyXmlOverride = rsa.ToXmlString(false) };
            }

            public LocalConfigStore Store { get; }
            public string Root { get; }
            public ReleaseManifestResponse Manifest { get; }
            public UpdateService Updates { get; }
            public List<string> Failures { get; } = new();
            public int Exits { get; private set; }
            public string RunDirectory => Directory.GetDirectories(Store.UpdatesDirectory).Single();
            public bool ReplacerStarted => File.Exists(Path.Combine(RunDirectory, "started.txt"));

            public PortableSwapJournal Run() => new PortableSwapService(Store).FindRuns(Root).Single();

            public async Task<(bool Success, string? ErrorKey)> StartAsync(Func<Task> beforeHandoff, TimeSpan? limit = null)
            {
                PortableUpdateHandoff.BeforeHandoff = beforeHandoff;
                PortableUpdateHandoff.HandoffFailed = Failures.Add;
                try
                {
                    return await PortableUpdateHandoff.StartAsync(Updates, Store, Manifest, () => Exits++, null, CancellationToken.None, limit);
                }
                finally
                {
                    PortableUpdateHandoff.BeforeHandoff = null;
                    PortableUpdateHandoff.HandoffFailed = null;
                }
            }

            public void AssertFailedOnce((bool Success, string? ErrorKey) result)
            {
                Assert.Equal((false, LocalizationKeys.UpdateHandoffFailed), result);
                Assert.Equal(LocalizationKeys.UpdateHandoffFailed, Assert.Single(Failures));
                Assert.Equal(0, Exits);
            }

            public void Dispose()
            {
                _api.Dispose();
                _tmp.Dispose();
            }
        }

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
