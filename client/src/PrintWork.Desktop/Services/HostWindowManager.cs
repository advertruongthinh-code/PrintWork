using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Services
{
    internal enum UiSurface
    {
        Wpf,
        Web,
    }

    /// <summary>Command line of PrintWork.Desktop.exe, parsed before the session mutex is taken.</summary>
    internal sealed class StartupOptions
    {
        public string? UiSmokeDir { get; private set; }
        public bool UiSmoke { get; private set; }
        public bool Minimized { get; private set; }
        public bool WebUi { get; private set; }
        public bool LegacyWpf { get; private set; }
        public bool Qa { get; private set; }
        public bool Mock { get; private set; }
        public bool Headless { get; private set; }
        public string? QaScenario { get; private set; }
        public string? QaActor { get; private set; }
        public bool ApplyPortableUpdate { get; private set; }
        public string RunId { get; private set; } = string.Empty;
        public string PipeIn { get; private set; } = string.Empty;
        public string PipeOut { get; private set; } = string.Empty;

        public UiSurface Surface => Qa || WebUi ? UiSurface.Web : LegacyWpf ? UiSurface.Wpf : HostWindowManager.DefaultUiSurface;

        /// <summary>False means exit code 2: unknown, repeated or conflicting flags.</summary>
        public static bool TryParse(IReadOnlyList<string> args, out StartupOptions options, out string error)
        {
            options = new StartupOptions();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int general = 0;
            for (int i = 0; i < args.Count; i++)
            {
                string raw = args[i];
                int eq = raw.IndexOf('=');
                string flag = (eq > 0 ? raw.Substring(0, eq) : raw).ToLowerInvariant();
                string? inline = eq > 0 ? raw.Substring(eq + 1) : null;
                if (!seen.Add(flag))
                {
                    error = "repeated flag " + flag;
                    return false;
                }
                string? Next() => i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : null;
                switch (flag)
                {
                    case "--ui-smoke": options.UiSmoke = true; options.UiSmokeDir = Next(); general++; break;
                    case "--minimized": options.Minimized = true; general++; break;
                    case "--webui": options.WebUi = true; general++; break;
                    case "--legacy-wpf": options.LegacyWpf = true; general++; break;
                    case "--qa": options.Qa = true; general++; break;
                    case "--mock": options.Mock = true; general++; break;
                    case "--headless": options.Headless = true; general++; break;
                    case "--qa-scenario": options.QaScenario = inline; general++; break;
                    case "--qa-actor": options.QaActor = inline; general++; break;
                    case "--apply-portable-update": options.ApplyPortableUpdate = true; break;
                    case "--run-id": options.RunId = Next() ?? string.Empty; break;
                    case "--pipe-in": options.PipeIn = Next() ?? string.Empty; break;
                    case "--pipe-out": options.PipeOut = Next() ?? string.Empty; break;
                    default:
                        error = "unknown flag " + flag;
                        return false;
                }
                if (flag is "--qa-scenario" or "--qa-actor" && string.IsNullOrEmpty(inline))
                {
                    error = flag + " needs =<id>";
                    return false;
                }
            }

            bool handoffArgs = options.RunId.Length != 0 || options.PipeIn.Length != 0 || options.PipeOut.Length != 0;
            error =
                options.WebUi && options.LegacyWpf ? "--webui with --legacy-wpf" :
                !options.Qa && (options.Mock || options.Headless || options.QaScenario is not null || options.QaActor is not null)
                    ? "--mock, --headless, --qa-scenario and --qa-actor need --qa" :
                (options.QaScenario ?? options.QaActor) is not null && !options.Mock ? "--qa-scenario and --qa-actor need --qa --mock" :
                options.UiSmoke && options.Qa ? "--ui-smoke with --qa flags" :
                options.ApplyPortableUpdate && general != 0 ? "--apply-portable-update with other flags" :
                options.ApplyPortableUpdate && !Guid.TryParseExact(options.RunId, "N", out _) ? "--apply-portable-update needs --run-id <guid-N>" :
                options.ApplyPortableUpdate && (options.PipeIn.Length == 0 || options.PipeOut.Length == 0) ? "--apply-portable-update needs both pipes" :
                !options.ApplyPortableUpdate && handoffArgs ? "--run-id and pipes need --apply-portable-update" :
                options.Minimized && options.Headless ? "--minimized with --headless" :
                string.Empty;
            return error.Length == 0;
        }
    }

    /// <summary>
    /// Opens the Web window (login or Office main): WebView2 in a WinForms Form on Windows 8+, Chrome or Edge --app= (Chromium 109+) on Win7.
    /// Any failure returns a resource key and App falls back to the WPF login. Lat 1 to 3a: App keeps the tray.
    /// </summary>
    internal sealed class HostWindowManager : IDisposable
    {
        /// <summary>Default UI until the 3a gate of item 16; changes only in its own commit with the item 16 tests.</summary>
        public const UiSurface DefaultUiSurface = UiSurface.Wpf;
        public const int MinimumChromiumMajor = 109;
        public const int LoginCssWidth = 440;
        public const int LoginCssHeight = 454;
        /// <summary>Page area of the Office mockup; the first run opens with it, or with what the work area holds.</summary>
        public const int MainCssWidth = 1440;
        public const int MainCssHeight = 900;
        public const int MainMinWidth = 1024;
        public const int MainMinHeight = 640;

        private readonly LocalWebHost _host;
        private readonly LocalConfigStore _store;
        private readonly bool _devTools;
        private Form? _form;
        private string? _windowId;
        private bool _main;
        private Timer? _browserWatch;
        private IntPtr _browserWindow;
        private SavedWindowPlacement? _browserPlacement;
        private bool _browserLaidOut;
        private int _browserSearches;
        private bool _browserGone; // closed, until the next one opens
        private Task _browserExit = Task.CompletedTask;

        public HostWindowManager(LocalWebHost host, LocalConfigStore store, bool devTools)
        {
            _host = host;
            _store = store;
            _devTools = devTools;
        }

        /// <summary>The user closed the WebView2 window; App decides between tray and exit from the session state.</summary>
        public event Action? WebWindowClosedByUser;

        /// <summary>
        /// True while closing by the user only hides the window, as the WPF shells do: unsaved input stays and the page keeps hearing
        /// events. Chrome --app= closes for real, there is no way to keep it.
        /// </summary>
        public Func<bool>? HideOnClose { get; set; }

        /// <summary>Files from Explorer dropped on the main page, with full paths; they go to the bridge, never to page script.</summary>
        public event Action<IReadOnlyList<string>>? FilesDropped;

        /// <summary>Owner for Windows dialogs a page asks for; null in Chrome --app= mode.</summary>
        public IWin32Window? DialogOwner => _form;

        /// <summary>WebView2 failed after <see cref="TryOpen"/> returned true; carries the resource key and App falls back to the WPF login.</summary>
        public event Action<string>? WebWindowFailed;

        public bool TryOpen(out string? failureKey)
        {
            failureKey = null;
            if (_form is not null)
            {
                Activate();
                return true;
            }
            // A Chrome window cannot be focused from here; reopening asks the browser for a new window with a fresh lease.
            return IsWin7(Environment.OSVersion.Version) ? TryOpenChromium(out failureKey) : TryOpenWebView2(out failureKey);
        }

        /// <summary>
        /// After login or logout the host serves another page at /ui/{id}/: every loaded document dies, an open window takes the size of
        /// that page and loads it. The page of Chrome --app= cannot be driven from here, so it is told to reload itself.
        /// </summary>
        public void SwitchPage(bool main)
        {
            RememberPlacement();
            _main = main;
            if (_form is null && _windowId is not null)
            {
                _host.Broadcast("local.window", new Dictionary<string, string> { ["state"] = "reload" });
            }
            _browserLaidOut = false;
            _browserPlacement = null;
            _host.InvalidateAllDocuments();
            if (_form is not null)
            {
                ApplyLayout(_form);
                foreach (Control control in _form.Controls)
                {
                    // Null while the browser starts: its boot URL then loads the new page anyway.
                    (control as Microsoft.Web.WebView2.WinForms.WebView2)?.CoreWebView2?.Navigate(_host.Origin + "/ui/" + _windowId + "/");
                }
            }
        }

        /// <summary>WebView2 refuses outside drops (AllowExternalDrop), so Windows offers them to the window around it.</summary>
        internal void AcceptDrops(Form form)
        {
            form.AllowDrop = true;
            form.DragEnter += (_, e) =>
            {
                bool files = _main && e.Data?.GetDataPresent(DataFormats.FileDrop) == true;
                e.Effect = files ? DragDropEffects.Copy : DragDropEffects.None;
                TellDrag(files);
            };
            form.DragLeave += (_, _) => TellDrag(false); // Esc too
            form.DragDrop += (_, e) =>
            {
                TellDrag(false);
                if (_main && e.Data?.GetData(DataFormats.FileDrop) is string[] files && files.Length != 0)
                {
                    FilesDropped?.Invoke(files);
                }
            };
        }

        /// <summary>The page marks the tray while files are held over the window.</summary>
        private void TellDrag(bool over)
        {
            if (_main)
            {
                _host.Broadcast("local.tray_drag", new Dictionary<string, bool> { ["over"] = over });
            }
        }

        private void ApplyLayout(Form form)
        {
            Color background = PageBackground(_host.DarkTheme());
            form.BackColor = background;
            foreach (Control control in form.Controls)
            {
                if (control is Microsoft.Web.WebView2.WinForms.WebView2 web)
                {
                    web.DefaultBackgroundColor = background;
                }
            }
            Screen screen = Screen.FromControl(form); // creates the window handle
            SavedWindowPlacement? saved = _main ? _store.LoadWindowPlacement() : null;
            form.WindowState = FormWindowState.Normal;
            if (form is HostForm own)
            {
                own.LeastSize = _main ? new Size(MainMinWidth, MainMinHeight) : Size.Empty;
            }
            form.FormBorderStyle = _main ? FormBorderStyle.Sizable : FormBorderStyle.FixedSingle;
            form.MaximizeBox = _main;
            if (saved is not null && ScreenOf(saved) is Screen last && !last.Equals(screen))
            {
                screen = last;
                form.Location = screen.WorkingArea.Location; // there first: its scale decides the size
            }
            double scale = HostWindowNative.DpiOf(form.Handle) / 96.0;
            SetPageSize(form, _main ? Scaled(MainCssWidth, MainCssHeight, scale) : Scaled(LoginCssWidth, LoginCssHeight, scale));
            form.Bounds = Place(saved, form.Size, screen.WorkingArea, scale);
            if (_main)
            {
                form.WindowState = saved?.Maximized == true ? FormWindowState.Maximized : FormWindowState.Normal;
            }
        }

        /// <summary>The window came to a monitor of another scale, or the scale of its monitor was changed.</summary>
        internal void ApplyScale(Form form, int dpi, Rectangle suggested)
        {
            HostWindowNative.SetBounds(form.Handle, suggested);
            if (!_main)
            {
                SetPageSize(form, Scaled(LoginCssWidth, LoginCssHeight, dpi / 96.0)); // borders do not grow in step with the page
            }
        }

        /// <summary>WinForms reckons the borders at the scale of the first monitor, so what is left over is corrected.</summary>
        private static void SetPageSize(Form form, Size page)
        {
            form.ClientSize = page;
            form.Size += page - form.ClientSize;
        }

        private static Size Scaled(int width, int height, double scale) => new((int)Math.Round(width * scale), (int)Math.Round(height * scale));

        private static Screen ScreenOf(SavedWindowPlacement saved) => Screen.FromRectangle(new Rectangle(saved.X, saved.Y, saved.Width, saved.Height));

        /// <summary>
        /// Bounds of a window in a work area: centered at its first size, or where it was left, no smaller than the main window can be and moved until all of it shows.
        /// </summary>
        internal static Rectangle Place(SavedWindowPlacement? saved, Size first, Rectangle area, double scale)
        {
            if (saved is null)
            {
                var size = new Size(Math.Min(first.Width, area.Width), Math.Min(first.Height, area.Height));
                return new Rectangle(area.X + (area.Width - size.Width) / 2, area.Y + (area.Height - size.Height) / 2, size.Width, size.Height);
            }
            // Windows 10 and 11 count an unseen border of some 7 px at three sides: a window snapped to a side stands that far outside.
            int border = (int)Math.Round(8 * scale);
            area = Rectangle.FromLTRB(area.Left - border, area.Top, area.Right + border, area.Bottom + border);
            int width = (int)Math.Min(Math.Round(Math.Max(saved.Width, MainMinWidth) * scale), area.Width);
            int height = (int)Math.Min(Math.Round(Math.Max(saved.Height, MainMinHeight) * scale), area.Height);
            return new Rectangle(
                Math.Max(area.Left, Math.Min(saved.X, area.Right - width)), Math.Max(area.Top, Math.Min(saved.Y, area.Bottom - height)), width, height);
        }

        /// <summary>--bg-canvas of printwork-office.css.</summary>
        internal static Color PageBackground(bool dark) => dark ? Color.FromArgb(0x19, 0x19, 0x19) : Color.White;

        /// <summary>Only the main window is remembered. Chrome may be gone by now, so its place comes from the last look at it.</summary>
        private void RememberPlacement()
        {
            if (_main && (_form is null ? _browserPlacement : HostWindowNative.Capture(_form.Handle)) is SavedWindowPlacement placement)
            {
                _store.SaveWindowPlacement(placement);
            }
        }

        /// <summary>False while the window is hidden in the tray, minimized or closed: only the tray can tell the user something.</summary>
        public bool OnScreen => _form is null
            ? _host.HasOpenPage && !_browserGone && !HostWindowNative.IsMinimized(_browserWindow)
            : _form.Visible && _form.WindowState != FormWindowState.Minimized;

        public void Activate()
        {
            if (_form is null)
            {
                return;
            }
            _form.Show();
            if (_form.WindowState == FormWindowState.Minimized)
            {
                HostWindowNative.Restore(_form.Handle); // back to maximized when it was
            }
            _form.Activate();
        }

        /// <summary>Programmatic close after the handover to WPF. Chrome is never killed: the page gets local.window closed.</summary>
        public void Close()
        {
            string? windowId = _windowId;
            if (windowId is null)
            {
                return;
            }
            RememberPlacement();
            _windowId = null;
            StopBrowserWatch();
            if (_form is not null)
            {
                Form form = _form;
                _form = null;
                form.Close();
                _host.UnregisterWindow(windowId);
                return;
            }
            _host.Broadcast("local.window", new Dictionary<string, string> { ["state"] = "closed" });
        }

        /// <summary>Update handoff: closes the window; the task ends when every WebView2 browser process it started has exited.</summary>
        public Task CloseForHandoff()
        {
            Close();
            return _browserExit;
        }

        internal void TrackBrowser(Task exited) => _browserExit = Task.WhenAll(_browserExit, exited);

        public void Dispose() => Close();

        internal static bool IsWin7(Version osVersion) => osVersion < new Version(6, 2);

        internal static bool IsSupportedChromium(string exePath) =>
            FileVersionInfo.GetVersionInfo(exePath).FileMajorPart >= MinimumChromiumMajor;

        /// <summary>
        /// Chrome then Edge from App Paths, then the standard install folders, then the default browser when it has the Chromium
        /// layout. Registry commands are never run through a shell: only the parsed executable path is used.
        /// </summary>
        internal static string? FindChromium()
        {
            foreach (string exe in new[] { "chrome.exe", "msedge.exe" })
            {
                foreach (RegistryKey hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
                {
                    using RegistryKey? key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exe);
                    if (key?.GetValue(null) is string path && IsPlainExistingExe(path, exe))
                    {
                        return path;
                    }
                }
                string sub = exe == "chrome.exe" ? @"Google\Chrome\Application\chrome.exe" : @"Microsoft\Edge\Application\msedge.exe";
                foreach (Environment.SpecialFolder root in new[]
                {
                    Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData,
                })
                {
                    string candidate = Path.Combine(Environment.GetFolderPath(root), sub);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
            return DefaultChromiumBrowser();
        }

        private static string? DefaultChromiumBrowser()
        {
            try
            {
                using RegistryKey? choice = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\http\UserChoice");
                using RegistryKey? command = choice?.GetValue("ProgId") is string progId && progId.Length != 0
                    ? Registry.ClassesRoot.OpenSubKey(progId + @"\shell\open\command")
                    : null;
                string? exe = ExeFromCommand(command?.GetValue(null) as string);
                return exe is not null && IsPlainExistingExe(exe, Path.GetFileName(exe)) &&
                    HasChromiumLayout(exe, FileVersionInfo.GetVersionInfo(exe).FileVersion) ? exe : null;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is System.Security.SecurityException ||
                ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>Executable path at the start of a registry open command, quoted or not; null when it is not an .exe.</summary>
        internal static string? ExeFromCommand(string? command)
        {
            string c = (command ?? string.Empty).Trim();
            string exe;
            if (c.StartsWith("\"", StringComparison.Ordinal))
            {
                int close = c.IndexOf('"', 1);
                exe = close > 0 ? c.Substring(1, close - 1) : string.Empty;
            }
            else
            {
                int dot = c.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                exe = dot >= 0 ? c.Substring(0, dot + 4) : string.Empty;
            }
            return exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe : null;
        }

        /// <summary>Chromium installs keep a folder named after the exact FileVersion beside the exe; Firefox and IE do not.</summary>
        internal static bool HasChromiumLayout(string exePath, string? fileVersion) =>
            !string.IsNullOrEmpty(fileVersion) && fileVersion!.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
            Directory.Exists(Path.Combine(Path.GetDirectoryName(exePath) ?? string.Empty, fileVersion));

        /// <summary>The --app profile must never offer to save or autofill the AD password typed into the login page.</summary>
        internal static void DisablePasswordManager(string profileDir)
        {
            string path = Path.Combine(profileDir, "Default", "Preferences");
            JsonObject root;
            try
            {
                root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject();
            }
            catch (Exception ex) when (ex is IOException || ex is System.Text.Json.JsonException)
            {
                root = new JsonObject();
            }
            root["credentials_enable_service"] = false;
            Section(root, "profile")["password_manager_enabled"] = false;
            Section(root, "autofill")["profile_enabled"] = false;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, root.ToJsonString());
        }

        private static JsonObject Section(JsonObject root, string name)
        {
            if (root[name] is not JsonObject section)
            {
                section = new JsonObject();
                root[name] = section;
            }
            return section;
        }

        private static bool IsPlainExistingExe(string path, string exe) =>
            Path.IsPathRooted(path) && path.IndexOf('"') < 0 &&
            string.Equals(Path.GetFileName(path), exe, StringComparison.OrdinalIgnoreCase) && File.Exists(path);

        private bool TryOpenWebView2(out string? failureKey)
        {
            failureKey = null;
            try
            {
                if (string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString()))
                {
                    failureKey = LocalizationKeys.HostWebView2Missing;
                    return false;
                }
            }
            catch (WebView2RuntimeNotFoundException)
            {
                failureKey = LocalizationKeys.HostWebView2Missing;
                return false;
            }

            string windowId = _host.RegisterWindow();
            var web = new Microsoft.Web.WebView2.WinForms.WebView2 { Dock = DockStyle.Fill };
            var form = new HostForm
            {
                Text = DesktopLocalizationProvider.Instance.Get(LocalizationKeys.AppTitle),
                StartPosition = FormStartPosition.Manual,
                Icon = AppIcon(),
            };
            form.ScaleChanged += (dpi, suggested) => ApplyScale(form, dpi, suggested);
            form.Controls.Add(web);
            ApplyLayout(form);
            AcceptDrops(form);
            form.FormClosed += (_, _) =>
            {
                web.Dispose();
                if (Forget(form))
                {
                    WebWindowClosedByUser?.Invoke();
                }
            };
            form.Load += async (_, _) => await RunWindow(form, windowId, async () =>
            {
                // Browser data lives under %LOCALAPPDATA%\PrintWork (already split per InstanceSuffix), never in the install folder.
                CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(_store.BaseDirectory, "WebView2"));
                // The task state keeps env alive after the control is gone, or BrowserProcessExited would never arrive.
                var exited = new TaskCompletionSource<bool>(env);
                env.BrowserProcessExited += (_, _) => exited.TrySetResult(true);
                TrackBrowser(exited.Task);
                try
                {
                    await web.EnsureCoreWebView2Async(env);
                }
                catch
                {
                    exited.TrySetResult(true); // no browser came up, so no exit event will follow
                    throw;
                }
                web.AllowExternalDrop = false;
                CoreWebView2 core = web.CoreWebView2;
                core.Settings.AreDevToolsEnabled = _devTools;
                core.Settings.AreDefaultContextMenusEnabled = _devTools;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;
                core.Settings.IsPinchZoomEnabled = false;
                core.NavigationStarting += (_, e) => e.Cancel = !IsHostUrl(e.Uri);
                core.FrameNavigationStarting += (_, e) => e.Cancel = !IsHostUrl(e.Uri);
                core.NewWindowRequested += (_, e) => e.Handled = true;
                core.ProcessFailed += (_, e) =>
                {
                    if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
                    {
                        // The control must not be disposed inside its own event.
                        form.BeginInvoke(new Action(() => Fail(form, nameof(CoreWebView2ProcessFailedKind.BrowserProcessExited))));
                    }
                };
                core.Navigate(_host.CreateBootUrl(windowId));
            });
            form.Show();
            return true;
        }

        /// <summary>Starts the browser of a window already on screen; a failure closes it and reports it, never as a close by the user.</summary>
        internal async Task RunWindow(Form form, string windowId, Func<Task> start)
        {
            _form = form;
            _windowId = windowId;
            form.FormClosing += (_, e) =>
            {
                // Form.Close() reports UserClosing too, but the program always lets go of the form first.
                if (!ReferenceEquals(_form, form))
                {
                    return;
                }
                RememberPlacement();
                if (e.CloseReason == CloseReason.UserClosing && HideOnClose?.Invoke() == true)
                {
                    e.Cancel = true;
                    form.Hide();
                }
            };
            try
            {
                await start();
            }
            catch (Exception ex)
            {
                Fail(form, ex.GetType().Name);
            }
        }

        private void Fail(Form form, string reason)
        {
            _store.LogError($"WebView2 failed: {reason}");
            bool current = Forget(form);
            form.Close();
            if (current)
            {
                WebWindowFailed?.Invoke(LocalizationKeys.HostWebView2Failed);
            }
        }

        /// <summary>False when the window was already closed by the program or replaced.</summary>
        private bool Forget(Form form)
        {
            if (!ReferenceEquals(_form, form))
            {
                return false;
            }
            _host.UnregisterWindow(_windowId!);
            _form = null;
            _windowId = null;
            return true;
        }

        private bool TryOpenChromium(out string? failureKey)
        {
            failureKey = null;
            string? browser = FindChromium();
            if (browser is null)
            {
                failureKey = LocalizationKeys.HostChromiumMissing;
                return false;
            }
            FileVersionInfo version = FileVersionInfo.GetVersionInfo(browser);
            _store.LogInfo($"Win7 browser {Path.GetFileName(browser)} {version.FileVersion}");
            if (!IsSupportedChromium(browser))
            {
                failureKey = LocalizationKeys.HostChromiumTooOld;
                return false;
            }

            if (_windowId is not null)
            {
                _host.UnregisterWindow(_windowId);
            }
            RememberPlacement(); // a window of an earlier start may still be open
            string windowId = _host.RegisterWindow();
            double scale = HostWindowNative.DpiOf(IntPtr.Zero) / 96.0;
            Rectangle start = BrowserBounds(Screen.PrimaryScreen, scale);
            string Dips(int a, int b) => (int)Math.Round(a / scale) + "," + (int)Math.Round(b / scale); // Chrome scales its switches itself
            string profile = Path.GetFullPath(Path.Combine(_store.BaseDirectory, "AppProfile"));
            HashSet<IntPtr> before = HostWindowNative.BrowserWindows(profile);
            var psi = new ProcessStartInfo(browser)
            {
                UseShellExecute = false,
                Arguments = "--app=" + _host.CreateBootUrl(windowId) + " --user-data-dir=\"" + profile + "\"" +
                    " --window-size=" + Dips(start.Width, start.Height) + " --window-position=" + Dips(start.X, start.Y) + " --no-first-run --no-default-browser-check",
            };
            try
            {
                DisablePasswordManager(profile);
                using Process? _ = Process.Start(psi);
            }
            catch (Exception ex)
            {
                _store.LogError($"Win7 browser start failed: {ex.GetType().Name}");
                _host.UnregisterWindow(windowId);
                failureKey = LocalizationKeys.HostChromiumMissing;
                return false;
            }
            _windowId = windowId;
            WatchBrowser(profile, before);
            return true;
        }

        private Rectangle BrowserBounds(Screen screen, double scale)
        {
            SavedWindowPlacement? saved = _main ? _store.LoadWindowPlacement() : null;
            // Title bar and borders of Chrome, near enough to start with: the sign-in window is measured once its page is there.
            Size first = _main ? Scaled(MainCssWidth + 16, MainCssHeight + 39, scale) : Scaled(LoginCssWidth + 16, LoginCssHeight + 39, scale);
            return Place(saved, first, (saved is null ? screen : ScreenOf(saved)).WorkingArea, scale);
        }

        /// <summary>
        /// Chrome has no switch for a fixed size and tells nobody about its window, so the window that appears after the start is looked
        /// after from here: the sign-in page keeps its size, the main page has its place noted.
        /// </summary>
        internal void WatchBrowser(string profile, HashSet<IntPtr> before)
        {
            StopBrowserWatch();
            _browserWatch = new Timer { Interval = 250 };
            _browserWatch.Tick += (_, _) => LookAtBrowser(profile, before);
            _browserWatch.Start();
        }

        /// <summary>One look. Chrome does what it is told in its own time, so what is not right yet is left to the next look.</summary>
        internal void LookAtBrowser(string profile, HashSet<IntPtr> before)
        {
            if (_browserWindow == IntPtr.Zero)
            {
                HashSet<IntPtr> now = HostWindowNative.BrowserWindows(profile);
                now.ExceptWith(before);
                _browserWindow = now.FirstOrDefault();
                if (_browserWindow != IntPtr.Zero)
                {
                    _browserGone = false;
                    _browserSearches = 0;
                }
                else if (++_browserSearches == (_browserGone ? 4 : 120)) // a second for a window that takes the place of a closed one, 30 for the first
                {
                    bool closed = _browserGone;
                    StopBrowserWatch();
                    if (closed)
                    {
                        _browserGone = true;
                        WebWindowClosedByUser?.Invoke();
                    }
                    else
                    {
                        _store.LogWarning("Win7 browser window not found, its size and place are left alone.");
                    }
                }
            }
            else if (!HostWindowNative.Exists(_browserWindow))
            {
                RememberPlacement();
                _browserWindow = IntPtr.Zero;
                _browserPlacement = null;
                _browserLaidOut = false;
                _browserGone = true;
            }
            else if (HostWindowNative.IsHung(_browserWindow))
            {
                // Changing its style would wait for it.
            }
            else if (!_browserLaidOut)
            {
                LayOutBrowserWindow();
            }
            else if (_main)
            {
                _browserPlacement = HostWindowNative.Capture(_browserWindow) ?? _browserPlacement;
            }
            else
            {
                HostWindowNative.KeepPageSize(_browserWindow, Scaled(LoginCssWidth, LoginCssHeight, HostWindowNative.DpiOf(_browserWindow) / 96.0));
            }
        }

        private void LayOutBrowserWindow()
        {
            if (!HostWindowNative.IsNormal(_browserWindow))
            {
                return;
            }
            _browserLaidOut = true;
            HostWindowNative.SetResizable(_browserWindow, _main);
            HostWindowNative.SetBounds(_browserWindow, BrowserBounds(Screen.FromHandle(_browserWindow), HostWindowNative.DpiOf(_browserWindow) / 96.0));
            if (_main && _store.LoadWindowPlacement()?.Maximized == true)
            {
                HostWindowNative.Maximize(_browserWindow);
            }
        }

        private void StopBrowserWatch()
        {
            _browserWatch?.Dispose();
            _browserWatch = null;
            _browserWindow = IntPtr.Zero;
            _browserPlacement = null;
            _browserLaidOut = false;
            _browserSearches = 0;
            _browserGone = false;
        }

        internal static Icon AppIcon()
        {
            using Stream ico = typeof(HostWindowManager).Assembly.GetManifestResourceStream("WebUI/favicon.ico")!;
            return new Icon(ico);
        }

        private bool IsHostUrl(string uri) =>
            Uri.TryCreate(uri, UriKind.Absolute, out Uri? u) && u.Scheme == Uri.UriSchemeHttp &&
            u.Host == "127.0.0.1" && u.Port == _host.Port && u.UserInfo.Length == 0;
    }
}
