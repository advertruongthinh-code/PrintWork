using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.ViewModels;

namespace PrintWork.Core.Services
{
    public static class WorkshopKanbanProjector
    {
        public const string Sync = "sync";
        public const string Ready = "ready";
        public const string Done = "done";
        public const string Cancelled = "cancelled";
        public const string Updated = "updated_at";
        public const string Delivery = "delivery_at";
        public const string Area = "area_m2";

        public static IReadOnlyList<string> LaneKeys { get; } = Array.AsReadOnly(new[] { Sync, Ready, Done, Cancelled });

        public static string? GetLane(OrderRowItem order, LocalSmbCheckResult? localCheck = null)
        {
            if (order.IsDraft)
            {
                return null;
            }

            return order.Status switch
            {
                "pending" => (localCheck.HasValue
                    ? localCheck == LocalSmbCheckResult.Exists
                    : order.Source.NasStatus.Ds918 == Ready) ? Ready : Sync,
                Done => Done,
                Cancelled => Cancelled,
                _ => null,
            };
        }

        public static WorkshopKanbanLane[] Build(
            IEnumerable<OrderRowItem> orders,
            UiPreferences preferences,
            DateTimeOffset now,
            Func<OrderRowItem, LocalSmbCheckResult?>? fileCheck = null)
        {
            var collapsed = new HashSet<string>(preferences.KanbanCollapsedColumns, StringComparer.Ordinal);
            if (LaneKeys.All(collapsed.Contains))
            {
                collapsed.Remove(Ready);
            }

            var lanes = orders.ToLookup(order => GetLane(order, fileCheck?.Invoke(order)));
            bool descending = preferences.KanbanSortDirection == UiPreferences.SortDescending;
            long SortValue(OrderRowItem order) => preferences.KanbanSortBy switch
            {
                Delivery => order.ExpectedDeliveryAt ?? (descending ? long.MinValue : long.MaxValue),
                Area => order.AreaMm2,
                _ => order.Source.UpdatedAt,
            };

            return LaneKeys.Select(key =>
            {
                var ranked = lanes[key].OrderBy(order =>
                {
                    int index = preferences.KanbanPinnedOrderIds.IndexOf(OrderKey(order.Id));
                    return index < 0 ? int.MaxValue : index;
                });
                var sorted = (descending ? ranked.ThenByDescending(SortValue) : ranked.ThenBy(SortValue))
                    .ThenBy(order => order.Id).ToArray();
                var entries = new List<object>();
                if (preferences.KanbanGroupBy is "printer" or "material" or "customer")
                {
                    var groups = sorted.GroupBy(order => preferences.KanbanGroupBy switch
                    {
                        "printer" => order.PrinterDisplay,
                        "material" => order.MaterialDisplay,
                        _ => order.CustomerName,
                    }, StringComparer.OrdinalIgnoreCase);
                    foreach (var group in groups)
                    {
                        string groupKey = $"{key}:{preferences.KanbanGroupBy}:{group.Key.ToUpperInvariant()}";
                        bool hidden = preferences.KanbanCollapsedGroups.Contains(groupKey);
                        entries.Add(new WorkshopKanbanGroup(groupKey, group.Key, group.Count(),
                            FormatArea(group.Sum(order => (decimal)order.AreaMm2), preferences.DisplayAreaUnit), hidden));
                        if (!hidden)
                        {
                            entries.AddRange(CreateCards(group.ToArray(), key, preferences, now, grouped: true));
                        }
                    }
                }
                else
                {
                    entries.AddRange(CreateCards(sorted, key, preferences, now, grouped: false));
                }

                return new WorkshopKanbanLane(key, sorted.Length, collapsed.Contains(key), entries);
            }).ToArray();
        }

        public static bool ToggleLane(UiPreferences preferences, string key)
        {
            if (LaneKeys.All(preferences.KanbanCollapsedColumns.Contains))
            {
                preferences.KanbanCollapsedColumns.Remove(Ready);
            }

            if (preferences.KanbanCollapsedColumns.Remove(key))
            {
                return true;
            }

            if (!LaneKeys.Contains(key) || LaneKeys.Count(lane => !preferences.KanbanCollapsedColumns.Contains(lane)) <= 1)
            {
                return false;
            }

            preferences.KanbanCollapsedColumns.Add(key);
            return true;
        }

