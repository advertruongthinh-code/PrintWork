using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PrintWork.Core.Contracts;
using PrintWork.Core.ViewModels;

namespace PrintWork.Core.Services
{
    /// <summary>
    /// Projects orders with expected delivery timestamps into Month, Day Summary, Day Agenda, and Week 7-column views (UTC+7).
    /// </summary>
    public static class DeliveryCalendarProjector
    {
        private static readonly TimeSpan VnOffset = TimeSpan.FromHours(7);

        private static readonly string[] VietnameseWeekdays =
        {
            "Ch\u1EE7 nh\u1EADt",
            "Th\u1EE9 Hai",
            "Th\u1EE9 Ba",
            "Th\u1EE9 T\u01B0",
            "Th\u1EE9 N\u0103m",
            "Th\u1EE9 S\u00E1u",
            "Th\u1EE9 B\u1EA3y",
        };

        private static readonly string[] ShortWeekdays = { "CN", "T2", "T3", "T4", "T5", "T6", "T7" };

        public static DateTime ToVnDateTime(long unixSeconds)
        {
            return DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToOffset(VnOffset).DateTime;
        }

        public static DateTime GetVnToday(DateTime? nowUtc = null)
        {
            DateTime utc = nowUtc ?? DateTime.UtcNow;
            if (utc.Kind != DateTimeKind.Utc)
            {
                utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
            }
            return utc.Add(VnOffset).Date;
        }

        public static string FormatVietnameseDayHeader(DateTime vnDate)
        {
            string dayName = VietnameseWeekdays[(int)vnDate.DayOfWeek];
            return string.Format(CultureInfo.InvariantCulture, "{0}, {1:dd/MM/yyyy}", dayName, vnDate);
        }

        public static string FormatShortWeekday(DateTime vnDate)
        {
            return ShortWeekdays[(int)vnDate.DayOfWeek];
        }

        public static int ComputeHeatLevel(DateTime cellDate, DateTime vnToday, double pendingAreaM2, bool hasOverduePending)
        {
            if (hasOverduePending)
            {
                return 5;
            }
            if (pendingAreaM2 <= 0.0)
            {
                return 0;
            }

            double weight;
            if (cellDate.Date < vnToday.Date)
            {
                weight = 2.0;
            }
            else if (cellDate.Date == vnToday.Date)
            {
                weight = 1.5;
            }
            else if (cellDate.Date == vnToday.Date.AddDays(1))
            {
                weight = 1.2;
            }
            else
            {
                weight = 1.0;
            }

            double score = weight * pendingAreaM2;
            if (score > 120.0)
            {
                return 5;
            }
            if (score > 60.0)
            {
                return 4;
            }
            if (score > 30.0)
            {
                return 3;
            }
            if (score > 10.0)
            {
                return 2;
            }
            return 1;
        }

        public static IReadOnlyList<DeliveryCalendarDayCell> BuildMonthGrid(
            int year,
            int month,
            DateTime selectedDate,
            IEnumerable<OrderRowItem> orders,
            DateTime? nowUtc = null)
        {
            DateTime vnNow = GetVnNow(nowUtc);
            DateTime vnToday = vnNow.Date;
            var byDate = GroupOrdersByVnDate(orders);

            var firstOfMonth = new DateTime(year, month, 1);
            int offsetFromMonday = ((int)firstOfMonth.DayOfWeek + 6) % 7;
            DateTime gridStart = firstOfMonth.AddDays(-offsetFromMonday);
            int daysInMonth = DateTime.DaysInMonth(year, month);
            int totalCells = offsetFromMonday + daysInMonth > 35 ? 42 : 35;

            var cells = new List<DeliveryCalendarDayCell>(totalCells);
            for (int i = 0; i < totalCells; i++)
            {
                DateTime d = gridStart.AddDays(i);
                bool inMonth = d.Year == year && d.Month == month;
                if (!inMonth)
                {
                    cells.Add(new DeliveryCalendarDayCell(d, 0, false, false, false, 0, 0.0, 0, false));
                    continue;
                }

                byDate.TryGetValue(d.Date, out List<OrderRowItem>? dayOrders);
                double pendingAreaM2 = 0.0;
                bool hasOverduePending = false;
                int totalCount = dayOrders?.Count ?? 0;

                if (dayOrders is not null)
                {
                    foreach (OrderRowItem o in dayOrders)
                    {
                        if (string.Equals(o.Status, "pending", StringComparison.Ordinal))
                        {
                            pendingAreaM2 += o.AreaMm2 / 1_000_000.0;
                            if (o.ExpectedDeliveryAt.HasValue && ToVnDateTime(o.ExpectedDeliveryAt.Value) < vnNow)
                            {
                                hasOverduePending = true;
                            }
                        }
                    }
                }

                int heat = ComputeHeatLevel(d, vnToday, pendingAreaM2, hasOverduePending);
                cells.Add(new DeliveryCalendarDayCell(
                    d,
                    d.Day,
                    true,
                    d.Date == vnToday,
                    d.Date == selectedDate.Date,
                    heat,
                    pendingAreaM2,
                    totalCount,
                    hasOverduePending));
            }

            return cells;
        }

