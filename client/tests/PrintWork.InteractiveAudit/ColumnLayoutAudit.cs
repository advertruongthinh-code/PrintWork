using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PrintWork.Core.Services;
using PrintWork.Desktop.Controls;
using PrintWork.Desktop.Views;

namespace InteractiveAudit
{
    internal static class ColumnLayoutAudit
    {
        private const string GridPrefix = "office.orders";
        private const string FixedKey = GridPrefix + ".Fixed";
        private const string FillKey = GridPrefix + ".Fill";
        private const string OtherGridKey = "workshop.orders.Code";
        private const string LegacyKey = "office.0";

        internal static void Run(string tempDirectory, Action<bool, string> assert)
        {
            var store = new LocalConfigStore(tempDirectory);
            UiPreferences preferences = store.LoadUiPreferences();
            preferences.ColumnWidths[LegacyKey] = 200;
            preferences.ColumnLayouts[OtherGridKey] = new ColumnLayoutEntry { Width = 130 };
            store.SaveUiPreferences(preferences);

            var grid = new AuditGrid { AutoGenerateColumns = false };
            var fixedColumn = new DataGridTextColumn { Header = "Fixed", Width = 120 };
            var fillColumn = new DataGridTextColumn { Header = "Fill", Width = new DataGridLength(1, DataGridLengthUnitType.Star) };
            ColumnLayout.SetKey(fixedColumn, "Fixed");
            ColumnLayout.SetKey(fillColumn, "Fill");
            grid.Columns.Add(fixedColumn);
            grid.Columns.Add(fillColumn);

            using var persistence = DataGridColumnPersistence.Attach(grid, GridPrefix, store);
            var window = new Window { Content = grid, Width = 400, Height = 220, ShowInTaskbar = false, Left = -32000 };
            try
            {
                window.Show();
                window.Width += 50;
                fixedColumn.Width = 140;
                window.UpdateLayout();
                ResizeColumn(grid, fixedColumn, canceled: true);
                PumpDispatcher(550);
                assert(store.LoadUiPreferences().ColumnLayouts.Count == 1,
                    "Automatic layout and canceled resize leave saved column preferences alone");

                ResizeColumn(grid, fixedColumn, canceled: false);
                grid.Reorder(fillColumn, 0);
                window.Content = null;
                PumpDispatcher(50);
                preferences = store.LoadUiPreferences();
                assert(preferences.ColumnLayouts.TryGetValue(FixedKey, out ColumnLayoutEntry fixedLayout) && fixedLayout.Width == 172,
                    "Completed thumb resize is saved when the grid unloads during the debounce");
                assert(preferences.ColumnLayouts.TryGetValue(FillKey, out ColumnLayoutEntry fillLayout) && fillLayout.DisplayIndex == 0 && fillLayout.Width == 0,
                    "Pending reorder is saved and the star column retains its sizing mode");

                window.Content = grid;
                PumpDispatcher(50);
                assert(fixedColumn.Width.Value == 172 && fillColumn.DisplayIndex == 0 && fillColumn.Width.IsStar,
                    "Reload preserves the user's column layout");
                grid.Reorder(fillColumn, 1);
                DataGridColumnPersistence.ResetColumns(grid, GridPrefix, store);
                PumpDispatcher(550);
                preferences = store.LoadUiPreferences();
                assert(fixedColumn.Width.Value == 120 && fixedColumn.DisplayIndex == 0 && fillColumn.Width.IsStar,
                    "Reset restores the default width and display order");
                assert(preferences.ColumnLayouts.Count == 1 && preferences.ColumnLayouts.ContainsKey(OtherGridKey) &&
                    preferences.ColumnWidths.TryGetValue(LegacyKey, out double legacyWidth) && legacyWidth == 200,
                    "Reset cancels pending saves and preserves unrelated and legacy preferences");
            }
            finally
            {
                window.Close();
            }

            RunFrozenQuickAddClipAudit(assert);
            RunWave7VisibilityAudit(tempDirectory, assert);
        }

