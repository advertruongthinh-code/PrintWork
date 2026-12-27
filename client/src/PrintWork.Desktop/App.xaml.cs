using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Resources;
using Hardcodet.Wpf.TaskbarNotification;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Services;
using PrintWork.Desktop.Themes;
using PrintWork.Desktop.Views;

namespace PrintWork.Desktop
{
    public partial class App : Application
    {
        private string _instanceSuffix = string.Empty;
        private StartupOptions _options = new();
        private string? _qaDataDir;
        private LocalWebHost? _webHost;
        private HostWindowManager? _webWindows;
        /// <summary>The Web window is the current surface, open or closed to the tray.</summary>
        private bool _webShown;
        private Task _webBrowserExit = Task.CompletedTask;

        private Mutex? _singleInstanceMutex;
        private EventWaitHandle? _wakeEvent;
        private RegisteredWaitHandle? _wakeRegistration;
        private bool _wakeRequested;
        private TaskbarIcon? _trayIcon;
        private Window? _activeWindow;
        private UpdateGateWindow? _softUpdateWindow;
        private bool _rememberLogin;
        private long? _currentSessionId;
        private RememberedSession? _currentSession;
        private bool _isExitingForUpdate;
        private bool _loginClosedUnderUpdate;
        private bool _isTransitioningWindow;

        private LocalConfigStore? _configStore;
        private RememberedSessionStore? _sessionStore;
        private ApiClient? _apiClient;
        private UpdateService? _updateService;
        private SseEventListener? _eventListener;
        private ILocalSmbProbe? _smbProbe;
        private PrintWork.Desktop.Services.WpfThumbnailImageCache? _thumbImageCache;
        private ThumbnailByteCacheService? _thumbByteCache;
        private ThumbnailFetchScheduler? _thumbScheduler;
        // One instance each for the WPF Office shell and the Web bridge: an alert or duplicate batch is never handled twice.
        private AlertCatchUpService? _alertCatchUp;
        private OfficeDuplicateBatchService? _duplicateBatches;
        private OfficeBridge? _officeBridge;
        private WorkshopDeliveryService? _workshopDelivery;
        private bool _interactiveAudit;