        public static DeliveryCalendarDaySummary BuildDaySummary(
            DateTime selectedDate,
            IEnumerable<OrderRowItem> orders,
            string? activeStatusFilter,
            string? activePrinterFilter,
            string areaUnit = "m2",
            ILocalizationProvider? workshopLocalization = null,
            IReadOnlyList<string>? activePrinters = null)
        {
            List<OrderRowItem> dayOrders = GetOrdersForDate(orders, selectedDate)
                .OrderBy(o => o.ExpectedDeliveryAt ?? long.MaxValue)
                .ToList();

            int total = dayOrders.Count;
            int doneCount = dayOrders.Count(o => string.Equals(o.Status, "done", StringComparison.Ordinal));
            long unprintedMm2 = dayOrders
                .Where(o => string.Equals(o.Status, "pending", StringComparison.Ordinal))
                .Sum(o => o.AreaMm2);

            double progress = total > 0 ? (double)doneCount / total : 0.0;
            string unprintedText = FormatAreaValue(unprintedMm2, areaUnit);

            var statusGroups = dayOrders
                .GroupBy(o => new { o.StatusTone, o.StatusText })
                .Select(g => new DeliveryCalendarFilterBucket(
                    g.Key.StatusTone,
                    g.Key.StatusText,
                    g.Count(),
                    string.Equals(g.Key.StatusTone, activeStatusFilter, StringComparison.Ordinal)))
                .OrderByDescending(b => b.Count)
                .ToList();

            var printerGroups = dayOrders
                .GroupBy(o => string.IsNullOrWhiteSpace(o.PrinterDisplay) ? "-" : o.PrinterDisplay)
                .Select(g => new DeliveryCalendarFilterBucket(
                    g.Key,
                    g.Key,
                    g.Count(),
                    string.Equals(g.Key, activePrinterFilter, StringComparison.Ordinal)))
                .OrderByDescending(b => b.Count)
                .ThenBy(b => b.Label, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (workshopLocalization is { } loc)
            {
                var statusLabels = new[]
                {
                    (Key: "ready", Label: loc.Get(LocalizationKeys.KanbanReady)),
                    (Key: "syncing", Label: loc.Get(LocalizationKeys.NasStateKey("syncing"))),
                    (Key: "done", Label: loc.Get(LocalizationKeys.KanbanDone)),
                    (Key: "cancelled", Label: loc.Get(LocalizationKeys.KanbanCancelled)),
                };
                var byStatus = dayOrders.ToLookup(order => order.StatusTone);
                var knownStatus = new HashSet<string>(statusLabels.Select(status => status.Key), StringComparer.Ordinal);
                statusGroups = statusLabels.Select(status => new DeliveryCalendarFilterBucket(
                    status.Key, status.Label, byStatus[status.Key].Count(), status.Key == activeStatusFilter))
                    .Concat(statusGroups.Where(status => !knownStatus.Contains(status.Key))).ToList();

                var byPrinter = dayOrders.ToLookup(order => order.PrinterDisplay);
                printerGroups = (activePrinters ?? Array.Empty<string>()).Concat(byPrinter.Select(printer => printer.Key))
                    .Distinct(StringComparer.Ordinal)
                    .Select(printer => new DeliveryCalendarFilterBucket(
                        printer, printer, byPrinter[printer].Count(), printer == activePrinterFilter,
                        WorkshopKanbanProjector.FormatArea(byPrinter[printer].Where(order => order.IsPending)
                            .Sum(order => (decimal)order.AreaMm2), areaUnit)))
                    .ToList();
            }

            return new DeliveryCalendarDaySummary(
                total,
                doneCount,
                unprintedMm2,
                unprintedText,
                progress,
                statusGroups,
                printerGroups);
        }

        public static IReadOnlyList<DeliveryCalendarAgendaItem> BuildDayAgenda(
            DateTime selectedDate,
            IEnumerable<OrderRowItem> orders,
            string? statusFilter,
            string? printerFilter,
            string? searchQuery,
            string areaUnit = "m2",
            DateTime? nowUtc = null)
        {
            DateTime vnNow = GetVnNow(nowUtc);
            IEnumerable<OrderRowItem> query = GetOrdersForDate(orders, selectedDate);

            if (!string.IsNullOrWhiteSpace(statusFilter))
            {
                query = query.Where(o => string.Equals(o.StatusTone, statusFilter, StringComparison.Ordinal));
            }
            if (!string.IsNullOrWhiteSpace(printerFilter))
            {
                query = query.Where(o => string.Equals(
                    string.IsNullOrWhiteSpace(o.PrinterDisplay) ? "-" : o.PrinterDisplay,
                    printerFilter,
                    StringComparison.Ordinal));
            }
            if (!string.IsNullOrWhiteSpace(searchQuery))
            {
                string q = searchQuery!.Trim();
                query = query.Where(o =>
                    o.Code.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    o.CustomerName.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    o.PrinterDisplay.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0);
            }

            return query
                .OrderBy(o => o.ExpectedDeliveryAt ?? long.MaxValue)
                .ThenBy(o => o.Code, StringComparer.OrdinalIgnoreCase)
                .Select(o => ToAgendaItem(o, areaUnit, vnNow))
                .ToList();
        }

        public static IReadOnlyList<DeliveryCalendarWeekColumn> BuildWeekColumns(
            DateTime selectedDate,
            IEnumerable<OrderRowItem> orders,
            string? statusFilter,
            string? printerFilter,
            string? searchQuery,
            string areaUnit = "m2",
            DateTime? nowUtc = null)
        {
            DateTime vnNow = GetVnNow(nowUtc);
            DateTime vnToday = vnNow.Date;
            int offsetFromMonday = ((int)selectedDate.DayOfWeek + 6) % 7;
            DateTime monday = selectedDate.Date.AddDays(-offsetFromMonday);

            var columns = new List<DeliveryCalendarWeekColumn>(7);
            for (int i = 0; i < 7; i++)
            {
                DateTime day = monday.AddDays(i);
                IReadOnlyList<DeliveryCalendarAgendaItem> items = BuildDayAgenda(
                    day,
                    orders,
                    statusFilter,
                    printerFilter,
                    searchQuery,
                    areaUnit,
                    nowUtc);

                string header = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} {1:dd/MM}",
                    FormatShortWeekday(day),
                    day);

                columns.Add(new DeliveryCalendarWeekColumn(
                    day,
                    header,
                    day == vnToday,
                    items.Count,
                    items));
            }

