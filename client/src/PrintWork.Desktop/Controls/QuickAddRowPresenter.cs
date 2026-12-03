using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PrintWork.Desktop.Views;

namespace PrintWork.Desktop.Controls
{
    public static class InlineCreateBehavior
    {
        public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(InlineCreateBehavior),
            new PropertyMetadata(false));

        public static readonly DependencyProperty IsRowOpenProperty = DependencyProperty.RegisterAttached(
            "IsRowOpen",
            typeof(bool),
            typeof(InlineCreateBehavior),
            new PropertyMetadata(false));

        public static readonly DependencyProperty RowContentProperty = DependencyProperty.RegisterAttached(
            "RowContent",
            typeof(object),
            typeof(InlineCreateBehavior),
            new PropertyMetadata(null));

        public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
        public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

        public static bool GetIsRowOpen(DependencyObject obj) => (bool)obj.GetValue(IsRowOpenProperty);
        public static void SetIsRowOpen(DependencyObject obj, bool value) => obj.SetValue(IsRowOpenProperty, value);

        public static object? GetRowContent(DependencyObject obj) => obj.GetValue(RowContentProperty);
        public static void SetRowContent(DependencyObject obj, object? value) => obj.SetValue(RowContentProperty, value);
    }

    /// <summary>
    /// Hosts the "New Record" row for the three Catalog tables (printers, materials, post-processes).
    /// It is a Panel living outside ItemsSource, so the new-record row never
    /// appears in DataGrid.SelectedItems and never leaks into contextual Excel export.
    /// </summary>
    public sealed class QuickAddRowPresenter : Panel
    {
        public static readonly DependencyProperty TargetColumnKeyProperty = DependencyProperty.RegisterAttached(
            "TargetColumnKey",
            typeof(string),
            typeof(QuickAddRowPresenter),
            new FrameworkPropertyMetadata(
                string.Empty,
                FrameworkPropertyMetadataOptions.AffectsParentMeasure | FrameworkPropertyMetadataOptions.AffectsParentArrange));

        private readonly List<(DataGridColumn Column, EventHandler Handler)> _widthHandlers = new();
        private readonly List<(DataGridColumn Column, EventHandler Handler)> _visibilityHandlers = new();
        private DataGrid? _grid;
        private ScrollViewer? _scrollViewer;
        private DependencyPropertyDescriptor? _actualWidthDpd;
        private DependencyPropertyDescriptor? _visibilityDpd;
        private DependencyPropertyDescriptor? _frozenCountDpd;
        private bool _isHooked;

        public QuickAddRowPresenter()
        {
            ClipToBounds = true;
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        public static string GetTargetColumnKey(DependencyObject obj)
            => (string)(obj.GetValue(TargetColumnKeyProperty) ?? string.Empty);

        public static void SetTargetColumnKey(DependencyObject obj, string value)
            => obj.SetValue(TargetColumnKeyProperty, value ?? string.Empty);

        public static bool IsInsideOpenDatePicker(DependencyObject? source)
        {
            DatePicker? dp = source is not null ? FindAncestor<DatePicker>(source) : null;
            return dp is not null && dp.IsDropDownOpen;
        }

        protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
        {
            if (IsInsideOpenDatePicker(e.OriginalSource as DependencyObject))
            {
                return;
            }
            base.OnPreviewKeyDown(e);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            Dictionary<string, DataGridColumn> colMap = BuildColumnMap();
            double maxHeight = 0.0;
            double totalWidth = 0.0;

            if (_grid is not null)
            {
                foreach (DataGridColumn col in _grid.Columns)
                {
                    if (col.Visibility == Visibility.Visible)
                    {
                        totalWidth += col.ActualWidth;
                    }
                }
            }

            foreach (UIElement child in InternalChildren)
            {
                string key = GetTargetColumnKey(child);
                if (colMap.TryGetValue(key, out DataGridColumn? col) && col.Visibility == Visibility.Visible)
                {
                    double colWidth = Math.Max(0.0, col.ActualWidth);
                    child.Measure(new Size(colWidth, availableSize.Height));
                    if (child.DesiredSize.Height > maxHeight)
                    {
                        maxHeight = child.DesiredSize.Height;
                    }
                }
                else
                {
                    child.Measure(new Size(0.0, 0.0));
                }
            }

            double finalWidth = double.IsInfinity(availableSize.Width) ? totalWidth : availableSize.Width;
            return new Size(finalWidth, maxHeight > 0.0 ? Math.Max(34.0, maxHeight) : 0.0);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            if (_grid is null)
            {
                return finalSize;
            }

            var offsets = new Dictionary<string, (double Left, double Width, bool Visible, bool IsFrozen)>(StringComparer.Ordinal);
            List<DataGridColumn> orderedCols = _grid.Columns.OrderBy(c => c.DisplayIndex).ToList();
            int frozenCount = Math.Max(0, _grid.FrozenColumnCount);
            double horizontalOffset = _scrollViewer?.HorizontalOffset ?? 0.0;

            double frozenWidth = 0.0;
            int visibleIdx = 0;
            foreach (DataGridColumn col in orderedCols)
            {
                if (col.Visibility != Visibility.Visible)
                {
                    continue;
                }
                double w = Math.Max(0.0, col.ActualWidth);
                bool isFrozen = visibleIdx < frozenCount;
                if (isFrozen)
                {
                    string colKey = ResolveColumnKey(col);
                    if (colKey.Length > 0)
                    {
                        offsets[colKey] = (frozenWidth, w, true, true);
                    }
                    frozenWidth += w;
                }
                visibleIdx++;
            }

            double scrollX = frozenWidth - horizontalOffset;
            visibleIdx = 0;
            foreach (DataGridColumn col in orderedCols)
            {
                bool visible = col.Visibility == Visibility.Visible;
                double w = visible ? Math.Max(0.0, col.ActualWidth) : 0.0;
                string colKey = ResolveColumnKey(col);
                if (!visible)
                {
                    if (colKey.Length > 0)
                    {
                        offsets[colKey] = (0.0, 0.0, false, false);
                    }
                    continue;
                }

                if (visibleIdx >= frozenCount)
                {
                    if (colKey.Length > 0)
                    {
                        offsets[colKey] = (scrollX, w, true, false);
                    }
                    scrollX += w;
                }
                visibleIdx++;
            }

            foreach (UIElement child in InternalChildren)
            {
                string key = GetTargetColumnKey(child);
                if (offsets.TryGetValue(key, out (double Left, double Width, bool Visible, bool IsFrozen) slot) &&
                    slot.Visible &&
                    slot.Width > 0.0)
                {
                    Panel.SetZIndex(child, slot.IsFrozen ? 2 : 1);
                    child.Arrange(new Rect(slot.Left, 0.0, slot.Width, finalSize.Height));
                    if (!slot.IsFrozen && slot.Left < frozenWidth)
                    {
                        double clipLeft = frozenWidth - slot.Left;
                        double clipWidth = Math.Max(0.0, slot.Width - clipLeft);
                        child.Clip = new RectangleGeometry(new Rect(clipLeft, 0.0, clipWidth, finalSize.Height));
                    }
                    else
                    {
                        child.Clip = null;
                    }
                }
                else
                {
                    Panel.SetZIndex(child, 0);
                    child.Clip = null;
                    child.Arrange(new Rect(0.0, 0.0, 0.0, 0.0));
                }
            }

            return finalSize;
        }

        private void OnLoaded(object sender, RoutedEventArgs e) => Hook();
        private void OnUnloaded(object sender, RoutedEventArgs e) => Unhook();

        private void Hook()
        {
            if (_isHooked)
            {
                return;
            }
            _grid = FindAncestor<DataGrid>(this);
            _scrollViewer = FindAncestor<ScrollViewer>(this);
            if (_grid is null)
            {
                return;
            }

            _isHooked = true;
            _grid.ColumnReordered += OnGridLayoutChanged;
            if (_scrollViewer is not null)
            {
                _scrollViewer.ScrollChanged += OnScrollChanged;
            }

            _actualWidthDpd ??= DependencyPropertyDescriptor.FromProperty(
                DataGridColumn.ActualWidthProperty,
                typeof(DataGridColumn));
            _visibilityDpd ??= DependencyPropertyDescriptor.FromProperty(
                DataGridColumn.VisibilityProperty,
                typeof(DataGridColumn));
            _frozenCountDpd ??= DependencyPropertyDescriptor.FromProperty(
                DataGrid.FrozenColumnCountProperty,
                typeof(DataGrid));
            _frozenCountDpd?.AddValueChanged(_grid, OnFrozenColumnCountChanged);

            if (_actualWidthDpd is not null || _visibilityDpd is not null)
            {
                foreach (DataGridColumn col in _grid.Columns)
                {
                    if (_actualWidthDpd is not null)
                    {
                        EventHandler handler = (_, _) => InvalidateMeasure();
                        _actualWidthDpd.AddValueChanged(col, handler);
                        _widthHandlers.Add((col, handler));
                    }
                    if (_visibilityDpd is not null)
                    {
                        EventHandler visHandler = (_, _) => InvalidateMeasure();
                        _visibilityDpd.AddValueChanged(col, visHandler);
                        _visibilityHandlers.Add((col, visHandler));
                    }
                }
            }

            InvalidateMeasure();
        }

        private void Unhook()
        {
            if (!_isHooked)
            {
                return;
            }
            _isHooked = false;

            if (_grid is not null)
            {
                _grid.ColumnReordered -= OnGridLayoutChanged;
                _frozenCountDpd?.RemoveValueChanged(_grid, OnFrozenColumnCountChanged);
            }
            if (_scrollViewer is not null)
            {
                _scrollViewer.ScrollChanged -= OnScrollChanged;
            }
            if (_actualWidthDpd is not null)
            {
                foreach ((DataGridColumn col, EventHandler handler) in _widthHandlers)
                {
                    _actualWidthDpd.RemoveValueChanged(col, handler);
                }
            }
            if (_visibilityDpd is not null)
            {
                foreach ((DataGridColumn col, EventHandler handler) in _visibilityHandlers)
                {
                    _visibilityDpd.RemoveValueChanged(col, handler);
                }
            }
            _widthHandlers.Clear();
            _visibilityHandlers.Clear();
            _grid = null;
            _scrollViewer = null;
        }

        private void OnGridLayoutChanged(object? sender, DataGridColumnEventArgs e) => InvalidateMeasure();

        private void OnFrozenColumnCountChanged(object? sender, EventArgs e) => InvalidateArrange();

        private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (Math.Abs(e.HorizontalChange) > 0.01)
            {
                InvalidateArrange();
            }
        }

        private Dictionary<string, DataGridColumn> BuildColumnMap()
        {
            var map = new Dictionary<string, DataGridColumn>(StringComparer.Ordinal);
            if (_grid is null)
            {
                return map;
            }
            foreach (DataGridColumn col in _grid.Columns)
            {
                string key = ResolveColumnKey(col);
                if (key.Length > 0)
                {
                    map[key] = col;
                }
            }
            return map;
        }

        private static string ResolveColumnKey(DataGridColumn col)
        {
            string key = ColumnLayout.GetKey(col);
            if (!string.IsNullOrWhiteSpace(key))
            {
                return key.Trim();
            }
            return !string.IsNullOrWhiteSpace(col.SortMemberPath)
                ? col.SortMemberPath.Trim()
                : string.Empty;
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
                node = VisualTreeHelper.GetParent(node);
            }
            return null;
        }
    }
}
