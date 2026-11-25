using System;
using System.Collections.Generic;
using System.Globalization;

namespace PrintWork.Core.Filtering
{
    public enum FilterColumnDataType
    {
        Text = 0,
        Number = 1,
        Date = 2,
        Enum = 3,
    }

    public enum FilterOperator
    {
        Contains = 0,
        NotContains = 1,
        Equals = 2,
        NotEquals = 3,
        StartsWith = 4,
        EndsWith = 5,
        Wildcard = 6,
        GreaterThan = 7,
        GreaterOrEqual = 8,
        LessThan = 9,
        LessOrEqual = 10,
        Between = 11,
        OnDay = 12,
        NotOnDay = 13,
        After = 14,
        OnOrAfter = 15,
        Before = 16,
        OnOrBefore = 17,
        Today = 18,
        Yesterday = 19,
        Last7Days = 20,
        ThisMonth = 21,
        LastMonth = 22,
        IsBlank = 23,
        IsNotBlank = 24,
    }

    public sealed class ColumnFilterDescriptor<TRow>
    {
        public ColumnFilterDescriptor(
            string columnKey,
            string headerKey,
            FilterColumnDataType dataType,
            Func<TRow, object?> valueSelector,
            bool isFilterable = true,
            Func<TRow, string?>? displaySelector = null,
            IReadOnlyDictionary<string, string>? enumCodeToLabel = null)
        {
            ColumnKey = columnKey ?? throw new ArgumentNullException(nameof(columnKey));
            HeaderKey = headerKey ?? throw new ArgumentNullException(nameof(headerKey));
            DataType = dataType;
            ValueSelector = valueSelector ?? throw new ArgumentNullException(nameof(valueSelector));
            IsFilterable = isFilterable;
            DisplaySelector = displaySelector;
            EnumCodeToLabel = enumCodeToLabel;
        }

        public string ColumnKey { get; }
        public string HeaderKey { get; }
        public FilterColumnDataType DataType { get; }
        public Func<TRow, object?> ValueSelector { get; }
        public bool IsFilterable { get; }
        public Func<TRow, string?>? DisplaySelector { get; }
        public IReadOnlyDictionary<string, string>? EnumCodeToLabel { get; }
    }

    public sealed class ColumnFilterCriterion
    {
        public string ColumnKey { get; set; } = string.Empty;
        public FilterOperator? QuickOperator { get; set; }
        public string? QuickValue1 { get; set; }
        public string? QuickValue2 { get; set; }
        public string? ExpressionText { get; set; }
        public ParsedFilterNode? ParsedExpression { get; set; }
        public HashSet<string>? SelectedChecklistValues { get; set; }
        public bool IncludeBlankInChecklist { get; set; }
        public bool HasChecklistFilter { get; set; }
    }

    public sealed class AdvancedFilterRule
    {
        public string ColumnKey { get; set; } = string.Empty;
        public FilterOperator Operator { get; set; } = FilterOperator.Contains;
        public string? Value1 { get; set; }
        public string? Value2 { get; set; }
    }

    public sealed class AdvancedFilterOrGroup
    {
        public List<AdvancedFilterRule> Rules { get; set; } = new();
    }

    public sealed class DistinctFilterValue
    {
        public DistinctFilterValue(string normalizedKey, string displayLabel, bool isBlank, int count)
        {
            NormalizedKey = normalizedKey;
            DisplayLabel = displayLabel;
            IsBlank = isBlank;
            Count = count;
        }

        public string NormalizedKey { get; }
        public string DisplayLabel { get; }
        public bool IsBlank { get; }
        public int Count { get; }
    }

    public sealed class FilterChipSummary
    {
        public FilterChipSummary(string chipId, string columnKey, string label, bool isAdvancedOrGroup = false, int orGroupIndex = -1)
        {
            ChipId = chipId;
            ColumnKey = columnKey;
            Label = label;
            IsAdvancedOrGroup = isAdvancedOrGroup;
            OrGroupIndex = orGroupIndex;
        }

        public string ChipId { get; }
        public string ColumnKey { get; }
        public string Label { get; }
        public bool IsAdvancedOrGroup { get; }
        public int OrGroupIndex { get; }
    }

    public abstract class ParsedFilterNode
    {
    }

    public sealed class AndFilterNode : ParsedFilterNode
    {
        public AndFilterNode(ParsedFilterNode left, ParsedFilterNode right)
        {
            Left = left;
            Right = right;
        }

        public ParsedFilterNode Left { get; }
        public ParsedFilterNode Right { get; }
    }

    public sealed class OrFilterNode : ParsedFilterNode
    {
        public OrFilterNode(ParsedFilterNode left, ParsedFilterNode right)
        {
            Left = left;
            Right = right;
        }

        public ParsedFilterNode Left { get; }
        public ParsedFilterNode Right { get; }
    }

    public sealed class NotFilterNode : ParsedFilterNode
    {
        public NotFilterNode(ParsedFilterNode inner)
        {
            Inner = inner;
        }

        public ParsedFilterNode Inner { get; }
    }

