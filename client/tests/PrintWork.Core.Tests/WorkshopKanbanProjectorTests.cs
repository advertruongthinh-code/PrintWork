using System;
using System.Collections.Generic;
using System.Linq;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using Xunit;

namespace PrintWork.Core.Tests
{
    public sealed class WorkshopKanbanProjectorTests
    {
        private static readonly DateTimeOffset Clock = DateTimeOffset.FromUnixTimeSeconds(1796266800);

        [Fact]
        public void PublishedOrdersEnterFourLanesAndLocalFileCheckOverridesReadiness()
        {
            OrderRowItem waiting = Row(1, nas: "syncing");
            OrderRowItem ready = Row(2);
            OrderRowItem done = Row(3, status: "done");
            OrderRowItem cancelled = Row(4, status: "cancelled");
            OrderRowItem draft = Row(5, published: false);
            var lanes = WorkshopKanbanProjector.Build(new[] { waiting, ready, done, cancelled, draft }, new UiPreferences(), Clock);

            Assert.Equal(new[] { "sync", "ready", "done", "cancelled" }, lanes.Select(lane => lane.Key));
            Assert.Equal(new long[] { 1, 2, 3, 4 }, lanes.Select(lane => Assert.Single(lane.Entries.OfType<WorkshopKanbanCard>()).Order.Id));
            Assert.Equal("sync", WorkshopKanbanProjector.GetLane(ready, LocalSmbCheckResult.Missing));
            Assert.True(Assert.Single(lanes[0].Entries.OfType<WorkshopKanbanCard>()).CanComplete);
            Assert.Equal("ready", WorkshopKanbanProjector.GetLane(waiting, LocalSmbCheckResult.Exists));
        }

        [Fact]
        public void OnlyUnpinnedCardsFollowSortDirectionAndPinOrderPersists()
        {
            OrderRowItem[] rows = { Row(1), Row(2), Row(3), Row(4) };
            var prefs = new UiPreferences { KanbanPinnedOrderIds = new List<string> { "2", "4" } };
            Assert.True(WorkshopKanbanProjector.MovePin(prefs, 4, 2, after: false));
            Assert.Equal(new[] { "4", "2" }, prefs.KanbanPinnedOrderIds);
            Assert.Equal(new long[] { 4, 2, 3, 1 }, OrderIds(rows, prefs));
            prefs.KanbanSortDirection = UiPreferences.SortAscending;
            Assert.Equal(new long[] { 4, 2, 1, 3 }, OrderIds(rows, prefs));
        }

        [Fact]
        public void CollapsedGroupKeepsItsCountAndAreaAndLanesCannotAllClose()
        {
            OrderRowItem[] rows = { Row(1), Row(2) };
            var prefs = new UiPreferences { KanbanGroupBy = "printer", DisplayAreaUnit = "cm2" };
            WorkshopKanbanLane lane = WorkshopKanbanProjector.Build(rows, prefs, Clock)[1];
            WorkshopKanbanGroup group = Assert.Single(lane.Entries.OfType<WorkshopKanbanGroup>());
            Assert.Equal(2, group.Count);
            Assert.Equal("30000.00 cm\u00B2", group.Area);
            prefs.KanbanCollapsedGroups.Add(group.Key);
            lane = WorkshopKanbanProjector.Build(rows, prefs, Clock)[1];
            Assert.True(Assert.Single(lane.Entries.OfType<WorkshopKanbanGroup>()).IsCollapsed);
            Assert.Empty(lane.Entries.OfType<WorkshopKanbanCard>());

            foreach (string key in new[] { "sync", "done", "cancelled" })
            {
                Assert.True(WorkshopKanbanProjector.ToggleLane(prefs, key));
            }
            Assert.False(WorkshopKanbanProjector.ToggleLane(prefs, "ready"));
        }

        [Fact]
        public void CardFormatsVietnamDeliveryInTwelveHoursAndUsesDisplayUnits()
        {
            var prefs = new UiPreferences { DisplayDimUnit = "cm", DisplayAreaUnit = "m2" };
            WorkshopKanbanCard card = Assert.Single(WorkshopKanbanProjector.Build(new[] { Row(1) }, prefs, Clock)[1].Entries.OfType<WorkshopKanbanCard>());
            Assert.Equal("03/12 09:59 AM", card.DueText);
            Assert.Equal("1.00 m\u00B2", card.Area);
            Assert.Equal("100\u00D7100 cm \u00D7 1", card.Dimensions);
            Assert.True(card.HasNote);
            Assert.True(card.IsOverdue);
        }

        private static IEnumerable<long> OrderIds(OrderRowItem[] rows, UiPreferences prefs) =>
            WorkshopKanbanProjector.Build(rows, prefs, Clock)[1].Entries.OfType<WorkshopKanbanCard>().Select(card => card.Order.Id);

        private static OrderRowItem Row(long id, string status = "pending", string nas = "ready", bool published = true)
            => new(new OrderListItemResponse
            {
                Id = id,
                Code = $"PW-{id}",
                CustomerName = "Workshop fixture",
                Status = status,
                PrinterName = "Printer A",
                Notes = "Fixture note",
                WidthMm = 1000,
                HeightMm = 1000,
                Quantity = 1,
                AreaMm2 = 1_000_000 * id,
                PublishedAt = published ? 1796260000000 : (long?)null,
                FileVersion = 1,
                UpdatedAt = 1796260000000 + id,
                ExpectedDeliveryAt = Clock.ToUnixTimeSeconds() - 60,
                NasStatus = new DualNasStatus { Ds918 = nas },
            }, new TestLocalizationProvider(), isAlertHighlighted: false);
    }
}
