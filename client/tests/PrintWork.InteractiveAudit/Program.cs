using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop;
using PrintWork.Desktop.Controls;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Services;
using PrintWork.Desktop.Themes;
using PrintWork.Desktop.Views;
using PrintWork.Desktop.Views.Admin;
using PrintWork.Desktop.Views.Tabs;

namespace InteractiveAudit
{
    internal static class Program
    {
        private const string LoginFixtureDeploymentId = "12345678-1234-4234-8234-123456789abc";
        private static readonly List<string> Logs = new();
        private static readonly List<string> Failures = new();
        private static readonly List<string> BindingWarnings = new();
        private static string _currentScope = "Startup";

        [STAThread]
        public static int Main(string[] args)
        {
            if (args.Length != 1)
            {
                Console.Error.WriteLine("Expected an audit output directory.");
                return 2;
            }
            string outDir = Path.GetFullPath(args[0]);
            Directory.CreateDirectory(outDir);
            string tempRoot = Path.Combine(Path.GetTempPath(), "pw-interactive-audit-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);

            var traceListener = new BindingWarningListener();
            PresentationTraceSources.Refresh();
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
            PresentationTraceSources.DataBindingSource.Listeners.Add(traceListener);

            CultureInfo vi = CultureInfo.GetCultureInfo("vi-VN");
            CultureInfo.DefaultThreadCurrentCulture = vi;
            CultureInfo.DefaultThreadCurrentUICulture = vi;
            Thread.CurrentThread.CurrentCulture = vi;
            Thread.CurrentThread.CurrentUICulture = vi;

            App app = App.CreateForInteractiveAudit();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));

            try
            {
                var store = new LocalConfigStore(tempRoot);
                using var handler = new AuditHttpHandler();
                using var api = new ApiClient(store, "1.0.0-rc.1", handler);
                using var events = new SseEventListener(store, api, handler);
                var updateSvc = new UpdateService(api, store);
                var smb = new AuditSmbProbe();
                ILocalizationProvider loc = DesktopLocalizationProvider.Instance;

                RunFlow1Login(app, store, loc, outDir);
                RunFlow2Settings(store, updateSvc, outDir);
                RunFlow3OrdersAndFilters(app, store, api, events, smb, loc, outDir);
                RunFlow4ReportsAndExcel(app, store, api, events, smb, loc, outDir);
                RunFlow5AdminAndCoordinator(app, store, handler, api, events, smb, loc, outDir);
                RunFlow6WorkshopHiddenAlertAndSearch(app, store, api, events, smb, loc, outDir);
                RunFlow7Wave3ThumbnailsAndDropzone(app, store, api, events, smb, loc, outDir);
                RunFlow9Wave5BatchStagingAndActions(app, store, handler, api, events, smb, loc);
                RunFlow41OfficeCalendar(app, store, api, events, smb, loc, outDir);
                RunFlow8WorkshopKanban(app, store, handler, api, events, smb, loc, outDir);
                _currentScope = "ColumnLayout";
                ColumnLayoutAudit.Run(Path.Combine(tempRoot, "column-layout"), AssertTrue);

                if (BindingWarnings.Count > 0)
                {
                    Failures.Add("WPF binding diagnostics were recorded during the interactive flows.");
                }
                WriteReport(Path.Combine(outDir, "audit-report.txt"));
                return Failures.Count == 0 ? 0 : 1;
            }
            catch (Exception ex)
            {
                Failures.Add($"UNHANDLED EXCEPTION in {_currentScope}: {ex}");
                WriteReport(Path.Combine(outDir, "audit-report.txt"));
                return 1;
            }
            finally
            {
                PresentationTraceSources.DataBindingSource.Listeners.Remove(traceListener);
                try
                {
                    app.Shutdown();
                }
                catch
                {
                    // Ignore shutdown races.
                }
                try
                {
                    if (Directory.Exists(tempRoot))
                    {
                        Directory.Delete(tempRoot, recursive: true);
                    }
                }
                catch
                {
                    // Ignore temp cleanup.
                }
            }
        }

