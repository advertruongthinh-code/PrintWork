using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace PrintWork.Desktop.Controls
{
    /// <summary>
    /// Explorer-style selection for <see cref="DataGrid"/> and <see cref="ListBox"/>: extended selection,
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
            if (d is not Selector selector || (selector is not DataGrid && selector is not ListBox))
            {
                return;
            }

            selector.Loaded -= OnSelectorLoaded;
            selector.PreviewKeyDown -= OnPreviewKeyDown;
            selector.PreviewMouseLeftButtonDown -= OnPreviewMouseLeftButtonDown;
            selector.PreviewMouseRightButtonDown -= OnPreviewMouseRightButtonDown;

            if (e.NewValue is bool enabled && enabled)
            {
                EnforceExtendedSelection(selector);
                selector.Loaded += OnSelectorLoaded;
                selector.PreviewKeyDown += OnPreviewKeyDown;
                selector.PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
                if (selector is DataGrid)
                {
                    // ListBox already keeps the selection when right-clicking a selected row.
                    selector.PreviewMouseRightButtonDown += OnPreviewMouseRightButtonDown;
                }
            }
        }

        private static void OnSelectorLoaded(object sender, RoutedEventArgs e)
        {
            if (sender is Selector selector && GetIsEnabled(selector))
            {
                EnforceExtendedSelection(selector);
            }
        }

        private static void EnforceExtendedSelection(Selector selector)
        {
            if (selector is DataGrid grid)
            {
                grid.SelectionMode = DataGridSelectionMode.Extended;
                grid.SelectionUnit = DataGridSelectionUnit.FullRow;
            }
            else if (selector is ListBox list)
            {
                list.SelectionMode = SelectionMode.Extended;
            }
        }

        private static void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && sender is Selector selector && !IsEditingInput(e.OriginalSource as DependencyObject))
            {
                UnselectAll(selector);
            }
        }

        private static void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is Selector selector && e.OriginalSource is DependencyObject source && IsEmptyArea(source, selector))
            {
                UnselectAll(selector);
            }
        }

        private static void UnselectAll(Selector selector)
        {
            switch (selector)
            {
                case DataGrid grid when grid.SelectedItems.Count > 0:
                    grid.UnselectAll();
                    break;
                case ListBox list when list.SelectedItems.Count > 0:
                    list.UnselectAll();
                    break;
            }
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

        private static bool IsEmptyArea(DependencyObject source, Selector selector)
        {
            DependencyObject? node = source;
            while (node is not null)
            {
                if (node is DataGridRow ||
                    node is DataGridColumnHeader ||
                    node is ListBoxItem ||
                    node is GridViewColumnHeader ||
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

                if (ReferenceEquals(node, selector))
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

                if (node is DataGrid || node is ListBox)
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
