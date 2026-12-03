using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;

namespace PrintWork.Desktop.Controls
{
    public sealed class ChecklistValueItem : INotifyPropertyChanged
    {
        private bool _isChecked;

        public ChecklistValueItem(string normalizedKey, string label, bool isBlank, int count, bool isChecked)
        {
            NormalizedKey = normalizedKey;
            Label = label;
            IsBlank = isBlank;
            Count = count;
            _isChecked = isChecked;
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public string NormalizedKey { get; }
        public string Label { get; }
        public bool IsBlank { get; }
        public int Count { get; }

        public bool IsChecked
        {
            get => _isChecked;
            set
            {
                if (_isChecked != value)
                {
                    _isChecked = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChecked)));
                }
            }
        }
    }

    public partial class ColumnFilterPopup : UserControl
    {
        private readonly List<ChecklistValueItem> _allItems = new();
        private readonly ObservableCollection<ChecklistValueItem> _visibleItems = new();

        private string _columnKey = string.Empty;
        private FilterColumnDataType _dataType;
        private ILocalizationProvider? _loc;
        private Action<ColumnFilterCriterion?, ListSortDirection?>? _onApply;
        private Action? _onCancel;
        private ListSortDirection? _sortDirection;
        private ColumnFilterCriterion? _existingCriterion;

        public ColumnFilterPopup()
        {
            InitializeComponent();
            ValuesListBox.ItemsSource = _visibleItems;
        }

        public void LoadForColumn(
            string columnKey,
            string columnTitle,
            FilterColumnDataType dataType,
            IReadOnlyList<DistinctFilterValue> distinctValues,
            ColumnFilterCriterion? existing,
            bool canSort,
            ListSortDirection? sortDirection,
            ILocalizationProvider loc,
            Action<ColumnFilterCriterion?, ListSortDirection?> onApply,
            Action onCancel)
        {
            _columnKey = columnKey;
            _dataType = dataType;
            _loc = loc;
            _onApply = onApply;
            _onCancel = onCancel;
            _existingCriterion = existing;

            TitleText.Text = loc.Format(LocalizationKeys.FilterColumnTitle, columnTitle);
            SortOptions.Visibility = canSort ? Visibility.Visible : Visibility.Collapsed;
            SetSortDirection(sortDirection);
            ExpressionBox.Text = existing?.ExpressionText ?? string.Empty;
            ErrorText.Text = string.Empty;
            ErrorText.Visibility = Visibility.Collapsed;
            ValueSearchBox.Text = string.Empty;

            BuildPresets(dataType, distinctValues.Any(value => value.IsBlank), loc);
            PopulateChecklist(distinctValues, existing, loc);
            RefreshVisibleChecklist();
            UpdateSelectAllState();
        }

        public void FocusExpressionInput()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                ExpressionBox.Focus();
                ExpressionBox.SelectAll();
            }));
        }

        private void BuildPresets(FilterColumnDataType dataType, bool hasBlankValues, ILocalizationProvider loc)
        {
            PresetBar.Children.Clear();

            if (dataType == FilterColumnDataType.Date)
            {
                AddPresetButton(loc.Get(LocalizationKeys.FilterOpToday), FilterOperator.Today);
                AddPresetButton(loc.Get(LocalizationKeys.FilterOpYesterday), FilterOperator.Yesterday);
                AddPresetButton(loc.Get(LocalizationKeys.FilterOpLast7Days), FilterOperator.Last7Days);
                AddPresetButton(loc.Get(LocalizationKeys.FilterOpThisMonth), FilterOperator.ThisMonth);
                AddPresetButton(loc.Get(LocalizationKeys.FilterOpLastMonth), FilterOperator.LastMonth);
            }

            if (hasBlankValues ||
                _existingCriterion?.QuickOperator is FilterOperator.IsBlank or FilterOperator.IsNotBlank)
            {
                AddPresetButton(loc.Get(LocalizationKeys.FilterOpIsBlank), FilterOperator.IsBlank);
                AddPresetButton(loc.Get(LocalizationKeys.FilterOpIsNotBlank), FilterOperator.IsNotBlank);
            }
            PresetBar.Visibility = PresetBar.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void AddPresetButton(string label, FilterOperator op)
        {
            var btn = new Button
            {
                Content = label,
                Margin = new Thickness(0, 0, 4, 4),
                Padding = new Thickness(8, 3, 8, 3),
                MinHeight = 24,
                FontSize = 11.5,
            };
            btn.Click += (_, _) =>
            {
                _onApply?.Invoke(new ColumnFilterCriterion
                {
                    ColumnKey = _columnKey,
                    QuickOperator = op,
                }, _sortDirection);
            };
            PresetBar.Children.Add(btn);
        }

        private void PopulateChecklist(
            IReadOnlyList<DistinctFilterValue> distinctValues,
            ColumnFilterCriterion? existing,
            ILocalizationProvider loc)
        {
            _allItems.Clear();
            string blankLabel = loc.Get(LocalizationKeys.FilterBlankItem);

            foreach (DistinctFilterValue dv in distinctValues)
            {
                string label = dv.IsBlank ? blankLabel : dv.DisplayLabel;
                _allItems.Add(new ChecklistValueItem(dv.NormalizedKey, label, dv.IsBlank, dv.Count,
                    IsValueSelected(existing, dv.NormalizedKey, dv.IsBlank)));
            }
        }

        private static bool IsValueSelected(ColumnFilterCriterion? criterion, string key, bool isBlank)
            => criterion is not { HasChecklistFilter: true } ||
                (isBlank ? criterion.IncludeBlankInChecklist : criterion.SelectedChecklistValues?.Contains(key) == true);

        private void RefreshVisibleChecklist()
        {
            _visibleItems.Clear();
            string needle = VietnameseTextNormalizer.Normalize(ValueSearchBox.Text.Trim());
            foreach (ChecklistValueItem item in _allItems)
            {
                if (needle.Length == 0 ||
                    VietnameseTextNormalizer.Normalize(item.Label).IndexOf(needle, StringComparison.Ordinal) >= 0)
                {
                    _visibleItems.Add(item);
                }
            }
        }

        private void UpdateSelectAllState()
        {
            if (_visibleItems.Count == 0)
            {
                SelectAllCheckBox.IsChecked = false;
                return;
            }
            bool allChecked = _visibleItems.All(i => i.IsChecked);
            bool anyChecked = _visibleItems.Any(i => i.IsChecked);
            SelectAllCheckBox.IsChecked = allChecked ? true : (anyChecked ? (bool?)null : false);
        }

        private void OnValueSearchTextChanged(object sender, TextChangedEventArgs e)
        {
            RefreshVisibleChecklist();
            UpdateSelectAllState();
        }

        private void OnSelectAllClick(object sender, RoutedEventArgs e)
        {
            bool target = SelectAllCheckBox.IsChecked == true;
            foreach (ChecklistValueItem item in _visibleItems)
            {
                item.IsChecked = target;
            }
        }

        private void OnItemCheckClick(object sender, RoutedEventArgs e) => UpdateSelectAllState();

        private void OnSortAscendingClick(object sender, RoutedEventArgs e)
            => ToggleSortDirection(ListSortDirection.Ascending);

        private void OnSortDescendingClick(object sender, RoutedEventArgs e)
            => ToggleSortDirection(ListSortDirection.Descending);

        private void ToggleSortDirection(ListSortDirection direction)
            => SetSortDirection(_sortDirection == direction ? null : direction);

        private void SetSortDirection(ListSortDirection? direction)
        {
            _sortDirection = direction;
            SortAscendingButton.Tag = direction == ListSortDirection.Ascending;
            SortDescendingButton.Tag = direction == ListSortDirection.Descending;
        }

        private void OnClearClick(object sender, RoutedEventArgs e)
        {
            _onApply?.Invoke(null, null);
        }

        private void OnCancelClick(object sender, RoutedEventArgs e)
        {
            _onCancel?.Invoke();
        }

        private void OnApplyClick(object sender, RoutedEventArgs e) => ApplyFilter();

        private void OnExpressionKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                ApplyFilter();
            }
        }

        private void OnPopupPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                _onCancel?.Invoke();
            }
        }

        private void ApplyFilter()
        {
            if (_loc is null)
            {
                return;
            }

            ErrorText.Text = string.Empty;
            ErrorText.Visibility = Visibility.Collapsed;

            ParsedFilterNode? parsedNode = null;
            string expr = ExpressionBox.Text.Trim();
            if (expr.Length > 0)
            {
                FilterParseResult res = FilterExpressionParser.Parse(expr, _dataType);
                if (!res.IsSuccess)
                {
                    ErrorText.Text = _loc.Get(res.ErrorKey ?? LocalizationKeys.FilterErrInvalidSyntax);
                    ErrorText.Visibility = Visibility.Visible;
                    return;
                }
                parsedNode = res.Node;
            }

            bool allChecked = _allItems.All(i => i.IsChecked);
            bool hasChecklistFilter = !allChecked && _allItems.Count > 0;
            HashSet<string>? selectedValues = null;
            bool includeBlank = false;
            bool checklistChanged = _allItems.Any(item =>
                item.IsChecked != IsValueSelected(_existingCriterion, item.NormalizedKey, item.IsBlank));
            if (!checklistChanged && _existingCriterion is { HasChecklistFilter: true } existing)
            {
                // The checklist shows only values available under the other active filters.
                hasChecklistFilter = true;
                selectedValues = existing.SelectedChecklistValues;
                includeBlank = existing.IncludeBlankInChecklist;
            }
            else if (hasChecklistFilter)
            {
                selectedValues = new HashSet<string>(StringComparer.Ordinal);
                foreach (ChecklistValueItem item in _allItems)
                {
                    if (!item.IsChecked)
                    {
                        continue;
                    }
                    if (item.IsBlank)
                    {
                        includeBlank = true;
                    }
                    else
                    {
                        selectedValues.Add(item.NormalizedKey);
                    }
                }
            }

            FilterOperator? quickOperator = parsedNode is null ? _existingCriterion?.QuickOperator : null;
            if (parsedNode is null && !hasChecklistFilter && !quickOperator.HasValue)
            {
                _onApply?.Invoke(null, _sortDirection);
                return;
            }

            _onApply?.Invoke(new ColumnFilterCriterion
            {
                ColumnKey = _columnKey,
                ExpressionText = expr.Length > 0 ? expr : null,
                ParsedExpression = parsedNode,
                QuickOperator = quickOperator,
                HasChecklistFilter = hasChecklistFilter,
                SelectedChecklistValues = selectedValues,
                IncludeBlankInChecklist = includeBlank,
            }, _sortDirection);
        }
    }
}