        private static void RunFlow41OfficeCalendar(
            App app, LocalConfigStore store, ApiClient api, SseEventListener events,
            AuditSmbProbe smb, ILocalizationProvider loc, string outDir)
        {
            var date = new DateTime(2026, 12, 3);
            foreach (string role in new[] { "manager", "coordinator" })
            {
                _currentScope = $"QA41.OfficeCalendar.{role}";
                bool manager = role == "manager";
                ThemeManager.ApplyTheme(ThemeMode.Light);
                var vm = new OfficeShellViewModel(api, store, smb, loc);
                var win = new OfficeShellWindow(vm, api, store, events, app, () => Task.CompletedTask);
                ShowOffscreen(win);
                WaitWithPump(vm.InitializeAsync(new ActorInfo
                {
                    Username = manager ? "quanly01" : "dieuphoi01",
                    DisplayName = manager ? "Audit Manager" : "Audit Coordinator",
                    RoleCode = role,
                }));
                PumpUi();
                try
                {
                    var tabs = FindVisualChildByName<TabControl>(win, "OfficeMainTabs")!;
                    var inspector = FindVisualChildByName<OrderInspectorView>(win, "DetailDrawer")!;
                    tabs.SelectedIndex = 1;
                    PumpUi();
                    var calendar = FindVisualChildByName<DeliveryCalendarView>(win, "CalendarTabView")!;
                    var calendarVm = (DeliveryCalendarViewModel)calendar.DataContext;
                    calendarVm.SelectDate(date);
                    calendarVm.ToggleStatusFilter("pending", loc.Get(LocalizationKeys.OrderStatusKey("pending")));
                    calendarVm.TogglePrinterFilter("Taimes C8 3.2m");
                    PumpUi();
                    var agenda = FindVisualChildByName<ListBox>(calendar, "AgendaListBox")!;
                    agenda.SelectedItem = agenda.Items.OfType<DeliveryCalendarAgendaItem>().Single(item => item.Order.Id == 101);
                    WaitMsWithPump(150);

                    bool CalendarIsUnchanged() => tabs.SelectedIndex == 1 && calendar.IsVisible &&
                        calendarVm.SelectedDate == date && calendarVm.SelectedStatusFilter == "pending" &&
                        calendarVm.SelectedPrinterFilter == "Taimes C8 3.2m";

                    var widthInput = FindVisualChildByName<TextBox>(inspector, "WidthInputBox")!;
                    var monthMode = FindVisualChildByName<RadioButton>(win, "CalendarMonthMode")!;
                    var weekMode = FindVisualChildByName<RadioButton>(win, "CalendarWeekMode")!;
                    AssertTrue(CalendarIsUnchanged() && !calendarVm.IsWeekMode && vm.Detail.OrderId == 101 &&
                        inspector.IsVisible && widthInput.IsVisible && widthInput.IsEnabled && vm.Detail.CanSavePatch &&
                        monthMode.IsChecked == true && weekMode.IsChecked == false &&
                        vm.Detail.ShowNetworkZone == manager && vm.Detail.RequiresReasonForPatch != manager,
                        "Opening an order in Month keeps both calendar filters and the Office role's edit permissions");
                    SaveWindowPng(win, Path.Combine(outDir, $"41-office-{role}-month-light.png"));

                    weekMode.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, weekMode));
                    PumpUi();
                    ListBox week = FindCalendarWeekList(calendar, 103);
                    var next = week.Items.OfType<DeliveryCalendarAgendaItem>().Single(item => item.Order.Id == 103);
                    if (manager)
                    {
                        vm.Detail.Notes = "Unsaved calendar audit note";
                        week.SelectedItem = next;
                        PumpUi();
                        AssertTrue(CalendarIsUnchanged() && vm.Detail.OrderId == 101 && vm.Detail.IsDirty &&
                            vm.Detail.Notes == "Unsaved calendar audit note" && week.SelectedItem is null,
                            "Selecting a different order protects the dirty inspector and restores the calendar row");
                        vm.DiscardInspectorChanges();
                    }
                    var toggle = FindVisualChildByName<ToggleButton>(win, "CalendarInspectorToggle")!;
                    toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, toggle));
                    PumpUi();
                    AssertTrue(CalendarIsUnchanged() && calendarVm.IsWeekMode && !inspector.IsVisible,
                        "Closing the inspector leaves the filtered Week open");
                    week.SelectedItem = next;
                    WaitMsWithPump(150);
                    AssertTrue(CalendarIsUnchanged() && calendarVm.IsWeekMode && vm.Detail.OrderId == 103 &&
                        weekMode.IsChecked == true && monthMode.IsChecked == false &&
                        inspector.IsVisible && widthInput.IsEnabled,
                        "Selecting a different Week order reopens the same editable inspector in the Calendar");
                    CheckCalendarWeekScroll(calendar, inspector, win);
                    SaveWindowPng(win, Path.Combine(outDir, $"41-office-{role}-week-light.png"));
                    ThemeManager.ApplyTheme(ThemeMode.Dark);
                    PumpUi();
                    SaveWindowPng(win, Path.Combine(outDir, $"41-office-{role}-week-dark.png"));
                }
                finally
                {
                    win.Close();
                }
            }
        }

        private static ListBox FindCalendarWeekList(DeliveryCalendarView calendar, long orderId)
            => FindVisualChildren<ListBox>(calendar).First(list => list.IsVisible &&
                list.DataContext is DeliveryCalendarWeekColumn &&
                list.Items.OfType<DeliveryCalendarAgendaItem>().Any(item => item.Order.Id == orderId));

        private static void CheckCalendarWeekScroll(DeliveryCalendarView calendar, FrameworkElement inspector, Window window)
        {
            ScrollViewer? board = calendar.FindName("CalendarWeekScroll") as ScrollViewer;
            if (board is null)
            {
                AssertTrue(false, "Week has a dedicated horizontal board");
                return;
            }
            ListBox[] days = FindVisualChildren<ListBox>(board)
                .Where(day => day.DataContext is DeliveryCalendarWeekColumn).ToArray();
            AssertTrue(days.Length == 7 && days.All(day => VirtualizingPanel.GetIsVirtualizing(day) &&
                VirtualizingPanel.GetVirtualizationMode(day) == VirtualizationMode.Recycling &&
                ScrollViewer.GetHorizontalScrollBarVisibility(day) == ScrollBarVisibility.Disabled),
                "Week keeps seven independently recycled day lists");
            double inspectorX = inspector.TranslatePoint(new Point(0, 0), window).X;
            board.ScrollToRightEnd();
            PumpUi();
            AssertTrue(board.HorizontalOffset > 0 && board.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled &&
                Math.Abs(inspector.TranslatePoint(new Point(0, 0), window).X - inspectorX) < 1,
                "Week scrolls horizontally without moving the details pane");
        }

        private static void RunFlow8WorkshopKanban(
            App app, LocalConfigStore store, AuditHttpHandler handler, ApiClient api, SseEventListener events,
            AuditSmbProbe smb, ILocalizationProvider loc, string outDir)
        {
            _currentScope = "Flow8.WorkshopKanban";
            ThemeManager.ApplyTheme(ThemeMode.Light);
            var completionGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var vm = new WorkshopShellViewModel(api, store, smb, loc);
            var win = new WorkshopShellWindow(vm, api, store, events, app, () => Task.CompletedTask)
            {
                Width = 1240,
                Height = 860,
            };
            ShowOffscreen(win);
            WaitWithPump(vm.InitializeAsync(new ActorInfo { Username = "tho01", DisplayName = "Tho In 01", RoleCode = "operator" }));
            PumpUi();
            try
            {
                var board = FindVisualChild<WorkshopNotionCardGrid>(win) ?? throw new InvalidOperationException("Workshop Kanban not shown");
                AssertTrue(board.Lanes.Select(lane => lane.Key).SequenceEqual(WorkshopKanbanProjector.LaneKeys) &&
                    FindVisualChildren<DataGrid>(win).All(grid => !grid.IsVisible),
                    "Workshop mounts four Kanban lanes without the retired table");
                var boardGrid = FindVisualChildByName<Grid>(board, "Board");
                AssertTrue(boardGrid is not null && boardGrid.ColumnDefinitions.Cast<ColumnDefinition>().All(column => column.MinWidth == 240),
                    "Kanban expanded lanes keep the HTML 240 DIP minimum width");
                SaveWindowPng(win, Path.Combine(outDir, "22-kanban-light.png"));

                ComboBox groupSelector = FindVisualChildByName<ComboBox>(win, "KanbanGroupSelector")
                    ?? throw new InvalidOperationException("Kanban group selector missing");
                groupSelector.SelectedIndex = 1;
                PumpUi();
                AssertTrue(board.Lanes.SelectMany(lane => lane.Entries).OfType<WorkshopKanbanGroup>().Any(),
                    "Grouping by printer projects real group headers");
                var groupButton = FindVisualChildren<Button>(board).First(button => button.Name == "KanbanGroupToggle" && button.IsVisible);
                string groupKey = ((WorkshopKanbanGroup)groupButton.DataContext).Key;
                InvokeButton(groupButton);
                PumpUi();
                AssertTrue(store.LoadUiPreferences().KanbanCollapsedGroups.Contains(groupKey) &&
                    board.Lanes.SelectMany(lane => lane.Entries).OfType<WorkshopKanbanGroup>().Any(group => group.Key == groupKey && group.IsCollapsed),
                    "Group collapse persists to the local UI preferences");
                ThemeManager.ApplyTheme(ThemeMode.Dark);
                PumpUi();
                SaveWindowPng(win, Path.Combine(outDir, "22-kanban-grouped-dark.png"));
                InvokeButton(FindVisualChildren<Button>(board).First(button => button.Name == "KanbanGroupToggle" &&
                    button.DataContext is WorkshopKanbanGroup group && group.Key == groupKey));
                groupSelector.SelectedIndex = 3;
                PumpUi();
                var groupedReady = FindVisualChildren<ListBox>(board).First(list =>
                    list.DataContext is WorkshopKanbanLane { Key: "ready" });
                WorkshopKanbanCard first = groupedReady.Items.OfType<WorkshopKanbanCard>().First(item => item.Order.Id == 101);
                WorkshopKanbanCard second = groupedReady.Items.OfType<WorkshopKanbanCard>().First(item => item.Order.Id == 103);
                groupedReady.SelectedItem = first;
                WaitMsWithPump(180);
                groupedReady.SelectedItems.Add(second);
                AssertTrue(board.SelectedCards.Count == 2 && vm.Detail.OrderId == 101,
                    "Selecting two Ready cards stages the batch without opening the second order");
                var selectedItem = (ListBoxItem)groupedReady.ItemContainerGenerator.ContainerFromItem(second);
                string dragDiag = "modifiers=" + Keyboard.Modifiers + " loaded=" + selectedItem.IsLoaded + " sel=" + board.SelectedCards.Count;
                var mouseDown = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = Mouse.PreviewMouseDownEvent };
                selectedItem.RaiseEvent(mouseDown);
                AssertTrue(mouseDown.Handled && board.SelectedCards.Count == 2,
                    "Pressing a selected card preserves both cards for a batch drag [" + dragDiag + " handled=" + mouseDown.Handled + " now=" + board.SelectedCards.Count + "]");
                var mouseUp = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                    { RoutedEvent = Mouse.PreviewMouseUpEvent };
                selectedItem.RaiseEvent(mouseUp);
                WaitMsWithPump(180);
                AssertTrue(board.SelectedCards.Count == 1 && vm.Detail.OrderId == 103,
                    "A click without a drag reduces the selection to the clicked card [" + dragDiag + " now=" + board.SelectedCards.Count + " detail=" + vm.Detail.OrderId + "]");
                groupedReady.SelectedItem = first;
                WaitMsWithPump(180);
                groupedReady.SelectedItems.Add(second);
                InvokeButton(FindVisualChildren<Button>(board).First(button => button.Name == "KanbanGroupToggle" &&
                    button.DataContext is WorkshopKanbanGroup group && group.Name == first.Order.CustomerName));
                WaitMsWithPump(180);
                AssertTrue(board.SelectedCards.Count == 1 && board.ActiveCard?.Order.Id == 103 &&
                    vm.Detail.OrderId == 103 && vm.StagedCount == 0,
                    "Collapsing the first selected group retargets the inspector and clears batch staging");
                groupSelector.SelectedIndex = 0;
                ThemeManager.ApplyTheme(ThemeMode.Light);
                PumpUi();

                var collapse = FindVisualChildren<Button>(board).First(button => button.Name == "KanbanCollapseLane" &&
                    button.DataContext is WorkshopKanbanLane { Key: "cancelled" });
                InvokeButton(collapse);
                PumpUi();
                AssertTrue(board.Lanes[3].IsCollapsed &&
                    store.LoadUiPreferences().KanbanCollapsedColumns.Contains("cancelled") &&
                    boardGrid?.ColumnDefinitions[3].Width.Value == 38,
                    "Collapsed lane is a persisted 38 DIP strip");
                SaveWindowPng(win, Path.Combine(outDir, "22-kanban-collapsed-light.png"));
                InvokeButton(FindVisualChildren<Button>(board).First(button => button.Name == "KanbanExpandLane" && button.IsVisible));
                PumpUi();

                var ready = FindVisualChildren<ListBox>(board).First(list => list.DataContext is WorkshopKanbanLane { Key: "ready" });
                WorkshopKanbanCard card = ready.Items.OfType<WorkshopKanbanCard>().First(item => item.Order.Id == 101);
                ready.SelectedItem = card;
                WaitMsWithPump(180);
                var pin = FindVisualChildren<Button>(board).First(button => button.Name == "KanbanPinButton" &&
                    button.DataContext is WorkshopKanbanCard item && item.Order.Id == card.Order.Id);
                InvokeButton(pin);
                PumpUi();
                AssertTrue(store.LoadUiPreferences().KanbanPinnedOrderIds.Contains("101"),
                    "Pin button persists the prioritized order ID");
                SaveWindowPng(win, Path.Combine(outDir, "22-kanban-pinned-light.png"));

                var calendarTab = FindVisualChildByName<RadioButton>(win, "WorkshopNavCalendar")!;
                calendarTab.IsChecked = true;
                calendarTab.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, calendarTab));
                PumpUi();
                var calendar = FindVisualChild<DeliveryCalendarView>(win)!;
                var calendarVm = (DeliveryCalendarViewModel)calendar.DataContext;
                calendarVm.SelectDate(new DateTime(2026, 12, 3));
                PumpUi();
                var agenda = FindVisualChildren<ListBox>(calendar).First(list => list.IsVisible && list.Items.Count > 0);
                agenda.SelectedIndex = 0;
                WaitMsWithPump(180);
                var inspector = FindVisualChildByName<OrderInspectorView>(win, "DetailDrawer")!;
                AssertTrue(calendar.IsVisible && inspector.IsVisible &&
                    !FindVisualChildren<TextBox>(inspector).Any(box => box.IsVisible && !box.IsReadOnly) &&
                    !FindVisualChildren<ComboBox>(inspector).Any(combo => combo.IsVisible),
                    "Calendar order opens the read-only inspector without leaving the calendar");
                SaveWindowPng(win, Path.Combine(outDir, "22-kanban-calendar-light.png"));
                SaveWindowPng(win, Path.Combine(outDir, "41-workshop-month-light.png"));
                var calendarComplete = FindVisualChildByName<Button>(inspector, "CalendarCompleteButton")!;
                AssertTrue(calendarComplete.IsVisible && agenda.SelectedItem is DeliveryCalendarAgendaItem { StatusTone: "ready" },
                    "Workshop calendar exposes completion and Ready status for a synced pending order");
                AssertTrue(calendarVm.DaySummary.StatusCounts.Select(bucket => bucket.Key)
                    .SequenceEqual(new[] { "ready", "syncing", "done", "cancelled" }) &&
                    calendarVm.DaySummary.PrinterCounts.Any(bucket => bucket.Label == "Taimes C8 3.2m" && bucket.ValueText == "24.00 m\u00B2") &&
                    calendarVm.DaySummary.PrinterCounts.Any(bucket => bucket.Label == "WitColor 1.6m" && bucket.ValueText == "0.00 m\u00B2"),
                    "Workshop calendar shows all four statuses and remaining area per active printer");

                calendarVm.ToggleStatusFilter("ready", loc.Get(LocalizationKeys.KanbanReady));
                calendarVm.TogglePrinterFilter("Taimes C8 3.2m");
                calendarVm.IsWeekMode = true;
                PumpUi();
                var workshopToggle = FindVisualChildByName<ToggleButton>(win, "WorkshopInspectorToggle")!;
                workshopToggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, workshopToggle));
                PumpUi();
                AssertTrue(calendar.IsVisible && calendarVm.IsWeekMode && !inspector.IsVisible,
                    "Workshop can close details during Week without changing the Calendar");
                ListBox nextDay = FindCalendarWeekList(calendar, 103);
                nextDay.SelectedItem = nextDay.Items.OfType<DeliveryCalendarAgendaItem>().Single(item => item.Order.Id == 103);
                WaitMsWithPump(150);
                AssertTrue(calendar.IsVisible && calendarVm.IsWeekMode && inspector.IsVisible && vm.Detail.OrderId == 103 &&
                    calendarVm.SelectedDate == new DateTime(2026, 12, 3) &&
                    calendarVm.SelectedStatusFilter == "ready" && calendarVm.SelectedPrinterFilter == "Taimes C8 3.2m" &&
                    !FindVisualChildren<ComboBox>(inspector).Any(combo => combo.IsVisible),
                    "A new Workshop Week order reopens read-only details and preserves the selected date and both filters");
                CheckCalendarWeekScroll(calendar, inspector, win);
                SaveWindowPng(win, Path.Combine(outDir, "41-workshop-week-light.png"));
                ThemeManager.ApplyTheme(ThemeMode.Dark);
                PumpUi();
                SaveWindowPng(win, Path.Combine(outDir, "41-workshop-week-dark.png"));
                ThemeManager.ApplyTheme(ThemeMode.Light);
                calendarVm.IsWeekMode = false;
                calendarVm.ClearStatusFilter();
                calendarVm.ClearPrinterFilter();
                PumpUi();
                agenda.SelectedItem = agenda.Items.OfType<DeliveryCalendarAgendaItem>().Single(item => item.Order.Id == 101);
                WaitMsWithPump(150);
                smb.Result = LocalSmbCheckResult.Missing;
                InvokeButton(calendarComplete);
                WaitMsWithPump(180);
                var calendarConfirm = FindVisualChildByName<InlineConfirmBar>(inspector, "KanbanConfirmBar")!;
                AssertTrue(calendar.IsVisible && calendarConfirm.IsVisible &&
                    calendarVm.AgendaItems.Single(item => item.Order.Id == 101).StatusTone == "syncing",
                    "Workshop calendar keeps its agenda open while warning about an unverified file");
                InvokeButton(FindVisualChildByName<Button>(calendarConfirm, "CancelButton")!);
                smb.Result = LocalSmbCheckResult.Exists;
                WaitWithPump(vm.SelectOrderAndMarkSeenAsync(vm.Orders.Single(order => order.Id == 101)));

                var boardTab = FindVisualChildByName<RadioButton>(win, "WorkshopNavKanban")!;
                boardTab.IsChecked = true;
                boardTab.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, boardTab));
                PumpUi();
                smb.Result = LocalSmbCheckResult.Missing;
                int before = handler.CompletionRequests;
                InvokeButton(FindVisualChildren<Button>(board).First(button => button.Name == "KanbanCompleteCard" &&
                    button.DataContext is WorkshopKanbanCard item && item.Order.Id == 101));
                WaitMsWithPump(180);
                var confirm = FindVisualChildByName<InlineConfirmBar>(win, "KanbanConfirmBar")!;
                AssertTrue(confirm.IsVisible && handler.CompletionRequests == before &&
                    vm.ProjectKanban(store.LoadUiPreferences())[0].Entries.OfType<WorkshopKanbanCard>().Any(item => item.Order.Id == 101),
                    "A missing DS918 file moves the card to Sync and requests inline confirmation before completing");
                SaveWindowPng(win, Path.Combine(outDir, "22-kanban-file-warning-light.png"));
                InvokeButton(FindVisualChildByName<Button>(confirm, "CancelButton")!);
                handler.ReportWorkshopFileReady(101);
                WaitWithPump(vm.RefreshQueueAsync());
                PumpUi();
                AssertTrue(vm.ProjectKanban(store.LoadUiPreferences())[1].Entries.OfType<WorkshopKanbanCard>()
                    .Any(item => item.Order.Id == 101), "A newer DS918 result supersedes a local miss for the same file version");
                InvokeButton(FindVisualChildren<Button>(board).First(button => button.Name == "KanbanCompleteCard" &&
                    button.DataContext is WorkshopKanbanCard item && item.Order.Id == 101));
                WaitMsWithPump(180);
                handler.CompletionGate = completionGate.Task;
                InvokeButton(FindVisualChildByName<Button>(confirm, "ConfirmButton")!);
                WaitMsWithPump(100);
                smb.Result = LocalSmbCheckResult.Exists;
                var otherReady = FindVisualChildren<ListBox>(board).First(list => list.DataContext is WorkshopKanbanLane { Key: "ready" });
                otherReady.SelectedItem = otherReady.Items.OfType<WorkshopKanbanCard>().First(item => item.Order.Id == 103);
                WaitMsWithPump(180);
                completionGate.SetResult(true);
                WaitMsWithPump(220);
                AssertTrue(handler.CompletionRequests == before + 1 && vm.Orders.Single(order => order.Id == 101).IsDone,
                    "Confirming a missing file completes the same order through the existing endpoint");
                AssertTrue(board.ActiveCard?.Order.Id == 103 && vm.Detail.OrderId == 103,
                    "Completing another order during a new selection keeps the inspector on that selection");
            }
            finally
            {
                completionGate.TrySetResult(true);
                handler.CompletionGate = null;
                smb.Result = LocalSmbCheckResult.Exists;
                store.UpdateColumnPreferences(prefs =>
                {
                    prefs.KanbanPinnedOrderIds.Clear();
                    prefs.KanbanCollapsedColumns.Clear();
                    prefs.KanbanCollapsedGroups.Clear();
                    prefs.KanbanGroupBy = "none";
                });
                win.Close();
            }
        }

        private static void RunFlow9Wave5BatchStagingAndActions(
            App app,
            LocalConfigStore store,
            AuditHttpHandler handler,
            ApiClient api,
            SseEventListener events,
            AuditSmbProbe smb,
            ILocalizationProvider loc)
        {
            _currentScope = "Flow9.Wave5Batch";
            ThemeManager.ApplyTheme(ThemeMode.Light);

            var actorMgr = new ActorInfo { Username = "quanly01", DisplayName = "Nguyen Van Quan Ly", RoleCode = "manager" };
            var officeVm = new OfficeShellViewModel(api, store, smb, loc);
            WaitWithPump(officeVm.InitializeAsync(actorMgr));
            var officeWin = new OfficeShellWindow(officeVm, api, store, events, app, () => Task.CompletedTask)
            {
                Width = 1280,
                Height = 984,
            };
            ShowOffscreen(officeWin);
            PumpUi();

            Border? officeActionBar = FindVisualChildByName<Border>(officeWin, "OfficeBatchActionBar");
            DataGrid? officeGrid = FindVisualChildByName<DataGrid>(officeWin, "OfficeOrdersGrid");
            AssertTrue(officeActionBar is not null && officeActionBar.Visibility == Visibility.Collapsed,
                "OfficeBatchActionBar starts collapsed when no orders are staged");
            AssertTrue(officeGrid is not null && officeGrid.Columns.Count > 0 && ColumnLayout.GetKey(officeGrid.Columns[0]) == "Code" &&
                officeGrid.SelectionMode == DataGridSelectionMode.Extended,
                "OfficeOrdersGrid leads with Code column (no checkbox column) and uses Extended multi-selection");

            AssertTrue(officeVm.Orders.Count >= 2, "Office has at least 2 seeded orders for batch staging");
            officeVm.ToggleStageOrder(officeVm.Orders[0], true);
            officeVm.ToggleStageOrder(officeVm.Orders[1], true);
            PumpUi();
            AssertTrue(officeActionBar!.Visibility == Visibility.Visible,
                "OfficeBatchActionBar becomes visible when 2 orders are staged");
            AssertTrue(officeActionBar.ActualWidth > 0 && officeActionBar.ActualWidth <= 420 &&
                officeActionBar.ActualHeight > 0 && officeActionBar.ActualHeight <= 260,
                $"OfficeBatchActionBar fits cleanly inside OrderInspectorView at 1280x984 ({officeActionBar.ActualWidth:F0}x{officeActionBar.ActualHeight:F0})");

            OrderRowItem first = officeVm.Orders[0];
            long checkedRevision = officeVm.StagedSnapshots.First(s => s.OrderId == first.Id).CheckedRevision;
            first.Source.Revision = checkedRevision + 1;
            var updatedRow = new OrderRowItem(first.Source, loc, false);
            officeVm.Orders[0] = updatedRow;
            officeVm.Orders.Remove(updatedRow);
            AssertTrue(officeVm.GetStagedOrderRows().Contains(updatedRow),
                "The latest loaded selected order is included after leaving the current page");
            var dlg = new BatchConfirmDialog(
                BatchDialogMode.EditMaterialPostProcess,
                loc.Get(LocalizationKeys.BatchEditMaterialPostProcess),
                officeVm.GetStagedOrderRows(),
                requireReason: false,
                officeVm.Printers,
                officeVm.Materials,
                officeVm.PostProcesses,
                Array.Empty<RecentPerformerEntry>(),
                officeVm.StagedSnapshots,
                row => !officeVm.Orders.Contains(row));
            ShowOffscreen(dlg);
            PumpUi();
            var applyMaterial = (CheckBox)dlg.FindName("ApplyMaterialCheck");
            var applyPostProcess = (CheckBox)dlg.FindName("ApplyPostProcessCheck");
            var versionWarning = (CheckBox)dlg.FindName("VersionWarningCheckBox");
            var confirm = (Button)dlg.FindName("ConfirmBtn");
            AssertTrue(applyMaterial.IsChecked == false && applyPostProcess.IsChecked == false,
                "Material and finishing are independently opt-in");
            AssertTrue(versionWarning.IsVisible && !confirm.IsEnabled,
                "A newer order version requires explicit confirmation");
            versionWarning.IsChecked = true;
            AssertTrue(confirm.IsEnabled, "Explicit version confirmation unlocks the form");
            ThemeManager.ApplyTheme(ThemeMode.Dark);
            PumpUi();
            var replace = (RadioButton)dlg.FindName("PpModeReplaceRadio");
            AssertTrue(replace.Foreground is SolidColorBrush actualInk &&
                dlg.FindResource("InkPrimaryBrush") is SolidColorBrush themeInk && actualInk.Color == themeInk.Color,
                "Finishing mode labels use readable dark theme text");
            dlg.Close();
            ThemeManager.ApplyTheme(ThemeMode.Light);
            Task<List<OrderRowItem>?> confirmed = officeVm.RefreshConfirmedBatchRowsAsync(
                officeVm.StagedSnapshots.ToList());
            WaitWithPump(confirmed);
            AssertTrue(confirmed.Result?.First(row => row.Id == first.Id).Revision == checkedRevision,
                "Off-page order is re-read by ID before submitting the confirmed batch");

            officeVm.ClearStagedSelections();
            PumpUi();
            AssertTrue(officeActionBar.Visibility == Visibility.Collapsed,
                "ClearStagedSelections collapses OfficeBatchActionBar");
            officeWin.Close();

            var actorOp = new ActorInfo { Username = "tho01", DisplayName = "Tho In 01", RoleCode = "operator" };
            var wsVm = new WorkshopShellViewModel(api, store, smb, loc);
            WaitWithPump(wsVm.InitializeAsync(actorOp));
            var wsWin = new WorkshopShellWindow(wsVm, api, store, events, app, () => Task.CompletedTask)
            {
                Width = 1366,
                Height = 728,
            };
            ShowOffscreen(wsWin);
            PumpUi();

            Border? wsActionBar = FindVisualChildByName<Border>(wsWin, "WorkshopBatchActionBar");
            AssertTrue(wsActionBar is not null && wsActionBar.Visibility == Visibility.Collapsed,
                "Workshop batch footer starts collapsed");
            var board = FindVisualChild<WorkshopNotionCardGrid>(wsWin)!;
            var readyLane = FindVisualChildren<ListBox>(board).First(list => list.DataContext is WorkshopKanbanLane { Key: "ready" });
            WorkshopKanbanCard[] ready = readyLane.Items.OfType<WorkshopKanbanCard>().Take(2).ToArray();
            AssertTrue(ready.Length == 2, "Workshop batch fixture has two Ready cards");
            if (ready.Length == 2 && wsActionBar is not null)
            {
                int seenBeforeFirst = handler.SeenRequests;
                readyLane.SelectedItems.Add(ready[0]);
                PumpUi();
                // Opening the first card marks it seen over async HTTP; wait for that call so it cannot land after the baseline.
                DateTime seenDeadline = DateTime.UtcNow.AddSeconds(5);
                while (handler.SeenRequests == seenBeforeFirst && DateTime.UtcNow < seenDeadline)
                {
                    WaitMsWithPump(30);
                }

                AssertTrue(handler.SeenRequests > seenBeforeFirst, "Opening a single Ready card marks it seen");
                WaitMsWithPump(150);
                int seenAfterFirst = handler.SeenRequests;
                readyLane.SelectedItems.Add(ready[1]);
                PumpUi();
                // A wrongly marked second card would send its seen call asynchronously; give it time to arrive.
                WaitMsWithPump(300);
                AssertTrue(wsVm.StagedCount == 2 && wsActionBar.Visibility == Visibility.Visible &&
                    handler.SeenRequests == seenAfterFirst, "A second Ready card enables batch completion without marking the staged order seen [staged=" + wsVm.StagedCount + " seen=" + handler.SeenRequests + " baseline=" + seenAfterFirst + "]");
                InvokeButton(FindVisualChildren<Button>(wsActionBar).First());
                PumpUi();
                var workshopConfirm = FindVisualChildByName<InlineConfirmBar>(wsWin, "KanbanConfirmBar")!;
                AssertTrue(workshopConfirm.IsVisible && workshopConfirm.Message.IndexOf("2", StringComparison.Ordinal) >= 0,
                    "Batch completion confirms both staged cards at the inspector footer");
                InvokeButton(FindVisualChildByName<Button>(workshopConfirm, "CancelButton")!);
                var doneLane = FindVisualChildren<ListBox>(board).First(list => list.DataContext is WorkshopKanbanLane { Key: "done" });
                doneLane.SelectedIndex = 0;
                PumpUi();
                AssertTrue(readyLane.SelectedItems.Count == 0 && wsVm.StagedCount == 0 && wsActionBar.Visibility == Visibility.Collapsed,
                    "Selecting a different lane clears Ready selection and batch staging");
            }
            wsWin.Close();

            var adminVm = new AdminCatalogViewModel(api, loc);
            adminVm.ToggleStageSession(101, true);
            AssertTrue(adminVm.HasStagedSessions && adminVm.StagedSessionCount == 1,
                "AdminCatalogViewModel stages session 101");
            adminVm.ClearStagedSessions();
            AssertTrue(!adminVm.HasStagedSessions && adminVm.StagedSessionCount == 0,
                "AdminCatalogViewModel clears staged sessions");
        }

        private static byte[] CreateJpegBytes(int width, int height)
        {
            var dv = new DrawingVisual();
            using (DrawingContext dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(230, 240, 250)), null, new Rect(0, 0, width, height));
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(30, 64, 175)), null, new Rect(10, 10, width / 2.0, height / 2.0));
            }
            var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var enc = new JpegBitmapEncoder { QualityLevel = 75 };
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var ms = new MemoryStream();
            enc.Save(ms);
            return ms.ToArray();
        }

        private static void RunFlow7Wave3ThumbnailsAndDropzone(
            App app,
            LocalConfigStore store,
            ApiClient api,
            SseEventListener events,
            AuditSmbProbe smb,
            ILocalizationProvider loc,
            string outDir)
        {
            _currentScope = "Flow7.Wave3Thumbnails";
            ThemeManager.ApplyTheme(ThemeMode.Light);

            // 1. STA WPF decoded bitmap cache budget proof (< 15 MiB)
            var imageCache = new WpfThumbnailImageCache();
            byte[] sample320 = CreateJpegBytes(320, 320);
            for (int i = 0; i < 60; i++)
            {
                BitmapSource? bmp = imageCache.DecodeAndCache($"audit_k_{i}", sample320, 320);
                AssertTrue(bmp is not null && bmp.IsFrozen, $"STA decoded thumbnail #{i} is frozen");
                AssertTrue(imageCache.CurrentBytes < 15L * 1024L * 1024L,
                    $"WpfThumbnailImageCache stayed < 15 MiB (actual {imageCache.CurrentBytes})");
            }
            AssertTrue(imageCache.CurrentBytes > 0, "WpfThumbnailImageCache holds decoded entries before Clear()");
            imageCache.Clear();
            AssertTrue(imageCache.CurrentBytes == 0, "WpfThumbnailImageCache cleared on scope reset");

            // 2. DropzoneExplorerView Details/Content + Ctrl+A + >5 confirm + >100 block + DetailThumbnailPreview
            var byteCache = new ThumbnailByteCacheService(store);
            using var scheduler = new ThumbnailFetchScheduler(new ApiClientThumbnailTransport(api), byteCache);
            var actorMgr = new ActorInfo { Username = "quanly01", DisplayName = "Nguyen Van Quan Ly", RoleCode = "manager" };
            var vm = new OfficeShellViewModel(api, store, smb, loc);
            WaitWithPump(vm.InitializeAsync(actorMgr));

            for (int i = 1; i <= 105; i++)
            {
                vm.DropzoneFiles.Add(new DropzoneRowItem(new DropzoneFileItem
                {
                    RelPath = $"Audit/file_{i:000}.tif",
                    SizeBytes = 1024 * 1024,
                    ModifiedAt = 1795300000000,
                    State = "ready",
                    ThumbKey = $"dz_audit_{i:000}",
                }, loc));
            }
            vm.IsDropzoneOpen = true;
            vm.DropzoneViewMode = DropzoneViewMode.Details;

            var win = new OfficeShellWindow(vm, api, store, events, app, () => Task.CompletedTask, scheduler, imageCache);
            ShowOffscreen(win);
            PumpUi();
            WaitMsWithPump(150);

            DropzoneExplorerView? explorer = FindVisualChild<DropzoneExplorerView>(win);
            AssertTrue(explorer is not null, "DropzoneExplorerView rendered inside OfficeShellWindow");
            if (explorer is not null)
            {
                ListView? lv = FindVisualChildByName<ListView>(explorer, "ExplorerListView");
                AssertTrue(lv is not null && lv.View is GridView, "DropzoneExplorerView starts in Details GridView mode");
                if (lv is not null && lv.View is GridView gv)
                {
                    AssertTrue(gv.Columns.Count == 4, $"Details GridView has 4 columns (actual {gv.Columns.Count})");
                    var headers = FindVisualChildren<GridViewColumnHeader>(lv).Where(header => header.Column is not null).ToArray();
                    AssertTrue(headers.Length == gv.Columns.Count && headers.All(header =>
                        header.Template.FindName("PART_HeaderGripper", header) is Thumb { IsVisible: true }),
                        "Dropzone detail columns expose the native drag and double-click resize parts");
                    AssertTrue(FindVisualChildren<ListViewItem>(lv).FirstOrDefault()?.FocusVisualStyle is not null,
                        "Dropzone file rows provide a keyboard focus cue");
                }

                vm.DropzoneViewMode = DropzoneViewMode.Content;
                PumpUi();
                WaitMsWithPump(150);
                AssertTrue(lv is not null && lv.View is null && lv.ItemTemplate is not null,
                    "DropzoneExplorerView switches cleanly to Content mode");
                SaveWindowPng(win, Path.Combine(outDir, "07-dropzone-content-audit.png"));

                if (lv is not null)
                {
                    lv.Focus();
                    lv.RaiseEvent(new System.Windows.Input.KeyEventArgs(
                        System.Windows.Input.Keyboard.PrimaryDevice,
                        PresentationSource.FromVisual(lv),
                        0,
                        System.Windows.Input.Key.A)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent,
                    });
                    // Also select all directly via ExplorerListView if modifier state isn't Ctrl in synthetic KeyEventArgs
                    lv.SelectedItems.Clear();
                    foreach (DropzoneRowItem r in vm.DropzoneFiles)
                    {
                        if (r.IsSelectableForExplorer)
                        {
                            lv.SelectedItems.Add(r);
                        }
                    }
                    PumpUi();

                    bool limitWarned = false;
                    explorer.ShowLimitWarning = (_, _) => limitWarned = true;
                    WaitWithPump(explorer.ExecuteCreateDraftsFromSelectionAsync());
                    AssertTrue(limitWarned, "DropzoneExplorerView blocks >100 batch draft creation with warning");

                    lv.SelectedItems.Clear();
                    for (int i = 0; i < 6; i++)
                    {
                        lv.SelectedItems.Add(vm.DropzoneFiles[i]);
                    }
                    PumpUi();
                    bool bulkConfirmed = false;
                    explorer.ConfirmBulkAction = (_, _) =>
                    {
                        bulkConfirmed = true;
                        return false;
                    };
                    WaitWithPump(explorer.ExecuteCreateDraftsFromSelectionAsync());
                    AssertTrue(bulkConfirmed, "DropzoneExplorerView prompts confirmation when >5 files selected");
                }
            }

            if (vm.Orders.Count > 0)
            {
                WaitWithPump(vm.SelectOrderAsync(vm.Orders[0]));
                PumpUi();
                WaitMsWithPump(150);
            }

            DetailThumbnailPreview? preview = FindVisualChildByName<DetailThumbnailPreview>(win, "OrderThumbPreview");
            AssertTrue(preview is not null, "DetailThumbnailPreview found in OrdersWorkspaceView");
            CheckZeroSizedVisibleControls(win, "OfficeShellWindow.Wave3Dropzone");
            win.Close();
        }

        private static void RunFlow1Login(
            App app,
            LocalConfigStore store,
            ILocalizationProvider loc,
            string outDir)
        {
            _currentScope = "Flow1.Login";
            ThemeManager.ApplyTheme(ThemeMode.Light);
            var catalogue = TrustedEndpointCatalog.Parse(
                "{\"catalog_version\":1,\"endpoints\":[" +
                "{\"id\":\"office\",\"label\":\"LAN Van phong\",\"origin\":\"https://nas.local:8443\",\"expected_dns_name\":\"nas.local\"," +
                "\"expected_deployment_id\":\"" + LoginFixtureDeploymentId + "\",\"pins\":[]}," +
                "{\"id\":\"workshop\",\"label\":\"LAN Xuong\",\"origin\":\"https://workshop.local:8443\",\"expected_dns_name\":\"workshop.local\"," +
                "\"expected_deployment_id\":\"" + LoginFixtureDeploymentId + "\",\"pins\":[]}]}");
            using var loginHandler = new AuditHttpHandler();
            using var loginApi = new ApiClient(store, "1.0.0-rc.1", loginHandler, catalogue);
            var loginVm = new LoginViewModel(loginApi, store, new UpdateService(loginApi, store), loc, requireTrustedRoutes: true)
            {
                Username = string.Empty,
            };

            bool loginSucceeded = false;
            loginVm.LoginSucceeded += (_, _) => loginSucceeded = true;
            AssertTrue(!loginVm.CanSubmit, "Login waits for a verified deployment before submitting");
            WaitWithPump(loginVm.DiscoverRoutesAsync());
            AssertTrue(loginVm.CanSubmit, "Verified route enables login");

            var win = new LoginWindow(loginVm, app);
            ShowOffscreen(win);
            PumpUi();

            TextBox? userBox = FindVisualChildren<TextBox>(win).FirstOrDefault();
            AssertTrue(userBox is not null, "LoginWindow Username TextBox found");
            if (userBox is not null)
            {
                userBox.Focus();
                win.ApplyTemplate();
                PumpUi();
                AssertTrue(userBox.IsKeyboardFocused, "Username TextBox receives keyboard focus");

                TextBlock? watermark = FindVisualChildByName<TextBlock>(userBox, "WatermarkText");
                AssertTrue(watermark is not null, "TextBox template WatermarkText found");
                if (watermark is not null)
                {
                    AssertTrue(watermark.Visibility == Visibility.Visible, "WatermarkText is Visible when focused and empty");
                    AssertTrue(watermark.Text == @"ADVER-TT\...", $"WatermarkText equals 'ADVER-TT\\...' (actual: '{watermark.Text}')");

                    Rect caretRect = userBox.GetRectFromCharacterIndex(0);
                    Point wmOrigin = watermark.TranslatePoint(new Point(0, 0), userBox);
                    double wmTextLeft = wmOrigin.X + watermark.Padding.Left;
                    double delta = Math.Abs(caretRect.Left - wmTextLeft);
                    Logs.Add($"[METRIC] Login TextBox caretLeft={caretRect.Left:F2}px watermarkTextLeft={wmTextLeft:F2}px delta={delta:F2}px");
                    AssertTrue(delta <= 4.0, $"Login TextBox caret vs placeholder left delta <= 4.0px (actual {delta:F2}px)");
                }
            }

            SaveWindowPng(win, Path.Combine(outDir, "01-login-focused-empty-light.png"));
            ThemeManager.ApplyTheme(ThemeMode.Dark);
            PumpUi();
            SaveWindowPng(win, Path.Combine(outDir, "02-login-focused-empty-dark.png"));

            ThemeManager.ApplyTheme(ThemeMode.Light);
            ComboBox? routeCombo = FindVisualChildByName<ComboBox>(win, "ServerRouteCombo");
            AssertTrue(routeCombo is not null && routeCombo.IsEditable,
                "Login accepts a configured route by address or from the dropdown");
            if (routeCombo is not null)
            {
                routeCombo.Text = "https://unconfigured.example";
                PumpUi();
                AssertTrue(!loginVm.CanSubmit, "Editing to an unconfigured address disables login");
                WaitWithPump(loginVm.DiscoverRoutesAsync());
                PumpUi();
                AssertTrue(!string.IsNullOrEmpty(loginVm.SelectedEndpointLabel) &&
                    routeCombo.Text == loginVm.SelectedEndpointLabel &&
                    loginVm.CanSubmit,
                    "DiscoverRoutesAsync with an open LoginWindow restores the selected route label and re-enables login");
                routeCombo.Text = "https://unconfigured.example";
                PumpUi();
                AssertTrue(!loginVm.CanSubmit, "Editing before switching route disables login");
                string alternateId = loginVm.SelectedEndpointId == "office" ? "workshop" : "office";
                routeCombo.SelectedValue = alternateId;
                PumpUi();
                AssertTrue(loginVm.SelectedEndpointId == alternateId &&
                    routeCombo.Text == loginVm.SelectedEndpointLabel &&
                    loginVm.CanSubmit,
                    "Selecting another route from ServerRouteCombo clears stale manual input and enables login");
                routeCombo.Text = "https://unconfigured.example";
                PumpUi();
                AssertTrue(!loginVm.CanSubmit, "Editing before ReloadConnectionConfig disables login");
                loginVm.ReloadConnectionConfig();
                PumpUi();
                AssertTrue(routeCombo.Text == loginVm.SelectedEndpointLabel &&
                    loginVm.CanSubmit,
                    "ReloadConnectionConfig with an open LoginWindow restores route text and enables login");
                routeCombo.Text = "https://unconfigured.example";
                PumpUi();
                AssertTrue(!loginVm.CanSubmit, "Re-editing to an unconfigured address disables login");
                routeCombo.Text = "nas.local";
                PumpUi();
                AssertTrue(loginVm.CanSubmit, "Typing the verified configured host enables login");
            }
            AssertTrue(!loginVm.TrySelectConfiguredServer("https://unconfigured.example"),
                "Login rejects an address outside the configured routes");
            loginVm.ErrorMessage = string.Empty;
            CheckBox? remember = FindVisualChildByName<CheckBox>(win, "RememberLoginCheck");
            AssertTrue(remember is not null && remember.IsChecked == false && !loginVm.RememberLogin,
                "Remember login checkbox defaults off");
            if (remember is not null)
            {
                remember.IsChecked = true;
                PumpUi();
                AssertTrue(loginVm.RememberLogin, "Remember login requires explicit user selection");
                remember.IsChecked = false;
            }
            PumpUi();

            Button? loginBtn = FindVisualChildren<Button>(win)
                .FirstOrDefault(b => (b.Content as string) == loc.Get(LocalizationKeys.LoginSubmit) || b.IsDefault);
            AssertTrue(loginBtn is not null && loginBtn.IsEnabled, "Login submit button found and enabled");
            if (loginBtn is not null)
            {
                InvokeButton(loginBtn);
                WaitMsWithPump(120);
            }

            TextBlock? errorBlock = FindVisualChildren<TextBlock>(win)
                .FirstOrDefault(tb => !string.IsNullOrWhiteSpace(tb.Text) && tb.Text == loginVm.ErrorMessage);
            AssertTrue(!string.IsNullOrWhiteSpace(loginVm.ErrorMessage) && errorBlock is not null && errorBlock.Visibility == Visibility.Visible,
                "Missing credentials trigger visible ErrorMessage");
            SaveWindowPng(win, Path.Combine(outDir, "03-login-error-state.png"));

            // Now valid login
            loginVm.Username = "quanly01";
            PasswordBox? passBox = FindVisualChildByName<PasswordBox>(win, "PasswordInput");
            AssertTrue(passBox is not null, "PasswordInput PasswordBox found");
            if (passBox is not null)
            {
                passBox.Password = "secret";
            }
            if (loginBtn is not null)
            {
                InvokeButton(loginBtn);
                WaitMsWithPump(200);
            }
            AssertTrue(loginSucceeded, "LoginSucceeded event fired with valid credentials and server URL");
            CheckZeroSizedVisibleControls(win, "LoginWindow");
            win.Close();
        }

        private static void RunFlow2Settings(LocalConfigStore store, UpdateService updateSvc, string outDir)
        {
            _currentScope = "Flow2.Settings";
            ThemeManager.ApplyTheme(ThemeMode.Light);
            var win = new SettingsDialog(store, updateSvc, _ => { }, osVersionOverride: new Version(10, 0, 19045));
            ShowOffscreen(win);
            PumpUi();
            RadioButton? lightBtn = FindVisualChildByName<RadioButton>(win, "ThemeLightBtn");
            RadioButton? darkBtn = FindVisualChildByName<RadioButton>(win, "ThemeDarkBtn");
            RadioButton? autoBtn = FindVisualChildByName<RadioButton>(win, "ThemeAutoBtn");
            AssertTrue(lightBtn is not null && darkBtn is not null && autoBtn is not null, "SettingsDialog renders 3-button theme pill");
            AssertTrue(autoBtn is not null && autoBtn.Visibility == Visibility.Visible && autoBtn.IsEnabled, "ThemeAutoBtn is visible and enabled on Windows 10/11");
            CheckZeroSizedVisibleControls(win, "SettingsDialog");
            SaveWindowPng(win, Path.Combine(outDir, "04-settings-light.png"));
            win.Close();

            var win7 = new SettingsDialog(store, updateSvc, _ => { }, osVersionOverride: new Version(6, 1, 7601));
            ShowOffscreen(win7);
            PumpUi();
            RadioButton? win7AutoBtn = FindVisualChildByName<RadioButton>(win7, "ThemeAutoBtn");
            AssertTrue(win7AutoBtn is not null && win7AutoBtn.Visibility == Visibility.Collapsed && !win7AutoBtn.IsEnabled, "ThemeAutoBtn is collapsed and disabled on Windows 7");
            win7.Close();

            const string draftOrigin = "https://draft-endpoint.example";
            int initialCount = store.LoadUserEndpoints().Count;
            var cancel = new SettingsDialog(store, updateSvc, _ => { });
            ShowOffscreen(cancel);
            PopulateEndpointEditor(cancel, draftOrigin);
            RaiseSettingsClick(cancel, "EndpointApplyButton");
            AssertTrue(((ItemsControl)cancel.FindName("EndpointsList")).Items.Count == initialCount + 1,
                "Applying an endpoint adds it to the visible draft");
            AssertTrue(store.LoadUserEndpoints().Count == initialCount, "Applying a draft does not write endpoints");
            cancel.Close();
            AssertTrue(store.LoadUserEndpoints().Count == initialCount, "Closing Settings discards endpoint drafts");

            var save = new SettingsDialog(store, updateSvc, _ => { })
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -32000,
                Top = -32000,
                ShowInTaskbar = false,
                ShowActivated = false,
            };
            save.Loaded += (_, _) =>
            {
                save.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    PopulateEndpointEditor(save, draftOrigin);
                    RaiseSettingsClick(save, "SettingsSaveButton");
                    if (save.IsVisible)
                    {
                        save.Close();
                    }
                }));
            };
            AssertTrue(save.ShowDialog() == true, "Settings Save accepts a valid open endpoint editor");
            AssertTrue(store.LoadUserEndpoints().Any(endpoint => endpoint.BaseUrl == draftOrigin),
                "Settings Save persists the endpoint draft");
        }

        private static void PopulateEndpointEditor(SettingsDialog dialog, string origin)
        {
            ((Expander)dialog.FindName("EndpointSettingsExpander")).IsExpanded = true;
            RaiseSettingsClick(dialog, "EndpointAddButton");
            ((TextBox)dialog.FindName("EndpointLabelBox")).Text = "Audit endpoint";
            ((TextBox)dialog.FindName("EndpointUrlBox")).Text = origin;
        }

        private static void RaiseSettingsClick(SettingsDialog dialog, string name)
        {
            var button = (Button)dialog.FindName(name);
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        }

        private static void RunFlow3OrdersAndFilters(
            App app,
            LocalConfigStore store,
            ApiClient api,
            SseEventListener events,
            AuditSmbProbe smb,
            ILocalizationProvider loc,
            string outDir)
        {
            _currentScope = "Flow3.OfficeOrders";
            ThemeManager.ApplyTheme(ThemeMode.Light);
            var actorMgr = new ActorInfo { Username = "quanly01", DisplayName = "Nguyen Van Quan Ly", RoleCode = "manager" };
            var vm = new OfficeShellViewModel(api, store, smb, loc);
            WaitWithPump(vm.InitializeAsync(actorMgr));
            if (vm.Orders.Count > 0)
            {
                WaitWithPump(vm.SelectOrderAsync(vm.Orders[0]));
            }

            var win = new OfficeShellWindow(vm, api, store, events, app, () => Task.CompletedTask);
            ShowOffscreen(win);
            PumpUi();
            CheckZeroSizedVisibleControls(win, "OfficeShellWindow.Orders");
            SaveWindowPng(win, Path.Combine(outDir, "05-office-orders-initial.png"));

            var ordersView = FindVisualChild<OrdersWorkspaceView>(win);
            AssertTrue(ordersView is not null, "OrdersWorkspaceView loaded inside OfficeShellWindow");
            if (ordersView is null)
            {
                win.Close();
                return;
            }

            int beforeCount = vm.Orders.Count;
            Button? newOrderBtn = FindButtonByText(ordersView, loc.Get(LocalizationKeys.NewRecordCreateDraftBtn));
            AssertTrue(newOrderBtn is not null, "Create draft button found in OrdersWorkspaceView");
            if (newOrderBtn is not null)
            {
                InvokeButton(newOrderBtn);
                PumpUi();
            }
            AssertTrue(vm.Detail.IsCreating, "OrderInspectorView entered Create mode after clicking the create draft button");
            AssertTrue(vm.IsDetailOpen, "OrderInspectorView opened for order creation");

            vm.Detail.CustomerName = "Cong ty Audit UI";
            vm.Detail.SelectedPrinterId = 1;
            vm.Detail.SelectedMaterialId = 10;
            vm.Detail.PerformerUsername = "tho01";
            PumpUi();
            AuditDeliveryPicker(win, ordersView, vm, outDir);

            Button? submitOrderBtn = FindButtonByText(ordersView, loc.Get(LocalizationKeys.BtnSaveOrder));
            AssertTrue(submitOrderBtn is not null, "Btn_SaveOrder button found inside OrderInspectorView");
            if (submitOrderBtn is not null)
            {
                InvokeButton(submitOrderBtn);
                WaitMsWithPump(200);
            }
            AssertTrue(vm.Orders.Count == beforeCount + 1, $"Orders count increased by 1 after inspector create ({beforeCount} -> {vm.Orders.Count})");
            AssertTrue(vm.SelectedOrder is not null && vm.SelectedOrder.CustomerName == "Cong ty Audit UI",
                "Newly created order auto-selected in OrderInspectorView");

            // Now fill Width=2.5, Height=1.2, Qty=3 (2.5m x 1.2m x 3 = 9.00 m2) and save
            WaitWithPump(vm.SelectOrderAsync(vm.Orders.First(o => o.CustomerName == "Cong ty Audit UI")));
            PumpUi();
            vm.Detail.DimUnit = "m";
            vm.Detail.WidthInput = "2.5";
            vm.Detail.HeightInput = "1.2";
            vm.Detail.QuantityInput = "3";
            WaitWithPump(vm.SaveSelectedOrderPatchAsync(null, null));
            AssertTrue(vm.SelectedOrder is not null && vm.SelectedOrder.AreaMm2 == 9_000_000L,
                $"Saved order computes AreaMm2 == 9,000,000 (9.00 m2), actual={vm.SelectedOrder?.AreaMm2}");
            SaveWindowPng(win, Path.Combine(outDir, "06-office-orders-after-quickadd.png"));

            // Apply filter via DataGrid column header + ColumnFilterPopup
            DataGrid? grid = FindVisualChildByName<DataGrid>(ordersView, "OfficeOrdersGrid");
            AssertTrue(grid is not null, "OfficeOrdersGrid found");
            if (grid is not null)
            {
                string[] visibleKeys = grid.Columns.Where(column => column.Visibility == Visibility.Visible)
                    .OrderBy(column => column.DisplayIndex)
                    .Select(column => ColumnLayout.GetKey(column)).ToArray();
                AssertTrue(visibleKeys.Take(7).SequenceEqual(new[]
                {
                    "Code", "Customer", "Status", "PrinterMaterial", "Performer", "AreaM2", "ExpectedDelivery",
                }), "Orders show the mockup's default column order");
                AssertTrue(vm.OrdersFilterEngine.GetDistinctValuesForColumn(vm.Orders, "PrinterMaterial").Count > 0,
                    "Combined printer/material has a populated column filter");
                var deliveryDescriptor = vm.OrdersFilterEngine.GetDescriptor("ExpectedDelivery");
                var deliveryValues = vm.OrdersFilterEngine.GetDistinctValuesForColumn(vm.Orders, "ExpectedDelivery");
                var datedOrder = vm.Orders.Single(row => row.Id == 101);
                AssertTrue(deliveryDescriptor?.DataType == FilterColumnDataType.Date &&
                    FilterValueHelper.TryCoerceDateTimeOffset(deliveryDescriptor.ValueSelector(datedOrder), out DateTimeOffset deliveryDate) &&
                    deliveryDate.Date == new DateTime(2026, 12, 3) &&
                    deliveryValues.Any(value => value.DisplayLabel == "03/12/2026 10:00 AM") &&
                    deliveryValues.Any(value => value.IsBlank),
                    "Delivery filter matches Vietnam dates, displays 12-hour times and keeps empty dates selectable");

                // Verify ColumnFilterHeader trigger button + popup load path
                DataGridColumnHeader? customerHeader = FindVisualChildren<DataGridColumnHeader>(grid)
                    .FirstOrDefault(h => h.Column is not null && ColumnLayout.GetKey(h.Column) == "Customer");
                AssertTrue(customerHeader is not null, "Customer DataGridColumnHeader found with ColumnLayout.Key='Customer'");
                if (customerHeader is not null)
                {
                    Button? filterBtn = FindVisualChildByName<Button>(customerHeader, "FilterTriggerBtn");
                    AssertTrue(filterBtn is not null && filterBtn.Visibility == Visibility.Visible,
                        "Column header FilterTriggerBtn is visible on filterable column");
                    if (filterBtn is not null)
                    {
                        InvokeButton(filterBtn);
                        PumpUi();
                        Popup? openPopup = FindOpenColumnFilter(filterBtn);
                        AssertTrue(openPopup is not null, "Clicking the Customer header filter opens the column options");
                        if (openPopup is not null)
                        {
                            SaveWindowPng(win, Path.Combine(outDir, "07-office-orders-column-filter-open.png"), openPopup);
                            openPopup.IsOpen = false;
                            PumpUi();
                        }
                    }
                }

                // Apply filter criterion directly through OrdersFilterEngine (same path ColumnFilterPopup.Apply calls)
                vm.OrdersFilterEngine.SetColumnFilter(new ColumnFilterCriterion
                {
                    ColumnKey = "Customer",
                    HasChecklistFilter = true,
                    SelectedChecklistValues = new HashSet<string>(StringComparer.Ordinal)
                    {
                        VietnameseTextNormalizer.Normalize("Cong ty Audit UI"),
                    },
                });
                CollectionViewSource.GetDefaultView(grid.ItemsSource)?.Refresh();
                PumpUi();

                int filteredCount = CollectionViewSource.GetDefaultView(grid.ItemsSource).Cast<object>().Count();
                AssertTrue(filteredCount == 1, $"Filtered Orders view narrowed to 1 matching row (actual: {filteredCount})");

                ActiveFilterStrip? strip = FindVisualChildByName<ActiveFilterStrip>(ordersView, "OrdersFilterStrip");
                AssertTrue(strip is not null && strip.Visibility == Visibility.Visible, "OrdersFilterStrip is Visible when filter active");
                SaveWindowPng(win, Path.Combine(outDir, "07-office-orders-filtered-chips.png"));

                if (strip is not null)
                {
                    Button? clearAllBtn = FindVisualChildByName<Button>(strip, "ClearAllBtn");
                    AssertTrue(clearAllBtn is not null, "ActiveFilterStrip ClearAllBtn found");
                    if (clearAllBtn is not null)
                    {
                        InvokeButton(clearAllBtn);
                        PumpUi();
                    }
                }
                int restoredCount = CollectionViewSource.GetDefaultView(grid.ItemsSource).Cast<object>().Count();
                AssertTrue(restoredCount == vm.Orders.Count, $"Clicking ClearAll restores all rows ({restoredCount} == {vm.Orders.Count})");
            }

            // Drawers + Dark theme
            vm.IsDropzoneOpen = true;
            vm.IsFiltersOpen = true;
            PumpUi();
            SaveWindowPng(win, Path.Combine(outDir, "09-office-orders-drawers.png"));
            vm.IsDropzoneOpen = false;
            vm.IsFiltersOpen = false;

            ThemeManager.ApplyTheme(ThemeMode.Dark);
            PumpUi();
            if (grid is not null)
            {
                var row = FindVisualChildren<DataGridRow>(grid).FirstOrDefault(candidate => candidate.IsSelected);
                var cells = row is null ? Array.Empty<DataGridCell>() : FindVisualChildren<DataGridCell>(row).ToArray();
                var darkInk = grid.FindResource("InkPrimaryBrush") as SolidColorBrush;
                AssertTrue(darkInk is not null && cells.Length > 0 && cells.All(cell =>
                    cell.Foreground is SolidColorBrush ink && ink.Color == darkInk.Color),
                    "Selected order cells keep the readable dark-theme ink");
            }
            SaveWindowPng(win, Path.Combine(outDir, "10-office-orders-dark.png"));

            win.Close();
        }

        private static void AuditDeliveryPicker(Window win, OrdersWorkspaceView view, OfficeShellViewModel vm, string outDir)
        {
            var picker = FindVisualChild<TwelveHourDateTimePicker>(view);
            if (picker?.FindName("DeliveryEditor") is not Popup editor ||
                picker.FindName("DeliveryEditorButton") is not Button button ||
                picker.FindName("DateInput") is not DatePicker dateInput ||
                picker.FindName("HourInput") is not ComboBox hourInput ||
                picker.FindName("MinuteInput") is not ComboBox minuteInput ||
                picker.FindName("PeriodInput") is not ComboBox periodInput ||
                picker.FindName("ClearButton") is not Button clearButton ||
                picker.FindName("DeliveryDisplay") is not TextBlock display)
            {
                AssertTrue(false, "Delivery picker exposes its trigger, date controls and summary");
                return;
            }

            InvokeButton(button);
            PumpUi();
            AssertTrue(editor.IsOpen && ReferenceEquals(editor.PlacementTarget, button),
                "Delivery editor opens below its single-line summary");
            if (!editor.IsOpen)
            {
                return;
            }

            dateInput.IsDropDownOpen = true;
            PumpUi();
            AssertTrue(editor.IsOpen && dateInput.IsDropDownOpen, "Opening the calendar keeps the delivery popup open");
            dateInput.IsDropDownOpen = false;
            DateTime date = DateTime.SpecifyKind(DateTime.Today.AddDays(2), DateTimeKind.Unspecified);
            dateInput.SelectedDate = date;
            hourInput.SelectedIndex = 1;
            minuteInput.SelectedIndex = 30;
            periodInput.SelectedIndex = 1;
            PumpUi();
            long expected = new DateTimeOffset(date.AddHours(14).AddMinutes(30), FilterValueHelper.VietnamOffset).ToUnixTimeSeconds();
            AssertTrue(vm.Detail.ExpectedDeliveryAt == expected &&
                display.Text == ClientXlsxExporter.FormatExpectedDelivery12h(expected),
                "Delivery changes update the draft and display the Vietnam date and 12-hour time");
            if (editor.IsOpen)
            {
                SaveWindowPng(win, Path.Combine(outDir, "06-office-orders-delivery-picker-light.png"), editor);
            }

            InvokeButton(clearButton);
            PumpUi();
            AssertTrue(vm.Detail.ExpectedDeliveryAt is null && dateInput.SelectedDate is null,
                "Clearing the delivery date updates the draft");
            editor.IsOpen = false;
        }

        private static void RunFlow4ReportsAndExcel(
            App app,
            LocalConfigStore store,
            ApiClient api,
            SseEventListener events,
            AuditSmbProbe smb,
            ILocalizationProvider loc,
            string outDir)
        {
            _currentScope = "Flow4.Reports";
            ThemeManager.ApplyTheme(ThemeMode.Light);
            var actorMgr = new ActorInfo { Username = "quanly01", DisplayName = "Nguyen Van Quan Ly", RoleCode = "manager" };
            var vm = new OfficeShellViewModel(api, store, smb, loc);
            WaitWithPump(vm.InitializeAsync(actorMgr));

            var win = new OfficeShellWindow(vm, api, store, events, app, () => Task.CompletedTask);
            ShowOffscreen(win);
            PumpUi();

            TabControl? mainTabs = FindVisualChildByName<TabControl>(win, "OfficeMainTabs");
            AssertTrue(mainTabs is not null, "OfficeMainTabs found");
            if (mainTabs is not null)
            {
                mainTabs.SelectedIndex = 2;
                WaitMsWithPump(150);
            }

            var reportsView = FindVisualChild<ReportsWorkspaceView>(win);
            AssertTrue(reportsView is not null, "ReportsWorkspaceView loaded in Tab 2");
            CheckZeroSizedVisibleControls(win, "OfficeShellWindow.Reports");
            SaveWindowPng(win, Path.Combine(outDir, "11-office-reports-light.png"));

            string xlsxPath = Path.Combine(Path.GetTempPath(), "pw-audit-export-" + Guid.NewGuid().ToString("N") + ".xlsx");
            try
            {
                vm.ExportFilteredLiveReportToXlsx(xlsxPath, vm.LiveReportItems);
                AssertTrue(File.Exists(xlsxPath) && new FileInfo(xlsxPath).Length > 1024,
                    $"Filtered Excel export generated valid file > 1KB ({(File.Exists(xlsxPath) ? new FileInfo(xlsxPath).Length : 0)} bytes)");
                using ZipArchive zip = ZipFile.OpenRead(xlsxPath);
                AssertTrue(zip.GetEntry("xl/worksheets/sheet1.xml") is not null,
                    "Exported .xlsx archive contains xl/worksheets/sheet1.xml");
            }
            finally
            {
                if (File.Exists(xlsxPath))
                {
                    File.Delete(xlsxPath);
                }
            }

            win.Close();
        }

        private static void RunFlow5AdminAndCoordinator(
            App app,
            LocalConfigStore store,
            AuditHttpHandler handlerForAdminAudit,
            ApiClient api,
            SseEventListener events,
            AuditSmbProbe smb,
            ILocalizationProvider loc,
            string outDir)
        {
            _currentScope = "Flow5.Admin";
            ThemeManager.ApplyTheme(ThemeMode.Light);
            var actorMgr = new ActorInfo { Username = "quanly01", DisplayName = "Nguyen Van Quan Ly", RoleCode = "manager" };
            var vm = new OfficeShellViewModel(api, store, smb, loc);
            WaitWithPump(vm.InitializeAsync(actorMgr));

            var win = new OfficeShellWindow(vm, api, store, events, app, () => Task.CompletedTask);
            ShowOffscreen(win);
            PumpUi();

            TabControl? mainTabs = FindVisualChildByName<TabControl>(win, "OfficeMainTabs");
            if (mainTabs is not null)
            {
                mainTabs.SelectedIndex = 3;
                WaitUntilWithPump(() => FindVisualChild<AdminWorkspaceView>(win) is { IsLoaded: true });
            }

            var adminView = FindVisualChild<AdminWorkspaceView>(win);
            AssertTrue(adminView is not null, "AdminWorkspaceView loaded in Tab 2");
            TabControl? subTabs = adminView is not null ? FindVisualChildByName<TabControl>(adminView, "AdminSubTabs") : null;
            AssertTrue(subTabs is not null, "AdminSubTabs found");

            if (adminView is not null && subTabs is not null)
            {
                var printersView = FindVisualChildByName<AdminPrintersView>(adminView, "PrintersView");
                var printersGrid = printersView?.FindName("PrintersGrid") as DataGrid;
                int beforePrinters = vm.Admin.Printers.Count;
                if (printersView is not null && printersGrid is not null)
                {
                    var code = printersView.FindName("NewCodeBox") as TextBox;
                    var name = printersView.FindName("NewNameBox") as TextBox;
                    var width = printersView.FindName("NewMaxWidthBox") as TextBox;
                    var newRow = printersView.FindName("NewRowPresenter") as QuickAddRowPresenter;
                    var create = newRow is null ? null : FindButtonByText(newRow, loc.Get(LocalizationKeys.NewRecordCreateItemBtn));
                    AssertTrue(code is { IsVisible: true, IsTabStop: true } &&
                        name is { IsVisible: true, IsTabStop: true } && width is { IsVisible: true, IsTabStop: true } &&
                        create is { IsVisible: true }, "Printer New Record is immediately visible and reachable by keyboard");
                    if (code is not null && name is not null && width is not null && create is not null)
                    {
                        AssertTrue(ItemsControl.ContainerFromElement(printersGrid, code) is null,
                            "Printer New Record is outside table selection");
                        code.Text = "MIMAKI";
                        name.Text = "Mimaki JV300";
                        width.Text = "1600";
                        InvokeButton(create);
                        WaitUntilWithPump(() => vm.Admin.Printers.Count == beforePrinters + 1 && code.Text.Length == 0);
                        AssertTrue(vm.Admin.Printers.Count == beforePrinters + 1,
                            $"Printer inline create added MIMAKI ({beforePrinters} -> {vm.Admin.Printers.Count})");
                        AssertTrue(code is { IsVisible: true, Text.Length: 0 }, "Printer New Record remains available after saving");
                    }
                }
                CheckZeroSizedVisibleControls(win, "AdminSubTab.Printers");
                SaveWindowPng(win, Path.Combine(outDir, "12-admin-printers.png"));

                if (printersView is not null)
                {
                    var badgeButton = FindVisualChildren<Button>(printersView).FirstOrDefault(button =>
                        button.Name == "MaterialBadgesButton" && button.DataContext is PrinterRecord);
                    var picker = printersView.FindName("CompatibilityPopup") as Popup;
                    AssertTrue(badgeButton is not null && picker is not null, "Printer materials column has an anchored picker");
                    if (badgeButton is not null && picker is not null)
                    {
                        var printer = (PrinterRecord)badgeButton.DataContext;
                        var badges = FindVisualChild<ItemsControl>(badgeButton);
                        AssertTrue(badges is { Items.Count: 2 }, "Two compatible materials render as separate badges");
                        InvokeButton(badgeButton);
                        WaitUntilWithPump(() =>
                            picker.IsOpen &&
                            vm.Admin.SelectedCompatPrinter?.Id == printer.Id &&
                            FindVisualChildren<CheckBox>(picker.Child).Count(box => box.DataContext is CatalogMaterialChoice) >= 2);
                        AssertTrue(picker.IsOpen && ReferenceEquals(picker.PlacementTarget, badgeButton) &&
                            vm.Admin.SelectedCompatPrinter?.Id == printer.Id, "Material picker opens for the clicked printer");
                        var cancel = printersView.FindName("CancelCompatibilityButton") as Button;
                        var choices = FindVisualChildren<CheckBox>(picker.Child).Where(box => box.DataContext is CatalogMaterialChoice).ToArray();
                        AssertTrue(cancel is { IsVisible: true } && choices.Length >= 2, "Material picker shows multiple selectable choices");
                        if (picker.IsOpen)
                        {
                            SaveWindowPng(win, Path.Combine(outDir, "12-admin-printers-materials-open-light.png"), picker);
                        }
                        if (cancel is not null && choices.Length >= 2)
                        {
                            choices[0].IsChecked = false;
                            PumpUi();
                            AssertTrue(vm.Admin.HasUnsavedCompatChanges, "Toggling a material in the picker prepares an edit");
                            InvokeButton(cancel);
                            WaitUntilWithPump(() => !picker.IsOpen && !vm.Admin.HasUnsavedCompatChanges);
                            AssertTrue(!picker.IsOpen && !vm.Admin.HasUnsavedCompatChanges && badges is { Items.Count: 2 },
                                "Cancel closes the picker and keeps the saved badges");
                            InvokeButton(badgeButton);
                            WaitUntilWithPump(() =>
                                picker.IsOpen &&
                                FindVisualChildren<CheckBox>(picker.Child).Any(box => box.DataContext is CatalogMaterialChoice && box.IsChecked == true));
                            var save = printersView.FindName("SaveCompatibilityButton") as Button;
                            var selectedChoice = FindVisualChildren<CheckBox>(picker.Child).FirstOrDefault(box =>
                                box.DataContext is CatalogMaterialChoice && box.IsChecked == true);
                            AssertTrue(save is { IsVisible: true } && selectedChoice is not null, "Manager can save selected materials");
                            if (save is not null && selectedChoice is not null)
                            {
                                selectedChoice.IsChecked = false;
                                PumpUi();
                                InvokeButton(save);
                                WaitUntilWithPump(() => !picker.IsOpen && !vm.Admin.HasUnsavedCompatChanges && badges is { Items.Count: 1 });
                                AssertTrue(!picker.IsOpen && !vm.Admin.HasUnsavedCompatChanges && badges is { Items.Count: 1 },
                                    "Saving refreshes the compatible material badge for the edited printer");
                                vm.Admin.CatalogStore.SetPrinterMaterials(printer.Id, new long[] { 10, 11 });
                                PumpUi();
                            }
                        }
                    }
                }
                if (printersView is not null)
                {
                    var materialButton = FindVisualChildByName<Button>(printersView, "MaterialBadgesButton");
                    var picker = printersView.FindName("CompatibilityPopup") as Popup;
                    if (materialButton is not null && picker is not null)
                    {
                        InvokeButton(materialButton);
                        WaitUntilWithPump(() => picker.IsOpen && printersView.FindName("NewMaterialNameBox") is TextBox { IsVisible: true });
                        var input = printersView.FindName("NewMaterialNameBox") as TextBox;
                        AssertTrue(input is { IsVisible: true }, "Material dropdown has an inline New Record field");
                        if (input is not null)
                        {
                            input.Text = "Audit shared material";
                            Button? create = FindButtonByText(picker.Child, loc.Get(LocalizationKeys.NewRecordCreateItemBtn));
                            AssertTrue(create is not null, "Material dropdown exposes inline create");
                            if (create is not null)
                            {
                                InvokeButton(create);
                                WaitUntilWithPump(() =>
                                    vm.Admin.Materials.Any(m => m.Name == "Audit shared material") &&
                                    vm.Admin.CompatMaterialChoices.Any(c => c.Name == "Audit shared material" && c.IsSelected));
                                SimpleCatalogRecord? created = vm.Admin.Materials.FirstOrDefault(m => m.Name == "Audit shared material");
                                AssertTrue(created is not null && vm.Admin.CompatMaterialChoices.Any(c => c.Id == created.Id && c.IsSelected),
                                    "Created shared material is selected for the clicked printer before saving links");
                                SaveWindowPng(win, Path.Combine(outDir, "14-admin-materials.png"), picker);
                                if (printersView.FindName("CancelCompatibilityButton") is Button cancelCreate)
                                {
                                    InvokeButton(cancelCreate);
                                    WaitUntilWithPump(() => !picker.IsOpen && !vm.Admin.HasUnsavedCompatChanges);
                                    AssertTrue(created is not null && vm.Admin.CatalogStore.FindMaterial(created.Id) is not null,
                                        "Canceling unsaved links preserves the independently created shared material");
                                }
                            }
                        }
                    }
                }
                if (printersGrid is not null)
                {
                    VerifyPrinterTableRows(printersGrid);
                    CapturePrinterColumnFilter(win, printersGrid, Path.Combine(outDir, "12-admin-printers-column-filter-open-light.png"),
                        filterEngineToExercise: vm.Admin.PrintersFilterEngine);
                }
                ThemeManager.ApplyTheme(ThemeMode.Dark);
                PumpUi();
                SaveWindowPng(win, Path.Combine(outDir, "12-admin-printers-dark.png"));
                if (printersView is not null)
                {
                    var badgeButton = FindVisualChildByName<Button>(printersView, "MaterialBadgesButton");
                    if (badgeButton is not null)
                    {
                        InvokeButton(badgeButton);
                        WaitUntilWithPump(() => printersView.FindName("CompatibilityPopup") is Popup
                        {
                            IsOpen: true,
                            Child: FrameworkElement { ActualWidth: > 0, ActualHeight: > 0 },
                        });
                        if (printersView.FindName("CompatibilityPopup") is Popup { IsOpen: true } darkPicker)
                        {
                            SaveWindowPng(win, Path.Combine(outDir, "12-admin-printers-materials-open-dark.png"), darkPicker);
                            darkPicker.IsOpen = false;
                            PumpUi();
                        }
                        else
                        {
                            AssertTrue(false, "Material picker opens in dark theme");
                        }
                    }
                }
                if (printersGrid is not null)
                {
                    CapturePrinterColumnFilter(win, printersGrid, Path.Combine(outDir, "12-admin-printers-column-filter-open-dark.png"));
                }
                ThemeManager.ApplyTheme(ThemeMode.Light);
                PumpUi();

                // CatalogItemEditDialog
                var firstPrinter = vm.Admin.Printers.First();
                var editDialog = new CatalogItemEditDialog(
                    new CatalogEditModel
                    {
                        CatalogKind = "printers",
                        Id = firstPrinter.Id,
                        Code = firstPrinter.Code,
                        Name = firstPrinter.Name,
                        MaxWidthMm = (uint)firstPrinter.MaxWidthMm,
                        IsPrinter = true,
                    },
                    m => vm.Admin.UpdatePrinterAsync(m.Id, m.Name, m.MaxWidthMm));
                ShowOffscreen(editDialog);
                PumpUi();
                CheckZeroSizedVisibleControls(editDialog, "CatalogItemEditDialog");
                SaveWindowPng(editDialog, Path.Combine(outDir, "13-catalog-edit-dialog.png"));
                editDialog.Close();

                if (vm.Admin.CompatMaterialChoices.Count > 0)
                {
                    var compatChoice = vm.Admin.CompatMaterialChoices[0];
                    compatChoice.IsSelected = !compatChoice.IsSelected;
                    PumpUi();
                    AssertTrue(vm.Admin.HasUnsavedCompatChanges, "Toggling compat material sets HasUnsavedCompatChanges");

                    adminView.ConfirmDiscardCompatChanges = (_, _) => false;
                    subTabs.SelectedIndex = 1;
                    WaitMsWithPump(80);
                    AssertTrue(subTabs.SelectedIndex == 0 && vm.Admin.HasUnsavedCompatChanges, "AdminWorkspaceView keeps Printers tab when discard is declined");

                    if (mainTabs is not null)
                    {
                        win.ConfirmDiscardCompatChanges = (_, _) => false;
                        mainTabs.SelectedIndex = 0;
                        WaitMsWithPump(80);
                        AssertTrue(mainTabs.SelectedIndex == 3 && vm.Admin.HasUnsavedCompatChanges, "OfficeShellWindow keeps Admin tab when discard is declined");

                        win.ConfirmDiscardCompatChanges = (_, _) => true;
                        mainTabs.SelectedIndex = 0;
                        WaitUntilWithPump(() => mainTabs.SelectedIndex == 0 && !vm.Admin.HasUnsavedCompatChanges);
                        AssertTrue(mainTabs.SelectedIndex == 0 && !vm.Admin.HasUnsavedCompatChanges, "OfficeShellWindow discards compat changes when confirmed");

                        mainTabs.SelectedIndex = 3;
                        WaitUntilWithPump(() => mainTabs.SelectedIndex == 3 && vm.Admin.CompatMaterialChoices.Count > 0);
                        compatChoice = vm.Admin.CompatMaterialChoices[0];
                        compatChoice.IsSelected = !compatChoice.IsSelected;
                        PumpUi();
                        AssertTrue(vm.Admin.HasUnsavedCompatChanges, "Re-toggling compat material sets HasUnsavedCompatChanges");
                    }

                    adminView.ConfirmDiscardCompatChanges = (_, _) => true;
                }

                subTabs.SelectedIndex = 1;
                WaitUntilWithPump(() =>
                    subTabs.SelectedIndex == 1 &&
                    !vm.Admin.HasUnsavedCompatChanges &&
                    vm.CrossStats.CanExport &&
                    vm.CrossStats.Rows.Count > 0);
                AssertTrue(!vm.Admin.HasUnsavedCompatChanges, "AdminWorkspaceView discards compat changes when confirmed");
                AssertTrue(vm.CrossStats.CanExport && vm.CrossStats.Rows.Count > 0,
                    "Order statistics loads an authorized result before enabling Excel");
                CheckZeroSizedVisibleControls(win, "AdminSubTab.OrderStatistics");
                SaveWindowPng(win, Path.Combine(outDir, "17-admin-cross-stats.png"));

                subTabs.SelectedIndex = 0;
                WaitUntilWithPump(() => FindVisualChildByName<SimpleCatalogView>(adminView, "PostProcessesView") is { IsVisible: true });
                var postProcessesView = FindVisualChildByName<SimpleCatalogView>(adminView, "PostProcessesView");
                var postProcessName = postProcessesView?.FindName("NewNameBox") as TextBox;
                var postProcessesGrid = postProcessesView?.FindName("CatalogGrid") as DataGrid;
                AssertTrue(postProcessName is { IsVisible: true, IsTabStop: true } && postProcessesGrid is not null &&
                    ItemsControl.ContainerFromElement(postProcessesGrid, postProcessName) is null,
                    "Post-process New Record is immediately visible, reachable by keyboard, and outside table selection");
                SaveWindowPng(win, Path.Combine(outDir, "15-admin-postprocesses.png"));

                subTabs.SelectedIndex = 2;
                WaitUntilWithPump(() => FindVisualChildByName<AdminSystemSessionsView>(adminView, "SystemSessionsView") is { IsVisible: true });
                CheckZeroSizedVisibleControls(win, "AdminSubTab.SystemSessions");
                SaveWindowPng(win, Path.Combine(outDir, "18-admin-system-sessions.png"));
            }
            win.Close();

            // Coordinator read-only check
            handlerForAdminAudit.ForbidAdminEndpoints = true;
            try
            {
                var actorCoord = new ActorInfo { Username = "dieuphoi01", DisplayName = "Dieu phoi 01", RoleCode = "coordinator" };
                var coordVm = new OfficeShellViewModel(api, store, smb, loc);
                WaitWithPump(coordVm.InitializeAsync(actorCoord));
                var coordWin = new OfficeShellWindow(coordVm, api, store, events, app, () => Task.CompletedTask);
                ShowOffscreen(coordWin);
                PumpUi();

                TabControl? coordMainTabs = FindVisualChildByName<TabControl>(coordWin, "OfficeMainTabs");
                if (coordMainTabs is not null)
                {
                    coordMainTabs.SelectedIndex = 3;
                    WaitUntilWithPump(() => FindVisualChild<AdminWorkspaceView>(coordWin) is { IsLoaded: true });
                }
                var coordAdminView = FindVisualChild<AdminWorkspaceView>(coordWin);
                var coordPrintersView = coordAdminView is not null ? FindVisualChildByName<AdminPrintersView>(coordAdminView, "PrintersView") : null;
                TabControl? coordSubTabs = coordAdminView is not null ? FindVisualChildByName<TabControl>(coordAdminView, "AdminSubTabs") : null;
                if (coordSubTabs is not null)
                {
                    for (int idx = 0; idx <= 1; idx++)
                    {
                        coordSubTabs.SelectedIndex = idx;
                        WaitMsWithPump(60);
                    }
                    if (coordSubTabs.Items.Count > 2 && coordSubTabs.Items[2] is TabItem sysTab)
                    {
                        AssertTrue(sysTab.Visibility != Visibility.Visible, "SystemSessions TabItem hidden for Coordinator role");
                        coordSubTabs.SelectedIndex = 2;
                        WaitMsWithPump(60);
                        AssertTrue(coordSubTabs.SelectedIndex == 0, $"Coordinator selecting SystemSessions clamps back to 0 (actual={coordSubTabs.SelectedIndex})");
                    }
                }
                if (coordPrintersView is not null)
                {
                    DataGrid? pGrid = FindVisualChildByName<DataGrid>(coordPrintersView, "PrintersGrid");
                    AssertTrue(pGrid is not null && pGrid.IsEnabled, "Coordinator PrintersGrid remains enabled for scrolling/inspecting");
                }
                var coordPostProcessesView = coordAdminView is null ? null : FindVisualChildByName<SimpleCatalogView>(coordAdminView, "PostProcessesView");
                AssertTrue(coordPrintersView?.FindName("NewCodeBox") is TextBox { IsVisible: false } &&
                    coordPostProcessesView?.FindName("NewNameBox") is TextBox { IsVisible: false },
                    "Coordinator cannot see either catalog New Record row");
                AssertTrue(handlerForAdminAudit.ForbiddenAdminHits == 0, $"Coordinator triggered 0 admin API requests across sub-tabs 0..1 (actual={handlerForAdminAudit.ForbiddenAdminHits})");
                CheckZeroSizedVisibleControls(coordWin, "AdminCoordinator");
                SaveWindowPng(coordWin, Path.Combine(outDir, "19-admin-coordinator-readonly.png"));
                coordWin.Close();
            }
            finally
            {
                handlerForAdminAudit.ForbidAdminEndpoints = false;
            }
        }

        private static void RunFlow6WorkshopHiddenAlertAndSearch(
            App app,
            LocalConfigStore store,
            ApiClient api,
            SseEventListener events,
            AuditSmbProbe smb,
            ILocalizationProvider loc,
            string outDir)
        {
            _currentScope = "Flow6.Workshop";
            ThemeManager.ApplyTheme(ThemeMode.Light);
            var actorOp = new ActorInfo { Username = "tho01", DisplayName = "Le Van Tho In", RoleCode = "operator" };
            var vm = new WorkshopShellViewModel(api, store, smb, loc);
            WaitWithPump(vm.InitializeAsync(actorOp));

            // Inject an unseen urgent alert condition on an order for banner testing
            OrderRowItem? firstPending = vm.Orders.FirstOrDefault(o => o.Status == "pending");
            AssertTrue(firstPending is not null, "Workshop has at least one pending order");
            if (firstPending is not null)
            {
                WaitWithPump(vm.SelectOrderAndMarkSeenAsync(firstPending));
                // Trigger urgent alert on another order (code PW-2026-000103) via HandleServerEventAsync
                WaitWithPump(vm.HandleServerEventAsync(new ServerEventMessage
                {
                    Type = "file_replaced",
                    OrderId = 103,
                }));
            }

            var win = new WorkshopShellWindow(vm, api, store, events, app, () => Task.CompletedTask);
            ShowOffscreen(win);
            PumpUi();

            // Apply filter via WorkshopQuickSearchBar hiding order 103
            FrameworkElement? searchBar = FindVisualChildByName<FrameworkElement>(win, "WorkshopQuickSearchBar");
            AssertTrue(searchBar is not null, "WorkshopQuickSearchBar found");
            if (searchBar is TextBox sb)
            {
                sb.Focus();
                PumpUi();
                AssertTrue(sb.IsKeyboardFocused, "Workshop search box receives keyboard focus");
                TextBlock? ph = FindVisualChildByName<TextBlock>(sb, "SearchPlaceholder");
                if (ph is not null)
                {
                    Rect caret = sb.GetRectFromCharacterIndex(0);
                    Point phOrigin = ph.TranslatePoint(new Point(0, 0), sb);
                    double phLeft = phOrigin.X + ph.Padding.Left;
                    double delta = Math.Abs(caret.Left - phLeft);
                    Logs.Add($"[METRIC] Workshop SearchBar caretLeft={caret.Left:F2}px placeholderLeft={phLeft:F2}px delta={delta:F2}px");
                    AssertTrue(delta <= 4.0, $"Workshop SearchBar caret vs placeholder delta <= 4.0px (actual {delta:F2}px)");
                }
            }

            // Narrow by searching for PW-2026-000102 so urgent alert order 103 is hidden
            vm.QuickSearchText = "000102";
            PumpUi();

            ActiveFilterStrip? strip = FindVisualChildByName<ActiveFilterStrip>(win, "WorkshopFilterStrip");
            Border? hiddenBanner = strip is not null ? FindVisualChildByName<Border>(strip, "HiddenAlertBanner") : null;
            AssertTrue(strip is not null && hiddenBanner is not null && strip.Visibility == Visibility.Visible && hiddenBanner.Visibility == Visibility.Visible,
                $"HiddenAlertBanner becomes Visible when urgent alert order is hidden by filter (hiddenCount={vm.HiddenUrgentAlertCount}, stripVis={strip?.Visibility}, bannerVis={hiddenBanner?.Visibility})");
            SaveWindowPng(win, Path.Combine(outDir, "20-workshop-hidden-alert-light.png"));

            // Reveal hidden alerts via banner button
            if (hiddenBanner is not null)
            {
                Button? revealBtn = FindVisualChildren<Button>(hiddenBanner).FirstOrDefault();
                AssertTrue(revealBtn is not null, "Reveal button inside HiddenAlertBanner found");
                if (revealBtn is not null)
                {
                    InvokeButton(revealBtn);
                    PumpUi();
                }
            }
            AssertTrue(hiddenBanner is null || hiddenBanner.Visibility != Visibility.Visible,
                "Clicking Reveal hides HiddenAlertBanner and reveals urgent orders");

            ThemeManager.ApplyTheme(ThemeMode.Dark);
            PumpUi();
            CheckZeroSizedVisibleControls(win, "WorkshopShellWindow.Dark");
            SaveWindowPng(win, Path.Combine(outDir, "21-workshop-dark.png"));
            win.Close();
        }

        private static void CheckZeroSizedVisibleControls(DependencyObject root, string contextName)
        {
            int zeroCount = 0;
            foreach (FrameworkElement fe in FindVisualChildren<FrameworkElement>(root))
            {
                if (!fe.IsVisible)
                {
                    continue;
                }
                if ((fe is Button || fe is ToggleButton || fe is CheckBox || fe is TextBox || fe is ComboBox || fe is DataGrid) &&
                    (fe.ActualWidth <= 0 || fe.ActualHeight <= 0))
                {
                    zeroCount++;
                    Failures.Add($"[{_currentScope}/{contextName}] Zero-sized visible control: {fe.GetType().Name} Name='{fe.Name}' ({fe.ActualWidth}x{fe.ActualHeight})");
                }
            }
            Logs.Add($"[GEOMETRY] {contextName}: zeroSizedVisibleControls={zeroCount}");

            int checkedHeaders = 0;
            int clippedHeaders = 0;
            foreach (DataGridColumnHeader header in FindVisualChildren<DataGridColumnHeader>(root))
            {
                if (!header.IsVisible || header.ActualWidth <= 0)
                {
                    continue;
                }
                ContentPresenter? cp = FindVisualChild<ContentPresenter>(header);
                TextBlock? tb = cp is not null ? FindVisualChild<TextBlock>(cp) : null;
                if (cp is null || tb is null || !tb.IsVisible || string.IsNullOrWhiteSpace(tb.Text))
                {
                    continue;
                }
                double available = cp.ActualWidth > 0 ? cp.ActualWidth : tb.ActualWidth;
                if (available <= 0)
                {
                    continue;
                }
                checkedHeaders++;
                var ft = new FormattedText(
                    tb.Text,
                    CultureInfo.CurrentUICulture,
                    tb.FlowDirection,
                    new Typeface(tb.FontFamily, tb.FontStyle, tb.FontWeight, tb.FontStretch),
                    tb.FontSize,
                    Brushes.Black,
                    VisualTreeHelper.GetDpi(tb).PixelsPerDip);
                if (ft.WidthIncludingTrailingWhitespace > available + 1.5)
                {
                    clippedHeaders++;
                    Failures.Add($"[{_currentScope}/{contextName}] Clipped DataGridColumnHeader text '{tb.Text}': natural={ft.WidthIncludingTrailingWhitespace:F1}px > available={available:F1}px (headerWidth={header.ActualWidth:F1}px)");
                }
            }
            bool hasVisibleGrid = FindVisualChildren<DataGrid>(root).Any(g => g.IsVisible && g.ActualWidth > 0);
            if (hasVisibleGrid && checkedHeaders == 0)
            {
                Failures.Add($"[{_currentScope}/{contextName}] Visible DataGrid found but checkedHeaders=0.");
            }
            Logs.Add($"[GEOMETRY] {contextName}: checkedHeaders={checkedHeaders}, clippedColumnHeaders={clippedHeaders}");

            int untranslatedCount = 0;
            var rawKeyRegex = new System.Text.RegularExpressions.Regex(
                @"\b(Nas|Err|Status|Event|Role|Dropzone|Alert|Col|Btn|Admin|AdminSubTab|Filter|FilterOp|FilterErr|Report|Detail|CrossStats|NewRecord|HiddenAlert|ExportClient|SessionStatus|Kpi|Panel|Smb|Offline|Reason)_[a-zA-Z0-9_]{2,}\b",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            foreach (TextBlock tb in FindVisualChildren<TextBlock>(root))
            {
                if (!tb.IsVisible || string.IsNullOrWhiteSpace(tb.Text))
                {
                    continue;
                }
                var m = rawKeyRegex.Match(tb.Text);
                if (m.Success)
                {
                    untranslatedCount++;
                    Failures.Add($"[{_currentScope}/{contextName}] Untranslated localization key visible: '{tb.Text}' (matched '{m.Value}')");
                }
            }
            Logs.Add($"[GEOMETRY] {contextName}: untranslatedKeys={untranslatedCount}");
        }

        private static void CheckQuickAddOverflow(DataGrid? grid, QuickAddRowPresenter presenter, string contextName)
        {
            if (grid is null || !presenter.IsVisible)
            {
                return;
            }
            int overflowCount = 0;
            foreach (UIElement child in presenter.Children)
            {
                string key = QuickAddRowPresenter.GetTargetColumnKey(child);
                DataGridColumn? col = grid.Columns.FirstOrDefault(c => string.Equals(ColumnLayout.GetKey(c), key, StringComparison.Ordinal));
                if (col is null || col.Visibility != Visibility.Visible)
                {
                    continue;
                }
                if (child.DesiredSize.Width > col.ActualWidth + 1.5)
                {
                    overflowCount++;
                    Failures.Add($"[{_currentScope}/{contextName}] QuickAddRowPresenter child '{key}' desired={child.DesiredSize.Width:F1}px > column ActualWidth={col.ActualWidth:F1}px");
                }
            }
            AssertTrue(overflowCount == 0, $"{contextName} has zero clipped QuickAddRowPresenter cells (overflows={overflowCount})");
        }

        private static void AssertTrue(bool condition, string description)
        {
            if (condition)
            {
                Logs.Add($"[PASS] ({_currentScope}) {description}");
            }
            else
            {
                Failures.Add($"[FAIL] ({_currentScope}) {description}");
                Logs.Add($"[FAIL] ({_currentScope}) {description}");
            }
        }

        private static void WriteReport(string path)
        {
            var sb = new StringBuilder();
            sb.AppendLine("=== PrintWork Interactive WPF UI/UX & E2E Audit Report ===");
            sb.AppendLine($"Failures: {Failures.Count}");
            sb.AppendLine($"WPF DataBinding warnings: {BindingWarnings.Count}");
            sb.AppendLine();
            sb.AppendLine("--- Flow Assertions & Metrics ---");
            foreach (string line in Logs)
            {
                sb.AppendLine(line);
            }
            if (Failures.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("--- Failure Details ---");
                foreach (string fail in Failures)
                {
                    sb.AppendLine(fail);
                }
            }
            if (BindingWarnings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("--- Unique WPF DataBinding Warnings ---");
                foreach (string warn in BindingWarnings.Distinct())
                {
                    sb.AppendLine(warn);
                }
            }
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            Console.WriteLine(sb.ToString());
        }

        private static void InvokeButton(Button button)
        {
            var peer = new ButtonAutomationPeer(button);
            if (peer.GetPattern(PatternInterface.Invoke) is IInvokeProvider invokeProvider)
            {
                invokeProvider.Invoke();
                return;
            }
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        }

        private static Button? FindButtonByText(DependencyObject root, string text)
        {
            foreach (Button btn in FindVisualChildren<Button>(root))
            {
                if (btn.Content is string s && string.Equals(s.Trim(), text.Trim(), StringComparison.Ordinal))
                {
                    return btn;
                }
                foreach (TextBlock tb in FindVisualChildren<TextBlock>(btn))
                {
                    if (string.Equals(tb.Text.Trim(), text.Trim(), StringComparison.Ordinal))
                    {
                        return btn;
                    }
                }
            }
            return null;
        }

        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
            => FindVisualChildren<T>(parent).FirstOrDefault();

        private static T? FindVisualChildByName<T>(DependencyObject parent, string name) where T : FrameworkElement
            => FindVisualChildren<T>(parent).FirstOrDefault(el => string.Equals(el.Name, name, StringComparison.Ordinal));

        private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                if (child is T typed)
                {
                    yield return typed;
                }
                foreach (T nested in FindVisualChildren<T>(child))
                {
                    yield return nested;
                }
            }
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
            DateTime end = DateTime.UtcNow.AddMilliseconds(ms);
            while (DateTime.UtcNow < end)
            {
                PumpUi();
                Thread.Sleep(15);
            }
            PumpUi();
        }

        private static void WaitUntilWithPump(Func<bool> condition, int timeoutMs = 2000)
        {
            DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            PumpUi();
            while (!condition() && DateTime.UtcNow < end)
            {
                Thread.Sleep(15);
                PumpUi();
            }
            PumpUi();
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

        private static void VerifyPrinterTableRows(DataGrid grid)
        {
            var rows = FindVisualChildren<DataGridRow>(grid).Where(row => row.Item is PrinterRecord).Take(2).ToArray();
            AssertTrue(grid.FontSize == 13 && rows.Length == 2 && rows.All(row => Math.Abs(row.ActualHeight - 38) < 1),
                "Printer records use 13 DIP text and 38 DIP rows from the approved mockup");
            if (rows.Length == 0)
            {
                return;
            }

            var cells = FindVisualChildren<DataGridCell>(rows[0]).ToArray();
            AssertTrue(cells.Length > 0 && cells.All(cell =>
                cell.Padding == new Thickness(10, 0, 10, 0) && cell.ActualHeight >= rows[0].ActualHeight - 1),
                "Printer cells use 10 DIP horizontal padding and fill the record height");
        }

        private static Popup? FindOpenColumnFilter(FrameworkElement anchor)
        {
            foreach (PresentationSource source in PresentationSource.CurrentSources)
            {
                if (source.RootVisual is DependencyObject root &&
                    FindVisualChild<ColumnFilterPopup>(root)?.Parent is Popup { IsOpen: true } popup &&
                    ReferenceEquals(popup.PlacementTarget, anchor))
                {
                    return popup;
                }
            }
            return null;
        }

        private static void CapturePrinterColumnFilter(Window win, DataGrid grid, string pngPath,
            TableFilterEngine<PrinterRecord>? filterEngineToExercise = null)
        {
            var header = FindVisualChildren<DataGridColumnHeader>(grid).FirstOrDefault(candidate =>
                candidate.Column is not null && ColumnLayout.GetKey(candidate.Column) == "Name");
            var trigger = header is null ? null : FindVisualChildByName<Button>(header, "FilterTriggerBtn");
            AssertTrue(header is not null && trigger is { IsVisible: true }, "Printer name column exposes the filter trigger");
            if (header is null || trigger is null)
            {
                return;
            }

            InvokeButton(trigger);
            PumpUi();
            Popup? popup = FindOpenColumnFilter(trigger);
            AssertTrue(popup?.Child is ColumnFilterPopup { ActualWidth: 282 },
                "Printer name filter opens anchored to its clicked header at the mockup width");
            if (popup?.Child is not ColumnFilterPopup filter)
            {
                return;
            }
            SaveWindowPng(win, pngPath, popup);
            if (filterEngineToExercise is null)
            {
                popup.IsOpen = false;
                PumpUi();
                return;
            }

            var sortButton = filter.FindName("SortDescendingButton") as Button;
            var applyButton = filter.FindName("ApplyColumnButton") as Button;
            AssertTrue(sortButton is { IsVisible: true } && applyButton is { IsVisible: true },
                "Printer filter exposes descending sort and Apply");
            if (sortButton is null || applyButton is null)
            {
                popup.IsOpen = false;
                return;
            }

            string[] originalNames = grid.Items.OfType<PrinterRecord>().Select(item => item.Name).ToArray();
            InvokeButton(sortButton);
            PumpUi();
            AssertTrue(grid.Items.OfType<PrinterRecord>().Select(item => item.Name).SequenceEqual(originalNames),
                "Changing the popup sort waits for Apply");
            InvokeButton(applyButton);
            PumpUi();
            AssertTrue(!popup.IsOpen && header.Column.SortDirection == System.ComponentModel.ListSortDirection.Descending &&
                grid.Items.OfType<PrinterRecord>().Select(item => item.Name)
                    .SequenceEqual(originalNames.OrderByDescending(name => name, StringComparer.CurrentCulture)),
                "Applying the popup sort orders rows descending and updates the header arrow");

            InvokeButton(trigger);
            PumpUi();
            var clearButton = filter.FindName("ClearColumnButton") as Button;
            if (clearButton is not null)
            {
                InvokeButton(clearButton);
                PumpUi();
            }
            AssertTrue(!popup.IsOpen && header.Column.SortDirection is null &&
                grid.Items.OfType<PrinterRecord>().Select(item => item.Name).SequenceEqual(originalNames),
                "Clear removes the column sort and restores the original row order");

            if (clearButton is not null && originalNames.Length > 1)
            {
                string retained = originalNames[0];
                filterEngineToExercise.SetColumnFilter(new ColumnFilterCriterion
                {
                    ColumnKey = "Name",
                    HasChecklistFilter = true,
                    SelectedChecklistValues = new HashSet<string>(StringComparer.Ordinal)
                    {
                        VietnameseTextNormalizer.Normalize(retained),
                    },
                });
                filterEngineToExercise.QuickSearchText = retained;
                PumpUi();
                InvokeButton(trigger);
                PumpUi();
                InvokeButton(sortButton);
                InvokeButton(applyButton);
                PumpUi();
                filterEngineToExercise.QuickSearchText = string.Empty;
                PumpUi();
                AssertTrue(
                    grid.Items.OfType<PrinterRecord>().Select(item => item.Name).SequenceEqual(new[] { retained }),
                    "Applying sort keeps the existing checklist after the other search is cleared");
                InvokeButton(trigger);
                PumpUi();
                InvokeButton(clearButton);
                PumpUi();
            }
        }

        private static void SaveWindowPng(Window win, string pngPath, Popup? popup = null)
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
                    DrawVisual(dc, root, new Rect(margin.Left, margin.Top, width, height));
                }
                if (popup is not null)
                {
                    if (root is null || popup is not
                        { IsOpen: true, Child: FrameworkElement contents, PlacementTarget: FrameworkElement anchor } ||
                        !root.IsAncestorOf(anchor) || contents.ActualWidth <= 0 || contents.ActualHeight <= 0)
                    {
                        throw new InvalidOperationException("Cannot capture a closed or unanchored popup.");
                    }

                    // The offscreen audit renders the Popup's separate WPF surface over its real anchor.
                    Point origin = anchor.TranslatePoint(
                        new Point(popup.HorizontalOffset, anchor.ActualHeight + popup.VerticalOffset), root);
                    double left = Math.Max(0, Math.Min(origin.X, width - contents.ActualWidth));
                    double top = Math.Max(0, Math.Min(origin.Y, height - contents.ActualHeight));
                    DrawVisual(dc, contents, new Rect(left + margin.Left, top + margin.Top, contents.ActualWidth, contents.ActualHeight));
                }
            }
            var rtb = new RenderTargetBitmap(pxW, pxH, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = new FileStream(pngPath, FileMode.Create, FileAccess.Write, FileShare.None);
            encoder.Save(fs);
        }

        private static void DrawVisual(DrawingContext dc, Visual visual, Rect bounds)
        {
            var brush = new VisualBrush(visual)
            {
                Stretch = Stretch.None,
                AlignmentX = AlignmentX.Left,
                AlignmentY = AlignmentY.Top,
            };
            dc.DrawRectangle(brush, null, bounds);
        }

        private sealed class BindingWarningListener : TraceListener
        {
            public override void Write(string? message)
            {
                if (!string.IsNullOrWhiteSpace(message))
                {
                    BindingWarnings.Add($"[{_currentScope}] {message!.Trim()}");
                }
            }

            public override void WriteLine(string? message)
            {
                if (!string.IsNullOrWhiteSpace(message))
                {
                    BindingWarnings.Add($"[{_currentScope}] {message!.Trim()}");
                }
            }
        }

        private sealed class AuditHttpHandler : HttpMessageHandler
        {
            private long _nextOrderId = 200;
            private long _nextPrinterId = 10;
            private long _nextMaterialId = 30;
            private readonly Dictionary<long, List<long>> _printerMaterials = new();
            private readonly Dictionary<long, string> _matrixTokens = new();

            public bool ForbidAdminEndpoints { get; set; }
            public int ForbiddenAdminHits { get; private set; }
            public int SeenRequests { get; private set; }
            public int CompletionRequests { get; private set; }
            public Task? CompletionGate { get; set; }

            public void ReportWorkshopFileReady(long orderId)
            {
                DualNasStatus nas = _orders.Single(order => order.Id == orderId).NasStatus;
                nas.Ds918 = "ready";
                nas.Ds918CheckedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }

            private readonly List<PrinterRecord> _printers = new()
            {
                new PrinterRecord { Id = 1, Code = "TAIMES", Name = "Taimes C8 3.2m", MaxWidthMm = 3200, Active = true, ReadToken = "initial", DeleteAction = "archived", SortOrder = 1 },
                new PrinterRecord { Id = 2, Code = "WIT", Name = "WitColor 1.6m", MaxWidthMm = 1600, Active = true, ReadToken = "initial", DeleteAction = "archived", SortOrder = 2 },
            };

            private readonly List<SimpleCatalogRecord> _materials = new()
            {
                new SimpleCatalogRecord { Id = 10, Name = "Hiflex 3.2m", Active = true, ReadToken = "initial", DeleteAction = "archived", SortOrder = 1 },
                new SimpleCatalogRecord { Id = 11, Name = "Decal PP", Active = true, ReadToken = "initial", DeleteAction = "archived", SortOrder = 2 },
            };

            private readonly List<SimpleCatalogRecord> _postProcesses = new()
            {
                new SimpleCatalogRecord { Id = 20, Name = "Can mang", Active = true, ReadToken = "initial", DeleteAction = "archived", SortOrder = 1 },
                new SimpleCatalogRecord { Id = 21, Name = "Dong khoen", Active = true, ReadToken = "initial", DeleteAction = "archived", SortOrder = 2 },
            };

            private readonly List<OrderListItemResponse> _orders = new()
            {
                new OrderListItemResponse
                {
                    Id = 101, Code = "PW-2026-000101", CustomerName = "Cong ty Truong Thinh",
                    AssigneeUsername = "dieuphoi01", AssigneeDisplayName = "Dieu phoi 01",
                    PerformerUsername = "tho01", PerformerDisplayName = "Tho In 01",
                    ReceivedDate = "2026-11-23", PrinterId = 1, PrinterCode = "TAIMES", PrinterName = "Taimes C8 3.2m",
                    MaterialId = 10, MaterialName = "Hiflex 3.2m", WidthMm = 3000, HeightMm = 2000, Quantity = 4, AreaMm2 = 24_000_000,
                    DimUnit = "m", AreaUnit = "m2", PathSourceType = "dropzone", FileRelPath = "2026-11-23/PW-2026-000101_v1_banner.tif",
                    FileVersion = 1, PublishedAt = 1795300000000, FilePublishedAt = 1795300000000, Status = "pending", Revision = 2,
                    ExpectedDeliveryAt = 1796266800,
                    NasStatus = new DualNasStatus { Ds923 = "ready", Ds918 = "ready" },
                },
                new OrderListItemResponse
                {
                    Id = 102, Code = "PW-2026-000102", CustomerName = "Cua hang Hoa Mai",
                    AssigneeUsername = "dieuphoi01", AssigneeDisplayName = "Dieu phoi 01",
                    PerformerUsername = "tho01", PerformerDisplayName = "Tho In 01",
                    ReceivedDate = "2026-11-23", PrinterId = 2, PrinterCode = "WIT", PrinterName = "WitColor 1.6m",
                    MaterialId = 11, MaterialName = "Decal PP", WidthMm = 800, HeightMm = 1800, Quantity = 10, AreaMm2 = 14_400_000,
                    DimUnit = "cm", AreaUnit = "m2", PathSourceType = "dropzone", FileRelPath = "2026-11-23/PW-2026-000102_v1_standee.tif",
                    FileVersion = 1, PublishedAt = 1795300100000, FilePublishedAt = 1795300100000, Status = "done", SeenAt = 1795300200000, Revision = 3,
                    NasStatus = new DualNasStatus { Ds923 = "ready", Ds918 = "syncing" },
                },
                new OrderListItemResponse
                {
                    Id = 103, Code = "PW-2026-000103", CustomerName = "Noi that Minh Phat",
                    AssigneeUsername = "dieuphoi02", AssigneeDisplayName = "Dieu phoi 02",
                    PerformerUsername = "tho01", PerformerDisplayName = "Tho In 01",
                    ReceivedDate = "2026-11-23", PrinterId = 1, PrinterCode = "TAIMES", PrinterName = "Taimes C8 3.2m",
                    MaterialId = 10, MaterialName = "Hiflex 3.2m", WidthMm = 2500, HeightMm = 4000, Quantity = 3, AreaMm2 = 30_000_000,
                    DimUnit = "m", AreaUnit = "m2", PathSourceType = "dropzone", FileRelPath = "2026-11-23/PW-2026-000103_v2_backdrop.tif",
                    FileVersion = 2, PublishedAt = 1795300150000, FilePublishedAt = 1795300150000, Status = "pending", SeenAt = null, Revision = 4,
                    ExpectedDeliveryAt = 1796353200,
                    NasStatus = new DualNasStatus { Ds923 = "ready", Ds918 = "ready" },
                },
            };

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string path = request.RequestUri?.AbsolutePath ?? "/";
                string method = request.Method.Method;
                string body = request.Content is not null ? await request.Content.ReadAsStringAsync() : string.Empty;

                if (path == "/api/health")
                {
                    return JsonOk(new HealthResponse { DeploymentId = Guid.Parse(LoginFixtureDeploymentId) });
                }

                if (method == "POST" && path == "/api/auth/login")
                {
                    var loginResp = new LoginResponse
                    {
                        Token = "audit-token",
                        ExpiresAt = DateTimeOffset.UtcNow.AddHours(8).ToUnixTimeMilliseconds(),
                        SessionId = 1,
                        DeploymentId = Guid.Parse(LoginFixtureDeploymentId),
                        Actor = new ActorInfo { Username = "quanly01", DisplayName = "Nguyen Van Quan Ly", RoleCode = "manager" },
                    };
                    return JsonOk(loginResp);
                }

                if (path == "/api/version")
                {
                    return JsonRaw("{\"latest_version\":\"1.0.0\",\"min_supported_version\":\"1.0.0-rc.1\",\"filename\":\"PrintWork-Setup-1.0.0-x64.exe\",\"download_url\":\"/api/updates/PrintWork-Setup-1.0.0-x64.exe\",\"sha256\":\"" + new string('a', 64) + "\",\"signature\":\"SIG\",\"release_notes\":\"Demo\"}");
                }

                if (path == "/api/catalogs/printers")
                {
                    if (method == "POST")
                    {
                        var doc = JsonDocument.Parse(body).RootElement;
                        var p = new PrinterRecord
                        {
                            Id = _nextPrinterId++,
                            Code = doc.GetProperty("code").GetString() ?? "NEW",
                            Name = doc.GetProperty("name").GetString() ?? "New Printer",
                            MaxWidthMm = doc.GetProperty("max_width_mm").GetUInt32(),
                            Active = true,
                            ReadToken = Guid.NewGuid().ToString("N"),
                            DeleteAction = "hard_deleted",
                            SortOrder = _printers.Count + 1,
                        };
                        _printers.Add(p);
                        return JsonOk(p);
                    }
                    return JsonOk(new { items = _printers });
                }

                if (path.StartsWith("/api/catalogs/printers/", StringComparison.Ordinal) && path.EndsWith("/materials", StringComparison.Ordinal))
                {
                    long printerId = long.Parse(path.Split('/')[4], CultureInfo.InvariantCulture);
                    if (!_printerMaterials.TryGetValue(printerId, out List<long>? ids))
                    {
                        ids = new List<long> { 10, 11 };
                        _printerMaterials[printerId] = ids;
                        _matrixTokens[printerId] = "initial";
                    }
                    if (method == "PUT")
                    {
                        JsonElement doc = JsonDocument.Parse(body).RootElement;
                        if (doc.GetProperty("expected_token").GetString() != _matrixTokens[printerId])
                        {
                            return CatalogConflict();
                        }
                        ids = doc.GetProperty("material_ids").EnumerateArray().Select(id => id.GetInt64()).ToList();
                        _printerMaterials[printerId] = ids;
                        _matrixTokens[printerId] = Guid.NewGuid().ToString("N");
                    }
                    return JsonOk(new { material_ids = ids, read_token = _matrixTokens[printerId] });
                }

                if (path == "/api/catalogs/materials")
                {
                    if (method == "POST")
                    {
                        JsonElement doc = JsonDocument.Parse(body).RootElement;
                        var material = new SimpleCatalogRecord
                        {
                            Id = _nextMaterialId++, Name = doc.GetProperty("name").GetString() ?? string.Empty,
                            Active = true, ReadToken = Guid.NewGuid().ToString("N"), DeleteAction = "hard_deleted",
                        };
                        _materials.Add(material);
                        return JsonOk(material);
                    }
                    foreach (SimpleCatalogRecord material in _materials)
                    {
                        material.DeleteAction = _printerMaterials.Values.Any(ids => ids.Contains(material.Id)) ? "archived" : "hard_deleted";
                    }
                    return JsonOk(new { items = _materials });
                }

                if (path == "/api/catalogs/post-processes")
                {
                    return JsonOk(new { items = _postProcesses });
                }

                if (path == "/api/dropzone/files")
                {
                    return JsonRaw("{\"items\":[{\"rel_path\":\"Taimes/banner_tet_2026.tif\",\"size_bytes\":52428800,\"modified_at\":1795300000000,\"state\":\"ready\",\"attached_order_code\":null}]}");
                }

                if ((path == "/api/orders" || path == "/api/order-statistics") && method == "GET")
                {
                    return JsonOk(new { items = _orders, next_cursor = (string?)null });
                }

                if ((path == "/api/orders/manual" || path == "/api/orders") && method == "POST")
                {
                    var doc = JsonDocument.Parse(body).RootElement;
                    long id = _nextOrderId++;
                    long printerId = doc.TryGetProperty("printer_id", out var pEl) && pEl.ValueKind == JsonValueKind.Number ? pEl.GetInt64() : 1;
                    long materialId = doc.TryGetProperty("material_id", out var mEl) && mEl.ValueKind == JsonValueKind.Number ? mEl.GetInt64() : 10;
                    var printer = _printers.FirstOrDefault(p => p.Id == printerId) ?? _printers[0];
                    var mat = _materials.FirstOrDefault(m => m.Id == materialId) ?? _materials[0];
                    var created = new OrderListItemResponse
                    {
                        Id = id,
                        Code = $"PW-2026-{id:D6}",
                        CustomerName = doc.TryGetProperty("customer_name", out var cEl) ? cEl.GetString() ?? "" : "",
                        ReceivedDate = doc.TryGetProperty("received_date", out var dEl) ? dEl.GetString() ?? "2026-11-24" : "2026-11-24",
                        PrinterId = printer.Id,
                        PrinterCode = printer.Code,
                        PrinterName = printer.Name,
                        MaterialId = mat.Id,
                        MaterialName = mat.Name,
                        PerformerUsername = doc.TryGetProperty("performer_username", out var uEl) ? uEl.GetString() : null,
                        PerformerDisplayName = "Tho In 01",
                        AssigneeUsername = "quanly01",
                        AssigneeDisplayName = "Nguyen Van Quan Ly",
                        WidthMm = 1000,
                        HeightMm = 1000,
                        Quantity = 1,
                        AreaMm2 = 1_000_000,
                        DimUnit = "m",
                        AreaUnit = "m2",
                        Status = "pending",
                        PublishedAt = null,
                        Revision = 1,
                        NasStatus = new DualNasStatus { Ds923 = "in_dropzone", Ds918 = "in_dropzone" },
                    };
                    _orders.Insert(0, created);
                    return JsonOk(new OrderDetailResponse { Order = created, PostProcessIds = new List<long>(), FileVersions = new List<OrderFileVersionRecord>(), Events = new List<OrderEventRecord>(), NasStatus = created.NasStatus });
                }

                if (path.StartsWith("/api/orders/", StringComparison.Ordinal) && path.EndsWith("/seen", StringComparison.Ordinal))
                {
                    SeenRequests++;
                    return JsonRaw("{\"order_id\":101,\"file_version\":1,\"seen_at\":1795300500000,\"revision\":2,\"ignored_stale\":false,\"newly_marked\":true}");
                }

                if (path == "/api/dropzone/files/thumbnail" ||
                    (path.StartsWith("/api/orders/", StringComparison.Ordinal) && path.EndsWith("/thumbnail", StringComparison.Ordinal)))
                {
                    var imgResp = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(CreateJpegBytes(320, 200)),
                    };
                    imgResp.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
                    return imgResp;
                }

                if (path.StartsWith("/api/orders/", StringComparison.Ordinal))
                {
                    string[] segs = path.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                    if (segs.Length >= 3 && long.TryParse(segs[2], out long oid))
                    {
                        OrderListItemResponse row = _orders.FirstOrDefault(o => o.Id == oid) ?? _orders[0];
                        if (method == "POST" && segs.Length == 4 && segs[3] == "complete")
                        {
                            CompletionRequests++;
                            if (CompletionGate is { } gate)
                            {
                                await gate.ConfigureAwait(false);
                            }
                            row.Status = "done";
                            row.Revision++;
                        }
                        if (method == "PATCH" || method == "PUT")
                        {
                            var doc = JsonDocument.Parse(body).RootElement;
                            if (doc.TryGetProperty("width_mm", out var w)) row.WidthMm = w.GetInt64();
                            if (doc.TryGetProperty("height_mm", out var h)) row.HeightMm = h.GetInt64();
                            if (doc.TryGetProperty("quantity", out var q)) row.Quantity = q.GetInt64();
                            row.AreaMm2 = (row.WidthMm ?? 0) * (row.HeightMm ?? 0) * (row.Quantity ?? 0);
                            row.Revision++;
                        }
                        return JsonOk(new OrderDetailResponse
                        {
                            Order = row,
                            PostProcessIds = new List<long> { 20 },
                            FileVersions = new List<OrderFileVersionRecord>(),
                            Events = new List<OrderEventRecord> { new() { EventType = "created", ActorDisplayName = "Nguyen Van Quan Ly", CreatedAt = 1795300000000 } },
                            NasStatus = row.NasStatus,
                        });
                    }
                }

                if (path == "/api/reports/monthly")
                {
                    return JsonRaw("{\"year_month\":\"2026-11\",\"live_total_orders\":12,\"live_total_area_mm2\":148500000,\"reports\":[{\"id\":1,\"revision_no\":1,\"created_by_display_name\":\"Quan ly 01\",\"total_orders\":10,\"total_area_mm2\":120000000,\"created_at\":1795250000000,\"has_post_finalize_changes\":true}],\"live_items\":[{\"order_code\":\"PW-2026-000102\",\"customer_name\":\"Cua hang Hoa Mai\",\"performer_display_name\":\"Tho In 01\",\"printer_name\":\"WitColor 1.6m\",\"material_name\":\"Decal PP\",\"width_mm\":800,\"height_mm\":1800,\"quantity\":10,\"area_mm2\":14400000,\"done_at\":1795300200000}]}");
                }

                if (ForbidAdminEndpoints && path.StartsWith("/api/admin/", StringComparison.Ordinal))
                {
                    ForbiddenAdminHits++;
                    return new HttpResponseMessage(HttpStatusCode.Forbidden)
                    {
                        Content = new StringContent("{\"error_code\":\"forbidden_role\",\"message\":\"forbidden\"}", Encoding.UTF8, "application/json"),
                    };
                }

                if (path == "/api/admin/settings")
                {
                    return JsonRaw("{\"file_retention_days\":14}");
                }

                if (path == "/api/admin/sessions")
                {
                    return JsonRaw("{\"items\":[{\"id\":1,\"username\":\"quanly01\",\"display_name\":\"Quan ly 01\",\"role_code\":\"manager\",\"device_id\":\"PC-QUANLY-01\",\"created_at\":1795300000000,\"expires_at\":1795343200000,\"revoked_at\":null,\"revoked_by\":null}]}");
                }

                return JsonRaw("{}");
            }

            private static HttpResponseMessage CatalogConflict() => new(HttpStatusCode.Conflict)
            {
                Content = new StringContent("{\"error_code\":\"catalog_stale\",\"message\":\"Catalog changed.\"}", Encoding.UTF8, "application/json"),
            };

            private static HttpResponseMessage JsonOk(object payload)
                => JsonRaw(JsonSerializer.Serialize(payload, ApiClient.JsonOptions));

            private static HttpResponseMessage JsonRaw(string json) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }

        private sealed class AuditSmbProbe : ILocalSmbProbe
        {
            public LocalSmbCheckResult Result { get; set; } = LocalSmbCheckResult.Exists;
            public Task<LocalSmbCheckResult> CheckFileExistsAsync(string? relPath, TimeSpan? timeout = null, CancellationToken ct = default)
                => Task.FromResult(Result);
            public bool OpenInExplorer(string? relPath) => true;
            public Task<bool> OpenInExplorerAsync(string? relPath, CancellationToken ct = default) => Task.FromResult(true);
            public string? BuildUncPath(string? relPath) => @"\\192.168.1.10\SanXuat\" + (relPath ?? string.Empty);
        }
    }
}
