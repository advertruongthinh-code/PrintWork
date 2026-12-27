using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using PrintWork.Core.Services;
using PrintWork.Desktop.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    /// <summary>Size, place and first color of the Web windows; no window here ever appears on screen.</summary>
    public sealed class HostWindowPlacementTests
    {
        private static readonly Rectangle Hd = new(0, 0, 1920, 1040);

        private static LocalWebHost NewHost() => new((_, _) => Task.FromResult(LocalResponse.NoContent()), new Dictionary<string, byte[]>(), string.Empty);

        [Theory]
        [InlineData(1456, 939, 232, 50, 1456, 939)]
        [InlineData(3000, 939, 0, 50, 1920, 939)]
        [InlineData(3000, 3000, 0, 0, 1920, 1040)]
        public void First_run_is_centered_and_never_larger_than_the_work_area(int width, int height, int x, int y, int fitWidth, int fitHeight)
        {
            Assert.Equal(new Rectangle(x, y, fitWidth, fitHeight), HostWindowManager.Place(null, new Size(width, height), Hd, 1));
        }

        [Theory]
        [InlineData(100, 60, 1200, 800, 1.0, 100, 60, 1200, 800)] // where it was
        [InlineData(-7, 0, 1040, 1047, 1.0, -7, 0, 1040, 1047)] // snapped to the left, with its unseen border
        [InlineData(1800, 1000, 1, 1, 1.0, 904, 408, 1024, 640)] // smaller than the window can be
        [InlineData(1700, 900, 500, 300, 1.0, 904, 408, 1024, 640)]
        [InlineData(100, 60, 500, 300, 2.0, -16, 0, 1952, 1056)] // the least size does not fit at 200 %
        [InlineData(2500, 300, 1200, 800, 1.0, 728, 248, 1200, 800)] // its monitor is gone
        [InlineData(-3000, -900, 1200, 800, 1.0, -8, 0, 1200, 800)]
        [InlineData(100, 60, 1200, 640, 1.5, 100, 60, 1800, 960)] // same size to the eye at 150 %
        [InlineData(5, 5, int.MaxValue, int.MaxValue, 1.0, -8, 0, 1936, 1048)] // spoiled file
        public void A_remembered_place_is_brought_back_inside_the_work_area(int x, int y, int width, int height, double scale,
            int atX, int atY, int atWidth, int atHeight)
        {
            var saved = new SavedWindowPlacement { X = x, Y = y, Width = width, Height = height };
            Assert.Equal(new Rectangle(atX, atY, atWidth, atHeight), HostWindowManager.Place(saved, Size.Empty, Hd, scale));
        }

        [Fact]
        public void The_saved_place_survives_a_restart_and_a_spoiled_file_counts_as_none()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            Assert.Null(store.LoadWindowPlacement());
            store.SaveWindowPlacement(new SavedWindowPlacement { X = -1900, Y = 40, Width = 1300, Height = 700, Maximized = true });

            SavedWindowPlacement? read = new LocalConfigStore(tmp.Path).LoadWindowPlacement();
            Assert.Equal((-1900, 40, 1300, 700, true), (read!.X, read.Y, read.Width, read.Height, read.Maximized));

            foreach (string spoiled in new[] { "{", "{}", "{\"Width\":-5,\"Height\":700}", "null" })
            {
                File.WriteAllText(store.WindowPlacementPath, spoiled);
                Assert.Null(store.LoadWindowPlacement());
            }
        }

        [Fact]
        public async Task The_main_window_comes_back_where_it_was_left_and_the_sign_in_window_is_not_remembered()
        {
            using var tmp = new TempDirScope();
            var store = new LocalConfigStore(tmp.Path);
            using LocalWebHost host = NewHost();
            Rectangle area = Screen.PrimaryScreen.WorkingArea;
            // 5: on a 1024 px screen (CI) the window has its least width and only the unseen 8 px border may leave the screen.
            var left = new Rectangle(area.X + 5, area.Y + 20, Math.Min(area.Width, 1100), Math.Min(area.Height, 700) - 20);
            var browser = new TaskCompletionSource<bool>();
            using (var windows = new HostWindowManager(host, store, devTools: false))
            using (var form = new NativeBridgeControllerTests.QuietForm())
            {
                Task run = windows.RunWindow(form, host.RegisterWindow(), () => browser.Task);
                windows.SwitchPage(main: false);
                windows.SwitchPage(main: true);
                Assert.Null(store.LoadWindowPlacement());
                form.Bounds = left;
                windows.SwitchPage(main: false);
                Assert.Equal(new Size(HostWindowManager.LoginCssWidth, HostWindowManager.LoginCssHeight), form.ClientSize);
                browser.SetResult(true);
                await run;
            }
            using var again = new NativeBridgeControllerTests.QuietForm();
            using var next = new HostWindowManager(host, store, devTools: false);
            await next.RunWindow(again, host.RegisterWindow(), () => Task.CompletedTask);
            next.SwitchPage(main: true);
            Assert.Equal(left, again.Bounds);
        }

        [Fact]
        public async Task A_new_monitor_scale_keeps_the_sign_in_page_whole_and_takes_the_suggested_place()
        {
            using var tmp = new TempDirScope();
            using LocalWebHost host = NewHost();
            using var windows = new HostWindowManager(host, new LocalConfigStore(tmp.Path), devTools: false);
            using var form = new HostForm(); // never shown
            form.ScaleChanged += (dpi, suggested) => windows.ApplyScale(form, dpi, suggested);
            await windows.RunWindow(form, host.RegisterWindow(), () => Task.CompletedTask);
            windows.SwitchPage(main: false);

            foreach ((int dpi, Size page) in new[] { (120, new Size(550, 568)), (144, new Size(660, 681)), (96, new Size(440, 454)) })
            {
                var suggested = new HostWindowNative.Rect { Left = 30, Top = 40, Right = 500, Bottom = 600 };
                SendMessage(form.Handle, 0x02E0, (IntPtr)(dpi | dpi << 16), ref suggested);
                Assert.Equal(page, form.ClientSize);
                Assert.Equal(new Point(30, 40), form.Location);
            }
        }

        [Fact]
        public void The_first_color_is_the_canvas_of_the_page_and_the_window_has_the_app_icon()
        {
            string css = Encoding.UTF8.GetString(LocalWebHost.LoadEmbeddedWebFiles(typeof(PrintWork.Desktop.App).Assembly)["css/printwork-office.css"]);
            Color[] canvas = Regex.Matches(css, "--bg-canvas: (#[0-9a-f]{6});").Cast<Match>().Select(m => ColorTranslator.FromHtml(m.Groups[1].Value)).ToArray();
            Assert.Equal(new[] { canvas[0].ToArgb(), canvas[1].ToArgb() },
                new[] { HostWindowManager.PageBackground(dark: false).ToArgb(), HostWindowManager.PageBackground(dark: true).ToArgb() });
            using Icon icon = HostWindowManager.AppIcon();
            Assert.True(icon.Width >= 16);
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, ref HostWindowNative.Rect lParam);
    }
}
