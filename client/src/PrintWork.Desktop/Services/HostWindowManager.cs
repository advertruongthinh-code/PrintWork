using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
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
        /// <summary>Same start and minimum size as the WPF Office shell.</summary>
        public const int MainWidth = 1240;
        public const int MainHeight = 860;
        public const int MainMinWidth = 1024;
        public const int MainMinHeight = 640;

        private readonly LocalWebHost _host;
        private readonly LocalConfigStore _store;
        private readonly bool _devTools;
        private Form? _form;
        private string? _windowId;
        private bool _main;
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
        /// that page and loads it. Chrome --app= cannot be driven from here, so its page is told to reload itself.
        /// </summary>
        public void SwitchPage(bool main)
        {
            _main = main;
            if (_form is null && _windowId is not null)
            {
                _host.Broadcast("local.window", new Dictionary<string, string> { ["state"] = "reload" });
            }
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
            form.DragEnter += (_, e) => e.Effect = _main && e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
            form.DragDrop += (_, e) =>
            {
                if (_main && e.Data?.GetData(DataFormats.FileDrop) is string[] files && files.Length != 0)
                {
                    FilesDropped?.Invoke(files);
                }
            };
        }

        private void ApplyLayout(Form form)
        {
            float scale = form.DeviceDpi / 96f;
            Size Scaled(int width, int height) => new((int)Math.Round(width * scale), (int)Math.Round(height * scale));
            Rectangle area = Screen.FromControl(form).WorkingArea;
            Size Fit(Size size) => new(Math.Min(size.Width, area.Width), Math.Min(size.Height, area.Height));
            form.WindowState = FormWindowState.Normal;
            form.FormBorderStyle = _main ? FormBorderStyle.Sizable : FormBorderStyle.FixedSingle;
            form.MaximizeBox = _main;
            form.MinimumSize = _main ? Fit(Scaled(MainMinWidth, MainMinHeight)) : Size.Empty;
            if (_main)
            {
                form.Size = Fit(Scaled(MainWidth, MainHeight));
            }
            else
            {
                form.ClientSize = Scaled(LoginCssWidth, LoginCssHeight);
            }
            form.Location = new Point(area.X + (area.Width - form.Width) / 2, area.Y + (area.Height - form.Height) / 2);
        }

        /// <summary>False while the window is hidden in the tray, minimized or closed: only the tray can tell the user something.</summary>
        public bool OnScreen => _form is null ? _host.HasOpenPage : _form.Visible && _form.WindowState != FormWindowState.Minimized;

        public void Activate()
        {
            if (_form is null)
            {
                return;
            }
            if (_form.WindowState == FormWindowState.Minimized)
            {
                _form.WindowState = FormWindowState.Normal;
            }
            _form.Show();
            _form.Activate();
        }

        /// <summary>Programmatic close after the handover to WPF. Chrome is never killed: the page gets local.window closed.</summary>
        public void Close()
        {
            string? windowId = _windowId;
            _windowId = null;
            if (windowId is null)
            {
                return;
            }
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
            var form = new Form
            {
                Text = DesktopLocalizationProvider.Instance.Get(LocalizationKeys.AppTitle),
                StartPosition = FormStartPosition.Manual,
                ShowIcon = false,
            };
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
                if (e.CloseReason == CloseReason.UserClosing && ReferenceEquals(_form, form) && HideOnClose?.Invoke() == true)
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
            string windowId = _host.RegisterWindow();
            float scale;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
            {
                scale = g.DpiX / 96f;
            }
            // shortcut: fixed frame allowance for the --app title bar and borders, measure per DPI on the Win7 rig before 3a.
            int width = (int)Math.Round((_main ? MainWidth : LoginCssWidth + 16) * scale);
            int height = (int)Math.Round((_main ? MainHeight : LoginCssHeight + 39) * scale);
            string profile = Path.Combine(_store.BaseDirectory, "AppProfile");
            var psi = new ProcessStartInfo(browser)
            {
                UseShellExecute = false,
                Arguments = "--app=" + _host.CreateBootUrl(windowId) + " --user-data-dir=\"" + profile + "\"" +
                    " --window-size=" + width + "," + height + " --no-first-run --no-default-browser-check",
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
            return true;
        }

        private bool IsHostUrl(string uri) =>
            Uri.TryCreate(uri, UriKind.Absolute, out Uri? u) && u.Scheme == Uri.UriSchemeHttp &&
            u.Host == "127.0.0.1" && u.Port == _host.Port && u.UserInfo.Length == 0;
    }
}
