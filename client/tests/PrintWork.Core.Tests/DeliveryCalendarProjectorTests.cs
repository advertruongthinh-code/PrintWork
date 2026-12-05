using System;
using System.Collections.Generic;
using System.Linq;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class DeliveryCalendarProjectorTests
    {
        private static readonly DateTime NowUtc = new DateTime(2026, 12, 2, 3, 0, 0, DateTimeKind.Utc); // 2026-12-02 10:00 AM UTC+7

        private static OrderRowItem MakeOrder(
            long id,
            string code,
            string customer,
            string status,
            string printer,
            long areaMm2,
            long? expectedDeliveryAt,
            long? publishedAt = 1700000000)
        {
            var item = new OrderListItemResponse
            {
                Id = id,
                Code = code,
                CustomerName = customer,
                Status = status,
                PrinterId = 1,
                PrinterName = printer,
                MaterialId = 1,
                MaterialName = "Hiflex",
                AreaMm2 = areaMm2,
                Quantity = 1,
                ExpectedDeliveryAt = expectedDeliveryAt,
                PublishedAt = publishedAt,
                FileVersion = publishedAt.HasValue ? 1 : 0,
                Revision = 1,
                CreatedAt = 1700000000,
                UpdatedAt = 1700000000,
            };
            return new OrderRowItem(item, new TestLocalizationProvider(), isAlertHighlighted: false);
        }

        [Fact]
        public void BuildMonthGrid_ExcludesNullExpectedDelivery_AndAlignsDec2026FirstToTuesday()
        {
            var orders = new[]
            {
                MakeOrder(1, "PW-001", "A", "pending", "Taimes", 5_000_000, null),
            };

            IReadOnlyList<DeliveryCalendarDayCell> cells = DeliveryCalendarProjector.BuildMonthGrid(
                2026, 12, new DateTime(2026, 12, 2), orders, NowUtc);

            // 2026-12-01 is Tuesday -> index 1 in Monday-first grid (T2=0, T3=1).
            Assert.False(cells[0].IsCurrentMonth);
            Assert.True(cells[1].IsCurrentMonth);
            Assert.Equal(1, cells[1].DayNumber);
            Assert.Equal(DayOfWeek.Tuesday, cells[1].Date.DayOfWeek);
            Assert.All(cells, c => Assert.Equal(0, c.TotalOrderCount));
            Assert.True(cells[2].IsToday);
            Assert.True(cells[2].IsSelected);
        }

        [Theory]
        [InlineData(0.0, false, 0, 0)]
        [InlineData(5.0, false, 1, 1)]
        [InlineData(12.0, false, 1, 2)]
        [InlineData(15.0, false, 0, 2)]
        [InlineData(35.0, false, 0, 3)]
        [InlineData(70.0, false, 0, 4)]
        [InlineData(130.0, false, 0, 5)]
        [InlineData(1.0, true, 0, 5)]
        public void ComputeHeatLevel_MatchesWeightAndThresholds(double pendingAreaM2, bool hasOverdue, int daysFromToday, int expectedLevel)
        {
            DateTime today = new DateTime(2026, 12, 2);
            DateTime target = today.AddDays(daysFromToday);
            int actual = DeliveryCalendarProjector.ComputeHeatLevel(target, today, pendingAreaM2, hasOverdue);
            Assert.Equal(expectedLevel, actual);
        }

        [Fact]
        public void WeekAndAgendaKeepEveryOneOfOneHundredOrdersInDeliveryOrder()
        {
            long first = new DateTimeOffset(2026, 12, 2, 8, 0, 0, TimeSpan.FromHours(7)).ToUnixTimeSeconds();
            var vm = new DeliveryCalendarViewModel(new DateTime(2026, 12, 2));
            vm.UpdateOrders(Enumerable.Range(1, 100).Reverse().Select(id =>
                MakeOrder(id, "PW-" + id, "Customer " + id, "pending", "Taimes", 1_000_000, first + id * 60L))
                .ToArray(), NowUtc);

            DeliveryCalendarWeekColumn day = Assert.Single(vm.WeekColumns, column => column.ItemCount != 0);
            Assert.Equal(100, day.ItemCount);
            Assert.Equal(Enumerable.Range(1, 100).Select(id => (long)id), day.Items.Select(row => row.Order.Id));
            Assert.Equal(day.Items.Select(row => row.Order.Id), vm.AgendaItems.Select(row => row.Order.Id));
        }

        [Fact]
        public void ViewModel_SupportsTwoIndependentFilters_AndWeekSevenColumns()
        {
            long dec02Morning = new DateTimeOffset(2026, 12, 2, 11, 0, 0, TimeSpan.FromHours(7)).ToUnixTimeSeconds();
            long dec02Afternoon = new DateTimeOffset(2026, 12, 2, 14, 30, 0, TimeSpan.FromHours(7)).ToUnixTimeSeconds();
            long dec03Morning = new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.FromHours(7)).ToUnixTimeSeconds();

            var vm = new DeliveryCalendarViewModel(new DateTime(2026, 12, 2));
            vm.UpdateOrders(new[]
            {
                MakeOrder(1, "PW-001", "An Khang", "pending", "Taimes T5", 10_000_000, dec02Afternoon),
                MakeOrder(2, "PW-002", "Minh Duc", "done", "Taimes T5", 5_000_000, dec02Morning),
                MakeOrder(3, "PW-003", "Tam An", "pending", "Mimaki JV150", 4_000_000, dec02Morning),
                MakeOrder(4, "PW-004", "Bien Dong", "pending", "Konica 512i", 8_000_000, dec03Morning),
            }, NowUtc);

            Assert.Equal(3, vm.AgendaItems.Count);
            Assert.Equal("PW-002", vm.AgendaItems[0].Code); // 11:00 AM before 02:30 PM
            Assert.Equal(7, vm.WeekColumns.Count);
            Assert.Equal("T2 30/11", vm.WeekColumns[0].HeaderText);
            Assert.Equal("CN 06/12", vm.WeekColumns[6].HeaderText);
            Assert.Equal(1, vm.WeekColumns[3].ItemCount); // Thu 03/12

            // Apply two independent filters: Status of PW-001 AND Printer=Taimes T5
            string pw001Tone = vm.AgendaItems.First(x => x.Code == "PW-001").StatusTone;
            vm.ToggleStatusFilter(pw001Tone, "San sang in");
            vm.TogglePrinterFilter("Taimes T5");
            Assert.True(vm.HasStatusFilter);
            Assert.True(vm.HasPrinterFilter);
            Assert.Single(vm.AgendaItems);
            Assert.Equal("PW-001", vm.AgendaItems[0].Code);

            // Clear status filter independently -> printer filter remains active
            vm.ClearStatusFilter();
            Assert.False(vm.HasStatusFilter);
            Assert.True(vm.HasPrinterFilter);
            Assert.Equal(2, vm.AgendaItems.Count);

            // Clear printer filter -> all 3 Dec 02 orders return
            vm.ClearPrinterFilter();
            Assert.False(vm.HasPrinterFilter);
            Assert.Equal(3, vm.AgendaItems.Count);
        }
    }
}
