using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace PrintWork.Desktop.Controls
{
    /// <summary>
    /// Explorer-style row selection for <see cref="DataGrid"/>: Extended full-row selection,
    /// Esc or an empty-area click clears the selection, and a right click on a selected row
    /// keeps the multi-selection so the context menu can act on all selected rows.
    /// </summary>
    public static class ExplorerSelectionBehavior
    {
        public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(ExplorerSelectionBehavior),
            new PropertyMetadata(false, OnIsEnabledChanged));

        public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);

        public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

        private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not DataGrid grid)
            {
                return;
            }

            grid.Loaded -= OnGridLoaded;
            grid.PreviewKeyDown -= OnPreviewKeyDown;
            grid.PreviewMouseLeftButtonDown -= OnPreviewMouseLeftButtonDown;
            grid.PreviewMouseRightButtonDown -= OnPreviewMouseRightButtonDown;

            if (e.NewValue is bool enabled && enabled)
            {
                EnforceExtendedSelection(grid);
                grid.Loaded += OnGridLoaded;
                grid.PreviewKeyDown += OnPreviewKeyDown;
                grid.PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
                grid.PreviewMouseRightButtonDown += OnPreviewMouseRightButtonDown;
            }
        }

        private static void OnGridLoaded(object sender, RoutedEventArgs e)
        {
            if (sender is DataGrid grid && GetIsEnabled(grid))
            {
                EnforceExtendedSelection(grid);
            }
        }

        private static void EnforceExtendedSelection(DataGrid grid)
        {
            grid.SelectionMode = DataGridSelectionMode.Extended;
            grid.SelectionUnit = DataGridSelectionUnit.FullRow;
        }

        private static void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape || sender is not DataGrid grid)
            {
                return;
            }

            if (IsEditingInput(e.OriginalSource as DependencyObject) || grid.SelectedItems.Count == 0)
            {
                return;
            }

            grid.UnselectAll();
        }

        private static void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not DataGrid grid || grid.SelectedItems.Count == 0)
            {
                return;
            }

            if (e.OriginalSource is not DependencyObject source || !IsEmptyArea(source))
            {
                return;
            }

            grid.UnselectAll();
        }

        private static void OnPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is not DataGrid grid || e.OriginalSource is not DependencyObject source)
            {
                return;
            }

            DataGridRow? row = FindAncestor<DataGridRow>(source);
            if (row is null)
            {
                return;
            }

            if (row.IsSelected)
            {
                // Keep the current multi-selection intact for the context menu.
                return;
            }

            grid.UnselectAll();
            row.IsSelected = true;
        }

        private static bool IsEmptyArea(DependencyObject source)
        {
            DependencyObject? node = source;
            while (node is not null)
            {
                if (node is DataGridRow ||
                    node is DataGridColumnHeader ||
                    node is ScrollBar ||
                    node is Thumb ||
                    node is ButtonBase ||
                    node is QuickAddRowPresenter ||
                    node is TextBoxBase ||
                    node is ComboBox ||
                    node is DatePicker)
                {
                    return false;
                }

                if (node is DataGrid)
                {
                    return true;
                }

                node = GetParent(node);
            }

            return false;
        }

        private static bool IsEditingInput(DependencyObject? source)
        {
            DependencyObject? node = source;
            while (node is not null)
            {
                if (node is TextBoxBase ||
                    node is ComboBox ||
                    node is DatePicker)
                {
                    return true;
                }

                if (node is DataGridCell cell && cell.IsEditing)
                {
                    return true;
                }

                if (node is DataGrid)
                {
                    return false;
                }

                node = GetParent(node);
            }

            return false;
        }

        private static DependencyObject? GetParent(DependencyObject node)
        {
            if (node is Visual || node is System.Windows.Media.Media3D.Visual3D)
            {
                return VisualTreeHelper.GetParent(node);
            }

            return LogicalTreeHelper.GetParent(node);
        }

        private static T? FindAncestor<T>(DependencyObject current) where T : DependencyObject
        {
            DependencyObject? node = current;
            while (node is not null)
            {
                if (node is T match)
                {
                    return match;
                }

                node = GetParent(node);
            }

            return null;
        }
    }
}