            return columns;
        }

        private static DeliveryCalendarAgendaItem ToAgendaItem(OrderRowItem order, string areaUnit, DateTime vnNow)
        {
            DateTime dueVn = ToVnDateTime(order.ExpectedDeliveryAt!.Value);
            string timeText = dueVn.ToString("hh:mm tt", CultureInfo.InvariantCulture);
            bool isOverdue = string.Equals(order.Status, "pending", StringComparison.Ordinal) && dueVn < vnNow;
            string areaText = FormatAreaValue(order.AreaMm2, areaUnit);

            return new DeliveryCalendarAgendaItem(
                order,
                timeText,
                order.Code,
                order.CustomerName,
                areaText,
                order.StatusText,
                order.StatusTone,
                order.PrinterDisplay,
                isOverdue);
        }

        private static string FormatAreaValue(long areaMm2, string areaUnit)
        {
            if (string.Equals(areaUnit, "cm2", StringComparison.OrdinalIgnoreCase))
            {
                return string.Format(CultureInfo.InvariantCulture, "{0:0.##} cm\u00B2", areaMm2 / 100.0);
            }
            return string.Format(CultureInfo.InvariantCulture, "{0:0.##} m\u00B2", areaMm2 / 1_000_000.0);
        }

        private static DateTime GetVnNow(DateTime? nowUtc)
        {
            DateTime utc = nowUtc ?? DateTime.UtcNow;
            if (utc.Kind != DateTimeKind.Utc)
            {
                utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
            }
            return utc.Add(VnOffset);
        }

        private static Dictionary<DateTime, List<OrderRowItem>> GroupOrdersByVnDate(IEnumerable<OrderRowItem> orders)
        {
            var map = new Dictionary<DateTime, List<OrderRowItem>>();
            foreach (OrderRowItem o in orders)
            {
                if (!o.ExpectedDeliveryAt.HasValue)
                {
                    continue;
                }
                DateTime key = ToVnDateTime(o.ExpectedDeliveryAt.Value).Date;
                if (!map.TryGetValue(key, out List<OrderRowItem>? list))
                {
                    list = new List<OrderRowItem>();
                    map[key] = list;
                }
                list.Add(o);
            }
            return map;
        }

