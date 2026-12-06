using System;
using System.Collections.Generic;
using System.ComponentModel;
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
using PrintWork.Desktop.Controls;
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
        private static readonly DependencyProperty OpenPickerActionProperty = DependencyProperty.RegisterAttached(
            "OpenPickerAction", typeof(Action<FrameworkElement>), typeof(DataGridColumnPersistence));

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
            public bool? PreferredVisibility { get; set; }
        }

        public static IDisposable Attach(
            DataGrid grid,
            string gridPrefix,
            LocalConfigStore store,
            Action? onReset = null,
            Func<bool>? canShowSource = null)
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

            bool IsAllowed(ColumnDefaultState column) => IsColumnAllowed(grid, gridPrefix, column.Key, canShowSource);

            bool IsQuickAddLocked(ColumnDefaultState column) =>
                InlineCreateBehavior.GetIsEnabled(grid) && InlineCreateBehavior.GetIsRowOpen(grid) &&
                IsQuickAddColumn(gridPrefix, column.Key);

            void ApplyVisibility()
            {
                foreach (ColumnDefaultState def in defaults)
                {
                    Visibility visibility;
                    if (!IsAllowed(def))
                    {
                        visibility = Visibility.Collapsed;
                    }
                    else if (IsProtectedColumn(gridPrefix, def.Key) || IsQuickAddLocked(def))
                    {
                        visibility = Visibility.Visible;
                    }
                    else
                    {
                        visibility = def.PreferredVisibility switch
                        {
                            true => Visibility.Visible,
                            false => Visibility.Collapsed,
                            null => IsSourceColumn(def.Key) || IsCatalogActionColumn(gridPrefix, def.Key)
                                ? Visibility.Visible
                                : def.Visibility,
                        };
                    }

                    if (def.Column.Visibility != visibility)
                    {
                        def.Column.SetCurrentValue(DataGridColumn.VisibilityProperty, visibility);
                    }
                }
            }

            ApplyVisibility();
            var debounceTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(400),
            };

            bool isHooked = false;
            bool isDisposed = false;
            ContextMenu? openMenu = null;
            var rowOpen = DependencyPropertyDescriptor.FromProperty(InlineCreateBehavior.IsRowOpenProperty, typeof(DataGrid));
            var rowEnabled = DependencyPropertyDescriptor.FromProperty(InlineCreateBehavior.IsEnabledProperty, typeof(DataGrid));
            var columnVisibility = DependencyPropertyDescriptor.FromProperty(DataGridColumn.VisibilityProperty, typeof(DataGridColumn));
            List<DataGridColumn> roleColumns = defaults
                .Where(d => IsSourceColumn(d.Key) || IsCatalogActionColumn(gridPrefix, d.Key))
                .Select(d => d.Column)
                .ToList();

            void FlushPendingSave()
            {
                if (debounceTimer.IsEnabled)
                {
                    debounceTimer.Stop();
                    SaveGridLayout(gridPrefix, store, defaults, IsAllowed, saveVisibility: true);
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
                    ClearSavedLayout(prefix, targetStore, CaptureDefaults(grid), d => IsColumnAllowed(grid, prefix, d.Key, null));
                    return;
                }
                debounceTimer.Stop();
                ClearSavedLayout(gridPrefix, store, defaults, IsAllowed);
                foreach (ColumnDefaultState def in defaults.Where(IsAllowed))
                {
                    def.Column.Width = def.Width;
                    def.PreferredVisibility = null;
                }
                ApplyDisplayOrder(defaults, d => IsAllowed(d) ? d.DisplayIndex : d.Column.DisplayIndex);
                onReset?.Invoke();
                ApplyVisibility();
            }

            var resizeCompleted = new DragCompletedEventHandler(OnResizeCompleted);
            Action<string, LocalConfigStore> resetAction = ResetAttachedColumns;
            grid.SetValue(ResetActionProperty, resetAction);

            void OpenPicker(FrameworkElement anchor)
            {
                if (isDisposed || !anchor.IsLoaded)
                {
                    return;
                }

                if (openMenu is not null)
                {
                    openMenu.IsOpen = false;
                }

                ApplyVisibility();
                var menu = new ContextMenu
                {
                    Placement = PlacementMode.Bottom,
                    PlacementTarget = anchor,
                };
                foreach (ColumnDefaultState def in defaults.Where(IsAllowed).OrderBy(d => d.Column.DisplayIndex))
                {
                    bool lockedForQuickAdd = IsQuickAddLocked(def);
                    string label = GetColumnLabel(def);
                    var columnItem = new MenuItem
                    {
                        Header = lockedForQuickAdd
                            ? $"{label} ({DesktopLocalizationProvider.Instance.Get(LocalizationKeys.ColumnRequiredForQuickAdd)})"
                            : label,
                        IsCheckable = true,
                        IsChecked = def.Column.Visibility == Visibility.Visible,
                        IsEnabled = !IsProtectedColumn(gridPrefix, def.Key) && !lockedForQuickAdd,
                        StaysOpenOnClick = true,
                    };
                    columnItem.Click += (_, _) =>
                    {
                        if (!IsAllowed(def) || IsQuickAddLocked(def))
                        {
                            return;
                        }
                        def.PreferredVisibility = columnItem.IsChecked;
                        ApplyVisibility();
                        ScheduleSave();
                    };
                    menu.Items.Add(columnItem);
                }

                menu.Items.Add(new Separator());
                var resetItem = new MenuItem
                {
                    Header = DesktopLocalizationProvider.Instance.Get(LocalizationKeys.FilterResetDefaultColumns),
                };
                resetItem.Click += (_, _) => ResetAttachedColumns(gridPrefix, store);
                menu.Items.Add(resetItem);

                menu.Closed += (_, _) =>
                {
                    if (ReferenceEquals(openMenu, menu))
                    {
                        openMenu = null;
                    }
                    if (anchor.IsVisible)
                    {
                        anchor.Focus();
                    }
                    else if (grid.IsVisible)
                    {
                        grid.Focus();
                    }
                };
                openMenu = menu;
                anchor.ContextMenu = menu;
                menu.IsOpen = true;
            }

            Action<FrameworkElement> openPickerAction = OpenPicker;
            grid.SetValue(OpenPickerActionProperty, openPickerAction);

            void OnHeaderMouseRightButtonUp(object sender, MouseButtonEventArgs e)
            {
                if (e.OriginalSource is DependencyObject source &&
                    FindAncestor<DataGridColumnHeader>(source) is { } header)
                {
                    OpenPicker(header);
                    e.Handled = true;
                }
            }

            void OnHeaderPreviewKeyDown(object sender, KeyEventArgs e)
            {
                Key key = e.Key == Key.System ? e.SystemKey : e.Key;
                if ((key == Key.Apps || (key == Key.F10 && Keyboard.Modifiers == ModifierKeys.Shift)) &&
                    e.OriginalSource is DependencyObject source &&
                    FindAncestor<DataGridColumnHeader>(source) is { } header)
                {
                    OpenPicker(header);
                    e.Handled = true;
                }
            }

            void OnColumnVisibilityChanged(object? sender, EventArgs e) => ApplyVisibility();

            void OnGridPolicyChanged(object? sender, EventArgs e)
            {
                if (openMenu is not null)
                {
                    openMenu.IsOpen = false;
                }
                ApplyVisibility();
            }

            void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) =>
                OnGridPolicyChanged(sender, EventArgs.Empty);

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
                grid.PreviewKeyDown += OnHeaderPreviewKeyDown;
                grid.MouseRightButtonUp += OnHeaderMouseRightButtonUp;
                grid.DataContextChanged += OnDataContextChanged;
                rowOpen?.AddValueChanged(grid, OnGridPolicyChanged);
                rowEnabled?.AddValueChanged(grid, OnGridPolicyChanged);
                foreach (DataGridColumn column in roleColumns)
                {
                    columnVisibility?.AddValueChanged(column, OnColumnVisibilityChanged);
                }
                ApplyVisibility();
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
                grid.PreviewKeyDown -= OnHeaderPreviewKeyDown;
                grid.MouseRightButtonUp -= OnHeaderMouseRightButtonUp;
                grid.DataContextChanged -= OnDataContextChanged;
                rowOpen?.RemoveValueChanged(grid, OnGridPolicyChanged);
                rowEnabled?.RemoveValueChanged(grid, OnGridPolicyChanged);
                foreach (DataGridColumn column in roleColumns)
                {
                    columnVisibility?.RemoveValueChanged(column, OnColumnVisibilityChanged);
                }
                if (openMenu is not null)
                {
                    openMenu.IsOpen = false;
                }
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
                if (ReferenceEquals(grid.GetValue(OpenPickerActionProperty), openPickerAction))
                {
                    grid.ClearValue(OpenPickerActionProperty);
                }
            });
        }

        public static void OpenColumnPicker(DataGrid grid, FrameworkElement anchor)
        {
            if (grid.GetValue(OpenPickerActionProperty) is Action<FrameworkElement> openPicker)
            {
                openPicker(anchor);
            }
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
                ClearSavedLayout(gridPrefix, store, CaptureDefaults(grid), d => IsColumnAllowed(grid, gridPrefix, d.Key, null));
            }
        }

        public static void SaveGridWidths(DataGrid grid, string gridPrefix, LocalConfigStore store)
        {
            if (grid is null || store is null)
            {
                return;
            }
            SaveGridLayout(
                gridPrefix, store, CaptureDefaults(grid),
                d => IsColumnAllowed(grid, gridPrefix, d.Key, null), saveVisibility: false);
        }

        private static void ClearSavedLayout(
            string gridPrefix,
            LocalConfigStore store,
            IReadOnlyList<ColumnDefaultState> defaults,
            Func<ColumnDefaultState, bool> isAllowed)
        {
            store.UpdateColumnPreferences(prefs =>
            {
                foreach (ColumnDefaultState def in defaults.Where(isAllowed))
                {
                    prefs.ColumnLayouts.Remove($"{gridPrefix}.{def.Key}");
                }
            });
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

            int ApplyEntry(ColumnDefaultState def)
            {
                string key = $"{gridPrefix}.{def.Key}";
                if (!prefs.ColumnLayouts.TryGetValue(key, out ColumnLayoutEntry? entry) || entry is null)
                {
                    return def.DisplayIndex;
                }
                if (entry.Width >= 30.0 && !def.Width.IsStar)
                {
                    def.Column.Width = new DataGridLength(entry.Width);
                }
                def.PreferredVisibility = prefs.ColumnLayoutSchemaVersion >= 3 ? entry.IsVisible : null;
                return Math.Max(0, Math.Min(grid.Columns.Count - 1, entry.DisplayIndex));
            }
            ApplyDisplayOrder(defaults, ApplyEntry);
        }

        private static void ApplyDisplayOrder(
            IReadOnlyList<ColumnDefaultState> defaults,
            Func<ColumnDefaultState, int> desiredIndex)
        {
            // Materialize the order before moving any columns, since WPF shifts the other display indices.
            List<ColumnDefaultState> ordered = defaults.OrderBy(desiredIndex).ToList();
            int nextIdx = 0;
            foreach (ColumnDefaultState def in ordered)
            {
                def.Column.DisplayIndex = nextIdx++;
            }
        }

        private static void SaveGridLayout(
            string gridPrefix,
            LocalConfigStore store,
            IReadOnlyList<ColumnDefaultState> defaults,
            Func<ColumnDefaultState, bool> isAllowed,
            bool saveVisibility)
        {
            store.UpdateColumnPreferences(prefs =>
            {
                foreach (ColumnDefaultState def in defaults.Where(isAllowed))
                {
                    DataGridColumn col = def.Column;
                    string key = $"{gridPrefix}.{def.Key}";
                    prefs.ColumnLayouts.TryGetValue(key, out ColumnLayoutEntry? previous);
                    double width = col.Visibility == Visibility.Visible
                        ? col.ActualWidth
                        : col.Width.IsAbsolute ? col.Width.Value : previous?.Width ?? 0.0;
                    prefs.ColumnLayouts[key] = new ColumnLayoutEntry
                    {
                        Width = !col.Width.IsStar && width >= 30.0 ? Math.Round(width, 1) : 0.0,
                        DisplayIndex = col.DisplayIndex,
                        IsVisible = saveVisibility ? def.PreferredVisibility : previous?.IsVisible,
                    };
                }
            });
        }

        private static string GetColumnLabel(ColumnDefaultState def) => def.Column.Header switch
        {
            string label when !string.IsNullOrWhiteSpace(label) => label,
            _ when def.Key is "Action" or "Actions" => DesktopLocalizationProvider.Instance.Get(LocalizationKeys.ColActions),
            _ => def.Key,
        };

        private static bool IsSourceColumn(string key) => key is "LastNetworkZone" or "CreatedNetworkZone" or "NetworkZone";

        private static bool IsCatalogActionColumn(string prefix, string key) =>
            key == "Actions" && prefix is ("admin.printers" or "admin.materials" or "admin.postprocesses");

        private static bool IsColumnAllowed(DataGrid grid, string prefix, string key, Func<bool>? canShowSource) =>
            (!IsSourceColumn(key) || canShowSource?.Invoke() == true) &&
            (!IsCatalogActionColumn(prefix, key) || InlineCreateBehavior.GetIsEnabled(grid));

        private static bool IsProtectedColumn(string prefix, string key) => prefix switch
        {
            "office.orders" or "workshop.orders" => key == "Code",
            "reports.monthly" => key == "Revision",
            "reports.live" => key == "OrderCode",
            "admin.sessions" => key == "Username",
            "admin.printers" => key is "Code" or "Name",
            "admin.materials" or "admin.postprocesses" => key == "Name",
            "admin.crossstats" => key is "Printer" or "Material",
            "admin.order-statistics" => key is "Code" or "Printer" or "Material",
            _ => false,
        };

        private static bool IsQuickAddColumn(string prefix, string key) => prefix switch
        {
            "office.orders" => key is "Customer" or "ReceivedDate" or "AreaM2",
            "admin.printers" => key is "MaxWidthMm" or "Actions",
            "admin.materials" or "admin.postprocesses" => key == "Actions",
            _ => false,
        };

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
