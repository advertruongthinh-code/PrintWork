using System;
using System.IO;
using System.Linq;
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
using PrintWork.Desktop.Controls;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Services;
using PrintWork.Desktop.Themes;
using PrintWork.Desktop.Views;
using PrintWork.Desktop.Views.Tabs;

namespace PrintWork.Desktop
{
    internal static class SmokeScreenshotRunner
    {
        private const string FixtureDeploymentId = "12345678-1234-4234-8234-123456789abc";

        public static int Run(App app, string outDir)
        {
            Directory.CreateDirectory(outDir);
            string tempRoot = Path.Combine(Path.GetTempPath(), "pw-ui-smoke-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                var store = new LocalConfigStore(tempRoot);
                using var handler = new SmokeHttpHandler();
                using var api = new ApiClient(store, "0.8.0", handler);
                using var events = new SseEventListener(store, api, handler);
                var thumbByteCache = new ThumbnailByteCacheService(store);
                using var thumbScheduler = new ThumbnailFetchScheduler(new ApiClientThumbnailTransport(api), thumbByteCache);
                var thumbImageCache = new WpfThumbnailImageCache();
                var updateSvc = new UpdateService(api, store);
                var smb = new SmokeSmbProbe();
                ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                var actorMgr = new ActorInfo { Username = "quanly01", DisplayName = "Nguy\u1EC5n V\u0103n Qu\u1EA3n L\u00FD", RoleCode = "manager" };
                var actorOp = new ActorInfo { Username = "tho01", DisplayName = "L\u00EA V\u0103n Th\u1EE3 In", RoleCode = "operator" };

                ThemeManager.ApplyTheme(ThemeMode.Light);
                var routes = TrustedEndpointCatalog.Parse(
                    "{\"catalog_version\":1,\"endpoints\":[{\"id\":\"office\",\"label\":\"LAN V\u0103n ph\u00F2ng\"," +
                    "\"origin\":\"https://nas.local:8443\",\"expected_dns_name\":\"nas.local\"," +
                    "\"expected_deployment_id\":\"" + FixtureDeploymentId + "\",\"pins\":[]}]}");
                using var loginApi = new ApiClient(store, "0.8.0", handler, routes);
                var loginVm = new LoginViewModel(loginApi, store, new UpdateService(loginApi, store), loc, requireTrustedRoutes: true)
                {
                    Username = "dieuphoi01",
                };
                WaitWithPump(loginVm.DiscoverRoutesAsync());
                CaptureWindow(new LoginWindow(loginVm, app), Path.Combine(outDir, "login-light.png"));

                ThemeManager.ApplyTheme(ThemeMode.Dark);
                CaptureWindow(new LoginWindow(loginVm, app), Path.Combine(outDir, "login-dark.png"));

                foreach (ThemeMode mode in new[] { ThemeMode.Light, ThemeMode.Dark })
                {
                    UiPreferences settingsPreferences = store.LoadUiPreferences();
                    settingsPreferences.ThemeMode = mode;
                    store.SaveUiPreferences(settingsPreferences);
                    ThemeManager.ApplyTheme(mode);
                    string suffix = mode == ThemeMode.Light ? "light" : "dark";
                    CaptureWindow(new SettingsDialog(store, updateSvc, _ => { }, loginApi), Path.Combine(outDir, $"settings-{suffix}.png"));
                    var expandedSettings = new SettingsDialog(store, updateSvc, _ => { }, loginApi);
                    ((Expander)expandedSettings.FindName("EndpointSettingsExpander")).IsExpanded = true;
                    CaptureWindow(expandedSettings, Path.Combine(outDir, $"settings-endpoints-{suffix}.png"));
                }

                HelpContentService helpSvc = EmbeddedHelpLoader.Load().WithoutWebOnly();
                if (helpSvc.Chapters.Count != 5)
                {
                    throw new InvalidOperationException($"Expected 5 embedded help chapters, found {helpSvc.Chapters.Count}.");
                }
                ThemeManager.ApplyTheme(ThemeMode.Light);
                CaptureWindow(new HelpWindow(helpSvc, app, "office-orders", "coordinator"), Path.Combine(outDir, "help-light.png"));
                ThemeManager.ApplyTheme(ThemeMode.Dark);
                CaptureWindow(new HelpWindow(helpSvc, app, "office-orders", "coordinator"), Path.Combine(outDir, "help-dark.png"));

                ThemeManager.ApplyTheme(ThemeMode.Light);
                var officeVm = new OfficeShellViewModel(api, store, smb, loc);
                WaitWithPump(officeVm.InitializeAsync(actorMgr));
                if (officeVm.Orders.Count > 0)
                {
                    WaitWithPump(officeVm.SelectOrderAsync(officeVm.Orders[0]));
                }

                var officeWin = new OfficeShellWindow(officeVm, api, store, events, app, () => Task.CompletedTask, thumbScheduler, thumbImageCache)
                {
                    Width = 1280,
                    Height = 984,
                };
                ShowOffscreen(officeWin);
                PumpUi();
                WaitMsWithPump(200);
                SaveWindowPng(officeWin, Path.Combine(outDir, "office-orders-light.png"));

                officeVm.IsDropzoneOpen = true;
                officeVm.DropzoneViewMode = DropzoneViewMode.Content;
                PumpUi();
                WaitMsWithPump(200);
                SaveWindowPng(officeWin, Path.Combine(outDir, "dropzone-content-light.png"));

                ThemeManager.ApplyTheme(ThemeMode.Dark);
                PumpUi();
                SaveWindowPng(officeWin, Path.Combine(outDir, "dropzone-content-dark.png"));

                ThemeManager.ApplyTheme(ThemeMode.Light);
                officeVm.DropzoneViewMode = DropzoneViewMode.Details;
                officeVm.IsDropzoneOpen = false;
                PumpUi();

                TabControl tabs = FindVisualChildByName<TabControl>(officeWin, "OfficeMainTabs")
                    ?? throw new InvalidOperationException("OfficeMainTabs control not found in OfficeShellWindow.");
                tabs.SelectedIndex = 1;
                PumpUi();
                SaveWindowPng(officeWin, Path.Combine(outDir, "office-calendar-light.png"));

                ThemeManager.ApplyTheme(ThemeMode.Dark);
                PumpUi();
                SaveWindowPng(officeWin, Path.Combine(outDir, "office-calendar-dark.png"));

                ThemeManager.ApplyTheme(ThemeMode.Light);
                var calView = FindVisualChildByName<Views.Tabs.DeliveryCalendarView>(officeWin, "CalendarTabView");
                if (calView?.DataContext is DeliveryCalendarViewModel calVm)
                {
                    calVm.IsWeekMode = true;
                    PumpUi();
                    SaveWindowPng(officeWin, Path.Combine(outDir, "office-calendar-week-light.png"));
                    calVm.IsWeekMode = false;
                }

                tabs.SelectedIndex = 2;
                PumpUi();
                SaveWindowPng(officeWin, Path.Combine(outDir, "office-reports-light.png"));

                tabs.SelectedIndex = 3;
                PumpUi();
                SaveWindowPng(officeWin, Path.Combine(outDir, "office-admin-light.png"));

                TabControl adminSubTabs = FindVisualChildByName<TabControl>(officeWin, "AdminSubTabs")
                    ?? throw new InvalidOperationException("AdminSubTabs control not found in AdminWorkspaceView.");
                ThemeManager.ApplyTheme(ThemeMode.Dark);
                PumpUi();
                SaveWindowPng(officeWin, Path.Combine(outDir, "office-admin-dark.png"));

                ThemeManager.ApplyTheme(ThemeMode.Light);
                WaitWithPump(officeVm.CrossStats.LoadAsync());
                if (handler.OrderStatisticsRequests == 0)
                {
                    throw new InvalidOperationException("Smoke did not query /api/order-statistics.");
                }
                adminSubTabs.SelectedItem = adminSubTabs.Items.OfType<TabItem>().Single(tab => tab.Name == "CrossStatsTab");
                PumpUi();
                SaveWindowPng(officeWin, Path.Combine(outDir, "office-admin-crossstats-light.png"));

                ThemeManager.ApplyTheme(ThemeMode.Dark);
                PumpUi();
                SaveWindowPng(officeWin, Path.Combine(outDir, "office-admin-crossstats-dark.png"));

                ThemeManager.ApplyTheme(ThemeMode.Light);
                adminSubTabs.SelectedItem = adminSubTabs.Items.OfType<TabItem>().Single(tab => tab.Name == "PrintersTab");
                PumpUi();
                if (FindVisualChildByName<InlineConfirmBar>(officeWin, "DeleteConfirmation") is { } printerConfirm)
                {
                    printerConfirm.Message = "Taimes C8 3.2m" + Environment.NewLine + loc.Get("Admin_DeleteArchiveConfirm");
                    printerConfirm.Visibility = Visibility.Visible;
                    PumpUi();
                    SaveWindowPng(officeWin, Path.Combine(outDir, "admin-printers-confirm-light.png"));
                    ThemeManager.ApplyTheme(ThemeMode.Dark);
                    PumpUi();
                    SaveWindowPng(officeWin, Path.Combine(outDir, "admin-printers-confirm-dark.png"));
                    printerConfirm.Visibility = Visibility.Collapsed;
                    ThemeManager.ApplyTheme(ThemeMode.Light);
                }

                ThemeManager.ApplyTheme(ThemeMode.Light);
                adminSubTabs.SelectedItem = adminSubTabs.Items.OfType<TabItem>().Single(tab => tab.Name == "SystemSessionsTab");
                PumpUi();
                if (officeVm.Admin.Sessions.Count > 0)
                {
                    officeVm.Admin.ToggleStageSession(officeVm.Admin.Sessions[0].Id, true);
                    PumpUi();
                    SaveWindowPng(officeWin, Path.Combine(outDir, "admin-sessions-batch-light.png"));
                    officeVm.Admin.ClearStagedSessions();
                }

                ThemeManager.ApplyTheme(ThemeMode.Dark);
                tabs.SelectedIndex = 0;
                PumpUi();
                SaveWindowPng(officeWin, Path.Combine(outDir, "office-orders-dark.png"));

                if (officeVm.Orders.Count >= 2)
                {
                    officeVm.ToggleStageOrder(officeVm.Orders[0], true);
                    officeVm.ToggleStageOrder(officeVm.Orders[1], true);
                    PumpUi();
                    SaveWindowPng(officeWin, Path.Combine(outDir, "office-batch-bar-dark.png"));
                    CaptureBatchDialog("batch-confirm-dark.png");

                    ThemeManager.ApplyTheme(ThemeMode.Light);
                    PumpUi();
                    SaveWindowPng(officeWin, Path.Combine(outDir, "office-batch-bar-light.png"));
                    CaptureBatchDialog("batch-confirm-light.png");

                    void CaptureBatchDialog(string filename)
                    {
                        var dialog = new BatchConfirmDialog(
                            BatchDialogMode.EditMaterialPostProcess,
                            loc.Get(LocalizationKeys.BatchEditMaterialPostProcess),
                            officeVm.GetStagedOrderRows(),
                            requireReason: false,
                            officeVm.Printers,
                            officeVm.Materials,
                            officeVm.PostProcesses,
                            Array.Empty<RecentPerformerEntry>(),
                            officeVm.StagedSnapshots);
                        CaptureWindow(dialog, Path.Combine(outDir, filename));
                    }

                    ThemeManager.ApplyTheme(ThemeMode.Dark);
                    officeVm.ClearStagedSelections();
                    PumpUi();
                }

                officeVm.IsDropzoneOpen = false;
                if (!officeVm.BeginCreateOrder())
                {
                    throw new InvalidOperationException("Smoke could not enter + Tao nhap create-draft mode.");
                }
                officeVm.Detail.CustomerName = "C\u00F4ng ty Minh H\u00F2a";
                officeVm.Detail.SelectedPrinterId = 1;
                officeVm.Detail.SelectedMaterialId = 10;
                officeVm.Detail.PerformerUsername = "tho01";
                officeVm.Detail.PerformerDisplayName = "Th\u1EE3 in 01";
                officeVm.ClientQuickSearchText = "Tr\u01B0\u1EDDng Th\u1ECBnh";
                PumpUi();
                SaveWindowPng(officeWin, Path.Combine(outDir, "office-orders-filtered-newrecord-dark.png"));

                ThemeManager.ApplyTheme(ThemeMode.Light);
                PumpUi();
                SaveWindowPng(officeWin, Path.Combine(outDir, "office-orders-filtered-newrecord-light.png"));
                officeVm.DiscardInspectorChanges();
                officeVm.ClientQuickSearchText = string.Empty;
                if (officeVm.Orders.Count > 0)
                {
                    WaitWithPump(officeVm.SelectOrderAsync(officeVm.Orders[0]));
                }
                officeWin.Close();

                using (var coordHandler = new SmokeHttpHandler(isCoordinator: true))
                using (var coordApi = new ApiClient(store, "0.8.0", coordHandler))
                using (var coordEvents = new SseEventListener(store, coordApi, coordHandler))
                {
                    var actorCoord = new ActorInfo { Username = "dieuphoi01", DisplayName = "Tr\u1EA7n Th\u1ECB \u0110i\u1EC1u Ph\u1ED1i", RoleCode = "coordinator" };
                    var coordVm = new OfficeShellViewModel(coordApi, store, smb, loc);
                    WaitWithPump(coordVm.InitializeAsync(actorCoord));
                    var coordWin = new OfficeShellWindow(coordVm, coordApi, store, coordEvents, app, () => Task.CompletedTask)
                    {
                        Width = 1280,
                        Height = 984,
                    };
                    ShowOffscreen(coordWin);
                    TabControl coordTabs = FindVisualChildByName<TabControl>(coordWin, "OfficeMainTabs")
                        ?? throw new InvalidOperationException("OfficeMainTabs control not found in Coordinator window.");
                    coordTabs.SelectedIndex = 3;
                    PumpUi();
                    SaveWindowPng(coordWin, Path.Combine(outDir, "office-admin-coord-readonly-light.png"));

                    ThemeManager.ApplyTheme(ThemeMode.Dark);
                    PumpUi();
                    SaveWindowPng(coordWin, Path.Combine(outDir, "office-admin-coord-readonly-dark.png"));

                    TabControl coordSubTabs = FindVisualChildByName<TabControl>(coordWin, "AdminSubTabs")
                        ?? throw new InvalidOperationException("AdminSubTabs control not found in Coordinator AdminWorkspaceView.");
                    foreach (TabItem subTab in coordSubTabs.Items.OfType<TabItem>().Where(tab => tab.Visibility == Visibility.Visible))
                    {
                        coordSubTabs.SelectedItem = subTab;
                        PumpUi();
                    }
                    coordWin.Close();

                    if (coordHandler.ForbiddenAdminCount != 0)
                    {
                        throw new InvalidOperationException($"Coordinator triggered {coordHandler.ForbiddenAdminCount} admin API calls.");
                    }
                }
                GC.Collect();
                GC.WaitForPendingFinalizers();

                ThemeManager.ApplyTheme(ThemeMode.Light);
                var wsVm = new WorkshopShellViewModel(api, store, smb, loc);
                WaitWithPump(wsVm.InitializeAsync(actorOp));
                if (wsVm.Orders.Count > 0)
                {
                    WaitWithPump(wsVm.SelectOrderAndMarkSeenAsync(wsVm.Orders[0]));
                }

                wsVm.Orders.Add(new OrderRowItem(new OrderListItemResponse
                {
                    Id = 108, Code = "PW-2026-000108", CustomerName = "Khach cho dong bo",
                    Status = "pending", PublishedAt = 1795300000000, FileVersion = 1, ExpectedDeliveryAt = 1796296800,
                    PrinterName = "Taimes C8 3.2m", MaterialName = "Hiflex 3.2m", AreaMm2 = 6_400_000,
                    WidthMm = 1600, HeightMm = 2000, Quantity = 2, Notes = "Workshop smoke note",
                    NasStatus = new DualNasStatus { Ds923 = "ready", Ds918 = "syncing" },
                }, loc, isAlertHighlighted: false));
                wsVm.Orders.Add(new OrderRowItem(new OrderListItemResponse
                {
                    Id = 109, Code = "PW-2026-000109", CustomerName = "Khach da huy",
                    Status = "cancelled", PublishedAt = 1795300000000, FileVersion = 1, ExpectedDeliveryAt = 1796191200,
                    PrinterName = "WitColor 1.6m", MaterialName = "Decal PP", AreaMm2 = 2_800_000,
                    WidthMm = 1400, HeightMm = 2000, Quantity = 1,
                    NasStatus = new DualNasStatus { Ds923 = "ready", Ds918 = "ready" },
                }, loc, isAlertHighlighted: false));
                store.UpdateColumnPreferences(prefs => prefs.KanbanPinnedOrderIds.Add("101"));
                var wsWin = new WorkshopShellWindow(wsVm, api, store, events, app, () => Task.CompletedTask, thumbScheduler, thumbImageCache)
                {
                    Width = 1240,
                    Height = 860,
                };
                ShowOffscreen(wsWin);
                PumpUi();
                WaitMsWithPump(200);
                SaveWindowPng(wsWin, Path.Combine(outDir, "workshop-light.png"));

                ThemeManager.ApplyTheme(ThemeMode.Dark);
                PumpUi();
                SaveWindowPng(wsWin, Path.Combine(outDir, "workshop-dark.png"));

                wsWin.Width = 1366;
                wsWin.Height = 728;
                PumpUi();
                SaveWindowPng(wsWin, Path.Combine(outDir, "workshop-1366-dark.png"));

                ThemeManager.ApplyTheme(ThemeMode.Light);
                PumpUi();
                SaveWindowPng(wsWin, Path.Combine(outDir, "workshop-1366-light.png"));

                if (FindVisualChildByName<WorkshopNotionCardGrid>(wsWin, "WorkshopCardGrid") is not { } board ||
                    board.FindName("ReadyLane") is not ContentControl readyLane ||
                    FindVisualChildByName<ListBox>(readyLane, "KanbanLaneList") is not { } readyList)
                {
                    throw new InvalidOperationException("Workshop Ready lane did not render.");
                }

                WorkshopKanbanCard[] staged = readyList.Items.OfType<WorkshopKanbanCard>().Take(2).ToArray();
                if (staged.Length != 2)
                {
                    throw new InvalidOperationException("Workshop smoke needs two Ready cards.");
                }
                foreach (WorkshopKanbanCard card in staged)
                {
                    if (!readyList.SelectedItems.Contains(card))
                    {
                        readyList.SelectedItems.Add(card);
                    }
                }
                PumpUi();
                SaveWindowPng(wsWin, Path.Combine(outDir, "workshop-batch-actionbar-light.png"));
                ThemeManager.ApplyTheme(ThemeMode.Dark);
                PumpUi();
                SaveWindowPng(wsWin, Path.Combine(outDir, "workshop-batch-actionbar-dark.png"));

                readyList.UnselectAll();
                readyList.SelectedItem = staged[0];
                wsWin.Width = 1240;
                wsWin.Height = 860;
                var groups = FindVisualChildByName<ComboBox>(wsWin, "KanbanGroupSelector")
                    ?? throw new InvalidOperationException("Workshop group selector did not render.");
                groups.SelectedIndex = 1;
                PumpUi();
                SaveWindowPng(wsWin, Path.Combine(outDir, "workshop-grouped-dark.png"));
                ThemeManager.ApplyTheme(ThemeMode.Light);
                PumpUi();
                SaveWindowPng(wsWin, Path.Combine(outDir, "workshop-grouped-light.png"));

                var calendarTab = FindVisualChildByName<RadioButton>(wsWin, "WorkshopNavCalendar")
                    ?? throw new InvalidOperationException("Workshop calendar tab did not render.");
                calendarTab.IsChecked = true;
                calendarTab.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, calendarTab));
                PumpUi();
                if (FindVisualChildByName<DeliveryCalendarView>(wsWin, "WorkshopCalendarView") is not { DataContext: DeliveryCalendarViewModel calendar } calendarView)
                {
                    throw new InvalidOperationException("Workshop delivery calendar did not render.");
                }
                calendar.SelectDate(new DateTime(2026, 12, 3));
                PumpUi();
                var agenda = FindVisualChildByName<ListBox>(calendarView, "AgendaListBox");
                if (agenda is null || agenda.Items.Count == 0)
                {
                    throw new InvalidOperationException("Workshop delivery calendar has no fixture order.");
                }
                agenda.SelectedIndex = 0;
                WaitMsWithPump(200);
                SaveWindowPng(wsWin, Path.Combine(outDir, "workshop-calendar-light.png"));
                ThemeManager.ApplyTheme(ThemeMode.Dark);
                PumpUi();
                SaveWindowPng(wsWin, Path.Combine(outDir, "workshop-calendar-dark.png"));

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

