using System;
using System.Collections.Generic;
using System.Linq;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.Filtering
{
    public sealed class TableFilterEngine<TRow>
    {
        private readonly Dictionary<string, ColumnFilterDescriptor<TRow>> _descriptors;
        private readonly IReadOnlyList<ColumnFilterDescriptor<TRow>> _orderedDescriptors;
        private readonly Func<TRow, IEnumerable<string?>> _quickSearchFieldsSelector;
        private readonly Func<TRow, string, bool>? _quickStatusMatcher;
        private readonly Func<DateTimeOffset> _clock;
        private readonly Dictionary<string, ColumnFilterCriterion> _columnFilters = new(StringComparer.Ordinal);
        private readonly List<AdvancedFilterOrGroup> _advancedOrGroups = new();

        private string _quickSearchText = string.Empty;
        private string _quickStatusFilter = string.Empty;

        public TableFilterEngine(
            IReadOnlyList<ColumnFilterDescriptor<TRow>> descriptors,
            Func<TRow, IEnumerable<string?>> quickSearchFieldsSelector,
            Func<TRow, string, bool>? quickStatusMatcher = null,
            Func<DateTimeOffset>? clock = null)
        {
            _orderedDescriptors = descriptors ?? throw new ArgumentNullException(nameof(descriptors));
            _quickSearchFieldsSelector = quickSearchFieldsSelector ?? throw new ArgumentNullException(nameof(quickSearchFieldsSelector));
            _quickStatusMatcher = quickStatusMatcher;
            _clock = clock ?? (() => DateTimeOffset.UtcNow);
            _descriptors = new Dictionary<string, ColumnFilterDescriptor<TRow>>(StringComparer.Ordinal);
            foreach (ColumnFilterDescriptor<TRow> desc in _orderedDescriptors)
            {
                _descriptors[desc.ColumnKey] = desc;
            }
        }

        public event EventHandler? FiltersChanged;

        public IReadOnlyList<ColumnFilterDescriptor<TRow>> Descriptors => _orderedDescriptors;
        public IReadOnlyDictionary<string, ColumnFilterCriterion> ColumnFilters => _columnFilters;
        public IReadOnlyList<AdvancedFilterOrGroup> AdvancedOrGroups => _advancedOrGroups;

        public string QuickSearchText
        {
            get => _quickSearchText;
            set
            {
                string next = value ?? string.Empty;
                if (!string.Equals(_quickSearchText, next, StringComparison.Ordinal))
                {
                    _quickSearchText = next;
                    FiltersChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        public string QuickStatusFilter
        {
            get => _quickStatusFilter;
            set
            {
                string next = value ?? string.Empty;
                if (!string.Equals(_quickStatusFilter, next, StringComparison.Ordinal))
                {
                    _quickStatusFilter = next;
                    FiltersChanged?.Invoke(this, EventArgs.Empty);
                }
            }
        }

        public bool HasActiveFilters =>
            !string.IsNullOrWhiteSpace(_quickSearchText) ||
            !string.IsNullOrWhiteSpace(_quickStatusFilter) ||
            _columnFilters.Count > 0 ||
            _advancedOrGroups.Count > 0;

        public bool IsColumnFiltered(string columnKey)
            => !string.IsNullOrEmpty(columnKey) && _columnFilters.ContainsKey(columnKey);

        public ColumnFilterCriterion? GetColumnFilter(string columnKey)
            => _columnFilters.TryGetValue(columnKey, out ColumnFilterCriterion? c) ? c : null;

        public ColumnFilterDescriptor<TRow>? GetDescriptor(string columnKey)
            => _descriptors.TryGetValue(columnKey, out ColumnFilterDescriptor<TRow>? d) ? d : null;

        public void SetColumnFilter(ColumnFilterCriterion criterion)
        {
            if (criterion is null)
            {
                throw new ArgumentNullException(nameof(criterion));
            }
            bool hasQuick = criterion.QuickOperator.HasValue;
            bool hasExpr = criterion.ParsedExpression is not null || !string.IsNullOrWhiteSpace(criterion.ExpressionText);
            bool hasChecklist = criterion.HasChecklistFilter;

            if (!hasQuick && !hasExpr && !hasChecklist)
            {
                _columnFilters.Remove(criterion.ColumnKey);
            }
            else
            {
                _columnFilters[criterion.ColumnKey] = criterion;
            }
            FiltersChanged?.Invoke(this, EventArgs.Empty);
        }

        public void ClearColumnFilter(string columnKey)
        {
            if (_columnFilters.Remove(columnKey))
            {
                FiltersChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public void SetAdvancedOrGroups(IEnumerable<AdvancedFilterOrGroup> groups)
        {
            _advancedOrGroups.Clear();
            if (groups is not null)
            {
                foreach (AdvancedFilterOrGroup g in groups)
                {
                    if (g is not null && g.Rules.Count > 0)
                    {
                        _advancedOrGroups.Add(g);
                    }
                }
            }
            FiltersChanged?.Invoke(this, EventArgs.Empty);
        }

        public void RemoveAdvancedOrGroup(int index)
        {
            if (index >= 0 && index < _advancedOrGroups.Count)
            {
                _advancedOrGroups.RemoveAt(index);
                FiltersChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public void ClearAllClientFilters()
        {
            bool hadAny = HasActiveFilters;
            _quickSearchText = string.Empty;
            _quickStatusFilter = string.Empty;
            _columnFilters.Clear();
            _advancedOrGroups.Clear();
            if (hadAny)
            {
                FiltersChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public bool Matches(TRow row)
        {
            if (!MatchesQuickSearch(row))
            {
                return false;
            }
            if (!MatchesQuickStatus(row))
            {
                return false;
            }
            if (!MatchesColumnFilters(row, excludedColumnKey: null))
            {
                return false;
            }
            if (!MatchesAdvancedOrGroups(row))
            {
                return false;
            }
            return true;
        }

        public IReadOnlyList<DistinctFilterValue> GetDistinctValuesForColumn(IEnumerable<TRow> allRows, string columnKey)
        {
            if (allRows is null || !_descriptors.TryGetValue(columnKey, out ColumnFilterDescriptor<TRow>? desc))
            {
                return Array.Empty<DistinctFilterValue>();
            }

            var counts = new Dictionary<string, (string Label, bool IsBlank, int Count)>(StringComparer.Ordinal);
            foreach (TRow row in allRows)
            {
                if (!MatchesQuickSearch(row) ||
                    !MatchesQuickStatus(row) ||
                    !MatchesColumnFilters(row, excludedColumnKey: columnKey) ||
                    !MatchesAdvancedOrGroups(row))
                {
                    continue;
                }

                object? raw = desc.ValueSelector(row);
                bool isBlank = FilterValueHelper.IsBlankValue(raw);
                string label = FormatDisplayValue(desc, row, raw);
                string key = isBlank ? string.Empty : VietnameseTextNormalizer.Normalize(label);
                if (counts.TryGetValue(key, out (string Label, bool IsBlank, int Count) existing))
                {
                    counts[key] = (existing.Label, existing.IsBlank, existing.Count + 1);
                }
                else
                {
                    counts[key] = (label, isBlank, 1);
                }
            }

            return counts
                .Select(kv => new DistinctFilterValue(kv.Key, kv.Value.Label, kv.Value.IsBlank, kv.Value.Count))
                .OrderBy(v => v.IsBlank ? 0 : 1)
                .ThenBy(v => v.DisplayLabel, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public IReadOnlyList<FilterChipSummary> BuildActiveChips(ILocalizationProvider loc)
        {
            var chips = new List<FilterChipSummary>();
            foreach (ColumnFilterDescriptor<TRow> desc in _orderedDescriptors)
            {
                if (!_columnFilters.TryGetValue(desc.ColumnKey, out ColumnFilterCriterion? criterion))
                {
                    continue;
                }
                string colHeader = loc.Get(desc.HeaderKey);
                string detail;
                if (!string.IsNullOrWhiteSpace(criterion.ExpressionText))
                {
                    detail = criterion.ExpressionText!.Trim();
                }
                else if (criterion.QuickOperator.HasValue)
                {
                    string opLabel = GetOperatorLabel(criterion.QuickOperator.Value, loc);
                    detail = criterion.QuickOperator.Value == FilterOperator.Between
                        ? $"{opLabel}: {criterion.QuickValue1}..{criterion.QuickValue2}"
                        : (string.IsNullOrWhiteSpace(criterion.QuickValue1)
                            ? opLabel
                            : $"{opLabel}: {criterion.QuickValue1}");
                }
                else
                {
                    int selectedCount = (criterion.SelectedChecklistValues?.Count ?? 0) + (criterion.IncludeBlankInChecklist ? 1 : 0);
                    detail = $"({selectedCount})";
                }
                chips.Add(new FilterChipSummary($"col:{desc.ColumnKey}", desc.ColumnKey, $"{colHeader}: {detail}"));
            }

            for (int i = 0; i < _advancedOrGroups.Count; i++)
            {
                AdvancedFilterOrGroup group = _advancedOrGroups[i];
                var parts = new List<string>(group.Rules.Count);
                foreach (AdvancedFilterRule rule in group.Rules)
                {
                    string colName = _descriptors.TryGetValue(rule.ColumnKey, out ColumnFilterDescriptor<TRow>? d)
                        ? loc.Get(d.HeaderKey)
                        : rule.ColumnKey;
                    string opLabel = GetOperatorLabel(rule.Operator, loc);
                    string valText = rule.Operator == FilterOperator.Between
                        ? $"{rule.Value1}..{rule.Value2}"
                        : (rule.Value1 ?? string.Empty);
                    parts.Add(string.IsNullOrWhiteSpace(valText) ? $"{colName} [{opLabel}]" : $"{colName} {opLabel} {valText}");
                }
                string joined = string.Join(" " + loc.Get(LocalizationKeys.FilterLogicAnd) + " ", parts);
                chips.Add(new FilterChipSummary($"or:{i}", string.Empty, $"{loc.Get(LocalizationKeys.FilterLogicOr)} #{i + 1}: {joined}", isAdvancedOrGroup: true, orGroupIndex: i));
            }

            return chips;
        }

        private static string GetOperatorLabel(FilterOperator op, ILocalizationProvider loc)
        {
            string key = op switch
            {
                FilterOperator.Contains => LocalizationKeys.FilterOpContains,
                FilterOperator.NotContains => LocalizationKeys.FilterOpNotContains,
                FilterOperator.Equals => LocalizationKeys.FilterOpEquals,
                FilterOperator.NotEquals => LocalizationKeys.FilterOpNotEquals,
                FilterOperator.StartsWith => LocalizationKeys.FilterOpStartsWith,
                FilterOperator.EndsWith => LocalizationKeys.FilterOpEndsWith,
                FilterOperator.Wildcard => LocalizationKeys.FilterOpWildcard,
                FilterOperator.GreaterThan => LocalizationKeys.FilterOpGreaterThan,
                FilterOperator.GreaterOrEqual => LocalizationKeys.FilterOpGreaterOrEqual,
                FilterOperator.LessThan => LocalizationKeys.FilterOpLessThan,
                FilterOperator.LessOrEqual => LocalizationKeys.FilterOpLessOrEqual,
                FilterOperator.Between => LocalizationKeys.FilterOpBetween,
                FilterOperator.OnDay => LocalizationKeys.FilterOpOnDay,
                FilterOperator.NotOnDay => LocalizationKeys.FilterOpNotOnDay,
                FilterOperator.After => LocalizationKeys.FilterOpAfter,
                FilterOperator.OnOrAfter => LocalizationKeys.FilterOpOnOrAfter,
                FilterOperator.Before => LocalizationKeys.FilterOpBefore,
                FilterOperator.OnOrBefore => LocalizationKeys.FilterOpOnOrBefore,
                FilterOperator.Today => LocalizationKeys.FilterOpToday,
                FilterOperator.Yesterday => LocalizationKeys.FilterOpYesterday,
                FilterOperator.Last7Days => LocalizationKeys.FilterOpLast7Days,
                FilterOperator.ThisMonth => LocalizationKeys.FilterOpThisMonth,
                FilterOperator.LastMonth => LocalizationKeys.FilterOpLastMonth,
                FilterOperator.IsBlank => LocalizationKeys.FilterOpIsBlank,
                FilterOperator.IsNotBlank => LocalizationKeys.FilterOpIsNotBlank,
                _ => LocalizationKeys.FilterOpContains,
            };
            return loc.Get(key);
        }

        public static bool EvaluateOperator(
            FilterColumnDataType dataType,
            FilterOperator op,
            object? rawValue,
            string? val1,
            string? val2,
            Func<DateTimeOffset> clock,
            IReadOnlyDictionary<string, string>? enumCodeToLabel = null)
        {
            DateTimeOffset? d1 = null;
            DateTimeOffset? d2 = null;
            bool t1 = false;
            bool t2 = false;
            decimal? n1 = null;
            decimal? n2 = null;

            if (dataType == FilterColumnDataType.Date)
            {
                if (!string.IsNullOrWhiteSpace(val1) && FilterValueHelper.TryParseVietnamDate(val1, out DateTimeOffset parsedD1, out bool parsedT1))
                {
                    d1 = parsedD1;
                    t1 = parsedT1;
                }
                if (!string.IsNullOrWhiteSpace(val2) && FilterValueHelper.TryParseVietnamDate(val2, out DateTimeOffset parsedD2, out bool parsedT2))
                {
                    d2 = parsedD2;
                    t2 = parsedT2;
                }
            }
            else if (dataType == FilterColumnDataType.Number)
            {
                if (FilterValueHelper.TryParseDecimalInput(val1, out decimal parsedN1))
                {
                    n1 = parsedN1;
                }
                if (FilterValueHelper.TryParseDecimalInput(val2, out decimal parsedN2))
                {
                    n2 = parsedN2;
                }
            }

            var leaf = new LeafFilterNode
            {
                Operator = op,
                TextValue = val1 ?? string.Empty,
                Number1 = n1,
                Number2 = n2,
                Date1 = d1,
                Date2 = d2,
                Date1HasTime = t1,
                Date2HasTime = t2,
            };

            return EvaluateLeaf(dataType, leaf, rawValue, clock, enumCodeToLabel);
        }

        private bool MatchesQuickSearch(TRow row)
        {
            if (string.IsNullOrWhiteSpace(_quickSearchText))
            {
                return true;
            }
            string needle = VietnameseTextNormalizer.Normalize(_quickSearchText.Trim());
            if (needle.Length == 0)
            {
                return true;
            }
            foreach (string? field in _quickSearchFieldsSelector(row))
            {
                if (!string.IsNullOrWhiteSpace(field) &&
                    VietnameseTextNormalizer.Normalize(field).IndexOf(needle, StringComparison.Ordinal) >= 0)
                {
                    return true;
                }
            }
            return false;
        }

        private bool MatchesQuickStatus(TRow row)
        {
            if (string.IsNullOrWhiteSpace(_quickStatusFilter) || _quickStatusMatcher is null)
            {
                return true;
            }
            return _quickStatusMatcher(row, _quickStatusFilter.Trim());
        }

        private bool MatchesColumnFilters(TRow row, string? excludedColumnKey)
        {
            foreach (KeyValuePair<string, ColumnFilterCriterion> kv in _columnFilters)
            {
                if (excludedColumnKey is not null && string.Equals(kv.Key, excludedColumnKey, StringComparison.Ordinal))
                {
                    continue;
                }
                if (!_descriptors.TryGetValue(kv.Key, out ColumnFilterDescriptor<TRow>? desc))
                {
                    continue;
                }
                if (!MatchesCriterion(desc, kv.Value, row))
                {
                    return false;
                }
            }
            return true;
        }

        private bool MatchesAdvancedOrGroups(TRow row)
        {
            if (_advancedOrGroups.Count == 0)
            {
                return true;
            }

            foreach (AdvancedFilterOrGroup group in _advancedOrGroups)
            {
                if (group.Rules.Count == 0)
                {
                    continue;
                }
                bool allInGroup = true;
                foreach (AdvancedFilterRule rule in group.Rules)
                {
                    if (!_descriptors.TryGetValue(rule.ColumnKey, out ColumnFilterDescriptor<TRow>? desc))
                    {
                        allInGroup = false;
                        break;
                    }
                    object? raw = desc.ValueSelector(row);
                    if (!EvaluateOperator(desc.DataType, rule.Operator, raw, rule.Value1, rule.Value2, _clock, desc.EnumCodeToLabel))
                    {
                        allInGroup = false;
                        break;
                    }
                }
                if (allInGroup)
                {
                    return true;
                }
            }

            return false;
        }

        private bool MatchesCriterion(ColumnFilterDescriptor<TRow> desc, ColumnFilterCriterion criterion, TRow row)
        {
            object? raw = desc.ValueSelector(row);

            if (criterion.HasChecklistFilter)
            {
                bool isBlank = FilterValueHelper.IsBlankValue(raw);
                bool checklistMatch;
                if (isBlank)
                {
                    checklistMatch = criterion.IncludeBlankInChecklist;
                }
                else
                {
                    string norm = VietnameseTextNormalizer.Normalize(FormatDisplayValue(desc, row, raw));
                    checklistMatch = criterion.SelectedChecklistValues is not null &&
                        criterion.SelectedChecklistValues.Contains(norm);
                }

                if (!checklistMatch)
                {
                    return false;
                }
            }

            if (criterion.QuickOperator.HasValue)
            {
                if (!EvaluateOperator(desc.DataType, criterion.QuickOperator.Value, raw, criterion.QuickValue1, criterion.QuickValue2, _clock, desc.EnumCodeToLabel))
                {
                    return false;
                }
            }

            if (criterion.ParsedExpression is not null)
            {
                if (!EvaluateAst(desc.DataType, criterion.ParsedExpression, raw, desc.EnumCodeToLabel))
                {
                    return false;
                }
            }

            return true;
        }

        private bool EvaluateAst(FilterColumnDataType dataType, ParsedFilterNode node, object? raw, IReadOnlyDictionary<string, string>? enumMap)
        {
            return node switch
            {
                AndFilterNode andNode => EvaluateAst(dataType, andNode.Left, raw, enumMap) && EvaluateAst(dataType, andNode.Right, raw, enumMap),
                OrFilterNode orNode => EvaluateAst(dataType, orNode.Left, raw, enumMap) || EvaluateAst(dataType, orNode.Right, raw, enumMap),
                NotFilterNode notNode => !EvaluateAst(dataType, notNode.Inner, raw, enumMap),
                LeafFilterNode leaf => EvaluateLeaf(dataType, leaf, raw, _clock, enumMap),
                _ => false,
            };
        }

        private static bool EvaluateLeaf(
            FilterColumnDataType dataType,
            LeafFilterNode leaf,
            object? raw,
            Func<DateTimeOffset> clock,
            IReadOnlyDictionary<string, string>? enumMap)
        {
            bool isBlank = FilterValueHelper.IsBlankValue(raw);
            if (leaf.Operator == FilterOperator.IsBlank)
            {
                return isBlank;
            }
            if (leaf.Operator == FilterOperator.IsNotBlank)
            {
                return !isBlank;
            }
            if (isBlank)
            {
                // Null or blank values evaluate to false for comparisons, ranges, and != X.
                return false;
            }

            return dataType switch
            {
                FilterColumnDataType.Number => EvaluateNumberLeaf(leaf, raw),
                FilterColumnDataType.Date => EvaluateDateLeaf(leaf, raw, clock),
                FilterColumnDataType.Enum => EvaluateEnumLeaf(leaf, raw, enumMap),
                _ => EvaluateTextLeaf(leaf, raw),
            };
        }

        private static bool EvaluateTextLeaf(LeafFilterNode leaf, object? raw)
        {
            string actual = VietnameseTextNormalizer.Normalize(raw?.ToString());
            string needle = VietnameseTextNormalizer.Normalize(leaf.TextValue);
            return leaf.Operator switch
            {
                FilterOperator.Contains => actual.IndexOf(needle, StringComparison.Ordinal) >= 0,
                FilterOperator.NotContains => actual.IndexOf(needle, StringComparison.Ordinal) < 0,
                FilterOperator.Equals => string.Equals(actual, needle, StringComparison.Ordinal),
                FilterOperator.NotEquals => !string.Equals(actual, needle, StringComparison.Ordinal),
                FilterOperator.StartsWith => actual.StartsWith(needle, StringComparison.Ordinal),
                FilterOperator.EndsWith => actual.EndsWith(needle, StringComparison.Ordinal),
                FilterOperator.Wildcard => MatchesWildcard(actual, needle),
                _ => false,
            };
        }

        private static bool EvaluateEnumLeaf(LeafFilterNode leaf, object? raw, IReadOnlyDictionary<string, string>? enumMap)
        {
            string codeStr = raw?.ToString() ?? string.Empty;
            string normCode = VietnameseTextNormalizer.Normalize(codeStr);
            string normLabel = enumMap is not null && enumMap.TryGetValue(codeStr, out string? mappedLabel)
                ? VietnameseTextNormalizer.Normalize(mappedLabel)
                : normCode;
            string needle = VietnameseTextNormalizer.Normalize(leaf.TextValue);

            bool matched = leaf.Operator switch
            {
                FilterOperator.Equals => string.Equals(normCode, needle, StringComparison.Ordinal) ||
                                         string.Equals(normLabel, needle, StringComparison.Ordinal),
                FilterOperator.NotEquals => !string.Equals(normCode, needle, StringComparison.Ordinal) &&
                                            !string.Equals(normLabel, needle, StringComparison.Ordinal),
                FilterOperator.Contains => normCode.IndexOf(needle, StringComparison.Ordinal) >= 0 ||
                                           normLabel.IndexOf(needle, StringComparison.Ordinal) >= 0,
                FilterOperator.NotContains => normCode.IndexOf(needle, StringComparison.Ordinal) < 0 &&
                                              normLabel.IndexOf(needle, StringComparison.Ordinal) < 0,
                _ => false,
            };
            return matched;
        }

        private static bool EvaluateNumberLeaf(LeafFilterNode leaf, object? raw)
        {
            if (!FilterValueHelper.TryCoerceDecimal(raw, out decimal actual) || !leaf.Number1.HasValue)
            {
                return false;
            }

            decimal target = leaf.Number1.Value;
            return leaf.Operator switch
            {
                FilterOperator.Equals => actual == target,
                FilterOperator.NotEquals => actual != target,
                FilterOperator.GreaterThan => actual > target,
                FilterOperator.GreaterOrEqual => actual >= target,
                FilterOperator.LessThan => actual < target,
                FilterOperator.LessOrEqual => actual <= target,
                FilterOperator.Between => leaf.Number2.HasValue && actual >= target && actual <= leaf.Number2.Value,
                _ => false,
            };
        }

        private static bool EvaluateDateLeaf(LeafFilterNode leaf, object? raw, Func<DateTimeOffset> clock)
        {
            if (!FilterValueHelper.TryCoerceDateTimeOffset(raw, out DateTimeOffset actual))
            {
                return false;
            }

            DateTimeOffset vnNow = clock().ToOffset(FilterValueHelper.VietnamOffset);
            DateTimeOffset todayStart = FilterValueHelper.StartOfVietnamDay(vnNow);

            switch (leaf.Operator)
            {
                case FilterOperator.Today:
                    return actual >= todayStart && actual <= FilterValueHelper.EndOfVietnamDay(vnNow);
                case FilterOperator.Yesterday:
                {
                    DateTimeOffset yStart = todayStart.AddDays(-1);
                    return actual >= yStart && actual <= FilterValueHelper.EndOfVietnamDay(yStart);
                }
                case FilterOperator.Last7Days:
                    return actual >= todayStart.AddDays(-6) && actual <= FilterValueHelper.EndOfVietnamDay(vnNow);
                case FilterOperator.ThisMonth:
                {
                    var mStart = new DateTimeOffset(new DateTime(vnNow.Year, vnNow.Month, 1), FilterValueHelper.VietnamOffset);
                    DateTimeOffset mEnd = mStart.AddMonths(1).AddMilliseconds(-1);
                    return actual >= mStart && actual <= mEnd;
                }
                case FilterOperator.LastMonth:
                {
                    var mThis = new DateTimeOffset(new DateTime(vnNow.Year, vnNow.Month, 1), FilterValueHelper.VietnamOffset);
                    DateTimeOffset mPrevStart = mThis.AddMonths(-1);
                    DateTimeOffset mPrevEnd = mThis.AddMilliseconds(-1);
                    return actual >= mPrevStart && actual <= mPrevEnd;
                }
            }

            if (!leaf.Date1.HasValue)
            {
                return false;
            }

            DateTimeOffset d1 = leaf.Date1.Value;
            DateTimeOffset d1Start = leaf.Date1HasTime ? d1 : FilterValueHelper.StartOfVietnamDay(d1);
            DateTimeOffset d1End = leaf.Date1HasTime ? d1 : FilterValueHelper.EndOfVietnamDay(d1);

            switch (leaf.Operator)
            {
                case FilterOperator.OnDay:
                    return leaf.Date1HasTime
                        ? actual >= d1 && actual < d1.AddMinutes(1)
                        : actual >= d1Start && actual <= d1End;
                case FilterOperator.NotOnDay:
                    return leaf.Date1HasTime
                        ? actual < d1 || actual >= d1.AddMinutes(1)
                        : actual < d1Start || actual > d1End;
                case FilterOperator.After:
                    return actual > d1End;
                case FilterOperator.OnOrAfter:
                    return actual >= d1Start;
                case FilterOperator.Before:
                    return actual < d1Start;
                case FilterOperator.OnOrBefore:
                    return actual <= d1End;
                case FilterOperator.Between:
                    if (!leaf.Date2.HasValue)
                    {
                        return false;
                    }
                    DateTimeOffset end = leaf.Date2HasTime ? leaf.Date2.Value : FilterValueHelper.EndOfVietnamDay(leaf.Date2.Value);
                    return actual >= d1Start && actual <= end;
                default:
                    return false;
            }
        }

        private static string FormatDisplayValue(ColumnFilterDescriptor<TRow> desc, TRow row, object? raw)
        {
            if (desc.DisplaySelector is not null)
            {
                return desc.DisplaySelector(row) ?? string.Empty;
            }
            if (raw is null)
            {
                return string.Empty;
            }
            string s = raw.ToString() ?? string.Empty;
            if (desc.EnumCodeToLabel is not null && desc.EnumCodeToLabel.TryGetValue(s, out string? mapped))
            {
                return mapped;
            }
            return s;
        }

        private static bool MatchesWildcard(string text, string pattern)
        {
            int ti = 0;
            int pi = 0;
            int starIdx = -1;
            int matchIdx = 0;

            while (ti < text.Length)
            {
                if (pi < pattern.Length && (pattern[pi] == '?' || pattern[pi] == text[ti]))
                {
                    ti++;
                    pi++;
                }
                else if (pi < pattern.Length && pattern[pi] == '*')
                {
                    starIdx = pi;
                    matchIdx = ti;
                    pi++;
                }
                else if (starIdx >= 0)
                {
                    pi = starIdx + 1;
                    matchIdx++;
                    ti = matchIdx;
                }
                else
                {
                    return false;
                }
            }

            while (pi < pattern.Length && pattern[pi] == '*')
            {
                pi++;
            }

            return pi == pattern.Length;
        }
    }
}