        public static bool MovePin(UiPreferences preferences, long source, long target, bool after)
        {
            List<string> pins = preferences.KanbanPinnedOrderIds;
            string sourceKey = OrderKey(source);
            string targetKey = OrderKey(target);
            if (source == target || !pins.Contains(targetKey) || !pins.Remove(sourceKey))
            {
                return false;
            }

            pins.Insert(pins.IndexOf(targetKey) + (after ? 1 : 0), sourceKey);
            return true;
        }

        public static string OrderKey(long id) => id.ToString(CultureInfo.InvariantCulture);

        public static string FormatArea(decimal areaMm2, string unit)
        {
            bool cm2 = unit == "cm2";
            string amount = (areaMm2 / (cm2 ? 100m : 1_000_000m)).ToString("0.00", CultureInfo.InvariantCulture);
            return cm2 ? $"{amount} cm\u00B2" : $"{amount} m\u00B2";
        }

        public static string FormatDimensions(OrderRecord order, string unit)
        {
            if (!order.WidthMm.HasValue || !order.HeightMm.HasValue)
            {
                return "-";
            }

            decimal divisor = unit switch { "cm" => 10m, "m" => 1_000m, _ => 1m };
            string width = (order.WidthMm.Value / divisor).ToString("0.###", CultureInfo.InvariantCulture);
            string height = (order.HeightMm.Value / divisor).ToString("0.###", CultureInfo.InvariantCulture);
            return $"{width}\u00D7{height} {unit} \u00D7 {order.Quantity ?? 0}";
        }

        private static IEnumerable<WorkshopKanbanCard> CreateCards(
            IReadOnlyList<OrderRowItem> orders, string lane, UiPreferences preferences, DateTimeOffset now, bool grouped)
        {
            return orders.Select((order, index) => new WorkshopKanbanCard(
                order, lane, preferences.KanbanPinnedOrderIds.Contains(OrderKey(order.Id)),
                order.IsPending && order.ExpectedDeliveryAt < now.ToUnixTimeSeconds(), grouped, grouped && index == orders.Count - 1,
                order.ExpectedDeliveryAt is long epoch
                    ? DateTimeOffset.FromUnixTimeSeconds(epoch).ToOffset(FilterValueHelper.VietnamOffset)
                        .ToString("dd/MM hh:mm tt", CultureInfo.InvariantCulture)
                    : null,
                FormatArea(order.AreaMm2, preferences.DisplayAreaUnit),
                FormatDimensions(order.Source, preferences.DisplayDimUnit)));
        }
    }

    public sealed class WorkshopKanbanLane
    {
        public WorkshopKanbanLane(string key, int count, bool isCollapsed, IReadOnlyList<object> entries)
        {
            Key = key;
            Count = count;
            IsCollapsed = isCollapsed;
            Entries = entries;
        }

        public string Key { get; }
        public int Count { get; }
        public bool IsCollapsed { get; }
        public IReadOnlyList<object> Entries { get; }
    }

    public sealed class WorkshopKanbanGroup
    {
        public WorkshopKanbanGroup(string key, string name, int count, string area, bool isCollapsed)
        {
            Key = key;
            Name = name;
            Count = count;
            Area = area;
            IsCollapsed = isCollapsed;
        }

        public string Key { get; }
        public string Name { get; }
        public int Count { get; }
        public string Area { get; }
        public bool IsCollapsed { get; }
    }

    public sealed class WorkshopKanbanCard
    {
        public WorkshopKanbanCard(OrderRowItem order, string lane, bool isPinned, bool isOverdue,
            bool isGrouped, bool isGroupEnd, string? dueText, string area, string dimensions)
        {
            Order = order;
            Lane = lane;
            IsPinned = isPinned;
            IsOverdue = isOverdue;
            IsGrouped = isGrouped;
            IsGroupEnd = isGroupEnd;
            DueText = dueText;
            Area = area;
            Dimensions = dimensions;
        }

        public OrderRowItem Order { get; }
        public string Lane { get; }
        public bool IsPinned { get; }
        public bool IsOverdue { get; }
        public bool IsGrouped { get; }
        public bool IsGroupEnd { get; }
        public string? DueText { get; }
        public string Area { get; }
        public string Dimensions { get; }
        public bool IsReady => Lane == WorkshopKanbanProjector.Ready;
        public bool IsWaitingForFile => Lane == WorkshopKanbanProjector.Sync;
        public bool CanComplete => Order.EffectiveStatus == EffectiveOrderStatus.Pending;
        public bool HasNote => !string.IsNullOrWhiteSpace(Order.Source.Notes);
    }
}
