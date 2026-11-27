using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Views
{
    public sealed class InverseBoolConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return !(value is bool b && b);
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return !(value is bool b && b);
        }
    }

    public sealed class InverseBoolToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            bool flag = value is bool b && b;
            return flag ? Visibility.Collapsed : Visibility.Visible;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        {
            return value is Visibility v && v != Visibility.Visible;
        }
    }

    public static class ColumnLayout
    {
        public static readonly DependencyProperty KeyProperty = DependencyProperty.RegisterAttached(
            "Key",
            typeof(string),
            typeof(ColumnLayout),
            new PropertyMetadata(string.Empty));

        public static string GetKey(DependencyObject obj) => (string)(obj.GetValue(KeyProperty) ?? string.Empty);
        public static void SetKey(DependencyObject obj, string value) => obj.SetValue(KeyProperty, value ?? string.Empty);

        public static void ApplyTablePresentation(
            DataGrid grid,
            bool showHorizontal,
            bool showVertical,
            RowAlternationMode alternation,
            int frozenColumnCount)
        {
            if (grid is null)
            {
                return;
            }
            grid.GridLinesVisibility = (showHorizontal, showVertical) switch
            {
                (true, true) => DataGridGridLinesVisibility.All,
                (true, false) => DataGridGridLinesVisibility.Horizontal,
                (false, true) => DataGridGridLinesVisibility.Vertical,
                (false, false) => DataGridGridLinesVisibility.None,
            };
            grid.AlternationCount = alternation == RowAlternationMode.Zebra ? 2 : 1;
            int maxFrozen = Math.Max(0, Math.Min(3, Math.Max(0, grid.Columns.Count - 1)));
            grid.FrozenColumnCount = Math.Max(0, Math.Min(maxFrozen, frozenColumnCount));
        }
    }

    public static class WindowWorkAreaHelper
    {
        public static void ClampToWorkArea(Window window)
        {
            // Early exit for hidden/offscreen smoke capture windows so pixel size and -32000 positioning stay intact.
            if (window is null || !window.ShowInTaskbar || window.Left <= -10000.0)
            {
                return;
            }

            Rect workArea = SystemParameters.WorkArea;
            if (workArea.Width <= 0.0 || workArea.Height <= 0.0)
            {
                return;
            }

            if (window.MinWidth > workArea.Width)
            {
                window.MinWidth = Math.Max(320.0, workArea.Width);
            }
            if (window.MinHeight > workArea.Height)
            {
                window.MinHeight = Math.Max(240.0, workArea.Height);
            }

            if (!double.IsNaN(window.Width) && window.Width > workArea.Width)
            {
                window.Width = workArea.Width;
            }
            if (!double.IsNaN(window.Height) && window.Height > workArea.Height)
            {
                window.Height = workArea.Height;
            }

            double effectiveWidth = !double.IsNaN(window.Width) ? window.Width : window.ActualWidth;
            double effectiveHeight = !double.IsNaN(window.Height) ? window.Height : window.ActualHeight;

            if (!double.IsNaN(window.Left))
            {
                double maxLeft = Math.Max(workArea.Left, workArea.Right - effectiveWidth);
                if (window.Left < workArea.Left)
                {
                    window.Left = workArea.Left;
                }
                else if (window.Left > maxLeft)
                {
                    window.Left = maxLeft;
                }
            }

            if (!double.IsNaN(window.Top))
            {
                double maxTop = Math.Max(workArea.Top, workArea.Bottom - effectiveHeight);
                if (window.Top < workArea.Top)
                {
                    window.Top = workArea.Top;
                }
                else if (window.Top > maxTop)
                {
                    window.Top = maxTop;
                }
            }
        }
    }

    public static class DataGridColumnPersistence
    {
        private static readonly DependencyProperty ResetActionProperty = DependencyProperty.RegisterAttached(
            "ResetAction", typeof(Action<string, LocalConfigStore>), typeof(DataGridColumnPersistence));

        private sealed class ColumnDefaultState
        {
            public ColumnDefaultState(DataGridColumn column, string key, DataGridLength width, int displayIndex, Visibility visibility)
            {
                Column = column;
                Key = key;
                Width = width;
                DisplayIndex = displayIndex;
                Visibility = visibility;
            }

            public DataGridColumn Column { get; }
            public string Key { get; }
            public DataGridLength Width { get; }
            public int DisplayIndex { get; }
            public Visibility Visibility { get; }
        }

        public static IDisposable Attach(DataGrid grid, string gridPrefix, LocalConfigStore store)
            => Attach(grid, gridPrefix, store, onReset: null);

        public static IDisposable Attach(DataGrid grid, string gridPrefix, LocalConfigStore store, Action? onReset)
        {
            if (grid is null)
            {
                throw new ArgumentNullException(nameof(grid));
            }
            if (store is null)
            {
                throw new ArgumentNullException(nameof(store));
            }

            List<ColumnDefaultState> defaults = CaptureDefaults(grid);
            ApplyStoredLayout(grid, gridPrefix, store, defaults);

            var debounceTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(400),
            };

            bool isHooked = false;
            bool isDisposed = false;

            void FlushPendingSave()
            {
                if (debounceTimer.IsEnabled)
                {
                    debounceTimer.Stop();
                    SaveGridLayout(grid, gridPrefix, store, defaults);
                }
            }

            void OnDebounceTick(object? sender, EventArgs e) => FlushPendingSave();

            void ScheduleSave()
            {
                if (!grid.IsLoaded || isDisposed)
                {
                    return;
                }
                debounceTimer.Stop();
                debounceTimer.Start();
            }

            void OnColumnReordered(object? sender, DataGridColumnEventArgs e) => ScheduleSave();

            void OnResizeCompleted(object sender, DragCompletedEventArgs e)
            {
                if (!e.Canceled && e.HorizontalChange != 0 && IsColumnResizeGripper(e.OriginalSource))
                {
                    ScheduleSave();
                }
            }

            void OnResizeDoubleClick(object sender, MouseButtonEventArgs e)
            {
                if (e.ClickCount == 2 && e.ChangedButton == MouseButton.Left && IsColumnResizeGripper(e.OriginalSource))
                {
                    ScheduleSave();
                }
            }

            void ResetAttachedColumns(string prefix, LocalConfigStore targetStore)
            {
                if (prefix != gridPrefix || !ReferenceEquals(store, targetStore))
                {
                    ResetColumns(grid, prefix, targetStore, defaults: null);
                    return;
                }
                debounceTimer.Stop();
                ResetColumns(grid, gridPrefix, store, defaults);
                onReset?.Invoke();
            }

            var resizeCompleted = new DragCompletedEventHandler(OnResizeCompleted);
            Action<string, LocalConfigStore> resetAction = ResetAttachedColumns;
            grid.SetValue(ResetActionProperty, resetAction);

            void OnHeaderMouseRightButtonUp(object sender, MouseButtonEventArgs e)
            {
                if (e.OriginalSource is not DependencyObject source)
                {
                    return;
                }
                DataGridColumnHeader? header = FindAncestor<DataGridColumnHeader>(source);
                if (header is null)
                {
                    return;
                }

                var menu = new ContextMenu();
                var resetItem = new MenuItem
                {
                    Header = DesktopLocalizationProvider.Instance.Get(LocalizationKeys.FilterResetDefaultColumns),
                };
                resetItem.Click += (_, _) => ResetColumns(grid, gridPrefix, store);
                menu.Items.Add(resetItem);
                menu.PlacementTarget = header;
                menu.IsOpen = true;
                e.Handled = true;
            }

            void Hook()
            {
                if (isHooked || isDisposed)
                {
                    return;
                }
                isHooked = true;
                debounceTimer.Tick += OnDebounceTick;
                grid.ColumnReordered += OnColumnReordered;
                // The WPF gripper handles DragCompleted before it bubbles to the grid.
                grid.AddHandler(Thumb.DragCompletedEvent, resizeCompleted, handledEventsToo: true);
                grid.PreviewMouseDown += OnResizeDoubleClick;
                grid.MouseRightButtonUp += OnHeaderMouseRightButtonUp;
            }

            void Unhook()
            {
                if (!isHooked)
                {
                    return;
                }
                isHooked = false;
                debounceTimer.Tick -= OnDebounceTick;
                grid.ColumnReordered -= OnColumnReordered;
                grid.RemoveHandler(Thumb.DragCompletedEvent, resizeCompleted);
                grid.PreviewMouseDown -= OnResizeDoubleClick;
                grid.MouseRightButtonUp -= OnHeaderMouseRightButtonUp;
                FlushPendingSave();
            }

            RoutedEventHandler onLoaded = (_, _) => Hook();
            RoutedEventHandler onUnloaded = (_, _) => Unhook();

            grid.Loaded += onLoaded;
            grid.Unloaded += onUnloaded;
            if (grid.IsLoaded)
            {
                Hook();
            }

            return new SubscriptionToken(() =>
            {
                isDisposed = true;
                grid.Loaded -= onLoaded;
                grid.Unloaded -= onUnloaded;
                Unhook();
                if (ReferenceEquals(grid.GetValue(ResetActionProperty), resetAction))
                {
                    grid.ClearValue(ResetActionProperty);
                }
            });
        }

        public static void ResetColumns(DataGrid grid, string gridPrefix, LocalConfigStore store)
        {
            if (grid is null || store is null)
            {
                return;
            }
            if (grid.GetValue(ResetActionProperty) is Action<string, LocalConfigStore> reset)
            {
                reset(gridPrefix, store);
            }
            else
            {
                ResetColumns(grid, gridPrefix, store, defaults: null);
            }
        }

        public static void SaveGridWidths(DataGrid grid, string gridPrefix, LocalConfigStore store)
        {
            if (grid is null || store is null)
            {
                return;
            }
            SaveGridLayout(grid, gridPrefix, store, defaults: null);
        }

        private static void ResetColumns(
            DataGrid grid,
            string gridPrefix,
            LocalConfigStore store,
            IReadOnlyList<ColumnDefaultState>? defaults)
        {
            UiPreferences prefs = store.LoadUiPreferences();
            string prefix = gridPrefix + ".";
            List<string> keysToRemove = prefs.ColumnLayouts.Keys
                .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
                .ToList();
            foreach (string k in keysToRemove)
            {
                prefs.ColumnLayouts.Remove(k);
            }
            prefs.ColumnLayoutSchemaVersion = 2;
            store.SaveUiPreferences(prefs);

            if (defaults is not null)
            {
                foreach (ColumnDefaultState def in defaults)
                {
                    def.Column.Width = def.Width;
                    def.Column.Visibility = def.Visibility;
                }
                foreach (ColumnDefaultState def in defaults.OrderBy(d => d.DisplayIndex))
                {
                    if (def.DisplayIndex >= 0 && def.DisplayIndex < grid.Columns.Count)
                    {
                        def.Column.DisplayIndex = def.DisplayIndex;
                    }
                }
            }
        }

        private static void ApplyStoredLayout(
            DataGrid grid,
            string gridPrefix,
            LocalConfigStore store,
            IReadOnlyList<ColumnDefaultState> defaults)
        {
            UiPreferences prefs = store.LoadUiPreferences();
            if (prefs.ColumnLayoutSchemaVersion < 2 || prefs.ColumnLayouts.Count == 0)
            {
                return;
            }

            var displayRequests = new List<(DataGridColumn Column, int DesiredIndex)>(defaults.Count);
            foreach (ColumnDefaultState def in defaults)
            {
                string key = $"{gridPrefix}.{def.Key}";
                if (prefs.ColumnLayouts.TryGetValue(key, out ColumnLayoutEntry? entry) && entry is not null)
                {
                    if (entry.Width >= 30.0 && !def.Width.IsStar)
                    {
                        def.Column.Width = new DataGridLength(entry.Width);
                    }
                    int clampedIdx = Math.Max(0, Math.Min(grid.Columns.Count - 1, entry.DisplayIndex));
                    displayRequests.Add((def.Column, clampedIdx));
                }
                else
                {
                    displayRequests.Add((def.Column, def.DisplayIndex));
                }
            }

            // Assign contiguous normalized DisplayIndex values (0..N-1) so duplicates never throw.
            int nextIdx = 0;
            foreach ((DataGridColumn col, _) in displayRequests.OrderBy(r => r.DesiredIndex))
            {
                col.DisplayIndex = nextIdx++;
            }
        }

        private static void SaveGridLayout(
            DataGrid grid,
            string gridPrefix,
            LocalConfigStore store,
            IReadOnlyList<ColumnDefaultState>? defaults)
        {
            UiPreferences prefs = store.LoadUiPreferences();
            prefs.ColumnLayoutSchemaVersion = 2;

            for (int i = 0; i < grid.Columns.Count; i++)
            {
                DataGridColumn col = grid.Columns[i];
                string colKey = ResolveColumnKey(col, i);
                bool wasStarDefault = defaults is not null &&
                    i < defaults.Count &&
                    defaults[i].Width.IsStar &&
                    col.Width.IsStar;

                double widthToSave = !wasStarDefault && !col.Width.IsStar && col.ActualWidth >= 30.0
                    ? Math.Round(col.ActualWidth, 1)
                    : 0.0;

                prefs.ColumnLayouts[$"{gridPrefix}.{colKey}"] = new ColumnLayoutEntry
                {
                    Width = widthToSave,
                    DisplayIndex = col.DisplayIndex,
                    IsVisible = col.Visibility == Visibility.Visible,
                };
            }

            store.SaveUiPreferences(prefs);
        }

        private static List<ColumnDefaultState> CaptureDefaults(DataGrid grid)
        {
            var list = new List<ColumnDefaultState>(grid.Columns.Count);
            if (grid.Columns.Count > 0)
            {
                // Initialize WPF's display order before reading columns in an unloaded grid.
                _ = grid.ColumnFromDisplayIndex(0);
            }
            for (int i = 0; i < grid.Columns.Count; i++)
            {
                DataGridColumn col = grid.Columns[i];
                list.Add(new ColumnDefaultState(col, ResolveColumnKey(col, i), col.Width, col.DisplayIndex, col.Visibility));
            }
            return list;
        }

        private static bool IsColumnResizeGripper(object source) => source is DependencyObject element &&
            FindAncestor<Thumb>(element) is { Name: "PART_LeftHeaderGripper" or "PART_RightHeaderGripper" };

        private static string ResolveColumnKey(DataGridColumn col, int fallbackIndex)
        {
            string explicitKey = ColumnLayout.GetKey(col);
            if (!string.IsNullOrWhiteSpace(explicitKey))
            {
                return explicitKey.Trim();
            }
            if (!string.IsNullOrWhiteSpace(col.SortMemberPath))
            {
                return col.SortMemberPath.Trim();
            }
            return fallbackIndex.ToString(CultureInfo.InvariantCulture);
        }

        private static T? FindAncestor<T>(DependencyObject current) where T : DependencyObject
        {
            DependencyObject? node = current;
            while (node is not null)
            {
                if (node is T typed)
                {
                    return typed;
                }
                node = VisualTreeHelper.GetParent(node);
            }
            return null;
        }

        private sealed class SubscriptionToken : IDisposable
        {
            private Action? _dispose;

            public SubscriptionToken(Action dispose) => _dispose = dispose;

            public void Dispose()
            {
                Action? action = _dispose;
                _dispose = null;
                action?.Invoke();
            }
        }
    }
}