        private static void RunWave7VisibilityAudit(string tempDirectory, Action<bool, string> assert)
        {
            var store = new LocalConfigStore(tempDirectory);
            bool isManager = true;
            var grid = new AuditGrid { AutoGenerateColumns = false };
            var codeCol = new DataGridTextColumn { Header = "Code", Width = 110 };
            var customerCol = new DataGridTextColumn { Header = "Customer", Width = 120 };
            var printerCol = new DataGridTextColumn { Header = "Printer", Width = 120 };
            var zoneCol = new DataGridTextColumn { Header = "LastNetworkZone", Width = 120 };
            ColumnLayout.SetKey(codeCol, "Code");
            ColumnLayout.SetKey(customerCol, "Customer");
            ColumnLayout.SetKey(printerCol, "Printer");
            ColumnLayout.SetKey(zoneCol, "LastNetworkZone");
            grid.Columns.Add(codeCol);
            grid.Columns.Add(customerCol);
            grid.Columns.Add(printerCol);
            grid.Columns.Add(zoneCol);
            grid.ColumnHeaderStyle = (Style)Application.Current.FindResource("AccessDataGridColumnHeaderStyle");

            var anchor = new Button { Content = "Columns" };
            var panel = new DockPanel();
            DockPanel.SetDock(anchor, Dock.Top);
            panel.Children.Add(anchor);
            panel.Children.Add(grid);

            using IDisposable persistence = DataGridColumnPersistence.Attach(grid, "office.orders", store, canShowSource: () => isManager);
            var win = new Window { Content = panel, Width = 520, Height = 220, ShowInTaskbar = false, Left = -32000 };
            try
            {
                win.Show();
                PumpDispatcher(50);
                assert(zoneCol.Visibility == Visibility.Visible, "Manager sees LastNetworkZone column");

                DataGridColumnHeader? header = FindHeader(grid, codeCol);
                assert(header?.Focusable == true, "Column header can receive keyboard focus");
                PresentationSource? headerSource = header is null ? null : PresentationSource.FromVisual(header);
                assert(headerSource is not null, "Column header has a WPF input source");
                if (header is not null && headerSource is not null)
                {
                    header.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, headerSource, 0, Key.Apps)
                    {
                        RoutedEvent = Keyboard.PreviewKeyDownEvent,
                    });
                    PumpDispatcher(50);
                    assert(header.ContextMenu?.IsOpen == true, "Menu key opens the column picker from the header");
                    if (header.ContextMenu is { } keyboardMenu)
                    {
                        keyboardMenu.IsOpen = false;
                    }
                }

                // Open column picker and toggle Printer off
                DataGridColumnPersistence.OpenColumnPicker(grid, anchor);
                PumpDispatcher(50);
                ContextMenu? menu = anchor.ContextMenu;
                MenuItem? codeItem = menu?.Items.OfType<MenuItem>().FirstOrDefault(m => string.Equals(m.Header?.ToString(), "Code", StringComparison.Ordinal));
                MenuItem? printerItem = menu?.Items.OfType<MenuItem>().FirstOrDefault(m => string.Equals(m.Header?.ToString(), "Printer", StringComparison.Ordinal));
                assert(codeItem is not null && !codeItem.IsEnabled, "Protected Code column is disabled in column picker");
                assert(printerItem is not null && printerItem.IsEnabled, "Printer column is toggleable in column picker");
                if (printerItem is not null)
                {
                    printerItem.IsChecked = false;
                    printerItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                }
                if (menu is not null)
                {
                    menu.IsOpen = false;
                }
                PumpDispatcher(500);
                UiPreferences prefs = store.LoadUiPreferences();
                assert(printerCol.Visibility == Visibility.Collapsed &&
                    prefs.ColumnLayoutSchemaVersion == 3 &&
                    prefs.ColumnLayouts.TryGetValue("office.orders.Printer", out ColumnLayoutEntry? pEntry) &&
                    pEntry.IsVisible == false,
                    "Column visibility change persists with schema v3");

                // Opening QuickAdd forces Customer column visible
                customerCol.Visibility = Visibility.Collapsed;
                InlineCreateBehavior.SetIsEnabled(grid, true);
                InlineCreateBehavior.SetIsRowOpen(grid, true);
                PumpDispatcher(50);
                assert(customerCol.Visibility == Visibility.Visible, "Quick-add row forces required Customer column visible");

