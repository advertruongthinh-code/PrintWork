using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using PrintWork.Core.Services;
using PrintWork.Desktop.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    /// <summary>Minimized, maximized and hung windows. They have to be really shown, so they are, on a Windows desktop nobody sees.</summary>
    public sealed class HostWindowStateTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_new_scale_while_minimized_leaves_the_remembered_place_alone(bool maximized)
        {
            OnHiddenDesktop((windows, store, host) =>
            {
                using var form = new HostForm { StartPosition = FormStartPosition.Manual };
                form.ScaleChanged += (dpi, suggested) => windows.ApplyScale(form, dpi, suggested);
                _ = windows.RunWindow(form, host.RegisterWindow(), () => Task.CompletedTask);
                windows.SwitchPage(main: true);
                form.Show();
                Rectangle area = Screen.FromControl(form).WorkingArea;
                var left = new Rectangle(area.X, area.Y, Math.Min(area.Width, 1300), Math.Min(area.Height, 800));
                form.Bounds = left;
                form.WindowState = maximized ? FormWindowState.Maximized : FormWindowState.Normal;
                form.WindowState = FormWindowState.Minimized;

                int now = HostWindowNative.DpiOf(form.Handle);
                GetWindowRect(form.Handle, out HostWindowNative.Rect icon);
                SendMessage(form.Handle, 0x02E0, (IntPtr)(now | now << 16), ref icon);
                windows.Activate(); // back from the task bar
                windows.Close();

                SavedWindowPlacement saved = store.LoadWindowPlacement()!;
                double scale = now / 96.0;
                Assert.Equal((left.X, left.Y, (int)Math.Round(left.Width / scale), (int)Math.Round(left.Height / scale), maximized),
                    (saved.X, saved.Y, saved.Width, saved.Height, saved.Maximized));
            });
        }

        [Fact]
        public void The_main_window_cannot_be_made_smaller_than_its_least_size()
        {
            OnHiddenDesktop((windows, store, host) =>
            {
                using var form = new HostForm { StartPosition = FormStartPosition.Manual };
                _ = windows.RunWindow(form, host.RegisterWindow(), () => Task.CompletedTask);
                windows.SwitchPage(main: true);
                form.Show();
                form.Size = new Size(300, 200);
                double scale = HostWindowNative.DpiOf(form.Handle) / 96.0;
                Size area = Screen.FromControl(form).WorkingArea.Size;
                Assert.Equal(new Size(Math.Min((int)Math.Round(1024 * scale), area.Width), Math.Min((int)Math.Round(640 * scale), area.Height)), form.Size);
                windows.Close();
            });
        }

        [Fact]
        public void Sign_in_is_centered_after_a_logout_from_a_minimized_window_that_was_maximized()
        {
            OnHiddenDesktop((windows, store, host) =>
            {
                using var chrome = new FakeChrome(store.BaseDirectory);
                windows.WatchBrowser(store.BaseDirectory, new HashSet<IntPtr>());
                windows.SwitchPage(main: true);
                Look(windows, store, 5);
                ShowWindow(chrome.Window, 3);
                ShowWindow(chrome.Window, 6);
                Look(windows, store, 1);
                windows.SwitchPage(main: false);
                LookUntilSignInSize(windows, store, chrome);

                double scale = HostWindowNative.DpiOf(chrome.Window) / 96.0;
                var first = new Size((int)Math.Round(456 * scale), (int)Math.Round(493 * scale));
                Assert.Equal(HostWindowManager.Place(null, first, Screen.FromHandle(chrome.Window).WorkingArea, scale).Location, chrome.Bounds.Location);
                Assert.True(store.LoadWindowPlacement()!.Maximized);
            });
        }

        [Fact]
        public void A_hung_browser_does_not_hold_up_the_host_and_gets_its_size_when_it_answers_again()
        {
            OnHiddenDesktop((windows, store, host) =>
            {
                using var chrome = new FakeChrome(store.BaseDirectory);
                windows.WatchBrowser(store.BaseDirectory, new HashSet<IntPtr>());
                LookUntilSignInSize(windows, store, chrome);

                SetWindowPos(chrome.Window, IntPtr.Zero, 0, 0, 900, 700, 0x16);
                chrome.Hang();
                Stopwatch watch = Stopwatch.StartNew();
                Look(windows, store, 2);
                Assert.True(watch.ElapsedMilliseconds < 2000, "two looks took " + watch.ElapsedMilliseconds + " ms");
                Thread.Sleep(5500); // Windows calls a window hung after 5 seconds
                windows.SwitchPage(main: true); // changes the style too, which only the thread of the window can do
                watch.Restart();
                Look(windows, store, 2);
                Assert.True(watch.ElapsedMilliseconds < 2000, "two looks at a hung window took " + watch.ElapsedMilliseconds + " ms");

                windows.SwitchPage(main: false);
                chrome.Answer();
                LookUntilSignInSize(windows, store, chrome);
            });
        }

        [Fact]
        public void Looking_for_a_browser_window_that_never_comes_ends_with_one_line_in_the_log()
        {
            OnHiddenDesktop((windows, store, host) =>
            {
                windows.WatchBrowser(store.BaseDirectory, new HashSet<IntPtr>());
                FieldInfo timer = typeof(HostWindowManager).GetField("_browserWatch", BindingFlags.NonPublic | BindingFlags.Instance)!;
                for (int look = 0; look < 300 && timer.GetValue(windows) is not null; look++)
                {
                    windows.LookAtBrowser(store.BaseDirectory, new HashSet<IntPtr>());
                }
                Assert.Null(timer.GetValue(windows));
                string log = string.Concat(Directory.GetFiles(store.BaseDirectory, "*.log", SearchOption.AllDirectories).Select(File.ReadAllText));
                Assert.Equal(2, log.Split(new[] { "browser window" }, StringSplitOptions.None).Length);
            });
        }

        [Fact]
        public void Closing_the_chrome_window_is_told_and_a_window_that_takes_its_place_is_not_a_close()
        {
            OnHiddenDesktop((windows, store, host) =>
            {
                int closed = 0;
                windows.WebWindowClosedByUser += () => closed++;
                windows.WatchBrowser(store.BaseDirectory, new HashSet<IntPtr>());
                using (new FakeChrome(store.BaseDirectory))
                {
                    Look(windows, store, 3);
                }
                Look(windows, store, 2);
                Assert.Equal(0, closed);
                using (var next = new FakeChrome(store.BaseDirectory))
                {
                    LookUntilSignInSize(windows, store, next);
                    Assert.Equal(0, closed);
                }
                Look(windows, store, 6); // the watch ends with it
                Assert.Equal(1, closed);

                // Opened again by the program while the old window is still there: that one is no longer looked at.
                HashSet<IntPtr> old;
                using (new FakeChrome(store.BaseDirectory))
                {
                    windows.WatchBrowser(store.BaseDirectory, new HashSet<IntPtr>());
                    Look(windows, store, 3);
                    old = HostWindowNative.BrowserWindows(store.BaseDirectory);
                    windows.WatchBrowser(store.BaseDirectory, old);
                    windows.LookAtBrowser(store.BaseDirectory, old);
                }
                for (int i = 0; i < 12; i++)
                {
                    windows.LookAtBrowser(store.BaseDirectory, old);
                }
                Assert.Equal(1, closed);
            });
        }

        [Fact]
        public void A_minimized_chrome_window_is_not_on_screen()
        {
            OnHiddenDesktop((windows, store, host) =>
            {
                windows.SwitchPage(main: true); // ends the pages open so far
                using HttpClient page = OpenPage(host);
                using var chrome = new FakeChrome(store.BaseDirectory);
                windows.WatchBrowser(store.BaseDirectory, new HashSet<IntPtr>());
                Look(windows, store, 5);
                Assert.True(windows.OnScreen);
                ShowWindow(chrome.Window, 6);
                Look(windows, store, 1);
                Assert.False(windows.OnScreen);
                ShowWindow(chrome.Window, 9);
                Look(windows, store, 1);
                Assert.True(windows.OnScreen);
            });
        }

        /// <summary>A page with its lifecycle stream, which is what the host calls an open page.</summary>
        private static HttpClient OpenPage(LocalWebHost host)
        {
            host.Start();
            var http = new HttpClient { BaseAddress = new Uri(host.Origin) };
            string window = host.RegisterWindow();
            Task.Run(async () =>
            {
                string html = await http.GetStringAsync(host.CreateBootUrl(window));
                string document = Regex.Match(html, "<meta name=\"pw-document\" content=\"([0-9a-f]+)\">").Groups[1].Value;
                http.DefaultRequestHeaders.Add("Sec-Fetch-Site", "same-origin");
                await http.GetStreamAsync(LocalWebHost.LifecycleStreamPath + "?window=" + window + "&document=" + document);
            }).GetAwaiter().GetResult();
            Assert.True(SpinWait.SpinUntil(() => host.HasOpenPage, 5000)); // the headers leave before the host notes the stream
            return http;
        }

        private static Size SignInPage(double scale) =>
            new((int)Math.Round(HostWindowManager.LoginCssWidth * scale), (int)Math.Round(HostWindowManager.LoginCssHeight * scale));

        /// <summary>What the timer does, with time for the window to obey in between.</summary>
        private static void Look(HostWindowManager windows, LocalConfigStore store, int times)
        {
            for (int i = 0; i < times; i++)
            {
                windows.LookAtBrowser(store.BaseDirectory, new HashSet<IntPtr>());
                Thread.Sleep(100);
            }
        }

        /// <summary>The host does not wait for the thread of the window, so that thread may still have the last size to come.</summary>
        private static void LookUntilSignInSize(HostWindowManager windows, LocalConfigStore store, FakeChrome chrome)
        {
            Size page = SignInPage(HostWindowNative.DpiOf(chrome.Window) / 96.0);
            for (Stopwatch watch = Stopwatch.StartNew(); chrome.Page != page && watch.Elapsed < TimeSpan.FromSeconds(20);)
            {
                Look(windows, store, 1);
            }
            Assert.Equal(page, chrome.Page);
        }

        private static void OnHiddenDesktop(Action<HostWindowManager, LocalConfigStore, LocalWebHost> test)
        {
            IntPtr desktop = CreateDesktop("pw-test-" + Guid.NewGuid().ToString("N"), null, IntPtr.Zero, 0, 0x10000000, IntPtr.Zero);
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    Assert.True(SetThreadDesktop(desktop)); // before the first window: nothing may reach the screen of the user
                    using var tmp = new TempDirScope();
                    var store = new LocalConfigStore(tmp.Path);
                    using var host = new LocalWebHost((_, _) => Task.FromResult(LocalResponse.NoContent()),
                        new Dictionary<string, byte[]> { ["login.html"] = Encoding.UTF8.GetBytes("<html><head></head></html>") }, string.Empty);
                    using var windows = new HostWindowManager(host, store, devTools: false);
                    test(windows, store, host);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            thread.Start();
            thread.Join();
            CloseDesktop(desktop);
            if (failure is not null)
            {
                ExceptionDispatchInfo.Capture(failure).Throw();
            }
        }

        /// <summary>A window with the class names Chrome uses, on a thread of its own like the real one, so that thread can hang.</summary>
        private sealed class FakeChrome : IDisposable
        {
            private const int WmSize = 0x0005;
            private const int WmQuit = 0x0012;
            private const int WmHang = 0x8001;
            private static readonly WndProc Proc = Handle;
            private static readonly ManualResetEventSlim Go = new(true);
            private readonly Thread _thread;
            private IntPtr _page;

            public FakeChrome(string profile)
            {
                IntPtr desktop = GetThreadDesktop(GetCurrentThreadId());
                using var ready = new ManualResetEventSlim();
                _thread = new Thread(() =>
                {
                    SetThreadDesktop(desktop);
                    foreach (string name in new[] { "Chrome_WidgetWin_1", "Chrome_RenderWidgetHostHWND", "Chrome_MessageWindow" })
                    {
                        var window = new WindowClass { Proc = Proc, Name = name };
                        RegisterClass(ref window); // fails from the second test on: the class is there already
                    }
                    Window = CreateWindowEx(0, "Chrome_WidgetWin_1", "", 0x10CF0000, 100, 100, 1000, 700, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    _page = CreateWindowEx(0, "Chrome_RenderWidgetHostHWND", "", 0x50000000, 0, 0, 100, 100, Window, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    CreateWindowEx(0, "Chrome_MessageWindow", profile, 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                    ready.Set();
                    while (GetMessage(out Message message, IntPtr.Zero, 0, 0) > 0)
                    {
                        DispatchMessage(ref message);
                    }
                    DestroyWindow(Window); // Windows would do it too, but a moment after Join
                });
                _thread.Start();
                ready.Wait();
            }

            public IntPtr Window { get; private set; }

            public Rectangle Bounds => GetWindowRect(Window, out HostWindowNative.Rect rect) ? rect.ToRectangle() : Rectangle.Empty;

            public Size Page => GetWindowRect(_page, out HostWindowNative.Rect rect) ? rect.ToRectangle().Size : Size.Empty;

            public void Hang()
            {
                Go.Reset();
                PostMessage(Window, WmHang, IntPtr.Zero, IntPtr.Zero);
                Thread.Sleep(100);
            }

            public void Answer() => Go.Set();

            public void Dispose()
            {
                Go.Set();
                PostThreadMessage(GetWindowThreadProcessId(Window, IntPtr.Zero), WmQuit, IntPtr.Zero, IntPtr.Zero);
                _thread.Join();
            }

            private static IntPtr Handle(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam)
            {
                if (message == WmHang)
                {
                    Go.Wait(TimeSpan.FromSeconds(20));
                }
                IntPtr page = message == WmSize ? FindWindowEx(hwnd, IntPtr.Zero, "Chrome_RenderWidgetHostHWND", null) : IntPtr.Zero;
                if (page != IntPtr.Zero)
                {
                    MoveWindow(page, 0, 0, (int)(lParam.ToInt64() & 0xFFFF), (int)(lParam.ToInt64() >> 16 & 0xFFFF), true);
                }
                return DefWindowProc(hwnd, message, wParam, lParam);
            }
        }

        private delegate IntPtr WndProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WindowClass
        {
            public int Style;
            public WndProc Proc;
            public int ClassExtra;
            public int WindowExtra;
            public IntPtr Instance;
            public IntPtr Icon;
            public IntPtr Cursor;
            public IntPtr Background;
            public string? Menu;
            public string Name;
        }

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hwnd);

        [DllImport("user32.dll", EntryPoint = "CreateDesktopW", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateDesktop(string name, string? device, IntPtr mode, int flags, uint access, IntPtr security);

        [DllImport("user32.dll")]
        private static extern bool CloseDesktop(IntPtr desktop);

        [DllImport("user32.dll")]
        private static extern bool SetThreadDesktop(IntPtr desktop);

        [DllImport("user32.dll")]
        private static extern IntPtr GetThreadDesktop(uint thread);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, IntPtr process);

        [DllImport("user32.dll", EntryPoint = "RegisterClassW", CharSet = CharSet.Unicode)]
        private static extern ushort RegisterClass(ref WindowClass window);

        [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateWindowEx(int exStyle, string name, string title, int style, int x, int y, int width, int height,
            IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

        [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
        private static extern IntPtr DefWindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "GetMessageW")]
        private static extern int GetMessage(out Message message, IntPtr hwnd, int first, int last);

        [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
        private static extern IntPtr DispatchMessage(ref Message message);

        [DllImport("user32.dll", EntryPoint = "PostMessageW")]
        private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")]
        private static extern bool PostThreadMessage(uint thread, int message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "SendMessageW")]
        private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, ref HostWindowNative.Rect lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string name, string? title);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out HostWindowNative.Rect rect);

        [DllImport("user32.dll")]
        private static extern bool MoveWindow(IntPtr hwnd, int x, int y, int width, int height, bool repaint);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hwnd, int command);

        [StructLayout(LayoutKind.Sequential)]
        private struct Message
        {
            public IntPtr Hwnd;
            public int Id;
            public IntPtr WParam;
            public IntPtr LParam;
            public int Time;
            public Point At;
        }
    }
}
