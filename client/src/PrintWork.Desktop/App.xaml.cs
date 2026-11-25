using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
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
        private const string SingleInstanceMutexName = @"Local\PrintWorkDesktopSingleInstance";

        private Mutex? _singleInstanceMutex;
        private TaskbarIcon? _trayIcon;
        private Window? _activeWindow;
        private string? _currentUsername;
        private bool _isExitingForUpdate;
        private bool _isTransitioningWindow;

        private LocalConfigStore? _configStore;
        private ApiClient? _apiClient;
        private UpdateService? _updateService;
        private SseEventListener? _eventListener;
        private ILocalSmbProbe? _smbProbe;

        protected override void OnStartup(StartupEventArgs e)
        {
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
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
                Shutdown(0);
                return;
            }

            _configStore = new LocalConfigStore();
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
            _apiClient = new ApiClient(_configStore, currentVersion);
            _updateService = new UpdateService(_apiClient, _configStore);
            _smbProbe = new LocalSmbProbe(_configStore);
            _eventListener = new SseEventListener(_configStore, _apiClient);

            _apiClient.UpgradeRequired += (_, _) => Dispatcher.BeginInvoke(new Action(() => OpenUpdateGate(null)));
            _eventListener.UpgradeRequired += (_, _) => Dispatcher.BeginInvoke(new Action(() => OpenUpdateGate(null)));
            _apiClient.SessionInvalidated += (_, _) => Dispatcher.BeginInvoke(new Action(HandleSessionInvalidated));
            _eventListener.EventReceived += (_, ev) =>
            {
                if (string.Equals(ev.Type, "session_revoked", StringComparison.Ordinal))
                {
                    Dispatcher.BeginInvoke(new Action(HandleSessionInvalidated));
                }
            };

            InitializeTrayIcon();

            bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
            TryRestoreOperatorSessionOnStartup(startMinimized);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try
            {
                _eventListener?.Dispose();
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

        public void OpenSettingsModal(Window owner)
        {
            if (_configStore is null || _updateService is null)
            {
                return;
            }
            var dlg = new SettingsDialog(_configStore, _updateService, manifest => OpenUpdateGate(manifest))
            {
                Owner = owner,
            };
            dlg.ShowDialog();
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
            exitItem.Click += (_, _) => ExitCompletely();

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

        private void RestoreActiveWindow()
        {
            if (_activeWindow is null)
            {
                ShowLoginWindow(startMinimized: false);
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

        private async void TryRestoreOperatorSessionOnStartup(bool startMinimized)
        {
            if (_apiClient is null || _configStore is null || _updateService is null)
            {
                return;
            }

            PersistedSession? saved = _configStore.LoadLastOperatorSession();
            ClientConfig cfg = _configStore.LoadConfig();
            if (saved is null ||
                !string.Equals(saved.Actor.RoleCode, "operator", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(saved.Token) ||
                !string.Equals(saved.ServerBaseUrl, cfg.ServerBaseUrl, StringComparison.OrdinalIgnoreCase))
            {
                ShowLoginWindow(startMinimized);
                return;
            }

            try
            {
                UpdateEvaluationResult versionCheck = await _updateService.CheckForUpdatesAsync();
                if (versionCheck.Status == UpdateEvaluationStatus.MandatoryUpdateRequired)
                {
                    OpenUpdateGate(versionCheck.Manifest);
                    return;
                }
            }
            catch (Exception ex) when (ApiClient.IsTransientNetworkOrGatewayError(ex))
            {
                _configStore.LogWarning($"Startup version check transient error: {ex.Message}");
            }
            catch (Exception ex)
            {
                _configStore.LogError($"Startup version check blocked session restore: {ex}");
                ShowLoginWindow(startMinimized);
                return;
            }

            _apiClient.SetBearerToken(saved.Token);
            try
            {
                MeResponse me = await _apiClient.GetMeAsync();
                var actor = new ActorInfo
                {
                    Username = me.Username,
                    DisplayName = me.DisplayName,
                    RoleCode = me.RoleCode,
                };
                if (string.Equals(actor.RoleCode, "operator", StringComparison.Ordinal))
                {
                    _configStore.SavePersistedSession(new PersistedSession
                    {
                        Token = saved.Token,
                        ExpiresAt = me.ExpiresAt,
                        ServerBaseUrl = cfg.ServerBaseUrl,
                        Actor = actor,
                    });
                }
                else
                {
                    _configStore.ClearPersistedSession(saved.Actor.Username);
                }
                OpenShellForActor(actor, startMinimized);
            }
            catch (ApiException ex) when ((int)ex.StatusCode == 426)
            {
                OpenUpdateGate(null);
            }
            catch (ApiException ex) when ((int)ex.StatusCode == 401)
            {
                _configStore.ClearPersistedSession(saved.Actor.Username);
                _apiClient.SetBearerToken(null);
                ShowLoginWindow(startMinimized);
            }
            catch (Exception ex) when (ApiClient.IsTransientNetworkOrGatewayError(ex))
            {
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (nowMs < saved.ExpiresAt)
                {
                    _configStore.LogWarning($"Restoring operator '{saved.Actor.Username}' in offline mode: {ex.Message}");
                    OpenShellForActor(saved.Actor, startMinimized);
                }
                else
                {
                    _configStore.ClearPersistedSession(saved.Actor.Username);
                    _apiClient.SetBearerToken(null);
                    ShowLoginWindow(startMinimized);
                }
            }
            catch (Exception ex)
            {
                _configStore.LogError($"Startup session restore blocked: {ex}");
                _apiClient.SetBearerToken(null);
                ShowLoginWindow(startMinimized);
            }
        }

        private void ShowLoginWindow(bool startMinimized)
        {
            if (_apiClient is null || _configStore is null || _updateService is null)
            {
                return;
            }

            var vm = new LoginViewModel(_apiClient, _configStore, _updateService, DesktopLocalizationProvider.Instance);
            vm.LoginSucceeded += (_, loginResp) =>
            {
                if (string.Equals(loginResp.Actor.RoleCode, "operator", StringComparison.Ordinal))
                {
                    ClientConfig currentCfg = _configStore.LoadConfig();
                    _configStore.SavePersistedSession(new PersistedSession
                    {
                        Token = loginResp.Token,
                        ExpiresAt = loginResp.ExpiresAt,
                        ServerBaseUrl = currentCfg.ServerBaseUrl,
                        Actor = loginResp.Actor,
                    });
                }
                OpenShellForActor(loginResp.Actor, startMinimized: false);
            };
            vm.MandatoryUpdateTriggered += (_, manifest) => OpenUpdateGate(manifest);

            var win = new LoginWindow(vm, this);
            SwapActiveWindow(win, showWindow: !startMinimized);
            _ = vm.CheckVersionOnStartupAsync();
        }

        private async void OpenShellForActor(ActorInfo actor, bool startMinimized = false)
        {
            if (_apiClient is null || _configStore is null || _smbProbe is null || _eventListener is null)
            {
                return;
            }

            _currentUsername = actor.Username;
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            try
            {
                if (string.Equals(actor.RoleCode, "operator", StringComparison.Ordinal))
                {
                    var vm = new WorkshopShellViewModel(_apiClient, _configStore, _smbProbe, loc);
                    var win = new WorkshopShellWindow(vm, _apiClient, _configStore, _eventListener, this, LogoutToLogin);
                    SwapActiveWindow(win, showWindow: !startMinimized);
                    await vm.InitializeAsync(actor);
                    _eventListener.Start();
                }
                else
                {
                    var vm = new OfficeShellViewModel(_apiClient, _configStore, _smbProbe, loc);
                    var win = new OfficeShellWindow(vm, _apiClient, _configStore, _eventListener, this, LogoutToLogin);
                    SwapActiveWindow(win, showWindow: !startMinimized);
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

            _ = _eventListener?.StopAsync();
            var win = new UpdateGateWindow(_apiClient, _updateService, preloadedManifest, ExitForUpdateInstaller);
            SwapActiveWindow(win, showWindow: true);
        }

        private async Task LogoutToLogin()
        {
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
            _configStore?.ClearPersistedSession(_currentUsername);
            _currentUsername = null;
            ShowLoginWindow(startMinimized: false);
        }

        private async void HandleSessionInvalidated()
        {
            if (_activeWindow is LoginWindow or UpdateGateWindow)
            {
                return;
            }
            try
            {
                if (_eventListener is not null)
                {
                    await _eventListener.StopAsync();
                }
                _apiClient?.SetBearerToken(null);
                _configStore?.ClearPersistedSession(_currentUsername);
                _currentUsername = null;
                ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                ShowTrayBalloon(loc.Get(LocalizationKeys.TrayUrgentTitle), loc.Get(LocalizationKeys.TraySessionRevoked), BalloonIcon.Warning);
                ShowLoginWindow(startMinimized: false);
            }
            catch (Exception ex)
            {
                _configStore?.LogError($"HandleSessionInvalidated failed: {ex.Message}");
            }
        }

        private void SwapActiveWindow(Window next, bool showWindow)
        {
            Window? old = _activeWindow;
            _activeWindow = next;
            next.Closing += (_, args) =>
            {
                if (_isTransitioningWindow || _isExitingForUpdate)
                {
                    return;
                }
                if (next is OfficeShellWindow or WorkshopShellWindow)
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
            _ = _eventListener?.StopAsync();
            _activeWindow?.Close();
            Shutdown(0);
        }

        private void ExitCompletely()
        {
            _isExitingForUpdate = true;
            _isTransitioningWindow = true;
            _ = _eventListener?.StopAsync();
            _activeWindow?.Close();
            Shutdown(0);
        }
    }
}