                // Reset restores defaults on the active attached persistence
                DataGridColumnPersistence.ResetColumns(grid, "office.orders", store);
                PumpDispatcher(50);
                assert(printerCol.Visibility == Visibility.Visible, "Reset restores hidden Printer column visibility");

                // Non-manager hides LastNetworkZone without overwriting manager preference
                isManager = false;
                win.Content = null;
                persistence.Dispose();
                PumpDispatcher(30);
                using (DataGridColumnPersistence.Attach(grid, "office.orders", store, canShowSource: () => isManager))
                {
                    win.Content = panel;
                    PumpDispatcher(50);
                    assert(zoneCol.Visibility == Visibility.Collapsed, "Non-manager hides LastNetworkZone column");
                }
            }
            finally
            {
                win.Close();
            }

            RunOrderStatisticsProtectedColumnsAudit(tempDirectory, assert);
        }

        private static void RunOrderStatisticsProtectedColumnsAudit(string tempDirectory, Action<bool, string> assert)
        {
            var store = new LocalConfigStore(tempDirectory);
            var grid = new AuditGrid { AutoGenerateColumns = false };
            var codeCol = new DataGridTextColumn { Header = "Code", Width = 120 };
            var customerCol = new DataGridTextColumn { Header = "Customer", Width = 140 };
            var printerCol = new DataGridTextColumn { Header = "Printer", Width = 120 };
            var materialCol = new DataGridTextColumn { Header = "Material", Width = 120 };
            ColumnLayout.SetKey(codeCol, "Code");
            ColumnLayout.SetKey(customerCol, "Customer");
            ColumnLayout.SetKey(printerCol, "Printer");
            ColumnLayout.SetKey(materialCol, "Material");
            grid.Columns.Add(codeCol);
            grid.Columns.Add(customerCol);
            grid.Columns.Add(printerCol);
            grid.Columns.Add(materialCol);

            var anchor = new Button { Content = "StatsColumns" };
            var panel = new DockPanel();
            DockPanel.SetDock(anchor, Dock.Top);
            panel.Children.Add(anchor);
            panel.Children.Add(grid);

            using IDisposable persistence = DataGridColumnPersistence.Attach(grid, "admin.order-statistics", store);
            var win = new Window { Content = panel, Width = 540, Height = 220, ShowInTaskbar = false, Left = -32000 };
            try
            {
                win.Show();
                PumpDispatcher(50);
                DataGridColumnPersistence.OpenColumnPicker(grid, anchor);
                PumpDispatcher(50);
                ContextMenu? menu = anchor.ContextMenu;
                MenuItem? codeItem = menu?.Items.OfType<MenuItem>().FirstOrDefault(m => string.Equals(m.Header?.ToString(), "Code", StringComparison.Ordinal));
                MenuItem? printerItem = menu?.Items.OfType<MenuItem>().FirstOrDefault(m => string.Equals(m.Header?.ToString(), "Printer", StringComparison.Ordinal));
                MenuItem? materialItem = menu?.Items.OfType<MenuItem>().FirstOrDefault(m => string.Equals(m.Header?.ToString(), "Material", StringComparison.Ordinal));
                MenuItem? customerItem = menu?.Items.OfType<MenuItem>().FirstOrDefault(m => string.Equals(m.Header?.ToString(), "Customer", StringComparison.Ordinal));
                assert(codeItem is not null && !codeItem.IsEnabled, "admin.order-statistics protects Code column in column picker");
                assert(printerItem is not null && !printerItem.IsEnabled, "admin.order-statistics protects Printer column in column picker");
                assert(materialItem is not null && !materialItem.IsEnabled, "admin.order-statistics protects Material column in column picker");
                assert(customerItem is not null && customerItem.IsEnabled, "admin.order-statistics allows toggling Customer column");
                if (menu is not null)
                {
                    menu.IsOpen = false;
                }
            }
            finally
            {
                win.Close();
            }
        }

        private static void RunFrozenQuickAddClipAudit(Action<bool, string> assert)
        {
            var grid = new DataGrid
            {
                AutoGenerateColumns = false,
                Width = 360,
                Height = 200,
                FrozenColumnCount = 2,
            };
            var c1 = new DataGridTextColumn { Header = "C1", Width = 110 };
            var c2 = new DataGridTextColumn { Header = "C2", Width = 110 };
            var c3 = new DataGridTextColumn { Header = "C3", Width = 180 };
            var c4 = new DataGridTextColumn { Header = "C4", Width = 180 };
            ColumnLayout.SetKey(c1, "C1");
            ColumnLayout.SetKey(c2, "C2");
            ColumnLayout.SetKey(c3, "C3");
            ColumnLayout.SetKey(c4, "C4");
            grid.Columns.Add(c1);
            grid.Columns.Add(c2);
            grid.Columns.Add(c3);
            grid.Columns.Add(c4);

            var presenter = new QuickAddRowPresenter();
            var frozenEditor = new TextBox { Text = "Frozen" };
            var scrollEditor = new TextBox { Text = "Scrollable" };
            QuickAddRowPresenter.SetTargetColumnKey(frozenEditor, "C1");
            QuickAddRowPresenter.SetTargetColumnKey(scrollEditor, "C3");
            presenter.Children.Add(frozenEditor);
            presenter.Children.Add(scrollEditor);
            InlineCreateBehavior.SetRowContent(grid, presenter);
            InlineCreateBehavior.SetIsEnabled(grid, true);
            InlineCreateBehavior.SetIsRowOpen(grid, true);

            var style = Application.Current.TryFindResource("InlineCreateDataGridStyle") as Style;
            if (style is not null)
            {
                grid.Style = style;
            }
            grid.ItemsSource = new[] { new object() };

            var win = new Window { Content = grid, Width = 380, Height = 240, ShowInTaskbar = false, Left = -32000 };
            try
            {
                win.Show();
                PumpDispatcher(80);
                ScrollViewer? sv = FindVisualChild<ScrollViewer>(grid);
                if (sv is not null)
                {
                    sv.ScrollToHorizontalOffset(90);
                    PumpDispatcher(80);
                }

                Point frozenPos = frozenEditor.TransformToAncestor(presenter).Transform(new Point(0, 0));
                assert(Math.Abs(frozenPos.X) < 1.0, $"Frozen QuickAdd column stays pinned at Left == 0 (actual X={frozenPos.X:0.0})");
                assert(scrollEditor.Clip is RectangleGeometry rg && rg.Rect.X >= 85.0,
                    "Non-frozen QuickAdd editor receives UIElement.Clip so it does not overlap frozen columns");
            }
            finally
            {
                win.Close();
            }
        }

        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                if (child is T match)
                {
                    return match;
                }
                T? nested = FindVisualChild<T>(child);
                if (nested is not null)
                {
                    return nested;
                }
            }
            return null;
        }

        private static void ResizeColumn(DependencyObject grid, DataGridColumn column, bool canceled)
        {
            DataGridColumnHeader header = FindHeader(grid, column) ?? throw new InvalidOperationException("Column header is missing.");
            var grip = (Thumb)header.Template.FindName("PART_RightHeaderGripper", header);
            grip.RaiseEvent(new DragStartedEventArgs(0, 0) { RoutedEvent = Thumb.DragStartedEvent });
            grip.RaiseEvent(new DragDeltaEventArgs(32, 0) { RoutedEvent = Thumb.DragDeltaEvent });
            grip.RaiseEvent(new DragCompletedEventArgs(32, 0, canceled) { RoutedEvent = Thumb.DragCompletedEvent });
        }

        private static DataGridColumnHeader? FindHeader(DependencyObject parent, DataGridColumn column)
        {
            if (parent is DataGridColumnHeader header && header.Column == column)
            {
                return header;
            }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                DataGridColumnHeader? child = FindHeader(VisualTreeHelper.GetChild(parent, i), column);
                if (child is not null)
                {
                    return child;
                }
            }
            return null;
        }

        private static void PumpDispatcher(int milliseconds)
        {
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.ApplicationIdle)
            {
                Interval = TimeSpan.FromMilliseconds(milliseconds),
            };
            timer.Tick += (_, _) => frame.Continue = false;
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();
        }

        private sealed class AuditGrid : DataGrid
        {
            internal void Reorder(DataGridColumn column, int index)
            {
                column.DisplayIndex = index;
                OnColumnReordered(new DataGridColumnEventArgs(column));
            }
        }
    }
}
