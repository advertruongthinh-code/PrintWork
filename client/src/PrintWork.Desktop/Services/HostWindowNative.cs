using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using PrintWork.Core.Services;

namespace PrintWork.Desktop.Services
{
    /// <summary>
    /// Form that hears about a new monitor scale. WinForms itself reports it only with a DpiAwareness entry in App.config, which would
    /// change every other WinForms dialog too.
    /// </summary>
    internal sealed class HostForm : Form
    {
        private const int WmGetMinMaxInfo = 0x0024;
        private const int WmDpiChanged = 0x02E0;

        /// <summary>
        /// Smallest size at 100 %, or empty. Form.MinimumSize will not do: it is in pixels of one scale, and setting it while the window
        /// is minimized overwrites the size the window goes back to.
        /// </summary>
        public Size LeastSize { get; set; }

        /// <summary>New DPI and the bounds Windows suggests for it.</summary>
        public event Action<int, Rectangle>? ScaleChanged;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmDpiChanged)
            {
                ScaleChanged?.Invoke((int)(m.WParam.ToInt64() & 0xFFFF), Marshal.PtrToStructure<HostWindowNative.Rect>(m.LParam).ToRectangle());
                m.Result = IntPtr.Zero;
                return;
            }
            base.WndProc(ref m);
            if (m.Msg == WmGetMinMaxInfo && !LeastSize.IsEmpty)
            {
                double scale = HostWindowNative.DpiOf(m.HWnd) / 96.0;
                Size area = Screen.FromHandle(m.HWnd).WorkingArea.Size;
                // MINMAXINFO.ptMinTrackSize, the fourth of five points.
                Marshal.WriteInt32(m.LParam, 24, Math.Min((int)Math.Round(LeastSize.Width * scale), area.Width));
                Marshal.WriteInt32(m.LParam, 28, Math.Min((int)Math.Round(LeastSize.Height * scale), area.Height));
            }
        }
    }

    /// <summary>Win32 calls on the host's own window and on the Chrome --app= window of Win7.</summary>
    internal static class HostWindowNative
    {
        private const int GwlStyle = -16;
        private const int ResizeStyles = 0x00040000 | 0x00010000; // WS_THICKFRAME | WS_MAXIMIZEBOX
        private const int WsCaption = 0x00C00000;
        private const uint GwOwner = 4;
        private const int SwMaximize = 3;
        private const int SwRestore = 9;
        private const int SwShowMinimized = 2;
        private const int WpfRestoreToMaximized = 2;
        private const uint SwpNoSize = 0x1;
        private const uint SwpNoMove = 0x2;
        private const uint SwpNoZOrder = 0x4;
        private const uint SwpNoActivate = 0x10;
        private const uint SwpFrameChanged = 0x20;
        private const uint SwpAsync = 0x4000; // the thread of another program may hang; for a window of this one it changes nothing
        private static readonly IntPtr HwndMessage = new(-3);

        /// <summary>DPI of the monitor the window is on; the DPI of the system for no window and on Windows 7.</summary>
        public static int DpiOf(IntPtr hwnd)
        {
            try
            {
                if (GetDpiForWindow(hwnd) is int dpi and not 0)
                {
                    return dpi;
                }
            }
            catch (EntryPointNotFoundException)
            {
                // Windows 7.
            }
            using Graphics screen = Graphics.FromHwnd(IntPtr.Zero);
            return (int)screen.DpiX;
        }

        /// <summary>Where the window stands, or stood before it was minimized or maximized; null when it is gone.</summary>
        public static SavedWindowPlacement? Capture(IntPtr hwnd)
        {
            var placement = new Placement { Length = Marshal.SizeOf(typeof(Placement)) };
            if (!GetWindowPlacement(hwnd, ref placement) || !GetWindowRect(hwnd, out Rect now))
            {
                return null;
            }
            bool minimized = placement.ShowCmd == SwShowMinimized;
            bool maximized = placement.ShowCmd == SwMaximize || (minimized && (placement.Flags & WpfRestoreToMaximized) != 0);
            Rectangle bounds = now.ToRectangle(); // a window snapped to a side reports its old place in the placement
            if (minimized || maximized)
            {
                bounds = placement.Normal.ToRectangle();
                Screen screen = Screen.FromRectangle(bounds);
                bounds.Offset(screen.WorkingArea.X - screen.Bounds.X, screen.WorkingArea.Y - screen.Bounds.Y); // placement counts from the work area
            }
            double scale = DpiOf(hwnd) / 96.0;
            return new SavedWindowPlacement
            {
                X = bounds.X,
                Y = bounds.Y,
                Width = (int)Math.Round(bounds.Width / scale),
                Height = (int)Math.Round(bounds.Height / scale),
                Maximized = maximized,
            };
        }

        public static void SetBounds(IntPtr hwnd, Rectangle bounds) =>
            SetWindowPos(hwnd, IntPtr.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height, SwpNoZOrder | SwpNoActivate | SwpAsync);

        /// <summary>For the browser window: returns before the window has obeyed.</summary>
        public static void Maximize(IntPtr hwnd) => ShowWindowAsync(hwnd, SwMaximize);

        /// <summary>From minimized back to normal or maximized, whichever it was.</summary>
        public static void Restore(IntPtr hwnd) => ShowWindow(hwnd, SwRestore);

        /// <summary>
        /// True when the browser window is neither minimized nor maximized; otherwise it is asked for one step back and looked at again later.
        /// </summary>
        public static bool IsNormal(IntPtr hwnd)
        {
            if (!IsIconic(hwnd) && !IsZoomed(hwnd))
            {
                return true;
            }
            ShowWindowAsync(hwnd, SwRestore);
            return false;
        }

        public static bool Exists(IntPtr hwnd) => IsWindow(hwnd);

        public static bool IsMinimized(IntPtr hwnd) => IsIconic(hwnd);

        public static bool IsHung(IntPtr hwnd) => IsHungAppWindow(hwnd);

        public static void SetResizable(IntPtr hwnd, bool resizable)
        {
            int style = GetWindowLong(hwnd, GwlStyle);
            int wanted = resizable ? style | ResizeStyles : style & ~ResizeStyles;
            if (wanted != style)
            {
                SetWindowLong(hwnd, GwlStyle, wanted);
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoZOrder | SwpNoActivate | SwpFrameChanged | SwpAsync);
            }
        }

        /// <summary>
        /// Holds a Chrome window at the size that shows exactly this much page. Chrome draws its own frame, so the page area is measured,
        /// and it can be maximized by other means than the button.
        /// </summary>
        public static void KeepPageSize(IntPtr hwnd, Size page)
        {
            if (IsIconic(hwnd))
            {
                return;
            }
            SetResizable(hwnd, false);
            if (!IsNormal(hwnd))
            {
                return;
            }
            IntPtr content = FindWindowEx(hwnd, IntPtr.Zero, "Chrome_RenderWidgetHostHWND", null);
            if (content == IntPtr.Zero || !GetWindowRect(content, out Rect inner) || !GetWindowRect(hwnd, out Rect outer) || inner.ToRectangle().IsEmpty)
            {
                return; // no page yet
            }
            Size off = page - inner.ToRectangle().Size;
            if (!off.IsEmpty)
            {
                Rectangle bounds = outer.ToRectangle();
                SetBounds(hwnd, new Rectangle(bounds.Location, bounds.Size + off));
            }
        }

        /// <summary>
        /// Top windows of the browser running on this profile. Chrome names a message window after its profile folder, so the user's own
        /// Chrome is never among them, and a browser that was already running is found too.
        /// </summary>
        public static HashSet<IntPtr> BrowserWindows(string profileDir)
        {
            var found = new HashSet<IntPtr>();
            IntPtr marker = FindWindowEx(HwndMessage, IntPtr.Zero, "Chrome_MessageWindow", profileDir);
            if (marker == IntPtr.Zero)
            {
                return found;
            }
            GetWindowThreadProcessId(marker, out uint browser);
            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out uint owner);
                var name = new StringBuilder(64);
                if (owner == browser && IsWindowVisible(hwnd) && GetWindow(hwnd, GwOwner) == IntPtr.Zero &&
                    (GetWindowLong(hwnd, GwlStyle) & WsCaption) == WsCaption &&
                    GetClassName(hwnd, name, name.Capacity) != 0 && name.ToString() == "Chrome_WidgetWin_1")
                {
                    found.Add(hwnd);
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;

            public Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Placement
        {
            public int Length;
            public int Flags;
            public int ShowCmd;
            public Point Min;
            public Point Max;
            public Rect Normal;
        }

        private delegate bool EnumProc(IntPtr hwnd, IntPtr param);

        [DllImport("user32.dll")]
        private static extern int GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowPlacement(IntPtr hwnd, ref Placement placement);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hwnd, int command);

        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr hwnd, int command);

        [DllImport("user32.dll")]
        private static extern bool IsHungAppWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsZoomed(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
        private static extern int GetWindowLong(IntPtr hwnd, int index);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
        private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumProc callback, IntPtr param);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? title);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int capacity);
    }
}
