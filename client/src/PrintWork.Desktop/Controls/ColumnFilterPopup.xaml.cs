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
        public string DisplayWithCount => $"{Label} ({Count})";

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
        private Action<ColumnFilterCriterion?>? _onApply;
        private Action? _onCancel;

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
            ILocalizationProvider loc,
            Action<ColumnFilterCriterion?> onApply,
            Action onCancel)
        {
            _columnKey = columnKey;
            _dataType = dataType;
            _loc = loc;
            _onApply = onApply;
            _onCancel = onCancel;

            TitleText.Text = loc.Format(LocalizationKeys.FilterColumnTitle, columnTitle);
            ExpressionBox.Text = existing?.ExpressionText ?? string.Empty;
            ErrorText.Text = string.Empty;
            ErrorText.Visibility = Visibility.Collapsed;
            ValueSearchBox.Text = string.Empty;

            BuildPresets(dataType, loc);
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

        private void BuildPresets(FilterColumnDataType dataType, ILocalizationProvider loc)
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

            AddPresetButton(loc.Get(LocalizationKeys.FilterOpIsBlank), FilterOperator.IsBlank);
            AddPresetButton(loc.Get(LocalizationKeys.FilterOpIsNotBlank), FilterOperator.IsNotBlank);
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
                });
            };
            PresetBar.Children.Add(btn);
        }

        private void PopulateChecklist(
            IReadOnlyList<DistinctFilterValue> distinctValues,
            ColumnFilterCriterion? existing,
            ILocalizationProvider loc)
        {
            _allItems.Clear();
            bool hasChecklist = existing?.HasChecklistFilter ?? false;
            string blankLabel = loc.Get(LocalizationKeys.FilterBlankItem);

            foreach (DistinctFilterValue dv in distinctValues)
            {
                bool isChecked = !hasChecklist ||
                    (dv.IsBlank
                        ? existing!.IncludeBlankInChecklist
                        : (existing!.SelectedChecklistValues?.Contains(dv.NormalizedKey) ?? false));
                string label = dv.IsBlank ? blankLabel : dv.DisplayLabel;
                _allItems.Add(new ChecklistValueItem(dv.NormalizedKey, label, dv.IsBlank, dv.Count, isChecked));
            }
        }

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

        private void OnClearClick(object sender, RoutedEventArgs e)
        {
            _onApply?.Invoke(null);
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
            if (hasChecklistFilter)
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

            if (parsedNode is null && !hasChecklistFilter)
            {
                _onApply?.Invoke(null);
                return;
            }

            _onApply?.Invoke(new ColumnFilterCriterion
            {
                ColumnKey = _columnKey,
                ExpressionText = expr.Length > 0 ? expr : null,
                ParsedExpression = parsedNode,
                HasChecklistFilter = hasChecklistFilter,
                SelectedChecklistValues = selectedValues,
                IncludeBlankInChecklist = includeBlank,
            });
        }
    }
}
