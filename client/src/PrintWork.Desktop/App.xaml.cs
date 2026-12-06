using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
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
using PrintWork.Desktop.Themes;
using PrintWork.Desktop.Views;

namespace PrintWork.Desktop
{
    public partial class App : Application
    {
        private static readonly string InstanceSuffix =
            LocalConfigStore.InstanceSuffix(Environment.GetEnvironmentVariable(LocalConfigStore.DataDirEnvironmentVariable));

        private static readonly string SingleInstanceMutexName = @"Local\PrintWorkDesktopSingleInstance" + InstanceSuffix;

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

            int smokeIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--ui-smoke", StringComparison.OrdinalIgnoreCase));
            if (smokeIdx >= 0)
            {
                string outDir = (smokeIdx + 1 < e.Args.Length && !string.IsNullOrWhiteSpace(e.Args[smokeIdx + 1]))
                    ? e.Args[smokeIdx + 1]
                    : Path.Combine(AppContext.BaseDirectory, "ui-smoke-out");
                int code = SmokeScreenshotRunner.Run(this, outDir);
                Shutdown(code);
                Environment.Exit(code);
                return;
            }

            _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
            if (!createdNew)
            {
                WakeOtherInstance();
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
                Shutdown(0);
                return;
            }

            _configStore = new LocalConfigStore();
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
            _smbProbe = new LocalSmbProbe(_configStore, () => _apiClient?.Routes.State.ActiveDataEndpoint);
            _eventListener = new SseEventListener(_configStore, _apiClient);
            _thumbByteCache = new ThumbnailByteCacheService(_configStore);
            _thumbScheduler = new ThumbnailFetchScheduler(new ApiClientThumbnailTransport(_apiClient), _thumbByteCache);
            _thumbImageCache = new PrintWork.Desktop.Services.WpfThumbnailImageCache();

            _apiClient.UpgradeRequired += (_, _) => Dispatcher.BeginInvoke(new Action(() => OpenUpdateGate(null)));
            _eventListener.UpgradeRequired += (_, _) => Dispatcher.BeginInvoke(new Action(() => OpenUpdateGate(null)));
            _apiClient.SessionInvalidated += (_, _) => Dispatcher.BeginInvoke(new Action(HandleSessionInvalidated));
            InitializeTrayIcon();

            bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
            RestoreLoginOnStartup(startMinimized);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                StopWakeListener();
                _apiClient?.SetBearerToken(null);
                _eventListener?.Dispose();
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

            var helpWin = new HelpWindow(Services.EmbeddedHelpLoader.Load(), this, screenKey, roleCode);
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

        public bool OpenSettingsModal(Window owner)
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
                if (_activeWindow is not null)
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

        private static string GetWakeEventName(SecurityIdentifier sid) => @"Local\PrintWork_Wake_" + sid.Value + InstanceSuffix;

        private void StartWakeListener()
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            if (identity.User is not SecurityIdentifier user)
            {
                return;
            }

            var security = new EventWaitHandleSecurity();
            security.AddAccessRule(new EventWaitHandleAccessRule(user, EventWaitHandleRights.FullControl, AccessControlType.Allow));
            _wakeEvent = new EventWaitHandle(false, EventResetMode.AutoReset, GetWakeEventName(user), out _, security);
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

        private static void WakeOtherInstance()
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
                    using EventWaitHandle wake = EventWaitHandle.OpenExisting(GetWakeEventName(user), EventWaitHandleRights.Modify);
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
                        _eventListener.Start();
                    }
                }
                else
                {
                    var vm = new OfficeShellViewModel(_apiClient, _configStore, _smbProbe, loc);
                    var win = new OfficeShellWindow(vm, _apiClient, _configStore, _eventListener, this, LogoutToLogin, _thumbScheduler, _thumbImageCache);
                    SwapActiveWindow(win, showWindow: !startMinimized || _wakeRequested);
                    await vm.InitializeAsync(actor);
                    _eventListener.Start();
                }
            }
            catch (Exception ex)
            {
                _configStore.LogError($"Failed to open workspace shell: {ex.Message}");
            }
        }

        private void OpenUpdateGate(ReleaseManifestResponse? preloadedManifest)
        {
            if (_isExitingForUpdate || _apiClient is null || _updateService is null)
            {
                return;
            }
            if (_activeWindow is UpdateGateWindow)
            {
                return;
            }

            if (_softUpdateWindow is not null)
            {
                _softUpdateWindow.Close();
                _softUpdateWindow = null;
            }
            _ = _eventListener?.StopAsync();
            var win = new UpdateGateWindow(_apiClient, _updateService, preloadedManifest, ExitForUpdateInstaller);
            SwapActiveWindow(win, showWindow: true);
        }

        public void OpenSoftUpdateDialog(Window? owner, ReleaseManifestResponse? preloadedManifest)
        {
            if (_isExitingForUpdate || _apiClient is null || _updateService is null ||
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

        private async Task LogoutToLogin()
        {
            ClearCurrentLogin();
            if (_eventListener is not null)
            {
                await _eventListener.StopAsync();
            }
            if (_apiClient is not null)
            {
                try
                {
                    await _apiClient.LogoutAsync();
                }
                catch
                {
                    _apiClient.SetBearerToken(null);
                }
            }
            ShowLoginWindow(startMinimized: false);
        }

        private async void HandleSessionInvalidated()
        {
            if (!_currentSessionId.HasValue || _activeWindow is LoginWindow or UpdateGateWindow)
            {
                return;
            }
            try
            {
                ClearCurrentLogin();
                if (_eventListener is not null)
                {
                    await _eventListener.StopAsync();
                }
                _apiClient?.SetBearerToken(null);
                ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                ShowTrayBalloon(loc.Get(LocalizationKeys.TrayUrgentTitle), loc.Get(LocalizationKeys.TraySessionRevoked), BalloonIcon.Warning);
                ShowLoginWindow(startMinimized: false);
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
