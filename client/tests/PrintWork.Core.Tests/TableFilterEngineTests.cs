using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class TableFilterEngineTests
    {
        private sealed class SampleRow
        {
            public string Name { get; set; } = string.Empty;
            public string? OptionalTag { get; set; }
            public decimal? AreaM2 { get; set; }
            public DateTimeOffset? ReceivedDate { get; set; }
            public string Status { get; set; } = string.Empty;
        }

        private static readonly Dictionary<string, string> StatusLabels = new(StringComparer.Ordinal)
        {
            ["pending"] = "\u0110ang ch\u1edd in",
            ["done"] = "\u0110\u00e3 xong",
            ["draft"] = "Nh\u00e1p",
        };

        private static TableFilterEngine<SampleRow> CreateEngine(Func<DateTimeOffset>? clock = null)
        {
            var descriptors = new ColumnFilterDescriptor<SampleRow>[]
            {
                new("Name", LocalizationKeys.ColCustomer, FilterColumnDataType.Text, r => r.Name),
                new("OptionalTag", LocalizationKeys.ColPrinter, FilterColumnDataType.Text, r => r.OptionalTag),
                new("AreaM2", LocalizationKeys.ColAreaM2, FilterColumnDataType.Number, r => r.AreaM2),
                new("ReceivedDate", LocalizationKeys.ColReceivedDate, FilterColumnDataType.Date, r => r.ReceivedDate),
                new("Status", LocalizationKeys.ColStatus, FilterColumnDataType.Enum, r => r.Status, enumCodeToLabel: StatusLabels),
            };
            return new TableFilterEngine<SampleRow>(
                descriptors,
                r => new[] { r.Name, r.OptionalTag, r.Status },
                (r, chip) => string.Equals(r.Status, chip, StringComparison.Ordinal),
                clock);
        }

        [Fact]
        public void VietnameseNormalizer_StripsDiacritics_And_MapsDStroke()
        {
            Assert.Equal("dieu phoi vien duong nguyen", VietnameseTextNormalizer.Normalize("\u0110i\u1ec1u ph\u1ed1i vi\u00ean \u0110\u01b0\u1eddng Nguy\u1ec5n"));
            Assert.Equal("da xong", VietnameseTextNormalizer.Normalize("\u0110\u00e3 xong"));
        }

        [Fact]
        public void Parser_Supports_NumberDecimalDotAndComma_And_RejectsAmbiguousOrReversed()
        {
            FilterParseResult dotRes = FilterExpressionParser.Parse(">= 4.25", FilterColumnDataType.Number);
            Assert.True(dotRes.IsSuccess);

            FilterParseResult commaRes = FilterExpressionParser.Parse("< 4,5", FilterColumnDataType.Number);
            Assert.True(commaRes.IsSuccess);

            FilterParseResult rangeRes = FilterExpressionParser.Parse("1.5..4,5", FilterColumnDataType.Number);
            Assert.True(rangeRes.IsSuccess);

            FilterParseResult reversed = FilterExpressionParser.Parse("10..5", FilterColumnDataType.Number);
            Assert.False(reversed.IsSuccess);
            Assert.Equal(LocalizationKeys.FilterErrReversedRange, reversed.ErrorKey);

            FilterParseResult ambiguous = FilterExpressionParser.Parse("1,234.56", FilterColumnDataType.Number);
            Assert.False(ambiguous.IsSuccess);
            Assert.Equal(LocalizationKeys.FilterErrInvalidNumber, ambiguous.ErrorKey);
        }

        [Fact]
        public void Parser_Rejects_InvalidDates_UnclosedQuotes_And_ReversedDateRanges()
        {
            FilterParseResult badDate = FilterExpressionParser.Parse("31/02/2026", FilterColumnDataType.Date);
            Assert.False(badDate.IsSuccess);
            Assert.Equal(LocalizationKeys.FilterErrInvalidDate, badDate.ErrorKey);

            FilterParseResult reversedDate = FilterExpressionParser.Parse("25/11/2026..20/11/2026", FilterColumnDataType.Date);
            Assert.False(reversedDate.IsSuccess);
            Assert.Equal(LocalizationKeys.FilterErrReversedRange, reversedDate.ErrorKey);

            FilterParseResult unclosed = FilterExpressionParser.Parse("\"Cty ABC", FilterColumnDataType.Text);
            Assert.False(unclosed.IsSuccess);
            Assert.Equal(LocalizationKeys.FilterErrUnclosedQuote, unclosed.ErrorKey);
        }

        [Fact]
        public void OperatorPrecedence_NotGreaterThanAndGreaterThanOr()
        {
            TableFilterEngine<SampleRow> engine = CreateEngine();
            // Expression: Alpha OR Beta AND NOT Gamma => Alpha OR (Beta AND NOT Gamma)
            FilterParseResult parsed = FilterExpressionParser.Parse("Alpha OR Beta AND NOT Gamma", FilterColumnDataType.Text);
            Assert.True(parsed.IsSuccess);
            engine.SetColumnFilter(new ColumnFilterCriterion
            {
                ColumnKey = "Name",
                ExpressionText = "Alpha OR Beta AND NOT Gamma",
                ParsedExpression = parsed.Node,
            });

            Assert.True(engine.Matches(new SampleRow { Name = "Alpha Gamma" }));
            Assert.True(engine.Matches(new SampleRow { Name = "Beta Only" }));
            Assert.False(engine.Matches(new SampleRow { Name = "Beta Gamma" }));
        }

        [Fact]
        public void NullSemantics_ReturnFalseForComparisons_AndTrueForIsBlank()
        {
            TableFilterEngine<SampleRow> engine = CreateEngine();
            var nullRow = new SampleRow { Name = "Test", OptionalTag = null, AreaM2 = null, ReceivedDate = null };

            FilterParseResult notEq = FilterExpressionParser.Parse("!= Taimes", FilterColumnDataType.Text);
            Assert.True(notEq.IsSuccess);
            engine.SetColumnFilter(new ColumnFilterCriterion { ColumnKey = "OptionalTag", ParsedExpression = notEq.Node });
            Assert.False(engine.Matches(nullRow));

            FilterParseResult blank = FilterExpressionParser.Parse("tr\u1ed1ng", FilterColumnDataType.Text);
            Assert.True(blank.IsSuccess);
            engine.SetColumnFilter(new ColumnFilterCriterion { ColumnKey = "OptionalTag", ParsedExpression = blank.Node });
            Assert.True(engine.Matches(nullRow));

            FilterParseResult lt = FilterExpressionParser.Parse("< 5", FilterColumnDataType.Number);
            Assert.True(lt.IsSuccess);
            engine.ClearAllClientFilters();
            engine.SetColumnFilter(new ColumnFilterCriterion { ColumnKey = "AreaM2", ParsedExpression = lt.Node });
            Assert.False(engine.Matches(nullRow));
        }

        [Fact]
        public void DateFiltering_RespectsVietnamUtcPlus7Boundaries_And_ClockPresets()
        {
            // Clock at 2026-11-24 00:30:00 +07:00
            var fixedClock = new DateTimeOffset(2026, 11, 24, 0, 30, 0, TimeSpan.FromHours(7));
            TableFilterEngine<SampleRow> engine = CreateEngine(() => fixedClock);

            // 2026-11-23 17:15 UTC == 2026-11-24 00:15 +07:00 (Today in VN, yesterday in UTC!)
            var vnTodayFromUtc = new SampleRow { ReceivedDate = new DateTimeOffset(2026, 11, 23, 17, 15, 0, TimeSpan.Zero) };
            // 2026-11-23 16:59:59 UTC == 2026-11-23 23:59:59 +07:00 (Yesterday in VN)
            var vnYesterday = new SampleRow { ReceivedDate = new DateTimeOffset(2026, 11, 23, 16, 59, 59, TimeSpan.Zero) };

            FilterParseResult onDay = FilterExpressionParser.Parse("24-11-2026", FilterColumnDataType.Date);
            Assert.True(onDay.IsSuccess);
            engine.SetColumnFilter(new ColumnFilterCriterion { ColumnKey = "ReceivedDate", ParsedExpression = onDay.Node });
            Assert.True(engine.Matches(vnTodayFromUtc));
            Assert.False(engine.Matches(vnYesterday));

            // After 23-11-2026 (date-only) uses 23:59:59.999 UTC+7 -> vnYesterday must be false, vnTodayFromUtc true
            FilterParseResult after = FilterExpressionParser.Parse("> 23/11/2026", FilterColumnDataType.Date);
            Assert.True(after.IsSuccess);
            engine.SetColumnFilter(new ColumnFilterCriterion { ColumnKey = "ReceivedDate", ParsedExpression = after.Node });
            Assert.True(engine.Matches(vnTodayFromUtc));
            Assert.False(engine.Matches(vnYesterday));

            // Last7Days preset via injected clock: [2026-11-18 .. 2026-11-24]
            engine.SetColumnFilter(new ColumnFilterCriterion { ColumnKey = "ReceivedDate", QuickOperator = FilterOperator.Last7Days });
            Assert.True(engine.Matches(vnTodayFromUtc));
            Assert.True(engine.Matches(new SampleRow { ReceivedDate = new DateTimeOffset(2026, 11, 18, 0, 0, 0, TimeSpan.FromHours(7)) }));
            Assert.False(engine.Matches(new SampleRow { ReceivedDate = new DateTimeOffset(2026, 11, 17, 23, 59, 59, TimeSpan.FromHours(7)) }));
        }

        [Fact]
        public void FullDnf_ChecklistPlusExpressionAnd_EnumLabels_And_CascadingDistinctValues()
        {
            TableFilterEngine<SampleRow> engine = CreateEngine();
            var rows = new[]
            {
                new SampleRow { Name = "Cty \u0110\u1ea1i Nam", OptionalTag = "Taimes", AreaM2 = 3.2m, Status = "pending" },
                new SampleRow { Name = "Cty An Ph\u00e1t", OptionalTag = "Wit", AreaM2 = 8.0m, Status = "pending" },
                new SampleRow { Name = "Cty \u0110\u1ea1i B\u00ecnh", OptionalTag = "Taimes", AreaM2 = 12.0m, Status = "done" },
                new SampleRow { Name = "Kh\u00e1ch l\u1ebb", OptionalTag = null, AreaM2 = 1.0m, Status = "draft" },
            };

            // Enum matches localized Vietnamese label without diacritics too.
            FilterParseResult enumExpr = FilterExpressionParser.Parse("dang cho in", FilterColumnDataType.Enum);
            Assert.True(enumExpr.IsSuccess);
            engine.SetColumnFilter(new ColumnFilterCriterion { ColumnKey = "Status", ParsedExpression = enumExpr.Node });

            // QuickSearch matches \u0111 -> d
            engine.QuickSearchText = "dai nam";
            engine.QuickStatusFilter = "pending";

            List<SampleRow> matched = rows.Where(engine.Matches).ToList();
            Assert.Single(matched);
            Assert.Equal("Cty \u0110\u1ea1i Nam", matched[0].Name);

            // Checklist + Expression on same column combine with AND
            engine.ClearAllClientFilters();
            FilterParseResult startsWithCty = FilterExpressionParser.Parse("*dai*", FilterColumnDataType.Text);
            Assert.True(startsWithCty.IsSuccess);
            engine.SetColumnFilter(new ColumnFilterCriterion
            {
                ColumnKey = "Name",
                HasChecklistFilter = true,
                SelectedChecklistValues = new HashSet<string>(StringComparer.Ordinal)
                {
                    VietnameseTextNormalizer.Normalize("Cty \u0110\u1ea1i Nam"),
                },
                ParsedExpression = startsWithCty.Node,
            });
            List<SampleRow> andCombined = rows.Where(engine.Matches).ToList();
            Assert.Single(andCombined);

            // Cross-filtering: OptionalTag filter limits distinct Name values, but Status does NOT limit Status's own distinct values
            engine.ClearAllClientFilters();
            engine.SetColumnFilter(new ColumnFilterCriterion
            {
                ColumnKey = "OptionalTag",
                HasChecklistFilter = true,
                SelectedChecklistValues = new HashSet<string>(StringComparer.Ordinal) { "wit" },
            });
            IReadOnlyList<DistinctFilterValue> distinctNames = engine.GetDistinctValuesForColumn(rows, "Name");
            Assert.Single(distinctNames);
            Assert.Equal("Cty An Ph\u00e1t", distinctNames[0].DisplayLabel);
        }

        [Fact]
        public void BuildActiveChips_LocalizesQuickOperatorsAndAdvancedRules()
        {
            var loc = new TestLocalizationProvider();
            TableFilterEngine<SampleRow> engine = CreateEngine();

            engine.SetColumnFilter(new ColumnFilterCriterion
            {
                ColumnKey = "ReceivedDate",
                QuickOperator = FilterOperator.Today,
            });
            engine.SetColumnFilter(new ColumnFilterCriterion
            {
                ColumnKey = "OptionalTag",
                QuickOperator = FilterOperator.IsBlank,
            });

            IReadOnlyList<FilterChipSummary> chips = engine.BuildActiveChips(loc);
            Assert.Equal(2, chips.Count);
            Assert.DoesNotContain(chips, c => c.Label.IndexOf(": Today", StringComparison.Ordinal) >= 0);
            Assert.DoesNotContain(chips, c => c.Label.IndexOf(": IsBlank", StringComparison.Ordinal) >= 0);
            Assert.Contains(chips, c => c.Label.IndexOf(loc.Get(LocalizationKeys.FilterOpToday), StringComparison.Ordinal) >= 0);
            Assert.Contains(chips, c => c.Label.IndexOf(loc.Get(LocalizationKeys.FilterOpIsBlank), StringComparison.Ordinal) >= 0);
        }

        private static JsonDocument LoadWebUiFixture()
        {
            string? dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                string candidate = Path.Combine(dir, "client", "tests", "fixtures", "gh-filter-orders-fixture.json");
                if (File.Exists(candidate))
                {
                    return JsonDocument.Parse(File.ReadAllText(candidate));
                }
                dir = Path.GetDirectoryName(dir);
            }
            throw new FileNotFoundException("gh-filter-orders-fixture.json");
        }

        [Fact]
        public void VietnameseNormalizer_MatchesSharedWebUiFixtureVectors()
        {
            using JsonDocument doc = LoadWebUiFixture();
            JsonElement vectors = doc.RootElement.GetProperty("normalization_vectors");
            Assert.True(vectors.GetArrayLength() > 0);
            foreach (JsonElement vec in vectors.EnumerateArray())
            {
                JsonElement inputEl = vec.GetProperty("input");
                string? input = inputEl.ValueKind == JsonValueKind.Null ? null : inputEl.GetString();
                string expected = vec.GetProperty("expected").GetString() ?? string.Empty;
                Assert.Equal(expected, VietnameseTextNormalizer.Normalize(input));
            }
        }

        [Fact]
        public void WebUiFixtureOrders_AreExactOrderListJson()
        {
            using JsonDocument doc = LoadWebUiFixture();
            JsonElement root = doc.RootElement;
            // file_generation is the only field the server leaves out when it has no value for a manager.
            string[] fields = typeof(OrderListItemResponse).GetProperties()
                .Select(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()!.Name)
                .Where(name => name != "file_generation")
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
            string[] nasStates = { "in_dropzone", "syncing", "ready", "cleaned_or_missing", "probe_unavailable" };
            var finishIds = new HashSet<long>(
                root.GetProperty("catalogs").GetProperty("post_processes").EnumerateArray().Select(p => p.GetProperty("id").GetInt64()));

            List<JsonElement> orders = root.GetProperty("orders").EnumerateArray()
                .Concat(root.GetProperty("archives").EnumerateArray().SelectMany(a => a.GetProperty("orders").EnumerateArray()))
                .ToList();
            Assert.True(orders.Count > 16);
            foreach (JsonElement json in orders)
            {
                Assert.Equal(fields, json.EnumerateObject().Select(p => p.Name).OrderBy(name => name, StringComparer.Ordinal));
                OrderListItemResponse order = json.Deserialize<OrderListItemResponse>(ApiClient.JsonOptions)!;
                Assert.StartsWith("PW-", order.Code, StringComparison.Ordinal);
                Assert.Contains(order.Status, new[] { "pending", "done", "cancelled" });
                Assert.Contains(order.NasStatus.Ds923, nasStates);
                Assert.Contains(order.NasStatus.Ds918, nasStates);
                Assert.Equal(order.WidthMm * order.HeightMm * order.Quantity, order.AreaMm2);
                Assert.Subset(finishIds, new HashSet<long>(order.PostProcessIds));
            }
        }

        [Fact]
        public void WebUiFixtureMonthly_TotalsMatchItsLiveItems()
        {
            using JsonDocument doc = LoadWebUiFixture();
            MonthlyReportsView monthly = doc.RootElement.GetProperty("monthly").Deserialize<MonthlyReportsView>(ApiClient.JsonOptions)!;
            Assert.Equal(new long[] { 15, 9, 5, 4 }, monthly.LiveItems.Select(i => i.OrderId));
            Assert.Equal(monthly.LiveItems.Count, monthly.LiveTotalOrders);
            Assert.Equal(monthly.LiveItems.Sum(i => i.AreaMm2), monthly.LiveTotalAreaMm2);
        }
    }
}
