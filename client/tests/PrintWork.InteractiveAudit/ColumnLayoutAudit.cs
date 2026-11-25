using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using PrintWork.Core.Services;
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