        private static void WaitMsWithPump(int ms)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(ms) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            Dispatcher.PushFrame(frame);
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

        private static T? FindVisualChildByName<T>(DependencyObject parent, string name) where T : FrameworkElement
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                if (child is T typed && string.Equals(typed.Name, name, StringComparison.Ordinal))
                {
                    return typed;
                }
                T? nested = FindVisualChildByName<T>(child, name);
                if (nested is not null)
                {
                    return nested;
                }
            }
            return null;
        }

        private sealed class SmokeHttpHandler : HttpMessageHandler
        {
            private const string Order102Json = "{\"id\":102,\"code\":\"PW-2026-000102\",\"customer_name\":\"C\u1EEDa h\u00E0ng Hoa Mai\",\"assignee_username\":\"dieuphoi01\",\"assignee_display_name\":\"\u0110i\u1EC1u ph\u1ED1i 01\",\"performer_username\":\"tho01\",\"performer_display_name\":\"Th\u1EE3 in 01\",\"received_date\":\"2026-11-23\",\"expected_delivery_at\":1796283000,\"printer_id\":2,\"printer_code\":\"WIT\",\"printer_name\":\"WitColor 1.6m\",\"material_id\":11,\"material_name\":\"Decal PP\",\"width_mm\":800,\"height_mm\":1800,\"quantity\":10,\"area_mm2\":14400000,\"dim_unit\":\"cm\",\"area_unit\":\"m2\",\"path_source_type\":\"dropzone\",\"file_rel_path\":\"2026-11-23/PW-2026-000102_v1_standee.tif\",\"file_version\":1,\"published_at\":1795300100000,\"file_published_at\":1795300100000,\"done_at\":1795300200000,\"status\":\"done\",\"seen_at\":1795300200000,\"post_process_ids\":[20,21],\"revision\":3,\"created_at\":1795300100000,\"updated_at\":1795300200000,\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"syncing\"}}";
            private const string Order105Json = "{\"id\":105,\"code\":\"PW-2026-000105\",\"customer_name\":\"Si\u00EAu th\u1ECB Th\u00E0nh C\u00F4ng\",\"assignee_username\":\"dieuphoi01\",\"assignee_display_name\":\"\u0110i\u1EC1u ph\u1ED1i 01\",\"performer_username\":\"tho02\",\"performer_display_name\":\"Th\u1EE3 in 02\",\"received_date\":\"2026-11-23\",\"expected_delivery_at\":1796446800,\"printer_id\":1,\"printer_code\":\"TAIMES\",\"printer_name\":\"Taimes C8 3.2m\",\"material_id\":10,\"material_name\":\"Hiflex 3.2m\",\"width_mm\":3000,\"height_mm\":4000,\"quantity\":3,\"area_mm2\":36000000,\"dim_unit\":\"m\",\"area_unit\":\"m2\",\"path_source_type\":\"dropzone\",\"file_rel_path\":\"2026-11-23/PW-2026-000105_v1_pano.tif\",\"file_version\":1,\"published_at\":1795300150000,\"file_published_at\":1795300150000,\"done_at\":1795300300000,\"status\":\"done\",\"seen_at\":1795300250000,\"post_process_ids\":[20],\"revision\":2,\"created_at\":1795300150000,\"updated_at\":1795300300000,\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}}";

            private readonly bool _isCoordinator;
            private readonly byte[] _jpegBytes = BuildSampleJpeg();

            public SmokeHttpHandler(bool isCoordinator = false)
            {
                _isCoordinator = isCoordinator;
            }

            public int ForbiddenAdminCount { get; private set; }
            public int OrderStatisticsRequests { get; private set; }

            private static byte[] BuildSampleJpeg()
            {
                var dv = new DrawingVisual();
                using (DrawingContext dc = dv.RenderOpen())
                {
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(236, 244, 252)), null, new Rect(0, 0, 320, 200));
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(29, 78, 216)), null, new Rect(18, 20, 120, 72));
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(16, 185, 129)), null, new Rect(154, 20, 148, 72));
                    dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(245, 158, 11)), null, new Rect(18, 108, 284, 72));
                }
                var rtb = new RenderTargetBitmap(320, 200, 96, 96, PixelFormats.Pbgra32);
                rtb.Render(dv);
                var enc = new JpegBitmapEncoder { QualityLevel = 80 };
                enc.Frames.Add(BitmapFrame.Create(rtb));
                using var ms = new MemoryStream();
                enc.Save(ms);
                return ms.ToArray();
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string path = request.RequestUri?.AbsolutePath ?? "/";
                string query = request.RequestUri?.Query ?? string.Empty;

                if (path == "/api/dropzone/files/thumbnail" ||
                    (path.StartsWith("/api/orders/", StringComparison.Ordinal) && path.EndsWith("/thumbnail", StringComparison.Ordinal)))
                {
                    var imgResp = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(_jpegBytes),
                    };
                    imgResp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
                    return Task.FromResult(imgResp);
                }

                if (_isCoordinator && path.StartsWith("/api/admin/", StringComparison.Ordinal))
                {
                    ForbiddenAdminCount++;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
                    {
                        Content = new StringContent("{\"error_code\":\"forbidden_role\",\"message\":\"forbidden\"}", Encoding.UTF8, "application/json"),
                    });
                }

                string json;
                if (path == "/api/order-statistics")
                {
                    if (query.IndexOf("from=", StringComparison.Ordinal) < 0 ||
                        query.IndexOf("through=", StringComparison.Ordinal) < 0)
                    {
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                        {
                            Content = new StringContent("{\"error_code\":\"validation_failed\"}", Encoding.UTF8, "application/json"),
                        });
                    }
                    OrderStatisticsRequests++;
                    json = "{\"items\":[" + Order102Json + "," + Order105Json + "],\"next_cursor\":null}";
                }
                else if (path == "/api/orders" && query.IndexOf("status=done", StringComparison.Ordinal) >= 0)
                {
                    json = "{\"items\":[" + Order102Json + "," + Order105Json + "],\"next_cursor\":null}";
                }
                else
                {
                    json = path switch
                    {
                        "/api/health" => "{\"deployment_id\":\"" + FixtureDeploymentId + "\"}",
                        "/api/version" => "{\"latest_version\":\"0.8.0\",\"min_supported_version\":\"0.8.0\",\"filename\":\"PrintWork-Portable-0.8.0-x64.zip\",\"download_url\":\"/api/updates/PrintWork-Portable-0.8.0-x64.zip\",\"sha256\":\"" + new string('a', 64) + "\",\"signature\":\"SIG\",\"release_notes\":\"Demo\"}",
                        "/api/dropzone/files" => "{\"items\":[{\"rel_path\":\"Taimes/banner_tet_2026.tif\",\"size_bytes\":52428800,\"modified_at\":1795300000000,\"state\":\"ready\",\"attached_order_code\":null,\"thumb_key\":\"dz_smoke_01\"},{\"rel_path\":\"Wit/standee_khai_truong.tif\",\"size_bytes\":18874368,\"modified_at\":1795290000000,\"state\":\"stale_gt_7d\",\"attached_order_code\":null,\"thumb_key\":\"dz_smoke_02\"},{\"rel_path\":\"ThietKe01/deleted_by_designer.tif\",\"size_bytes\":0,\"modified_at\":0,\"state\":\"missing\",\"attached_order_code\":null}]}",
                        "/api/catalogs/printers" => "{\"items\":[{\"id\":1,\"code\":\"TAIMES\",\"name\":\"Taimes C8 3.2m\",\"max_width_mm\":3200,\"active\":true,\"sort_order\":1},{\"id\":2,\"code\":\"WIT\",\"name\":\"WitColor 1.6m\",\"max_width_mm\":1600,\"active\":true,\"sort_order\":2}]}",
                        "/api/catalogs/materials" => "{\"items\":[{\"id\":10,\"name\":\"Hiflex 3.2m\",\"active\":true,\"sort_order\":1},{\"id\":11,\"name\":\"Decal PP\",\"active\":true,\"sort_order\":2}]}",
                        "/api/catalogs/post-processes" => "{\"items\":[{\"id\":20,\"name\":\"C\u00E1n m\u00E0ng\",\"active\":true,\"sort_order\":1},{\"id\":21,\"name\":\"\u0110\u00F3ng khoen\",\"active\":true,\"sort_order\":2}]}",
                        "/api/orders" => "{\"items\":[{\"id\":101,\"code\":\"PW-2026-000101\",\"customer_name\":\"C\u00F4ng ty Tr\u01B0\u1EDDng Th\u1ECBnh\",\"assignee_username\":\"dieuphoi01\",\"assignee_display_name\":\"\u0110i\u1EC1u ph\u1ED1i 01\",\"performer_username\":\"tho01\",\"performer_display_name\":\"Th\u1EE3 in 01\",\"received_date\":\"2026-11-23\",\"expected_delivery_at\":1796266800,\"printer_id\":1,\"printer_code\":\"TAIMES\",\"printer_name\":\"Taimes C8 3.2m\",\"material_id\":10,\"material_name\":\"Hiflex 3.2m\",\"width_mm\":3000,\"height_mm\":2000,\"quantity\":4,\"area_mm2\":24000000,\"dim_unit\":\"m\",\"area_unit\":\"m2\",\"path_source_type\":\"dropzone\",\"file_rel_path\":\"2026-11-23/PW-2026-000101_v1_banner.tif\",\"file_version\":1,\"published_at\":1795300000000,\"file_published_at\":1795300000000,\"status\":\"pending\",\"seen_at\":null,\"revision\":2,\"created_at\":1795300000000,\"updated_at\":1795300000000,\"thumb_key\":\"ord_101_v1_smoke\",\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}}," + Order102Json + ",{\"id\":103,\"code\":\"PW-2026-000103\",\"customer_name\":\"N\u1ED9i th\u1EA5t Minh Ph\u00E1t\",\"assignee_username\":\"dieuphoi02\",\"assignee_display_name\":\"\u0110i\u1EC1u ph\u1ED1i 02\",\"performer_username\":\"tho02\",\"performer_display_name\":\"Th\u1EE3 in 02\",\"received_date\":\"2026-11-23\",\"expected_delivery_at\":1796289300,\"printer_id\":1,\"printer_code\":\"TAIMES\",\"printer_name\":\"Taimes C8 3.2m\",\"material_id\":10,\"material_name\":\"Hiflex 3.2m\",\"width_mm\":2500,\"height_mm\":4000,\"quantity\":3,\"area_mm2\":30000000,\"dim_unit\":\"m\",\"area_unit\":\"m2\",\"path_source_type\":\"dropzone\",\"file_rel_path\":\"2026-11-23/PW-2026-000103_v2_backdrop.tif\",\"file_version\":2,\"published_at\":1795300150000,\"file_published_at\":1795300150000,\"status\":\"pending\",\"seen_at\":1795300180000,\"revision\":4,\"created_at\":1795300150000,\"updated_at\":1795300180000,\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}},{\"id\":104,\"code\":\"PW-2026-000104\",\"customer_name\":\"Nh\u00E0 h\u00E0ng Bi\u1EC3n Xanh\",\"assignee_username\":\"dieuphoi01\",\"assignee_display_name\":\"\u0110i\u1EC1u ph\u1ED1i 01\",\"performer_username\":\"tho03\",\"performer_display_name\":\"Th\u1EE3 in 03\",\"received_date\":\"2026-11-23\",\"expected_delivery_at\":1796356800,\"printer_id\":2,\"printer_code\":\"WIT\",\"printer_name\":\"WitColor 1.6m\",\"material_id\":11,\"material_name\":\"Decal PP\",\"width_mm\":1200,\"height_mm\":2000,\"quantity\":2,\"area_mm2\":4800000,\"dim_unit\":\"cm\",\"area_unit\":\"m2\",\"path_source_type\":\"dropzone\",\"file_rel_path\":null,\"file_version\":0,\"published_at\":null,\"file_published_at\":null,\"status\":\"pending\",\"seen_at\":null,\"revision\":1,\"created_at\":1795300200000,\"updated_at\":1795300200000,\"nas_status\":{\"ds923\":\"in_dropzone\",\"ds918\":\"in_dropzone\"}}," + Order105Json + "],\"next_cursor\":null}",
                        "/api/orders/101" => "{\"order\":{\"id\":101,\"code\":\"PW-2026-000101\",\"customer_name\":\"C\u00F4ng ty Tr\u01B0\u1EDDng Th\u1ECBnh\",\"assignee_username\":\"dieuphoi01\",\"assignee_display_name\":\"\u0110i\u1EC1u ph\u1ED1i 01\",\"performer_username\":\"tho01\",\"performer_display_name\":\"Th\u1EE3 in 01\",\"received_date\":\"2026-11-23\",\"printer_id\":1,\"printer_code\":\"TAIMES\",\"printer_name\":\"Taimes C8 3.2m\",\"material_id\":10,\"material_name\":\"Hiflex 3.2m\",\"width_mm\":3000,\"height_mm\":2000,\"quantity\":4,\"area_mm2\":24000000,\"expected_delivery_at\":1796266800,\"dim_unit\":\"m\",\"area_unit\":\"m2\",\"path_source_type\":\"dropzone\",\"file_rel_path\":\"2026-11-23/PW-2026-000101_v1_banner.tif\",\"file_version\":1,\"published_at\":1795300000000,\"file_published_at\":1795300000000,\"status\":\"pending\",\"seen_at\":null,\"revision\":2,\"created_at\":1795300000000,\"updated_at\":1795300000000,\"thumb_key\":\"ord_101_v1_smoke\"},\"post_process_ids\":[20],\"file_versions\":[{\"version_no\":1,\"file_name\":\"banner_tet.tif\",\"file_rel_path\":\"2026-11-23/PW-2026-000101_v1_banner.tif\",\"published_at\":1795300000000,\"published_by_display_name\":\"\u0110i\u1EC1u ph\u1ED1i 01\",\"thumb_key\":\"ord_101_v1_smoke\"}],\"events\":[{\"event_type\":\"published\",\"actor_display_name\":\"\u0110i\u1EC1u ph\u1ED1i 01\",\"created_at\":1795300000000}],\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}}",
                        "/api/orders/102" => "{\"order\":" + Order102Json + ",\"post_process_ids\":[20,21],\"file_versions\":[{\"version_no\":1,\"file_name\":\"standee.tif\",\"file_rel_path\":\"2026-11-23/PW-2026-000102_v1_standee.tif\",\"published_at\":1795300100000,\"published_by_display_name\":\"\u0110i\u1EC1u ph\u1ED1i 01\"}],\"events\":[],\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"syncing\"}}",
                        "/api/orders/105" => "{\"order\":" + Order105Json + ",\"post_process_ids\":[20],\"file_versions\":[{\"version_no\":1,\"file_name\":\"pano.tif\",\"file_rel_path\":\"2026-11-23/PW-2026-000105_v1_pano.tif\",\"published_at\":1795300150000,\"published_by_display_name\":\"\u0110i\u1EC1u ph\u1ED1i 01\"}],\"events\":[],\"nas_status\":{\"ds923\":\"ready\",\"ds918\":\"ready\"}}",
                        "/api/orders/101/seen" => "{\"order_id\":101,\"file_version\":1,\"seen_at\":1795300500000,\"revision\":2,\"ignored_stale\":false,\"newly_marked\":true}",
                        "/api/reports/monthly" => "{\"year_month\":\"2026-11\",\"live_total_orders\":12,\"live_total_area_mm2\":148500000,\"reports\":[{\"id\":1,\"revision_no\":1,\"created_by_display_name\":\"Qu\u1EA3n l\u00FD 01\",\"total_orders\":10,\"total_area_mm2\":120000000,\"created_at\":1795250000000,\"has_post_finalize_changes\":true}],\"live_items\":[{\"order_code\":\"PW-2026-000102\",\"customer_name\":\"C\u1EEDa h\u00E0ng Hoa Mai\",\"performer_display_name\":\"Th\u1EE3 in 01\",\"printer_name\":\"WitColor 1.6m\",\"material_name\":\"Decal PP\",\"width_mm\":800,\"height_mm\":1800,\"quantity\":10,\"area_mm2\":14400000,\"done_at\":1795300200000},{\"order_code\":\"PW-2026-000095\",\"customer_name\":\"Si\u00EAu th\u1ECB Th\u00E0nh C\u00F4ng\",\"performer_display_name\":\"Th\u1EE3 in 01\",\"printer_name\":\"Taimes C8 3.2m\",\"material_name\":\"Hiflex 3.2m\",\"width_mm\":3000,\"height_mm\":5000,\"quantity\":4,\"area_mm2\":60000000,\"done_at\":1795280200000},{\"order_code\":\"PW-2026-000096\",\"customer_name\":\"Ph\u00F2ng kh\u00E1m An T\u00E2m\",\"performer_display_name\":\"Th\u1EE3 in 02\",\"printer_name\":\"Taimes C8 3.2m\",\"material_name\":\"Hiflex 3.2m\",\"width_mm\":2500,\"height_mm\":4000,\"quantity\":4,\"area_mm2\":40000000,\"done_at\":1795285200000},{\"order_code\":\"PW-2026-000097\",\"customer_name\":\"Showroom \u00D4 t\u00F4 Vi\u1EC7t\",\"performer_display_name\":\"Th\u1EE3 in 03\",\"printer_name\":\"WitColor 1.6m\",\"material_name\":\"Decal PP\",\"width_mm\":1500,\"height_mm\":3000,\"quantity\":7,\"area_mm2\":34100000,\"done_at\":1795290200000}]}",
                        "/api/admin/settings" => "{\"file_retention_days\":14}",
                        "/api/admin/sessions" => "{\"items\":[{\"id\":1,\"username\":\"quanly01\",\"display_name\":\"Qu\u1EA3n l\u00FD 01\",\"role_code\":\"manager\",\"device_id\":\"PC-QUANLY-01\",\"created_at\":1795300000000,\"expires_at\":1895343200000,\"revoked_at\":null,\"revoked_by\":null},{\"id\":2,\"username\":\"tho01\",\"display_name\":\"Th\u1EE3 in 01\",\"role_code\":\"operator\",\"device_id\":\"PC-XUONG-01\",\"created_at\":1795300000000,\"expires_at\":1795328800000,\"revoked_at\":null,\"revoked_by\":null}]}",
                        _ when path.StartsWith("/api/catalogs/printers/", StringComparison.Ordinal) => "{\"material_ids\":[10,11]}",
                        _ => "{}",
                    };
                }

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