        private static IEnumerable<OrderRowItem> GetOrdersForDate(IEnumerable<OrderRowItem> orders, DateTime vnDate)
        {
            DateTime target = vnDate.Date;
            return orders.Where(o => o.ExpectedDeliveryAt.HasValue && ToVnDateTime(o.ExpectedDeliveryAt.Value).Date == target);
        }
    }

    public sealed class DeliveryCalendarDayCell
    {
        public DeliveryCalendarDayCell(
            DateTime date,
            int dayNumber,
            bool isCurrentMonth,
            bool isToday,
            bool isSelected,
            int heatLevel,
            double pendingAreaM2,
            int totalOrderCount,
            bool hasOverduePending)
        {
            Date = date;
            DayNumber = dayNumber;
            IsCurrentMonth = isCurrentMonth;
            IsToday = isToday;
            IsSelected = isSelected;
            HeatLevel = heatLevel;
            PendingAreaM2 = pendingAreaM2;
            TotalOrderCount = totalOrderCount;
            HasOverduePending = hasOverduePending;
        }

        public DateTime Date { get; }
        public int DayNumber { get; }
        public string DayNumberText => IsCurrentMonth ? DayNumber.ToString(CultureInfo.InvariantCulture) : string.Empty;
        public bool IsCurrentMonth { get; }
        public bool IsToday { get; }
        public bool IsSelected { get; }
        public int HeatLevel { get; }
        public double PendingAreaM2 { get; }
        public int TotalOrderCount { get; }
        public bool HasOverduePending { get; }
    }

    public sealed class DeliveryCalendarFilterBucket
    {
        public DeliveryCalendarFilterBucket(string key, string label, int count, bool isActive, string? valueText = null)
        {
            Key = key;
            Label = label;
            Count = count;
            IsActive = isActive;
            ValueText = valueText ?? count.ToString(CultureInfo.InvariantCulture);
        }

        public string Key { get; }
        public string Label { get; }
        public int Count { get; }
        public bool IsActive { get; }
        public string ValueText { get; }
    }

    public sealed class DeliveryCalendarDaySummary
    {
        public DeliveryCalendarDaySummary(
            int totalOrders,
            int doneOrders,
            long unprintedAreaMm2,
            string unprintedAreaText,
            double progressRatio,
            IReadOnlyList<DeliveryCalendarFilterBucket> statusCounts,
            IReadOnlyList<DeliveryCalendarFilterBucket> printerCounts)
        {
            TotalOrders = totalOrders;
            DoneOrders = doneOrders;
            UnprintedAreaMm2 = unprintedAreaMm2;
            UnprintedAreaText = unprintedAreaText;
            ProgressRatio = progressRatio;
            StatusCounts = statusCounts;
            PrinterCounts = printerCounts;
        }

        public int TotalOrders { get; }
        public int DoneOrders { get; }
        public long UnprintedAreaMm2 { get; }
        public string UnprintedAreaText { get; }
        public double ProgressRatio { get; }
        public double ProgressPercent => Math.Max(0.0, Math.Min(100.0, ProgressRatio * 100.0));
        public IReadOnlyList<DeliveryCalendarFilterBucket> StatusCounts { get; }
        public IReadOnlyList<DeliveryCalendarFilterBucket> PrinterCounts { get; }
    }

    public sealed class DeliveryCalendarAgendaItem
    {
        public DeliveryCalendarAgendaItem(
            OrderRowItem order,
            string timeText,
            string code,
            string customerName,
            string areaText,
            string statusText,
            string statusTone,
            string printerDisplay,
            bool isOverdue)
        {
            Order = order;
            TimeText = timeText;
            Code = code;
            CustomerName = customerName;
            AreaText = areaText;
            StatusText = statusText;
            StatusTone = statusTone;
            PrinterDisplay = printerDisplay;
            IsOverdue = isOverdue;
        }

        public OrderRowItem Order { get; }
        public string TimeText { get; }
        public string Code { get; }
        public string CustomerName { get; }
        public string AreaText { get; }
        public string StatusText { get; }
        public string StatusTone { get; }
        public string PrinterDisplay { get; }
        public bool IsOverdue { get; }
    }

    public sealed class DeliveryCalendarWeekColumn
    {
        public DeliveryCalendarWeekColumn(
            DateTime date,
            string headerText,
            bool isToday,
            int itemCount,
            IReadOnlyList<DeliveryCalendarAgendaItem> items)
        {
            Date = date;
            HeaderText = headerText;
            IsToday = isToday;
            ItemCount = itemCount;
            Items = items;
        }

        public DateTime Date { get; }
        public string HeaderText { get; }
        public bool IsToday { get; }
        public int ItemCount { get; }
        public IReadOnlyList<DeliveryCalendarAgendaItem> Items { get; }
    }
}
