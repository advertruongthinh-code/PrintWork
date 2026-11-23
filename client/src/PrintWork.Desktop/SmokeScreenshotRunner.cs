using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Themes;
using PrintWork.Desktop.Views;

namespace PrintWork.Desktop
{
    internal static class SmokeScreenshotRunner
    {
        public static int Run(App app, string outDir)
        {
            Directory.CreateDirectory(outDir);
            string tempRoot = Path.Combine(Path.GetTempPath(), "pw-ui-smoke-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                var store = new LocalConfigStore(tempRoot);
                using var handler = new SmokeHttpHandler();
                using var api = new ApiClient(store, "1.0.0-rc.1", handler);
                using var events = new SseEventListener(store, api, handler);
                var updateSvc = new UpdateService(api, store);
                var smb = new SmokeSmbProbe();
                ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                var actorMgr = new ActorInfo { Username = "quanly01", DisplayName = "Nguyen Van Quan Ly", RoleCode = "manager" };
                var actorOp = new ActorInfo { Username = "tho01", DisplayName = "Le Van Tho In", RoleCode = "operator" };

                ThemeManager.ApplyTheme(ThemeMode.Light);
                var loginVm = new LoginViewModel(api, store, updateSvc, loc)
                {
                    Username = "dieuphoi01",
                    IsConnectionExpanded = true,
                };
                CaptureWindow(new LoginWindow(loginVm, app), Path.Combine(outDir, "login-light.png"));

                ThemeManager.ApplyTheme(ThemeMode.Dark);
                CaptureWindow(new LoginWindow(loginVm, app), Path.Combine(outDir, "login-dark.png"));

                ThemeManager.ApplyTheme(ThemeMode.Light);
                CaptureWindow(new SettingsDialog(store, updateSvc, _ => { }), Path.Combine(outDir, "settings-light.png"));

                var officeVm = new OfficeShellViewModel(api, store, smb, loc);
                WaitWithPump(officeVm.InitializeAsync(actorMgr));
                if (officeVm.Orders.Count > 0)
                {
                    WaitWithPump(officeVm.SelectOrderAsync(officeVm.Orders[0]));
                }

                var officeWin = new OfficeShellWindow(officeVm, api, store, events, app, () => Task.CompletedTask);
                ShowOffscreen(officeWin);
                PumpUi();
                SaveWindowPng(officeWin, Path.Combine(outDir, "office-orders-light.png"));

                TabControl? tabs = FindVisualChild<TabControl>(officeWin);
                if (tabs is not null)
                {
                    tabs.SelectedIndex = 1;
                    PumpUi();
                    SaveWindowPng(officeWin, Path.Combine(outDir, "office-reports-light.png"));

                    tabs.SelectedIndex = 2;
                    PumpUi();
                    SaveWindowPng(officeWin, Path.Combine(outDir, "office-admin-light.png"));

                    tabs.SelectedIndex = 0;
                }

                ThemeManager.ApplyTheme(ThemeMode.Dark);
                PumpUi();
                SaveWindowPng(officeWin, Path.Combine(outDir, "office-orders-dark.png"));
                officeWin.Close();

                ThemeManager.ApplyTheme(ThemeMode.Light);
                var wsVm = new WorkshopShellViewModel(api, store, smb, loc);
                WaitWithPump(wsVm.InitializeAsync(actorOp));
                if (wsVm.Orders.Count > 0)
                {
                    WaitWithPump(wsVm.SelectOrderAndMarkSeenAsync(wsVm.Orders[0]));
                }

                var wsWin = new WorkshopShellWindow(wsVm, api, store, events, app, () => Task.CompletedTask);
                ShowOffscreen(wsWin);
                PumpUi();
                SaveWindowPng(wsWin, Path.Combine(outDir, "workshop-light.png"));

                ThemeManager.ApplyTheme(ThemeMode.Dark);
                PumpUi();
                SaveWindowPng(wsWin, Path.Combine(outDir, "workshop-dark.png"));
                wsWin.Close();
                return 0;
            }
            catch (Exception ex)
            {
                File.WriteAllText(Path.Combine(outDir, "smoke-error.txt"), ex.ToString(), Encoding.UTF8);
                return 1;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempRoot))
                    {
                        Directory.Delete(tempRoot, recursive: true);
                    }
                }
                catch
                {
                    // Ignore temp cleanup failures.
                }
            }
        }

        private static void CaptureWindow(Window win, string pngPath)
        {
            ShowOffscreen(win);
            PumpUi();
            SaveWindowPng(win, pngPath);
            win.Close();
        }

        private static void ShowOffscreen(Window win)
        {
            win.WindowStartupLocation = WindowStartupLocation.Manual;
            win.Left = -32000;
            win.Top = -32000;
            win.ShowInTaskbar = false;
            win.ShowActivated = false;
            win.Show();
        }

        private static void WaitWithPump(Task task)
        {
            if (task.IsCompleted)
            {
                task.GetAwaiter().GetResult();
                return;
            }
            Dispatcher uiDispatcher = Dispatcher.CurrentDispatcher;
            var frame = new DispatcherFrame();
            task.ContinueWith(
                _ => uiDispatcher.BeginInvoke(new Action(() => frame.Continue = false)),
                TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            task.GetAwaiter().GetResult();
        }

        private static void PumpUi()
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(
                DispatcherPriority.ContextIdle,
                new DispatcherOperationCallback(_ =>
                {
                    frame.Continue = false;
                    return null;
                }),
                null);
            Dispatcher.PushFrame(frame);
        }

        private static void SaveWindowPng(Window win, string pngPath)
        {
            win.UpdateLayout();
            var root = win.Content as FrameworkElement;
            Thickness margin = root?.Margin ?? new Thickness(0);
            double width = root is not null && root.ActualWidth > 0 ? root.ActualWidth : win.ActualWidth;
            double height = root is not null && root.ActualHeight > 0 ? root.ActualHeight : win.ActualHeight;
            int pxW = Math.Max(1, (int)Math.Ceiling(width + margin.Left + margin.Right));
            int pxH = Math.Max(1, (int)Math.Ceiling(height + margin.Top + margin.Bottom));

            var dv = new DrawingVisual();
            using (DrawingContext dc = dv.RenderOpen())
            {
                Brush bg = win.Background ?? (win.TryFindResource("PaperBgBrush") as Brush) ?? Brushes.White;
                dc.DrawRectangle(bg, null, new Rect(0, 0, pxW, pxH));
                if (root != null)
                {
                    var brush = new VisualBrush(root)
                    {
                        Stretch = Stretch.None,
                        AlignmentX = AlignmentX.Left,
                        AlignmentY = AlignmentY.Top,
                    };
                    dc.DrawRectangle(brush, null, new Rect(margin.Left, margin.Top, width, height));
                }
            }
            var rtb = new RenderTargetBitmap(pxW, pxH, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = new FileStream(pngPath, FileMode.Create, FileAccess.Write, FileShare.None);
            encoder.Save(fs);
        }

        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                if (child is T typed)
                {
                    return typed;
                }
                T? nested = FindVisualChild<T>(child);
                if (nested is not null)
                {
                    return nested;
                }
            }
            return null;
        }

        private sealed class SmokeHttpHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string path = request.RequestUri?.AbsolutePath ?? "/";
                string json = path switch
                {
                    "/api/version" => "{\"latest_version\":\"1.0.0\",\"min_supported_version\":\"1.0.0-rc.1\",\"filename\":\"PrintWork-Setup-1.0.0-x64.exe\",\"download_url\":\"/api/updates/PrintWork-Setup-1.0.0-x64.exe\",\"sha256\":\"" + new string('a', 64) + "\",\"signature\":\"SIG\",\"release_notes\":\"Demo\"}",
                    "/api/dropzone/files" => "{\"items\":[{\"rel_path\":\"Taimes/banner_tet_2026.tif\",\"size_bytes\":52428800,\"modified_at\":1795300000000,\"state\":\"ready\",\"attached_order_code\":null},{\"rel_path\":\"Wit/standee_khai_truong.tif\",\"size_bytes\":18874368,\"modified_at\":1795290000000,\"state\":\"stale_gt_7d\",\"attached_order_code\":null},{\"rel_path\":\"ThietKe01/deleted_by_designer.tif\",\"size_bytes\":0,\"modified_at\":0,\"state\":\"missing\",\"attached_order_code\":null}]}",
                    "/api/catalogs/printers" => "{\"items\":[{\"id\":1,\"code\":\"TAIMES\",\"name\":\"Taimes C8 3.2m\",\"max_width_mm\":3200,\"active\":true,\"sort_order\":1},{\"id\":2,\"code\":\"WIT\",\"name\":\"WitColor 1.6m\",\"max_width_mm\":1600,\"active\":true,\"sort_order\":2}]}",
                    "/api/catalogs/materials" => "{\"items\":[{\"id\":10,\"name\":\"Hiflex 3.2m\",\"active\":true,\"sort_order\":1},{\"id\":11,\"name\":\"Decal PP\",\"active\":true,\"sort_order\":2}]}",
                    "/api/catalogs/post-processes" => "{\"items\":[{\"id\":20,\"name\":\"Can mang\",\"active\":true,\"sort_order\":1},{\"id\":21,\"name\":\"Dong khoen\",\"active\":true,\"sort_order\":2}]}",
                    "/api/orders" => "{\"items\":[{\"id\":101,\"code\":\"PW-2026-000101\",\"customer_name\":\"Cong ty Truong Thinh\",\"assignee_username\":\"dieuphoi01\",\"assignee_display_name\":\"Dieu phoi 01\",\"performer_username\":\"tho01\",\"performer_display_name\":\"Tho In 01\",\"received_date\":\"2026-11-23\",\"printer_id\":1,\"printer_code\":\"TAIMES\",\"printer_name\":\"Taimes C8 3.2m\",\"material_id\":10,\"material_name\":\"Hiflex 3.2m\",\"width_mm\":3000,\"height_mm\":2000,\"quantity\":4,\"area_mm2\":24000000,\"dim_unit\":\"m\",\"area_unit\":\"m2\",\"path_source_type\":\"dropzone\",\"file_rel_path\":\"2026-11-23/PW-2026-000101_v1_banner.tif\",\"file_version\":1,\"published_at\":1795300000000,\"file_published_at\":1795300000000,\"status\":\"pending\",\"seen_at\":null,\"revision\":2,\"created_at\":1795300000000,\"updated_at\":1795300000000,\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}},{\"id\":102,\"code\":\"PW-2026-000102\",\"customer_name\":\"Cua hang Hoa Mai\",\"assignee_username\":\"dieuphoi01\",\"assignee_display_name\":\"Dieu phoi 01\",\"performer_username\":\"tho01\",\"performer_display_name\":\"Tho In 01\",\"received_date\":\"2026-11-23\",\"printer_id\":2,\"printer_code\":\"WIT\",\"printer_name\":\"WitColor 1.6m\",\"material_id\":11,\"material_name\":\"Decal PP\",\"width_mm\":800,\"height_mm\":1800,\"quantity\":10,\"area_mm2\":14400000,\"dim_unit\":\"cm\",\"area_unit\":\"m2\",\"path_source_type\":\"dropzone\",\"file_rel_path\":\"2026-11-23/PW-2026-000102_v1_standee.tif\",\"file_version\":1,\"published_at\":1795300100000,\"file_published_at\":1795300100000,\"status\":\"done\",\"seen_at\":1795300200000,\"revision\":3,\"created_at\":1795300100000,\"updated_at\":1795300200000,\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"syncing\"}}],\"next_cursor\":null}",
                    "/api/orders/101" => "{\"order\":{\"id\":101,\"code\":\"PW-2026-000101\",\"customer_name\":\"Cong ty Truong Thinh\",\"assignee_username\":\"dieuphoi01\",\"assignee_display_name\":\"Dieu phoi 01\",\"performer_username\":\"tho01\",\"performer_display_name\":\"Tho In 01\",\"received_date\":\"2026-11-23\",\"printer_id\":1,\"printer_code\":\"TAIMES\",\"printer_name\":\"Taimes C8 3.2m\",\"material_id\":10,\"material_name\":\"Hiflex 3.2m\",\"width_mm\":3000,\"height_mm\":2000,\"quantity\":4,\"area_mm2\":24000000,\"dim_unit\":\"m\",\"area_unit\":\"m2\",\"path_source_type\":\"dropzone\",\"file_rel_path\":\"2026-11-23/PW-2026-000101_v1_banner.tif\",\"file_version\":1,\"published_at\":1795300000000,\"file_published_at\":1795300000000,\"status\":\"pending\",\"seen_at\":null,\"revision\":2,\"created_at\":1795300000000,\"updated_at\":1795300000000},\"post_process_ids\":[20],\"file_versions\":[{\"version_no\":1,\"file_name\":\"banner_tet.tif\",\"file_rel_path\":\"2026-11-23/PW-2026-000101_v1_banner.tif\",\"published_at\":1795300000000,\"published_by_display_name\":\"Dieu phoi 01\"}],\"events\":[{\"event_type\":\"published\",\"actor_display_name\":\"Dieu phoi 01\",\"created_at\":1795300000000}],\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}}",
                    "/api/orders/101/seen" => "{\"order_id\":101,\"file_version\":1,\"seen_at\":1795300500000,\"revision\":2,\"ignored_stale\":false,\"newly_marked\":true}",
                    "/api/reports/monthly" => "{\"year_month\":\"2026-11\",\"live_total_orders\":12,\"live_total_area_mm2\":148500000,\"reports\":[{\"id\":1,\"revision_no\":1,\"created_by_display_name\":\"Quan ly 01\",\"total_orders\":10,\"total_area_mm2\":120000000,\"created_at\":1795250000000,\"has_post_finalize_changes\":true}],\"live_items\":[{\"order_code\":\"PW-2026-000102\",\"customer_name\":\"Cua hang Hoa Mai\",\"performer_display_name\":\"Tho In 01\",\"printer_name\":\"WitColor 1.6m\",\"material_name\":\"Decal PP\",\"width_mm\":800,\"height_mm\":1800,\"quantity\":10,\"area_mm2\":14400000,\"done_at\":1795300200000}]}",
                    "/api/admin/settings" => "{\"file_retention_days\":14}",
                    "/api/admin/sessions" => "{\"items\":[{\"id\":1,\"username\":\"quanly01\",\"display_name\":\"Quan ly 01\",\"role_code\":\"manager\",\"device_id\":\"PC-QUANLY-01\",\"created_at\":1795300000000,\"expires_at\":1795343200000,\"revoked_at\":null,\"revoked_by\":null},{\"id\":2,\"username\":\"tho01\",\"display_name\":\"Tho In 01\",\"role_code\":\"operator\",\"device_id\":\"PC-XUONG-01\",\"created_at\":1795300000000,\"expires_at\":1795328800000,\"revoked_at\":null,\"revoked_by\":null}]}",
                    _ when path.StartsWith("/api/catalogs/printers/", StringComparison.Ordinal) => "{\"material_ids\":[10,11]}",
                    _ => "{}",
                };

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                });
            }
        }

        private sealed class SmokeSmbProbe : ILocalSmbProbe
        {
            public Task<LocalSmbCheckResult> CheckFileExistsAsync(string? relPath, TimeSpan? timeout = null, CancellationToken ct = default)
                => Task.FromResult(LocalSmbCheckResult.Exists);
            public bool OpenInExplorer(string? relPath) => true;
            public Task<bool> OpenInExplorerAsync(string? relPath, CancellationToken ct = default) => Task.FromResult(true);
            public string? BuildUncPath(string? relPath) => @"\\192.168.1.10\SanXuat\" + (relPath ?? string.Empty);
        }
    }
}