        public static App CreateForInteractiveAudit()
        {
            var app = new App { _interactiveAudit = true };
            app.InitializeComponent();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            return app;
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            if (_interactiveAudit)
            {
                return;
            }
            base.OnStartup(e);

            // Force vi-VN culture early so neutral Vietnamese resources always resolve cleanly on en-US Windows.
            CultureInfo vi = CultureInfo.GetCultureInfo("vi-VN");
            CultureInfo.DefaultThreadCurrentCulture = vi;
            CultureInfo.DefaultThreadCurrentUICulture = vi;
            Thread.CurrentThread.CurrentCulture = vi;
            Thread.CurrentThread.CurrentUICulture = vi;

            if (!StartupOptions.TryParse(e.Args, out StartupOptions options, out string flagError))
            {
                new LocalConfigStore().LogError($"Invalid command line: {flagError}");
                Shutdown(2);
                return;
            }
            _options = options;

            if (options.ApplyPortableUpdate)
            {
                // Replacer copy started by PortableUpdateHandoff: no UI, no session lock, no tray.
                var swap = new PortableSwapService(new LocalConfigStore());
                int replaceCode = PortableUpdateHandoff.RunChild(options, swap.InstallRootOf, swap.LoadJournal, (runId, target) => swap.ApplyRun(runId, target));
                Shutdown(replaceCode);
                return;
            }

            if (options.UiSmoke)
            {
                string outDir = !string.IsNullOrWhiteSpace(options.UiSmokeDir)
                    ? options.UiSmokeDir!
                    : Path.Combine(AppContext.BaseDirectory, "ui-smoke-out");
                int code = SmokeScreenshotRunner.Run(this, outDir);
                Shutdown(code);
                Environment.Exit(code);
                return;
            }

            // --qa --mock gets its own data folder, browser profile and mutex so a real session on this PC stays untouched.
            bool qaMock = options.Qa && options.Mock;
            _qaDataDir = qaMock ? Path.Combine(Path.GetTempPath(), "PrintWork-qa-" + Guid.NewGuid().ToString("N")) : null;
            _instanceSuffix = LocalConfigStore.InstanceSuffix(
                _qaDataDir ?? Environment.GetEnvironmentVariable(LocalConfigStore.DataDirEnvironmentVariable));

            string appDir = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\');
            _configStore = new LocalConfigStore(_qaDataDir);
            var portable = new PortableSwapService(_configStore);
            // A recovery copy the launcher started serves the install its verified journal names.
            string installRoot = portable.InstallRootOf(appDir);
            string sessionMutexName = @"Local\PrintWorkDesktopSingleInstance" + _instanceSuffix;
            bool otherSession = Mutex.TryOpenExisting(sessionMutexName, out Mutex? running);
            running?.Dispose();
            IReadOnlyList<PortableSwapJournal>? intervention = PortableUpdateHandoff.RecoverAtStartup(installRoot, portable, otherSession);
            if (intervention is null)
            {
                Shutdown(0);
                return;
            }
            if (intervention.Count != 0)
            {
                ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                MessageBox.Show(loc.Format(LocalizationKeys.UpdateNeedsIntervention, installRoot), loc.Get(LocalizationKeys.AppTitle),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            if (!qaMock && PortableUpdateHandoff.ActiveVersionElsewhere(installRoot, appDir) is string activeExe)
            {
                // A flat install after its first swap, an old folder, or a newer flat copy beside it: the selected version runs instead.
                PortableUpdateHandoff.StartDesktop(activeExe, e.Args);
                Shutdown(0);
                return;
            }
            _singleInstanceMutex = new Mutex(initiallyOwned: true, sessionMutexName, out bool createdNew);
            if (!createdNew || PortableUpdateHandoff.IsUpdateLockHeld(installRoot))
            {
                if (!createdNew)
                {
                    WakeOtherInstance();
                }
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
                Shutdown(0);
                return;
            }

            if (qaMock)
            {
                StartQaMock();
                return;
            }
            StartWakeListener();
            _sessionStore = new RememberedSessionStore(_configStore);
            _sessionStore.CleanupLegacySessions();
            DispatcherUnhandledException += (_, args) =>
            {
                _configStore?.LogError($"Unhandled UI exception: {args.Exception}");
                args.Handled = true;
            };
            ClientConfig cfg = _configStore.LoadConfig();
            if (cfg.RenderSoftwareOnly)
            {
                RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            }

            UiPreferences prefs = _configStore.LoadUiPreferences();
            ThemeManager.ApplyTheme(prefs.ThemeMode);

            string currentVersion = AppVersionInfo.GetCurrentVersion();
            var protectedCatalog = TrustedEndpointCatalog.Load(typeof(App).Assembly, "PrintWork.Desktop.trusted-endpoints.json");
            var catalog = new ConfiguredEndpointCatalog(protectedCatalog, _configStore);
            _apiClient = new ApiClient(_configStore, currentVersion, endpointCatalog: catalog);
            _updateService = new UpdateService(_apiClient, _configStore);
            _alertCatchUp = new AlertCatchUpService(_apiClient);
            _duplicateBatches = new OfficeDuplicateBatchService(_apiClient, _configStore);
            _smbProbe = new LocalSmbProbe(_configStore, () => _apiClient?.Routes.State.ActiveDataEndpoint);
            _eventListener = new SseEventListener(_configStore, _apiClient);
            _updateService.Attach(_eventListener);
            _thumbByteCache = new ThumbnailByteCacheService(_configStore);
            _thumbScheduler = new ThumbnailFetchScheduler(new ApiClientThumbnailTransport(_apiClient), _thumbByteCache);
            _thumbImageCache = new PrintWork.Desktop.Services.WpfThumbnailImageCache();

            // One signal for both surfaces: HTTP 426, a hello below the minimum or a mandatory check result.
            _updateService.MandatoryUpdateRequired += (_, _) => Dispatcher.BeginInvoke(new Action(() => OpenUpdateGate(null)));
            _updateService.UpdateAvailable += (_, version) => Dispatcher.BeginInvoke(new Action(() => ShowTrayBalloon(
                DesktopLocalizationProvider.Instance.Get(LocalizationKeys.UpdateAvailableTitle),
                DesktopLocalizationProvider.Instance.Format(LocalizationKeys.LoginSoftUpdateBanner, version))));
            PortableUpdateHandoff.BeforeHandoff = () => Dispatcher.InvokeAsync(CloseForPortableHandoffAsync).Task.Unwrap();
            PortableUpdateHandoff.HandoffFailed = failureKey => Dispatcher.BeginInvoke(new Action(() => OpenUpdateGate(null, failureKey)));
            _apiClient.SessionInvalidated += (_, _) => Dispatcher.BeginInvoke(new Action(HandleSessionInvalidated));
            InitializeTrayIcon();
            if (options.Surface == UiSurface.Web)
            {
                StartCoreWebHost();
            }

            RestoreLoginOnStartup(options.Minimized);
        }

        private void StartCoreWebHost()
        {
            if (_apiClient is null || _configStore is null || _updateService is null || _alertCatchUp is null || _duplicateBatches is null ||
                _thumbScheduler is null || _smbProbe is not LocalSmbProbe smb)
            {
                return;
            }
            _workshopDelivery = new WorkshopDeliveryService(_apiClient, _configStore, smb, _alertCatchUp);
            _officeBridge = new OfficeBridge(_apiClient, _configStore, () => _currentSession?.Session.Actor, _alertCatchUp, _duplicateBatches,
                _thumbScheduler, DesktopLocalizationProvider.Instance, new OfficeNative
                {
                    PickSavePath = name => Dispatcher.InvokeAsync(() => PickSavePath(name)).Task,
                    PickFiles = root => Dispatcher.InvokeAsync(() => PickPrintFilesAsync(root)).Task.Unwrap(),
                    Open = smb.OpenVerifiedAsync,
                }, workshop: _workshopDelivery);
            var backend = new CoreBridgeBackend(_apiClient, _configStore, _updateService, () => _currentSession,
                () => Dispatcher.Invoke(ExitForUpdateInstaller), office: _officeBridge);
            ConnectOfficeEvents(_officeBridge);
            backend.Authenticated += (session, remember) =>
                Dispatcher.BeginInvoke(new Action(() => UseSession(session, remember, startMinimized: false)));
            // Same tray notice as the WPF shells: the Web window may be closed to the tray. An operator hears every kind, the Office only this one.
            _officeBridge.Push += (name, data) =>
            {
                if (name == "order_urgent_alert" && data is System.Text.Json.JsonElement alert &&
                    (alert.TryGetProperty("alert_kind", out System.Text.Json.JsonElement kind) ? kind.GetString() : null) is var alertKind &&
                    (alertKind == "offline_conflict" || _currentSession?.Session.Actor.RoleCode == "operator"))
                {
                    ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                    Dispatcher.BeginInvoke(new Action(() => ShowTrayBalloon(
                        loc.Get(LocalizationKeys.TrayUrgentTitle),
                        loc.Get(string.IsNullOrWhiteSpace(alertKind) ? LocalizationKeys.TrayUrgentTitle : LocalizationKeys.AlertKindKey(alertKind!)),
                        BalloonIcon.Warning)));
                }
            };
            // On screen, the page has a line of its own for them.
            _officeBridge.NewOrders += orders => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_webWindows?.OnScreen != true)
                {
                    ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                    ShowTrayBalloon(loc.Get(LocalizationKeys.TrayUrgentTitle), OfficeBridge.NewOrdersText(loc, orders));
                }
            }));
            backend.LogoutRequested += () => Dispatcher.BeginInvoke(new Action(() => _ = LogoutToLogin()));
            backend.ExitRequested += () => Dispatcher.BeginInvoke(new Action(() => _ = ExitCompletelyAsync()));
            StartWebHost(backend);
        }

        /// <summary>
        /// Server events reach the bridge only while no WPF shell is open: the shell that replaces a failed Web window is the one consumer.
        /// </summary>
        private void ConnectOfficeEvents(OfficeBridge office)
        {
            if (_eventListener is null || _apiClient is null)
            {
                return;
            }
            void WhenWebOwnsSession(Action action) => Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_activeWindow is null && _currentSessionId.HasValue)
                {
                    action();
                }
            }));
            _eventListener.EventReceived += (_, ev) => WhenWebOwnsSession(() => _ = office.HandleServerEventAsync(ev));
            _eventListener.FallbackPollRequested += (_, _) => WhenWebOwnsSession(office.OnFallbackPoll);
            _eventListener.NetworkZoneRejected += (_, _) => WhenWebOwnsSession(office.OnNetworkZoneRejected);
            _eventListener.ConnectionStateChanged += (_, state) =>
                office.SetLive(state == LiveConnectionState.Connecting ? null : state != LiveConnectionState.Disconnected);
            _eventListener.DeploymentMismatch += (_, _) => office.OnDeploymentMismatch();
            _eventListener.ServerHelloReceived += (_, hello) => _webHost?.Broadcast(SseEventListener.ServerHelloType,
                new { latest_version = hello.LatestVersion, min_supported_version = hello.MinSupportedVersion });
            _apiClient.SessionInvalidated += (_, _) => office.OnSessionInvalidated();
        }

        private string? PickSavePath(string suggestedName)
        {
            bool csv = suggestedName.EndsWith(".csv", StringComparison.Ordinal);
            using var dialog = new System.Windows.Forms.SaveFileDialog
            {
                Filter = csv ? "CSV (*.csv)|*.csv" : "Excel Workbook (*.xlsx)|*.xlsx",
                FileName = suggestedName,
                DefaultExt = csv ? "csv" : "xlsx",
            };
            return dialog.ShowDialog(_webWindows?.DialogOwner) == System.Windows.Forms.DialogResult.OK ? dialog.FileName : null;
        }

        private async Task<IReadOnlyList<string>?> PickPrintFilesAsync(string root)
        {
            // An unreachable share must not freeze the dialog: same 400 ms budget as the WPF dropzone.
            Task<bool> probe = Task.Run(() => Directory.Exists(root));
            bool reachable = await Task.WhenAny(probe, Task.Delay(400)) == probe && await probe;
            using var dialog = new System.Windows.Forms.OpenFileDialog
            {
                Multiselect = true,
                CheckFileExists = true,
                Filter = DesktopLocalizationProvider.Instance.Get(LocalizationKeys.DropzoneBrowseFilter),
                InitialDirectory = reachable ? root : string.Empty,
            };
            return dialog.ShowDialog(_webWindows?.DialogOwner) == System.Windows.Forms.DialogResult.OK ? dialog.FileNames : null;
        }

        private void StartQaMock()
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            QaOrdersFixture fixture;
            try
            {
                fixture = QaOrdersFixture.LoadEmbedded();
            }
            catch (InvalidDataException ex)
            {
                _configStore?.LogError(ex.Message);
                Shutdown(1);
                return;
            }
            if ((_options.QaScenario is string scenario && Array.IndexOf(QaMockBackend.Scenarios, scenario) < 0) ||
                (_options.QaActor is string id && (!fixture.Actors.TryGetValue(id, out QaOrdersFixture.Actor? actor) ||
                    (_options.QaScenario == "office-2000" && !OfficeBridge.IsOffice(actor.Role)) ||
                    (_options.QaScenario == "workshop-queue" && actor.Role != "operator"))))
            {
                _configStore?.LogError("Unknown --qa-scenario or --qa-actor: " + _options.QaScenario + " " + _options.QaActor);
                Shutdown(2);
                return;
            }
            var backend = new QaMockBackend(AppVersionInfo.GetCurrentVersion(), _options.QaScenario, _configStore, _options.QaActor);
            StartWebHost(backend);
            if (_webHost is not null && _options.Headless)
            {
                // Exactly one JSON line on the redirected stdout of the test harness; never printed for a real session.
                string windowId = _webHost.RegisterWindow();
                using var stdout = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false));
                stdout.Write("{\"boot_url\":\"" + _webHost.CreateBootUrl(windowId) + "\"}\n");
                stdout.Flush();
                return;
            }
            // Closing the QA window exits through the no-session rule wired in StartWebHost.
            string? failureKey = null;
            if (backend.Office?.HasSession == true)
            {
                _webWindows?.SwitchPage(main: true);
            }
            if (_webWindows is null || !_webWindows.TryOpen(out failureKey))
            {
                _configStore?.LogError("QA window could not open: " + (failureKey ?? "no host"));
                Shutdown(1);
            }
        }

        /// <summary>The loopback host with its bridge. app.html needs a session no WPF shell holds; everyone else gets login.html.</summary>
        internal static LocalWebHost CreateWebHost(IBridgeBackend backend, Func<bool> wpfShellOpen, StartupOptions options)
        {
            NativeBridgeController? controller = null;
            IReadOnlyDictionary<string, byte[]> files = LocalWebHost.LoadEmbeddedWebFiles(typeof(App).Assembly);
            var host = new LocalWebHost((request, ct) => controller!.HandleAsync(request, ct), files, LocalizationJsBuilder.Build())
            {
                PageSelector = _ => !wpfShellOpen() && backend.Office?.HasSession == true && files.ContainsKey("app.html") ? "app.html" : "login.html",
                DarkTheme = () => ThemeManager.IsDark((ThemeMode)Enum.Parse(typeof(ThemeMode), backend.GetSettings().ThemeMode, ignoreCase: true)),
                QaPages = options.Qa,
                QaToday = options.Mock ? OfficeQaDataset.DefaultAnchorDay : null,
            };
            controller = new NativeBridgeController(backend, host.IsCurrentDocument);
            backend.UpdateStatusChanged += status => host.Broadcast("local.update_status", status);
            if (backend.Office is OfficeBridge office)
            {
                office.Push += host.Broadcast;
                host.StreamOpened += office.OnStreamOpened;
            }
            return host;
        }

        /// <summary>Under --webui all three roles stay in the Web window; without it, or after it failed, they get the WPF shells.</summary>
        internal static bool UsesWebShell(ActorInfo actor, bool webWindow) =>
            webWindow && (OfficeBridge.IsOffice(actor.RoleCode) || actor.RoleCode == "operator");

        private void StartWebHost(IBridgeBackend backend)
        {
            if (_configStore is null)
            {
                return;
            }
            LocalWebHost host = CreateWebHost(backend, () => _activeWindow is not null, _options);
            host.Start();
            _webHost = host;
            if (!_options.Headless)
            {
                System.Windows.Forms.Integration.WindowsFormsHost.EnableWindowsFormsInterop();
                _webWindows = new HostWindowManager(host, _configStore, devTools: _options.Qa)
                {
                    HideOnClose = () => _currentSessionId.HasValue && !_isExitingForUpdate,
                };
                _webWindows.WebWindowClosedByUser += () =>
                {
                    // Closing the login window with no session ends the process (section 2 case b), but not under an update that is on its way.
                    _loginClosedUnderUpdate = !_currentSessionId.HasValue;
                    EndAfterLoginClosed(backend.GetUpdateStatus().State);
                };
                // Under an update it ends when that did not go through, or a process without a window would stay.
                // The state is read in the callback: a late event must not end an update that has started since.
                backend.UpdateStatusChanged += _ => Dispatcher.BeginInvoke(new Action(() => EndAfterLoginClosed(backend.GetUpdateStatus().State)));
                _webWindows.FilesDropped += files => _ = StageDroppedFilesAsync(backend.Office, files);
                _webWindows.WebWindowFailed += failureKey => Dispatcher.BeginInvoke(new Action(() => FallBackToWpf(failureKey)));
            }
        }

        private void EndAfterLoginClosed(string updateState)
        {
            if (EndsAfterLoginClosed(_loginClosedUnderUpdate, _currentSessionId.HasValue || _activeWindow is not null || _isExitingForUpdate, updateState))
            {
                Shutdown(0);
            }
        }

        internal static bool EndsAfterLoginClosed(bool loginClosed, bool stillNeeded, string updateState) =>
            loginClosed && !stillNeeded && updateState is not ("preparing" or "ready_to_handoff" or "handing_off");

        /// <summary>The page shows the new tray by itself; refused files and errors have no request to answer, so the tray icon tells.</summary>
        private async Task StageDroppedFilesAsync(OfficeBridge? office, IReadOnlyList<string> files)
        {
            if (office is null)
            {
                return;
            }
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            string text;
            try
            {
                // Off the UI thread: Explorer waits for the drop, and a mapped drive may take a moment to resolve.
                StageDropzoneFilesResponse? staged = await Task.Run(() => office.DropAsync(files));
                if (staged is null || staged.Rejected.Count == 0)
                {
                    return;
                }
                text = loc.Format(LocalizationKeys.MsgDropzoneStagedSummary, staged.Added.Count, staged.AlreadyPresent.Count, staged.Rejected.Count);
            }
            catch (BridgeException)
            {
                // Another account signed in meanwhile.
                return;
            }
            catch (Exception ex)
            {
                text = ErrorTranslator.Translate(ex, loc);
            }
            ShowTrayBalloon(loc.Get(LocalizationKeys.AppTitle), text, BalloonIcon.Warning);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                StopWakeListener();
                _webWindows?.Dispose();
                _webHost?.Dispose();
                _apiClient?.SetBearerToken(null);
                _eventListener?.Dispose();
                _workshopDelivery?.Dispose();
                _thumbScheduler?.Dispose();
                _thumbImageCache?.Clear();
                _apiClient?.Dispose();
                _trayIcon?.Dispose();
            }
            finally
            {
                if (_singleInstanceMutex is not null)
                {
                    try
                    {
                        _singleInstanceMutex.ReleaseMutex();
                    }
                    catch
                    {
                        // Mutex ownership may already be released on early exit.
                    }
                    _singleInstanceMutex.Dispose();
                    _singleInstanceMutex = null;
                }
                if (_qaDataDir is not null)
                {
                    try
                    {
                        Directory.Delete(_qaDataDir, recursive: true);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // WebView2 may still hold the per-run profile for a moment; the folder sits in %TEMP%.
                    }
                }
            }
            base.OnExit(e);
        }

        public void ShowTrayBalloon(string title, string message, BalloonIcon icon = BalloonIcon.Info)
        {
            _trayIcon?.ShowBalloonTip(title, message, icon);
        }

        internal void OpenHelpWindow(Window? owner, string? screenKey = null, string? roleCode = null)
        {
            foreach (Window w in Windows)
            {
                if (w is HelpWindow existing && existing.IsVisible)
                {
                    existing.NavigateToContext(screenKey, roleCode);
                    if (existing.WindowState == WindowState.Minimized)
                    {
                        existing.WindowState = WindowState.Normal;
                    }
                    existing.Activate();
                    return;
                }
            }

            var helpWin = new HelpWindow(Services.EmbeddedHelpLoader.Load().WithoutWebOnly(), this, screenKey, roleCode);
            if (owner is not null && owner.IsVisible)
            {
                helpWin.Owner = owner;
            }
            helpWin.Show();
        }

        internal void SetThemeMode(ThemeMode requestedMode)
        {
            ThemeManager.ApplyTheme(requestedMode);
            if (_configStore is null)
            {
                return;
            }
            UiPreferences prefs = _configStore.LoadUiPreferences();
            prefs.ThemeMode = ThemeManager.CurrentRequestedMode;
            _configStore.SaveUiPreferences(prefs);
        }

        public bool OpenSettingsModal(Window? owner)
        {
            if (_configStore is null || _updateService is null)
            {
                return false;
            }
            var dlg = new SettingsDialog(
                _configStore, _updateService, manifest => OpenUpdateGate(manifest), _apiClient,
                _smbProbe as LocalSmbProbe, _rememberLogin, _currentSessionId.HasValue,
                launchSoftUpdate: manifest => OpenSoftUpdateDialog(owner, manifest))
            {
                Owner = owner,
            };
            if (dlg.ShowDialog() != true)
            {
                return false;
            }
            _apiClient?.ReloadConfiguredEndpoints();
            _officeBridge?.WorkshopRootChanged();
            if (_currentSession is not null && _rememberLogin != dlg.RememberLogin)
            {
                SetRememberLogin(dlg.RememberLogin);
            }
            if (_eventListener is not null && _currentSessionId.HasValue)
            {
                _ = _eventListener.RestartAsync();
            }
            return true;
        }

        private void InitializeTrayIcon()
        {
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            var menu = new ContextMenu();

            var openItem = new MenuItem { Header = loc.Get(LocalizationKeys.TrayOpen) };
            openItem.Click += (_, _) => RestoreActiveWindow();

            var settingsItem = new MenuItem { Header = loc.Get(LocalizationKeys.TraySettings) };
            settingsItem.Click += (_, _) =>
            {
                RestoreActiveWindow();
                // The Web login page has its own settings; the signed-in Web window uses this dialog.
                if (_activeWindow is not null || (_webShown && _currentSessionId.HasValue))
                {
                    OpenSettingsModal(_activeWindow);
                }
            };

            var exitItem = new MenuItem { Header = loc.Get(LocalizationKeys.TrayExit) };
            exitItem.Click += async (_, _) => await ExitCompletelyAsync();

            menu.Items.Add(openItem);
            menu.Items.Add(settingsItem);
            menu.Items.Add(new Separator());
            menu.Items.Add(exitItem);

            _trayIcon = new TaskbarIcon
            {
                ToolTipText = loc.Get(LocalizationKeys.AppTitle),
                ContextMenu = menu,
                Icon = LoadTrayIcon(),
            };
            _trayIcon.TrayMouseDoubleClick += (_, _) => RestoreActiveWindow();
        }

        private static Icon? LoadTrayIcon()
        {
            try
            {
                StreamResourceInfo? info = GetResourceStream(new Uri("pack://application:,,,/Assets/printwork.ico"));
                if (info is not null)
                {
                    using Stream s = info.Stream;
                    return new Icon(s);
                }
            }
            catch
            {
                // Fallback to executable associated icon when pack resource stream is unavailable.
            }
            return Icon.ExtractAssociatedIcon(Process.GetCurrentProcess().MainModule?.FileName ?? string.Empty);
        }

        private static string GetWakeEventName(SecurityIdentifier sid, string instanceSuffix) => @"Local\PrintWork_Wake_" + sid.Value + instanceSuffix;

        private void StartWakeListener()
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            if (identity.User is not SecurityIdentifier user)
            {
                return;
            }

            var security = new EventWaitHandleSecurity();
            security.AddAccessRule(new EventWaitHandleAccessRule(user, EventWaitHandleRights.FullControl, AccessControlType.Allow));
            _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, GetWakeEventName(user, _instanceSuffix), out _, security);
            _wakeRegistration = ThreadPool.RegisterWaitForSingleObject(
                _wakeEvent, (_, _) => Dispatcher.BeginInvoke(new Action(RestoreActiveWindow)), null, Timeout.Infinite, executeOnlyOnce: false);
        }

        private void StopWakeListener()
        {
            _wakeRegistration?.Unregister(null);
            _wakeRegistration = null;
            _wakeEvent?.Dispose();
            _wakeEvent = null;
        }

        private void WakeOtherInstance()
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            if (identity.User is not SecurityIdentifier user)
            {
                return;
            }

            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    using EventWaitHandle wake = EventWaitHandle.OpenExisting(GetWakeEventName(user, _instanceSuffix), EventWaitHandleRights.Modify);
                    using Process current = Process.GetCurrentProcess();
                    foreach (Process instance in Process.GetProcessesByName(current.ProcessName))
                    {
                        using (instance)
                        {
                            if (instance.Id != current.Id && instance.SessionId == current.SessionId)
                            {
                                _ = AllowSetForegroundWindow(instance.Id);
                            }
                        }
                    }
                    wake.Set();
                    return;
                }
                catch (WaitHandleCannotBeOpenedException)
                {
                    Thread.Sleep(30);
                }
                catch (UnauthorizedAccessException)
                {
                    return;
                }
            }
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AllowSetForegroundWindow(int processId);

        private void UpdateTrayTooltip(ActorInfo? actor)
        {
            if (_trayIcon is null)
            {
                return;
            }
            var loc = DesktopLocalizationProvider.Instance;
            string text = actor is null
                ? loc.Get(LocalizationKeys.AppTitle)
                : loc.Format(LocalizationKeys.TrayActorTooltip, actor.DisplayName, loc.Get(LocalizationKeys.RoleKey(actor.RoleCode)));
            int length = Math.Min(63, text.Length);
            if (length < text.Length && char.IsHighSurrogate(text[length - 1]))
            {
                length--;
            }
            _trayIcon.ToolTipText = text.Substring(0, length);
        }

        private void RestoreActiveWindow()
        {
            if (_isExitingForUpdate)
            {
                return;
            }
            if (_activeWindow is null)
            {
                if (_webShown && _webWindows is not null)
                {
                    ShowWebWindow();
                    return;
                }
                _wakeRequested = true;
                return;
            }
            if (!_activeWindow.IsVisible)
            {
                _activeWindow.Show();
            }
            if (_activeWindow.WindowState == WindowState.Minimized)
            {
                _activeWindow.WindowState = WindowState.Normal;
            }
            _activeWindow.Activate();
        }

        private async void RestoreLoginOnStartup(bool startMinimized)
        {
            if (_apiClient is null || _sessionStore is null || _configStore is null || _updateService is null)
            {
                return;
            }

            RememberedSession? saved = _sessionStore.Load();
            if (saved is null || !_apiClient.RestoreRememberedEndpoint(saved))
            {
                ShowLoginWindow(startMinimized);
                return;
            }

            try
            {
                await _apiClient.RefreshRoutesAsync();
                try
                {
                    UpdateEvaluationResult version = await _updateService.CheckForUpdatesAsync();
                    if (version.Status == UpdateEvaluationStatus.MandatoryUpdateRequired)
                    {
                        OpenUpdateGate(version.Manifest);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    _configStore.LogWarning($"Startup update check failed: {ex.GetType().Name}");
                }

                if (await _apiClient.TryRestoreSessionAsync(saved.Session.Token, saved.DeploymentId,
                    saved.SessionId, saved.CanonicalUsername, saved.ConfirmedCustomOrigin))
                {
                    MeResponse? me = await _apiClient.TryGetMeForStartupRestoreAsync();

                    if (me is null)
                    {
                        if (string.Equals(saved.Session.Actor.RoleCode, "operator", StringComparison.Ordinal) &&
                            _apiClient.TryBindOfflineSession(saved.Session.Token, saved.DeploymentId, saved.SessionId,
                                saved.CanonicalUsername, saved.ConfirmedCustomOrigin))
                        {
                            UseSession(saved, rememberLogin: true, startMinimized);
                            return;
                        }
                        _apiClient.SetBearerToken(null);
                        ShowLoginWindow(startMinimized);
                        return;
                    }

                    if (me.SessionId != saved.SessionId ||
                        !string.Equals(me.Username, saved.CanonicalUsername, StringComparison.Ordinal))
                    {
                        _sessionStore.Clear();
                        _apiClient.SetBearerToken(null);
                        ShowLoginWindow(startMinimized);
                        return;
                    }

                    saved.Session.Actor = new ActorInfo
                    {
                        Username = me.Username,
                        DisplayName = me.DisplayName,
                        RoleCode = me.RoleCode,
                    };
                    saved.Session.ExpiresAt = me.ExpiresAt;
                    UseSession(saved, rememberLogin: true, startMinimized);
                    return;
                }

                if (string.Equals(saved.Session.Actor.RoleCode, "operator", StringComparison.Ordinal) &&
                    _apiClient.TryBindOfflineSession(saved.Session.Token, saved.DeploymentId, saved.SessionId,
                        saved.CanonicalUsername, saved.ConfirmedCustomOrigin))
                {
                    UseSession(saved, rememberLogin: true, startMinimized);
                    return;
                }
            }
            catch (ApiException ex) when ((int)ex.StatusCode == 426)
            {
                OpenUpdateGate(null);
                return;
            }
            catch (ApiException ex) when ((int)ex.StatusCode == 401)
            {
                _sessionStore.Clear();
            }
            catch (Exception ex)
            {
                _configStore.LogWarning($"Startup session restore stopped: {ex.GetType().Name}");
            }

            _apiClient.SetBearerToken(null);
            if (_activeWindow is not UpdateGateWindow)
            {
                ShowLoginWindow(startMinimized);
            }
        }

        private void UseSession(RememberedSession session, bool rememberLogin, bool startMinimized)
        {
            _thumbImageCache?.Clear();
            _thumbScheduler?.ResetScope(session.DeploymentId, session.CanonicalUsername);
            _currentSession = session;
            _currentSessionId = session.SessionId;
            SetRememberLogin(rememberLogin);
            OpenShellForActor(session.Session.Actor, startMinimized);
        }

        private void SetRememberLogin(bool remember)
        {
            if (_sessionStore is null)
            {
                return;
            }

            if (!remember || _currentSession is null)
            {
                _rememberLogin = false;
                _sessionStore.Clear();
                return;
            }

            try
            {
                _sessionStore.Save(_currentSession);
                _rememberLogin = true;
            }
            catch (Exception ex)
            {
                _rememberLogin = false;
                _configStore?.LogWarning($"Could not remember login: {ex.GetType().Name}");
                _sessionStore.Clear();
                var loc = DesktopLocalizationProvider.Instance;
                ShowTrayBalloon(loc.Get(LocalizationKeys.AppTitle), loc.Get(LocalizationKeys.LoginRememberFailed), BalloonIcon.Warning);
            }
        }

        private void ShowLoginWindow(bool startMinimized)
        {
            if (_apiClient is null || _configStore is null || _updateService is null)
            {
                return;
            }
            if (_webWindows is not null)
            {
                HandOverToWeb(main: false, startMinimized);
                return;
            }
            ShowWpfLoginWindow(startMinimized);
        }

        /// <summary>Login, logout or restore: the WPF shell closes, documents of the previous session die, the Web window shows its new page.</summary>
        private void HandOverToWeb(bool main, bool startMinimized)
        {
            if (_activeWindow is UpdateGateWindow)
            {
                // The 426 gate opened meanwhile and keeps the screen.
                return;
            }
            if (_activeWindow is not null)
            {
                _isTransitioningWindow = true;
                try
                {
                    _activeWindow.Close();
                }
                finally
                {
                    _isTransitioningWindow = false;
                }
                _activeWindow = null;
            }
            _webShown = true;
            _webWindows?.SwitchPage(main);
            if (!startMinimized || _wakeRequested)
            {
                ShowWebWindow();
            }
        }

        private void ShowWebWindow()
        {
            _wakeRequested = false;
            _loginClosedUnderUpdate = false;
            if (_webWindows is null || _webWindows.TryOpen(out string? failureKey))
            {
                return;
            }
            FallBackToWpf(failureKey ?? LocalizationKeys.HostChromiumMissing);
        }

        /// <summary>Missing or failed WebView2, no browser or Chromium below 109: say why and keep working in WPF.</summary>
        private void FallBackToWpf(string failureKey)
        {
            if (_webWindows is null)
            {
                return;
            }
            if (_apiClient is null)
            {
                // --qa --mock has no Core for a WPF window.
                _configStore?.LogError("QA window failed: " + failureKey);
                Shutdown(1);
                return;
            }
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            ShowTrayBalloon(loc.Get(LocalizationKeys.AppTitle), loc.Get(failureKey), BalloonIcon.Warning);
            _webWindows.Dispose();
            _webWindows = null;
            _webShown = false;
            if (_currentSession is RememberedSession session)
            {
                OpenShellForActor(session.Session.Actor);
                return;
            }
            ShowWpfLoginWindow(startMinimized: false);
        }

        private void ShowWpfLoginWindow(bool startMinimized)
        {
            if (_apiClient is null || _configStore is null || _updateService is null)
            {
                return;
            }

            var vm = new LoginViewModel(_apiClient, _configStore, _updateService, DesktopLocalizationProvider.Instance, requireTrustedRoutes: true);
            vm.LoginSucceeded += (_, loginResp) =>
            {
                UseSession(new RememberedSession
                {
                    Session = new PersistedSession
                    {
                        Token = loginResp.Token,
                        ExpiresAt = loginResp.ExpiresAt,
                        Actor = loginResp.Actor,
                    },
                    SessionId = loginResp.SessionId,
                    DeploymentId = loginResp.DeploymentId,
                    CanonicalUsername = loginResp.Actor.Username,
                    ConfirmedCustomOrigin = _apiClient.ConfirmedSessionOrigin,
                }, vm.RememberLogin, startMinimized: false);
            };
            vm.MandatoryUpdateTriggered += (_, manifest) => OpenUpdateGate(manifest);

            var win = new LoginWindow(vm, this);
            SwapActiveWindow(win, showWindow: !startMinimized || _wakeRequested);
            _ = vm.InitializeConnectionAsync();
        }

        private async void OpenShellForActor(ActorInfo actor, bool startMinimized = false)
        {
            if (_apiClient is null || _configStore is null || _smbProbe is null || _eventListener is null)
            {
                return;
            }

            UpdateTrayTooltip(actor);
            // The stream of the session before may still be closing: RestartAsync waits for it, Start would be ignored.
            if (UsesWebShell(actor, _webWindows is not null))
            {
                // One owner of an operator's queue file: the bridge from here on, until a WPF shell takes over below.
                _officeBridge?.OpenWorkshop();
                HandOverToWeb(main: true, startMinimized);
                if (_webShown)
                {
                    // Otherwise the 426 gate stays closed to events, or the fallback opened the WPF shell, which starts the stream itself.
                    _ = _eventListener.RestartAsync();
                }
                return;
            }
            _officeBridge?.CloseWorkshop();
            _webShown = false;
            _webWindows?.Close();
            _webHost?.InvalidateAllDocuments();
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            try
            {
                if (string.Equals(actor.RoleCode, "operator", StringComparison.Ordinal))
                {
                    var vm = new WorkshopShellViewModel(_apiClient, _configStore, _smbProbe, loc, deploymentId: _currentSession?.DeploymentId);
                    var win = new WorkshopShellWindow(vm, _apiClient, _configStore, _eventListener, this, LogoutToLogin, _thumbScheduler, _thumbImageCache);
                    SwapActiveWindow(win, showWindow: !startMinimized || _wakeRequested);
                    await vm.InitializeAsync(actor, win.WorkCancellation);
                    if (!win.WorkCancellation.IsCancellationRequested)
                    {
                        _ = _eventListener.RestartAsync();
                    }
                }
                else
                {
                    var vm = new OfficeShellViewModel(_apiClient, _configStore, _smbProbe, loc, alertCatchUp: _alertCatchUp, duplicateBatches: _duplicateBatches);
                    var win = new OfficeShellWindow(vm, _apiClient, _configStore, _eventListener, this, LogoutToLogin, _thumbScheduler, _thumbImageCache);
                    SwapActiveWindow(win, showWindow: !startMinimized || _wakeRequested);
                    await vm.InitializeAsync(actor);
                    _ = _eventListener.RestartAsync();
                }
            }
            catch (Exception ex)
            {
                _configStore.LogError($"Failed to open workspace shell: {ex.Message}");
            }
        }

        private void OpenUpdateGate(ReleaseManifestResponse? preloadedManifest) => OpenUpdateGate(preloadedManifest, failureKey: null);

        private void OpenUpdateGate(ReleaseManifestResponse? preloadedManifest, string? failureKey)
        {
            if (_isExitingForUpdate || _apiClient is null || _updateService is null || _configStore is null)
            {
                return;
            }
            if (_activeWindow is UpdateGateWindow)
            {
                return;
            }

            _officeBridge?.CloseWorkshop();
            if (_softUpdateWindow is not null)
            {
                _softUpdateWindow.Close();
                _softUpdateWindow = null;
            }
            _ = _eventListener?.StopAsync();
            _webWindows?.Close();
            _webShown = false;
            var win = new UpdateGateWindow(_apiClient, _updateService, _configStore, preloadedManifest, ExitForUpdateInstaller, failureKey: failureKey);
            SwapActiveWindow(win, showWindow: true);
        }

        public void OpenSoftUpdateDialog(Window? owner, ReleaseManifestResponse? preloadedManifest)
        {
            if (_isExitingForUpdate || _apiClient is null || _updateService is null || _configStore is null ||
                _activeWindow is UpdateGateWindow)
            {
                return;
            }
            if (preloadedManifest is not null &&
                UpdateService.EvaluateManifest(_apiClient.ClientVersion, preloadedManifest).Status == UpdateEvaluationStatus.MandatoryUpdateRequired)
            {
                OpenUpdateGate(preloadedManifest);
                return;
            }
            if (_softUpdateWindow is not null)
            {
                if (_softUpdateWindow.WindowState == WindowState.Minimized)
                {
                    _softUpdateWindow.WindowState = WindowState.Normal;
                }
                _softUpdateWindow.Activate();
                return;
            }

            Window? effectiveOwner = owner is { IsVisible: true }
                ? owner
                : (_activeWindow is { IsVisible: true } ? _activeWindow : null);
            var win = new UpdateGateWindow(
                _apiClient,
                _updateService,
                _configStore,
                preloadedManifest,
                ExitForUpdateInstaller,
                isMandatory: false,
                onMandatoryUpdateRequired: OpenUpdateGate)
            {
                Owner = effectiveOwner,
                WindowStartupLocation = effectiveOwner is not null
                    ? WindowStartupLocation.CenterOwner
                    : WindowStartupLocation.CenterScreen,
            };
            _softUpdateWindow = win;
            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(_softUpdateWindow, win))
                {
                    _softUpdateWindow = null;
                }
            };
            if (effectiveOwner is not null)
            {
                win.ShowDialog();
            }
            else
            {
                win.Show();
            }
        }

        private Task LogoutToLogin() => LeaveSessionAsync(ClearCurrentLogin, () => ShowLoginWindow(startMinimized: false),
            StopEventsAsync, () => _apiClient?.LogoutAsync() ?? Task.CompletedTask);

        private Task StopEventsAsync() => _eventListener?.StopAsync() ?? Task.CompletedTask;

        /// <summary>
        /// The login window opens at once and nothing here runs after the wait: a slow or failed logout belongs to the session that
        /// ended and must not touch the login form or the next user's session. LogoutAsync clears only its own token.
        /// </summary>
        internal static async Task LeaveSessionAsync(Action clear, Action showLogin, params Func<Task>[] endings)
        {
            clear();
            Task rest = Task.WhenAll(Array.ConvertAll(endings, end => end()));
            showLogin();
            try
            {
                await rest;
            }
            catch (Exception)
            {
                // Best effort: the session ends on this machine either way.
            }
        }

        private async void HandleSessionInvalidated()
        {
            if (!_currentSessionId.HasValue || _activeWindow is LoginWindow or UpdateGateWindow || _apiClient?.BearerToken is not null)
            {
                // Nobody is signed in, or somebody else already is.
                return;
            }
            try
            {
                // A role mapping save on its way decides the text; the bridge already dropped the session's data.
                string? reason = _officeBridge is null ? null : await _officeBridge.SignOutReasonAsync();
                if (!_currentSessionId.HasValue || _apiClient?.BearerToken is not null)
                {
                    return;
                }
                await LeaveSessionAsync(ClearCurrentLogin, () =>
                {
                    ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                    ShowTrayBalloon(loc.Get(LocalizationKeys.TrayUrgentTitle), loc.Get(OfficeBridge.SignOutTextKey(reason)), BalloonIcon.Warning);
                    ShowLoginWindow(startMinimized: false);
                }, StopEventsAsync);
            }
            catch (Exception ex)
            {
                _configStore?.LogError($"HandleSessionInvalidated failed: {ex.Message}");
            }
        }

        private void ClearCurrentLogin()
        {
            _thumbScheduler?.ResetScope(null, null);
            _thumbImageCache?.Clear();
            if (_activeWindow is WorkshopShellWindow workshop)
            {
                workshop.CancelPendingWork();
            }
            SetRememberLogin(false);
            _currentSession = null;
            _currentSessionId = null;
            // The page reloads on this event and must already find no session.
            _officeBridge?.EndSession();
            UpdateTrayTooltip(null);
        }

        private void SwapActiveWindow(Window next, bool showWindow)
        {
            Window? old = _activeWindow;
            _activeWindow = next;
            _wakeRequested = false;
            next.Closing += (_, args) =>
            {
                if (_isTransitioningWindow || _isExitingForUpdate)
                {
                    return;
                }
                if (next is OfficeShellWindow or WorkshopShellWindow or LoginWindow)
                {
                    args.Cancel = true;
                    next.Hide();
                }
                else if (ReferenceEquals(_activeWindow, next))
                {
                    Shutdown(0);
                }
            };

            if (showWindow)
            {
                next.Show();
                next.Activate();
            }

            if (old is not null && !ReferenceEquals(old, next))
            {
                _isTransitioningWindow = true;
                try
                {
                    old.Close();
                }
                finally
                {
                    _isTransitioningWindow = false;
                }
            }
        }

        /// <summary>Phase 1 of the Portable handoff: the Web host, its windows, their WebView2 browser and the SSE listener close before the replacer starts.</summary>
        private async Task CloseForPortableHandoffAsync()
        {
            if (_eventListener is not null)
            {
                await _eventListener.StopAsync();
            }
            if (_webWindows is not null)
            {
                _webBrowserExit = _webWindows.CloseForHandoff();
                _webWindows = null;
            }
            _webHost?.Dispose();
            _webHost = null;
            // Kept in a field: a retry after a timeout waits for the same browser again. StartAsync holds the time limit.
            await _webBrowserExit;
        }

        private void ExitForUpdateInstaller()
        {
            _isExitingForUpdate = true;
            _isTransitioningWindow = true;
            StopWakeListener();
            _ = _eventListener?.StopAsync();
            _activeWindow?.Close();
            Shutdown(0);
        }

        private async Task ExitCompletelyAsync()
        {
            if (_isExitingForUpdate)
            {
                return;
            }
            _isExitingForUpdate = true;
            _isTransitioningWindow = true;
            StopWakeListener();
            _ = _eventListener?.StopAsync();
            if (_apiClient is not null && _currentSessionId.HasValue && !_rememberLogin)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
                ApiClient api = _apiClient;
                Task logout = Task.Run(async () =>
                {
                    try
                    {
                        await api.LogoutAsync(timeout.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _configStore?.LogWarning($"Best-effort tray logout ended: {ex.GetType().Name}");
                    }
                });
                await Task.WhenAny(logout, Task.Delay(800));
            }
            _apiClient?.SetBearerToken(null);
            _currentSession = null;
            _activeWindow?.Close();
            Shutdown(0);
        }
    }
}