    public sealed class LeafFilterNode : ParsedFilterNode
    {
        public FilterOperator Operator { get; set; }
        public string TextValue { get; set; } = string.Empty;
        public decimal? Number1 { get; set; }
        public decimal? Number2 { get; set; }
        public DateTimeOffset? Date1 { get; set; }
        public DateTimeOffset? Date2 { get; set; }
        public bool Date1HasTime { get; set; }
        public bool Date2HasTime { get; set; }
    }

    public static class FilterValueHelper
    {
        public static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);

        private static readonly string[] DateOnlyFormats =
        {
            "dd/MM/yyyy",
            "d/M/yyyy",
            "dd-MM-yyyy",
            "d-M-yyyy",
            "yyyy-MM-dd",
        };

        private static readonly string[] DateTimeFormats =
        {
            "dd/MM/yyyy HH:mm",
            "d/M/yyyy H:mm",
            "dd-MM-yyyy HH:mm",
            "d-M-yyyy H:mm",
            "yyyy-MM-dd HH:mm",
            "yyyy-MM-dd H:mm",
        };

        public static bool TryParseDecimalInput(string? raw, out decimal value)
        {
            value = 0m;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            string trimmed = raw!.Trim();
            int dotCount = 0;
            int commaCount = 0;
            for (int i = 0; i < trimmed.Length; i++)
            {
                char ch = trimmed[i];
                if (ch == '.')
                {
                    dotCount++;
                }
                else if (ch == ',')
                {
                    commaCount++;
                }
            }

            // Reject ambiguous thousand separators or multiple decimal points.
            if (dotCount + commaCount > 1)
            {
                return false;
            }

            string normalized = commaCount == 1 ? trimmed.Replace(',', '.') : trimmed;
            return decimal.TryParse(
                normalized,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture,
                out value);
        }

        public static bool TryParseVietnamDate(string? raw, out DateTimeOffset result, out bool hasTime)
        {
            result = default;
            hasTime = false;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            string trimmed = raw!.Trim();
            if (DateTime.TryParseExact(trimmed, DateTimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dtWithTime))
            {
                result = new DateTimeOffset(DateTime.SpecifyKind(dtWithTime, DateTimeKind.Unspecified), VietnamOffset);
                hasTime = true;
                return true;
            }

            if (DateTime.TryParseExact(trimmed, DateOnlyFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dtDateOnly))
            {
                result = new DateTimeOffset(DateTime.SpecifyKind(dtDateOnly.Date, DateTimeKind.Unspecified), VietnamOffset);
                hasTime = false;
                return true;
            }

            return false;
        }

        public static DateTimeOffset StartOfVietnamDay(DateTimeOffset value)
        {
            DateTime date = value.ToOffset(VietnamOffset).Date;
            return new DateTimeOffset(date, VietnamOffset);
        }

        public static DateTimeOffset EndOfVietnamDay(DateTimeOffset value)
        {
            DateTime date = value.ToOffset(VietnamOffset).Date;
            return new DateTimeOffset(date, VietnamOffset).AddDays(1).AddMilliseconds(-1);
        }

        public static bool TryCoerceDecimal(object? raw, out decimal value)
        {
            value = 0m;
            if (raw is null)
            {
                return false;
            }

            switch (raw)
            {
                case decimal d:
                    value = d;
                    return true;
                case long l:
                    value = l;
                    return true;
                case int i:
                    value = i;
                    return true;
                case short s:
                    value = s;
                    return true;
                case double dbl when !double.IsNaN(dbl) && !double.IsInfinity(dbl):
                    value = Convert.ToDecimal(dbl, CultureInfo.InvariantCulture);
                    return true;
                case float flt when !float.IsNaN(flt) && !float.IsInfinity(flt):
                    value = Convert.ToDecimal(flt, CultureInfo.InvariantCulture);
                    return true;
                case string str:
                    return TryParseDecimalInput(str, out value);
                default:
                    return false;
            }
        }

        public static bool TryCoerceDateTimeOffset(object? raw, out DateTimeOffset value)
        {
            value = default;
            if (raw is null)
            {
                return false;
            }

            switch (raw)
            {
                case DateTimeOffset dto:
                    value = dto.ToOffset(VietnamOffset);
                    return true;
                case DateTime dt:
                    DateTimeOffset coerced = dt.Kind == DateTimeKind.Unspecified
                        ? new DateTimeOffset(dt, VietnamOffset)
                        : new DateTimeOffset(dt).ToOffset(VietnamOffset);
                    value = coerced;
                    return true;
                case long epochMs when epochMs > 0:
                    value = DateTimeOffset.FromUnixTimeMilliseconds(epochMs).ToOffset(VietnamOffset);
                    return true;
                case string str:
                    return TryParseVietnamDate(str, out value, out _);
                default:
                    return false;
            }
        }

        public static bool IsBlankValue(object? raw)
        {
            if (raw is null)
            {
                return true;
            }
            if (raw is string s)
            {
                return string.IsNullOrWhiteSpace(s);
            }
            if (raw is long epochMs)
            {
                return epochMs <= 0;
            }
            return false;
        }
    }
}
