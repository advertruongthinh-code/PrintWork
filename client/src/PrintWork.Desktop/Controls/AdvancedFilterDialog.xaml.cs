using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;

namespace PrintWork.Desktop.Controls
{
    public sealed class AdvancedFilterColumnMeta
    {
        public AdvancedFilterColumnMeta(string columnKey, string headerLabel, FilterColumnDataType dataType)
        {
            ColumnKey = columnKey;
            HeaderLabel = headerLabel;
            DataType = dataType;
        }

        public string ColumnKey { get; }
        public string HeaderLabel { get; }
        public FilterColumnDataType DataType { get; }
    }

    public sealed class OperatorOption
    {
        public OperatorOption(FilterOperator op, string label)
        {
            Operator = op;
            Label = label;
        }

        public FilterOperator Operator { get; }
        public string Label { get; }
    }

    public sealed class AdvancedFilterRuleRow : INotifyPropertyChanged
    {
        private readonly ILocalizationProvider _loc;
        private readonly Action _onChanged;
        private AdvancedFilterColumnMeta _selectedColumn;
        private OperatorOption _selectedOperator;
        private string _value1 = string.Empty;
        private string _value2 = string.Empty;

        public AdvancedFilterRuleRow(
            IReadOnlyList<AdvancedFilterColumnMeta> columns,
            ILocalizationProvider loc,
            Action onChanged,
            AdvancedFilterRule? seed = null)
        {
            AvailableColumns = columns;
            _loc = loc;
            _onChanged = onChanged;
            _selectedColumn = (seed is not null ? columns.FirstOrDefault(c => c.ColumnKey == seed.ColumnKey) : null) ?? columns[0];
            AvailableOperators = new ObservableCollection<OperatorOption>();
            RebuildOperators(seed?.Operator);
            _selectedOperator = AvailableOperators[0];
            if (seed is not null)
            {
                OperatorOption? matched = AvailableOperators.FirstOrDefault(o => o.Operator == seed.Operator);
                if (matched is not null)
                {
                    _selectedOperator = matched;
                }
                _value1 = seed.Value1 ?? string.Empty;
                _value2 = seed.Value2 ?? string.Empty;
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public AdvancedFilterGroupRow? ParentGroup { get; set; }
        public IReadOnlyList<AdvancedFilterColumnMeta> AvailableColumns { get; }
        public ObservableCollection<OperatorOption> AvailableOperators { get; }

        public AdvancedFilterColumnMeta SelectedColumn
        {
            get => _selectedColumn;
            set
            {
                if (value is not null && !ReferenceEquals(_selectedColumn, value))
                {
                    _selectedColumn = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedColumn)));
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value1Placeholder)));
                    RebuildOperators(null);
                    _onChanged();
                }
            }
        }

        public OperatorOption SelectedOperator
        {
            get => _selectedOperator;
            set
            {
                if (value is not null && !ReferenceEquals(_selectedOperator, value))
                {
                    _selectedOperator = value;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedOperator)));
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NeedsValue1)));
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value2Visibility)));
                    _onChanged();
                }
            }
        }

        public string Value1
        {
            get => _value1;
            set
            {
                string next = value ?? string.Empty;
                if (!string.Equals(_value1, next, StringComparison.Ordinal))
                {
                    _value1 = next;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value1)));
                    _onChanged();
                }
            }
        }

        public string Value2
        {
            get => _value2;
            set
            {
                string next = value ?? string.Empty;
                if (!string.Equals(_value2, next, StringComparison.Ordinal))
                {
                    _value2 = next;
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value2)));
                    _onChanged();
                }
            }
        }

        public bool NeedsValue1 => _selectedOperator.Operator is not (
            FilterOperator.Today or FilterOperator.Yesterday or FilterOperator.Last7Days or
            FilterOperator.ThisMonth or FilterOperator.LastMonth or
            FilterOperator.IsBlank or FilterOperator.IsNotBlank);

        public Visibility Value2Visibility => _selectedOperator.Operator == FilterOperator.Between
            ? Visibility.Visible
            : Visibility.Collapsed;

        public string Value1Placeholder => _selectedColumn.DataType == FilterColumnDataType.Date
            ? "dd/MM/yyyy"
            : string.Empty;

        private void RebuildOperators(FilterOperator? preferred)
        {
            AvailableOperators.Clear();
            switch (_selectedColumn.DataType)
            {
                case FilterColumnDataType.Number:
                    AddOp(FilterOperator.Equals, LocalizationKeys.FilterOpEquals);
                    AddOp(FilterOperator.NotEquals, LocalizationKeys.FilterOpNotEquals);
                    AddOp(FilterOperator.GreaterThan, LocalizationKeys.FilterOpGreaterThan);
                    AddOp(FilterOperator.GreaterOrEqual, LocalizationKeys.FilterOpGreaterOrEqual);
                    AddOp(FilterOperator.LessThan, LocalizationKeys.FilterOpLessThan);
                    AddOp(FilterOperator.LessOrEqual, LocalizationKeys.FilterOpLessOrEqual);
                    AddOp(FilterOperator.Between, LocalizationKeys.FilterOpBetween);
                    AddOp(FilterOperator.IsBlank, LocalizationKeys.FilterOpIsBlank);
                    AddOp(FilterOperator.IsNotBlank, LocalizationKeys.FilterOpIsNotBlank);
                    break;
                case FilterColumnDataType.Date:
                    AddOp(FilterOperator.OnDay, LocalizationKeys.FilterOpOnDay);
                    AddOp(FilterOperator.NotOnDay, LocalizationKeys.FilterOpNotOnDay);
                    AddOp(FilterOperator.After, LocalizationKeys.FilterOpAfter);
                    AddOp(FilterOperator.OnOrAfter, LocalizationKeys.FilterOpOnOrAfter);
                    AddOp(FilterOperator.Before, LocalizationKeys.FilterOpBefore);
                    AddOp(FilterOperator.OnOrBefore, LocalizationKeys.FilterOpOnOrBefore);
                    AddOp(FilterOperator.Between, LocalizationKeys.FilterOpBetween);
                    AddOp(FilterOperator.Today, LocalizationKeys.FilterOpToday);
                    AddOp(FilterOperator.Yesterday, LocalizationKeys.FilterOpYesterday);
                    AddOp(FilterOperator.Last7Days, LocalizationKeys.FilterOpLast7Days);
                    AddOp(FilterOperator.ThisMonth, LocalizationKeys.FilterOpThisMonth);
                    AddOp(FilterOperator.LastMonth, LocalizationKeys.FilterOpLastMonth);
                    AddOp(FilterOperator.IsBlank, LocalizationKeys.FilterOpIsBlank);
                    AddOp(FilterOperator.IsNotBlank, LocalizationKeys.FilterOpIsNotBlank);
                    break;
                case FilterColumnDataType.Enum:
                    AddOp(FilterOperator.Equals, LocalizationKeys.FilterOpEquals);
                    AddOp(FilterOperator.NotEquals, LocalizationKeys.FilterOpNotEquals);
                    AddOp(FilterOperator.Contains, LocalizationKeys.FilterOpContains);
                    AddOp(FilterOperator.IsBlank, LocalizationKeys.FilterOpIsBlank);
                    AddOp(FilterOperator.IsNotBlank, LocalizationKeys.FilterOpIsNotBlank);
                    break;
                default:
                    AddOp(FilterOperator.Contains, LocalizationKeys.FilterOpContains);
                    AddOp(FilterOperator.NotContains, LocalizationKeys.FilterOpNotContains);
                    AddOp(FilterOperator.Equals, LocalizationKeys.FilterOpEquals);
                    AddOp(FilterOperator.NotEquals, LocalizationKeys.FilterOpNotEquals);
                    AddOp(FilterOperator.StartsWith, LocalizationKeys.FilterOpStartsWith);
                    AddOp(FilterOperator.EndsWith, LocalizationKeys.FilterOpEndsWith);
                    AddOp(FilterOperator.Wildcard, LocalizationKeys.FilterOpWildcard);
                    AddOp(FilterOperator.IsBlank, LocalizationKeys.FilterOpIsBlank);
                    AddOp(FilterOperator.IsNotBlank, LocalizationKeys.FilterOpIsNotBlank);
                    break;
            }

            SelectedOperator = (preferred.HasValue ? AvailableOperators.FirstOrDefault(o => o.Operator == preferred.Value) : null)
                ?? AvailableOperators[0];
        }

        private void AddOp(FilterOperator op, string locKey)
            => AvailableOperators.Add(new OperatorOption(op, _loc.Get(locKey)));
    }

    public sealed class AdvancedFilterGroupRow
    {
        public AdvancedFilterGroupRow(int groupIndex, ILocalizationProvider loc)
        {
            GroupTitle = $"{loc.Get(LocalizationKeys.FilterLogicOr)} #{groupIndex}";
            AddAndRuleLabel = $"+ {loc.Get(LocalizationKeys.FilterLogicAnd)}";
        }

        public string GroupTitle { get; }
        public string AddAndRuleLabel { get; }
        public ObservableCollection<AdvancedFilterRuleRow> Rules { get; } = new();
    }

    public partial class AdvancedFilterDialog : Window
    {
        private readonly IReadOnlyList<AdvancedFilterColumnMeta> _columns;
        private readonly ILocalizationProvider _loc;
        private readonly ObservableCollection<AdvancedFilterGroupRow> _groups = new();

        public AdvancedFilterDialog(
            IReadOnlyList<AdvancedFilterColumnMeta> columns,
            IReadOnlyList<AdvancedFilterOrGroup> existingGroups,
            ILocalizationProvider loc)
        {
            InitializeComponent();
            _columns = columns ?? throw new ArgumentNullException(nameof(columns));
            _loc = loc ?? throw new ArgumentNullException(nameof(loc));
            GroupsItemsControl.ItemsSource = _groups;

            if (existingGroups is not null && existingGroups.Count > 0)
            {
                foreach (AdvancedFilterOrGroup g in existingGroups)
                {
                    var groupRow = new AdvancedFilterGroupRow(_groups.Count + 1, _loc);
                    foreach (AdvancedFilterRule r in g.Rules)
                    {
                        var ruleRow = new AdvancedFilterRuleRow(_columns, _loc, UpdatePreview, r) { ParentGroup = groupRow };
                        groupRow.Rules.Add(ruleRow);
                    }
                    if (groupRow.Rules.Count > 0)
                    {
                        _groups.Add(groupRow);
                    }
                }
            }

            if (_groups.Count == 0 && _columns.Count > 0)
            {
                AddGroup();
            }
            UpdatePreview();
        }

        public IReadOnlyList<AdvancedFilterOrGroup> ResultGroups { get; private set; } = Array.Empty<AdvancedFilterOrGroup>();

        private void AddGroup()
        {
            var groupRow = new AdvancedFilterGroupRow(_groups.Count + 1, _loc);
            var ruleRow = new AdvancedFilterRuleRow(_columns, _loc, UpdatePreview) { ParentGroup = groupRow };
            groupRow.Rules.Add(ruleRow);
            _groups.Add(groupRow);
        }

        private void OnAddGroupClick(object sender, RoutedEventArgs e)
        {
            AddGroup();
            UpdatePreview();
        }

        private void OnRemoveGroupClick(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: AdvancedFilterGroupRow group })
            {
                _groups.Remove(group);
                UpdatePreview();
            }
        }

        private void OnAddRuleClick(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: AdvancedFilterGroupRow group } && _columns.Count > 0)
            {
                var ruleRow = new AdvancedFilterRuleRow(_columns, _loc, UpdatePreview) { ParentGroup = group };
                group.Rules.Add(ruleRow);
                UpdatePreview();
            }
        }

        private void OnRemoveRuleClick(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: AdvancedFilterRuleRow rule } && rule.ParentGroup is not null)
            {
                rule.ParentGroup.Rules.Remove(rule);
                if (rule.ParentGroup.Rules.Count == 0)
                {
                    _groups.Remove(rule.ParentGroup);
                }
                UpdatePreview();
            }
        }

        private void OnClearAllClick(object sender, RoutedEventArgs e)
        {
            ResultGroups = Array.Empty<AdvancedFilterOrGroup>();
            DialogResult = true;
            Close();
        }

        private void OnCancelClick(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void OnApplyClick(object sender, RoutedEventArgs e)
        {
            ValidationErrorText.Text = string.Empty;
            ValidationErrorText.Visibility = Visibility.Collapsed;

            var built = new List<AdvancedFilterOrGroup>();
            foreach (AdvancedFilterGroupRow g in _groups)
            {
                var orGroup = new AdvancedFilterOrGroup();
                foreach (AdvancedFilterRuleRow r in g.Rules)
                {
                    if (!ValidateRule(r, out string? errorMsg))
                    {
                        ValidationErrorText.Text = errorMsg ?? _loc.Get(LocalizationKeys.FilterErrInvalidSyntax);
                        ValidationErrorText.Visibility = Visibility.Visible;
                        return;
                    }
                    orGroup.Rules.Add(new AdvancedFilterRule
                    {
                        ColumnKey = r.SelectedColumn.ColumnKey,
                        Operator = r.SelectedOperator.Operator,
                        Value1 = r.NeedsValue1 ? r.Value1.Trim() : null,
                        Value2 = r.SelectedOperator.Operator == FilterOperator.Between ? r.Value2.Trim() : null,
                    });
                }
                if (orGroup.Rules.Count > 0)
                {
                    built.Add(orGroup);
                }
            }

            ResultGroups = built;
            DialogResult = true;
            Close();
        }

        private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                DialogResult = false;
                Close();
            }
        }

        private bool ValidateRule(AdvancedFilterRuleRow rule, out string? error)
        {
            error = null;
            if (!rule.NeedsValue1)
            {
                return true;
            }
            if (string.IsNullOrWhiteSpace(rule.Value1))
            {
                error = _loc.Get(LocalizationKeys.FilterErrInvalidSyntax);
                return false;
            }

            if (rule.SelectedColumn.DataType == FilterColumnDataType.Number)
            {
                if (!FilterValueHelper.TryParseDecimalInput(rule.Value1, out decimal n1))
                {
                    error = _loc.Get(LocalizationKeys.FilterErrInvalidNumber);
                    return false;
                }
                if (rule.SelectedOperator.Operator == FilterOperator.Between)
                {
                    if (!FilterValueHelper.TryParseDecimalInput(rule.Value2, out decimal n2))
                    {
                        error = _loc.Get(LocalizationKeys.FilterErrInvalidNumber);
                        return false;
                    }
                    if (n1 > n2)
                    {
                        error = _loc.Get(LocalizationKeys.FilterErrReversedRange);
                        return false;
                    }
                }
            }
            else if (rule.SelectedColumn.DataType == FilterColumnDataType.Date)
            {
                if (!FilterValueHelper.TryParseVietnamDate(rule.Value1, out DateTimeOffset d1, out _))
                {
                    error = _loc.Get(LocalizationKeys.FilterErrInvalidDate);
                    return false;
                }
                if (rule.SelectedOperator.Operator == FilterOperator.Between)
                {
                    if (!FilterValueHelper.TryParseVietnamDate(rule.Value2, out DateTimeOffset d2, out _))
                    {
                        error = _loc.Get(LocalizationKeys.FilterErrInvalidDate);
                        return false;
                    }
                    if (FilterValueHelper.StartOfVietnamDay(d1) > FilterValueHelper.EndOfVietnamDay(d2))
                    {
                        error = _loc.Get(LocalizationKeys.FilterErrReversedRange);
                        return false;
                    }
                }
            }

            return true;
        }

        private void UpdatePreview()
        {
            string andWord = " " + _loc.Get(LocalizationKeys.FilterLogicAnd) + " ";
            string orWord = "  " + _loc.Get(LocalizationKeys.FilterLogicOr) + "  ";
            var groupTexts = new List<string>(_groups.Count);
            foreach (AdvancedFilterGroupRow g in _groups)
            {
                var ruleTexts = new List<string>(g.Rules.Count);
                foreach (AdvancedFilterRuleRow r in g.Rules)
                {
                    string val = r.NeedsValue1
                        ? (r.SelectedOperator.Operator == FilterOperator.Between ? $"{r.Value1}..{r.Value2}" : r.Value1)
                        : string.Empty;
                    ruleTexts.Add($"{r.SelectedColumn.HeaderLabel} [{r.SelectedOperator.Label}] {val}".Trim());
                }
                if (ruleTexts.Count > 0)
                {
                    groupTexts.Add("(" + string.Join(andWord, ruleTexts) + ")");
                }
            }
            PreviewText.Text = groupTexts.Count > 0 ? string.Join(orWord, groupTexts) : "-";
        }
    }
}
