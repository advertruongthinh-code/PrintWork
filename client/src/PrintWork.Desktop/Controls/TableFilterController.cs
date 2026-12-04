using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Desktop.Views;

namespace PrintWork.Desktop.Controls
{
    public sealed class ColumnFilterRequestedEventArgs : RoutedEventArgs
    {
        public ColumnFilterRequestedEventArgs(
            RoutedEvent routedEvent,
            DataGridColumnHeader header,
            DataGridColumn column,
            string columnKey,
            FrameworkElement? anchor = null)
            : base(routedEvent, header)
        {
            Header = header;
            Column = column;
            ColumnKey = columnKey;
            Anchor = anchor ?? header;
        }

        public DataGridColumnHeader Header { get; }
        public DataGridColumn Column { get; }
        public string ColumnKey { get; }
        public FrameworkElement Anchor { get; }
    }

    public static class ColumnFilterHeader
    {
        public static readonly DependencyProperty IsFilterableProperty = DependencyProperty.RegisterAttached(
            "IsFilterable",
            typeof(bool),
            typeof(ColumnFilterHeader),
            new PropertyMetadata(false));

        public static readonly DependencyProperty IsFilterActiveProperty = DependencyProperty.RegisterAttached(
            "IsFilterActive",
            typeof(bool),
            typeof(ColumnFilterHeader),
            new PropertyMetadata(false));

        public static readonly DependencyProperty ColumnKeyProperty = DependencyProperty.RegisterAttached(
            "ColumnKey",
            typeof(string),
            typeof(ColumnFilterHeader),
            new PropertyMetadata(string.Empty));

        public static readonly DependencyProperty IsFilterTriggerButtonProperty = DependencyProperty.RegisterAttached(
            "IsFilterTriggerButton",
            typeof(bool),
            typeof(ColumnFilterHeader),
            new PropertyMetadata(false, OnIsFilterTriggerButtonChanged));

        public static readonly RoutedEvent ColumnFilterRequestedEvent = EventManager.RegisterRoutedEvent(
            "ColumnFilterRequested",
            RoutingStrategy.Bubble,
            typeof(EventHandler<ColumnFilterRequestedEventArgs>),
            typeof(ColumnFilterHeader));

        public static bool GetIsFilterable(DependencyObject obj) => (bool)obj.GetValue(IsFilterableProperty);
        public static void SetIsFilterable(DependencyObject obj, bool value) => obj.SetValue(IsFilterableProperty, value);

        public static bool GetIsFilterActive(DependencyObject obj) => (bool)obj.GetValue(IsFilterActiveProperty);
        public static void SetIsFilterActive(DependencyObject obj, bool value) => obj.SetValue(IsFilterActiveProperty, value);

        public static string GetColumnKey(DependencyObject obj) => (string)(obj.GetValue(ColumnKeyProperty) ?? string.Empty);
        public static void SetColumnKey(DependencyObject obj, string value) => obj.SetValue(ColumnKeyProperty, value ?? string.Empty);

        public static bool GetIsFilterTriggerButton(DependencyObject obj) => (bool)obj.GetValue(IsFilterTriggerButtonProperty);
        public static void SetIsFilterTriggerButton(DependencyObject obj, bool value) => obj.SetValue(IsFilterTriggerButtonProperty, value);

        private static void OnIsFilterTriggerButtonChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ButtonBase btn)
            {
                btn.Click -= OnTriggerButtonClick;
                if (e.NewValue is bool enabled && enabled)
                {
                    btn.Click += OnTriggerButtonClick;
                }
            }
        }

        private static void OnTriggerButtonClick(object sender, RoutedEventArgs e)
        {
            if (sender is not DependencyObject btn)
            {
                return;
            }
            DataGridColumnHeader? header = FindAncestor<DataGridColumnHeader>(btn);
            if (header?.Column is null)
            {
                return;
            }

            e.Handled = true;
            string colKey = ResolveColumnKey(header.Column);
            if (colKey.Length == 0)
            {
                return;
            }
            header.RaiseEvent(new ColumnFilterRequestedEventArgs(ColumnFilterRequestedEvent, header, header.Column, colKey, btn as FrameworkElement));
        }

        internal static string ResolveColumnKey(DataGridColumn col)
        {
            string explicitKey = GetColumnKey(col);
            if (!string.IsNullOrWhiteSpace(explicitKey))
            {
                return explicitKey.Trim();
            }
            string layoutKey = ColumnLayout.GetKey(col);
            if (!string.IsNullOrWhiteSpace(layoutKey))
            {
                return layoutKey.Trim();
            }
            return !string.IsNullOrWhiteSpace(col.SortMemberPath) ? col.SortMemberPath.Trim() : string.Empty;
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

    public sealed class TableFilterController<TRow> : IDisposable
    {
        private readonly DataGrid _grid;
        private readonly TableFilterEngine<TRow> _engine;
        private readonly ILocalizationProvider _loc;
        private readonly Action? _onNewRecordShortcut;
        private readonly Action<DataGridColumn, ListSortDirection?>? _onPopupSortChanged;

        private DependencyPropertyDescriptor? _itemsSourceDpd;
        private Popup? _popup;
        private ColumnFilterPopup? _popupContent;
        private ICollectionView? _attachedView;
        private INotifyCollectionChanged? _attachedNotifier;
        private bool _isHooked;
        private bool _isDisposed;

        public TableFilterController(
            DataGrid grid,
            TableFilterEngine<TRow> engine,
            ILocalizationProvider loc,
            Action? onNewRecordShortcut = null,
            Action<DataGridColumn, ListSortDirection?>? onPopupSortChanged = null)
        {
            _grid = grid ?? throw new ArgumentNullException(nameof(grid));
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
            _loc = loc ?? throw new ArgumentNullException(nameof(loc));
            _onNewRecordShortcut = onNewRecordShortcut;
            _onPopupSortChanged = onPopupSortChanged;

            _grid.Loaded += OnGridLoaded;
            _grid.Unloaded += OnGridUnloaded;
            if (_grid.IsLoaded)
            {
                Hook();
            }
        }

        public event EventHandler? ViewFiltered;

        public int VisibleRowCount { get; private set; }
        public int TotalRowCount { get; private set; }

        public void RefreshView()
        {
            if (_isDisposed)
            {
                return;
            }

            AttachCollectionViewFilter();
            SyncHeaderStates();
            _attachedView?.Refresh();
            UpdateCounts();
            ViewFiltered?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose()
        {
            if (_isDisposed)
            {
                return;
            }
            _isDisposed = true;
            _grid.Loaded -= OnGridLoaded;
            _grid.Unloaded -= OnGridUnloaded;
            Unhook();
            if (_attachedView is not null)
            {
                _attachedView.Filter = null;
                _attachedView = null;
            }
            if (_popup is not null)
            {
                _popup.IsOpen = false;
                _popup.Child = null;
            }
            _popupContent = null;
            _popup = null;
        }

        private void OnGridLoaded(object sender, RoutedEventArgs e) => Hook();

        private void OnGridUnloaded(object sender, RoutedEventArgs e)
        {
            if (_popup is not null && _popup.IsOpen)
            {
                _popup.IsOpen = false;
            }
            Unhook();
        }

        private void Hook()
        {
            if (_isHooked || _isDisposed)
            {
                return;
            }
            _isHooked = true;
            _grid.AddHandler(ColumnFilterHeader.ColumnFilterRequestedEvent, new EventHandler<ColumnFilterRequestedEventArgs>(OnColumnFilterRequested));
            _grid.PreviewKeyDown += OnGridPreviewKeyDown;
            _engine.FiltersChanged += OnEngineFiltersChanged;

            _itemsSourceDpd ??= DependencyPropertyDescriptor.FromProperty(ItemsControl.ItemsSourceProperty, typeof(DataGrid));
            _itemsSourceDpd?.AddValueChanged(_grid, OnItemsSourceChanged);

            AttachCollectionViewFilter();
            SyncHeaderStates();
            UpdateCounts();
        }

        private void Unhook()
        {
            if (!_isHooked)
            {
                return;
            }
            _isHooked = false;
            _grid.RemoveHandler(ColumnFilterHeader.ColumnFilterRequestedEvent, new EventHandler<ColumnFilterRequestedEventArgs>(OnColumnFilterRequested));
            _grid.PreviewKeyDown -= OnGridPreviewKeyDown;
            _engine.FiltersChanged -= OnEngineFiltersChanged;
            _itemsSourceDpd?.RemoveValueChanged(_grid, OnItemsSourceChanged);
            if (_attachedNotifier is not null)
            {
                _attachedNotifier.CollectionChanged -= OnSourceCollectionChanged;
                _attachedNotifier = null;
            }
        }

        private void OnEngineFiltersChanged(object? sender, EventArgs e) => RefreshView();

        private void OnItemsSourceChanged(object? sender, EventArgs e) => RefreshView();

        private void OnSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (_isDisposed || !_isHooked)
            {
                return;
            }
            UpdateCounts();
            ViewFiltered?.Invoke(this, EventArgs.Empty);
        }

        private void OnGridPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.N &&
                (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
                InlineCreateBehavior.GetIsEnabled(_grid) &&
                _onNewRecordShortcut is not null)
            {
                e.Handled = true;
                _onNewRecordShortcut();
            }
        }

        private void OnColumnFilterRequested(object? sender, ColumnFilterRequestedEventArgs e)
        {
            ColumnFilterDescriptor<TRow>? descriptor = _engine.GetDescriptor(e.ColumnKey);
            if (descriptor is null || !descriptor.IsFilterable)
            {
                return;
            }

            EnsurePopupCreated();
            IEnumerable<TRow> allRows = EnumerateSourceRows();
            IReadOnlyList<DistinctFilterValue> distinctValues = _engine.GetDistinctValuesForColumn(allRows, e.ColumnKey);
            ColumnFilterCriterion? existing = _engine.GetColumnFilter(e.ColumnKey);
            bool canSort = _grid.CanUserSortColumns && e.Column.CanUserSort && _grid.Items.CanSort &&
                !string.IsNullOrEmpty(e.Column.SortMemberPath);
            ListSortDirection? initialSort = canSort ? e.Column.SortDirection : null;

            _popupContent!.LoadForColumn(
                e.ColumnKey,
                _loc.Get(descriptor.HeaderKey),
                descriptor.DataType,
                distinctValues,
                existing,
                canSort,
                initialSort,
                _loc,
                (criterion, sort) =>
                {
                    if (canSort && sort != initialSort)
                    {
                        ApplyColumnSort(e.Column, sort);
                        _onPopupSortChanged?.Invoke(e.Column, sort);
                    }
                    if (criterion is null)
                    {
                        _engine.ClearColumnFilter(e.ColumnKey);
                    }
                    else
                    {
                        _engine.SetColumnFilter(criterion);
                    }
                    _popup!.IsOpen = false;
                },
                () => _popup!.IsOpen = false);

            // Re-anchor on every request so the popup follows the clicked trigger/header.
            _popup!.IsOpen = false;
            _popup.PlacementTarget = e.Anchor;
            _popup.Placement = PlacementMode.Bottom;
            _popup.VerticalOffset = 6;
            _popup.StaysOpen = false;
            _popup.IsOpen = true;
            _popupContent.FocusExpressionInput();
        }

        private void ApplyColumnSort(DataGridColumn column, ListSortDirection? direction)
        {
            SortDescriptionCollection sortDescriptions = _grid.Items.SortDescriptions;
            using (_grid.Items.DeferRefresh())
            {
                if (direction is ListSortDirection value)
                {
                    sortDescriptions.Clear();
                    sortDescriptions.Add(new SortDescription(column.SortMemberPath, value));
                    foreach (DataGridColumn gridColumn in _grid.Columns)
                    {
                        gridColumn.SortDirection = ReferenceEquals(gridColumn, column) ? direction : null;
                    }
                }
                else
                {
                    for (int i = sortDescriptions.Count - 1; i >= 0; i--)
                    {
                        if (string.Equals(sortDescriptions[i].PropertyName, column.SortMemberPath, StringComparison.Ordinal))
                        {
                            sortDescriptions.RemoveAt(i);
                        }
                    }
                    column.SortDirection = null;
                }
            }
        }

        private void EnsurePopupCreated()
        {
            if (_popup is not null)
            {
                return;
            }
            _popupContent = new ColumnFilterPopup();
            _popup = new Popup
            {
                Child = _popupContent,
                StaysOpen = false,
                AllowsTransparency = true,
                PopupAnimation = PopupAnimation.None,
            };
        }

        private void AttachCollectionViewFilter()
        {
            IEnumerable? src = _grid.ItemsSource;
            if (_attachedNotifier is not null && !ReferenceEquals(_attachedNotifier, src as INotifyCollectionChanged))
            {
                _attachedNotifier.CollectionChanged -= OnSourceCollectionChanged;
                _attachedNotifier = null;
            }

            if (src is null)
            {
                if (_attachedView is not null)
                {
                    _attachedView.Filter = null;
                    _attachedView = null;
                }
                return;
            }

            ICollectionView view = CollectionViewSource.GetDefaultView(src);
            if (!ReferenceEquals(_attachedView, view))
            {
                if (_attachedView is not null)
                {
                    _attachedView.Filter = null;
                }
                _attachedView = view;
            }

            if (_attachedView is not null)
            {
                _attachedView.Filter = MatchesObject;
            }

            INotifyCollectionChanged? nextNotifier = src as INotifyCollectionChanged;
            if (!ReferenceEquals(_attachedNotifier, nextNotifier))
            {
                if (_attachedNotifier is not null)
                {
                    _attachedNotifier.CollectionChanged -= OnSourceCollectionChanged;
                }
                _attachedNotifier = nextNotifier;
                if (_attachedNotifier is not null)
                {
                    _attachedNotifier.CollectionChanged += OnSourceCollectionChanged;
                }
            }
        }

        private bool MatchesObject(object obj)
            => obj is TRow row && _engine.Matches(row);

        private void SyncHeaderStates()
        {
            foreach (DataGridColumn col in _grid.Columns)
            {
                string key = ColumnFilterHeader.ResolveColumnKey(col);
                ColumnFilterDescriptor<TRow>? desc = _engine.GetDescriptor(key);
                bool isFilterable = desc is not null && desc.IsFilterable;
                ColumnFilterHeader.SetIsFilterable(col, isFilterable);
                ColumnFilterHeader.SetIsFilterActive(col, isFilterable && _engine.IsColumnFiltered(key));
            }
        }

        private void UpdateCounts()
        {
            int total = 0;
            int visible = 0;
            foreach (TRow row in EnumerateSourceRows())
            {
                total++;
                if (_engine.Matches(row))
                {
                    visible++;
                }
            }
            TotalRowCount = total;
            VisibleRowCount = visible;
        }

        private IEnumerable<TRow> EnumerateSourceRows()
        {
            if (_grid.ItemsSource is IEnumerable src)
            {
                foreach (object? item in src)
                {
                    if (item is TRow row)
                    {
                        yield return row;
                    }
                }
            }
        }
    }
}
