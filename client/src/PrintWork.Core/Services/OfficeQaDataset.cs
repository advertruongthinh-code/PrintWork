using System;
using System.Collections.Generic;
using System.Globalization;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;

namespace PrintWork.Core.Services
{
    public sealed class OfficeQaDatasetResult
    {
        public List<OrderListItemResponse> Orders { get; } = new();
        public List<PrinterRecord> Printers { get; } = new();
        public List<SimpleCatalogRecord> Materials { get; } = new();
        public List<SimpleCatalogRecord> PostProcesses { get; } = new();
    }

    // Deterministic fake orders for `--qa-scenario=office-2000`: same seed and anchor give the same data on every machine.
    // Orders span the 12 months before the anchor and cover every status group, printer and material.
    public static class OfficeQaDataset
    {
        public const int DefaultSeed = 20261225;
        public const int DefaultOrderCount = 2000;
        public static readonly DateTime DefaultAnchorDay = new(2026, 12, 16);

        private static readonly string[] Customers =
        {
            "C\u00f4ng ty TNHH \u0110\u1ea1i Nam", "Cty An Ph\u00e1t", "Shop Minh \u0110\u1ee9c", "Nh\u00e0 s\u00e1ch H\u1ed3ng H\u1ebfn",
            "Qu\u00e1n c\u00e0 ph\u00ea S\u00e1ng", "Tr\u01b0\u1eddng THPT L\u00ea L\u1ee5a", "Ng\u00e2n h\u00e0ng Vi\u1ec7t \u00d3", "Si\u00eau th\u1ecb B\u00ecnh Minh",
            "Kh\u00e1ch s\u1ea1n S\u00f4ng H\u1ebfu", "Studio \u00c1nh D\u01b0\u01a1ng", "Ph\u00f2ng kh\u00e1m Thi\u1ec7n T\u00e2m", "Nh\u00e0 h\u00e0ng Bi\u1ec3n \u0110\u00f4ng",
        };

        private static readonly (string Username, string Display)[] Assignees =
        {
            ("ha.lt", "L\u00ea Thu H\u00e0"), ("minh.pm", "Ph\u1ea1m Minh"), ("lan.nt", "Nguy\u1ec5n Th\u1ecb Lan"),
        };

        private static readonly (string Username, string Display)[] Performers =
        {
            ("an.nv", "Nguy\u1ec5n V\u0103n An"), ("binh.tq", "Tr\u1ea7n Qu\u1ed1c B\u00ecnh"), ("cuong.lv", "L\u00ea V\u0103n C\u01b0\u1eddng"),
        };

        private static readonly string[] StatusGroups = { "draft", "sync", "ready", "done", "cancelled" };
        private static readonly string[] Zones = { "office_lan", "workshop_lan", "external_internet" };

        public static OfficeQaDatasetResult Generate(int seed = DefaultSeed, DateTime? anchorDay = null, int orderCount = DefaultOrderCount)
        {
            DateTime anchor = (anchorDay ?? DefaultAnchorDay).Date;
            var rng = new SplitMix64((ulong)seed);
            var result = new OfficeQaDatasetResult();
            string[] printerNames = { "Taimes T5", "Mimaki JV100", "Roland VG3", "HP Latex 365" };
            for (int i = 0; i < printerNames.Length; i++)
            {
                result.Printers.Add(new PrinterRecord { Id = i + 1, Code = $"P{i + 1:00}", Name = printerNames[i], MaxWidthMm = 3200, ReadToken = $"qa-p{i + 1}" });
            }
            string[] materialNames = { "B\u1ea1t Hiflex", "Decal PP", "Decal trong", "Canvas", "Backlit", "Gi\u1ea5y \u1ea3nh" };
            for (int i = 0; i < materialNames.Length; i++)
            {
                result.Materials.Add(new SimpleCatalogRecord { Id = i + 1, Name = materialNames[i], Active = true, SortOrder = i, ReadToken = $"qa-m{i + 1}" });
            }
            string[] postNames = { "\u0110\u1ee5c khoen", "C\u00e1n m\u1edd", "C\u00e1n b\u00f3ng", "B\u1ebf demi" };
            for (int i = 0; i < postNames.Length; i++)
            {
                result.PostProcesses.Add(new SimpleCatalogRecord { Id = i + 1, Name = postNames[i], Active = true, SortOrder = i, ReadToken = $"qa-pp{i + 1}" });
            }

            long anchorStartMs = new DateTimeOffset(anchor, FilterValueHelper.VietnamOffset).ToUnixTimeMilliseconds();
            for (int i = 0; i < orderCount; i++)
            {
                // Index-driven printer/material/status cycle guarantees coverage; the rest comes from the seeded generator.
                PrinterRecord printer = result.Printers[i % result.Printers.Count];
                SimpleCatalogRecord material = result.Materials[(i / result.Printers.Count) % result.Materials.Count];
                string group = StatusGroups[i % StatusGroups.Length];
                int dayBack = rng.Next(365);
                DateTime received = anchor.AddDays(-dayBack);
                long receivedMs = anchorStartMs - dayBack * 86_400_000L;
                long createdAt = receivedMs + rng.Next(10 * 3600) * 1000L + i;
                (string assigneeUser, string assigneeName) = Assignees[rng.Next(Assignees.Length)];
                long width = 500 + rng.Next(30) * 100;
                long height = 500 + rng.Next(20) * 100;
                long qty = 1 + rng.Next(5);
                bool draft = group == "draft";
                bool noReceived = draft && rng.Next(10) == 0;
                var order = new OrderListItemResponse
                {
                    Id = i + 1,
                    Code = $"PW-{received.Year}-{i + 1:000000}",
                    CustomerName = Customers[rng.Next(Customers.Length)],
                    AssigneeUsername = assigneeUser,
                    AssigneeDisplayName = assigneeName,
                    ReceivedDate = noReceived ? null : received.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ExpectedDeliveryAt = rng.Next(10) == 0 ? null : (receivedMs + (1 + rng.Next(10)) * 86_400_000L + 17 * 3_600_000L) / 1000,
                    PrinterId = printer.Id,
                    PrinterCode = printer.Code,
                    PrinterName = printer.Name,
                    MaterialId = material.Id,
                    MaterialName = material.Name,
                    WidthMm = width,
                    HeightMm = height,
                    Quantity = qty,
                    AreaMm2 = width * height * qty,
                    PathSourceType = rng.Next(4) == 0 ? "manual" : "dropzone",
                    FileVersion = draft ? 0 : 1 + rng.Next(3),
                    Status = group switch { "done" => "done", "cancelled" => "cancelled", _ => "pending" },
                    PublishedAt = draft ? null : createdAt + 600_000,
                    Notes = rng.Next(3) == 0 ? $"QA note {i + 1}" : null,
                    PostProcessIds = rng.Next(2) == 0 ? new List<long>() : new List<long> { 1 + rng.Next(result.PostProcesses.Count) },
                    Revision = 1 + rng.Next(6),
                    CreatedAt = createdAt,
                    UpdatedAt = createdAt + 3_600_000,
                    LastNetworkZone = Zones[rng.Next(Zones.Length)],
                    FileGeneration = draft ? null : $"qa-gen-{i + 1}",
                };
                order.FileRelPath = draft ? null : $"{received:yyyy-MM-dd}/{order.Code}_v{order.FileVersion}_qa.tif";
                order.DropzoneRelPath = draft ? $"qa/{order.Code}.tif" : null;
                if (group != "draft" && group != "sync")
                {
                    (string performerUser, string performerName) = Performers[rng.Next(Performers.Length)];
                    order.PerformerUsername = performerUser;
                    order.PerformerDisplayName = performerName;
                }
                if (group == "done")
                {
                    order.DoneAt = Math.Min(receivedMs + (1 + rng.Next(5)) * 86_400_000L, anchorStartMs + 86_399_000L);
                }
                if (!draft && group != "cancelled" && rng.Next(2) == 0)
                {
                    order.SeenAt = order.PublishedAt + 1_800_000;
                }
                order.DeliverySeq = draft ? 0 : 1;
                order.LastDispatchedAt = order.PublishedAt;
                order.DeliverySummary = SummaryWithoutPc(order);
                order.NasStatus = group switch
                {
                    "draft" => new DualNasStatus { Ds923 = "in_dropzone", Ds918 = "probe_unavailable" },
                    "sync" => new DualNasStatus { Ds923 = "ready", Ds918 = "syncing" },
                    "cancelled" => new DualNasStatus { Ds923 = "cleaned_or_missing", Ds918 = "cleaned_or_missing" },
                    _ => new DualNasStatus { Ds923 = "ready", Ds918 = "ready" },
                };
                result.Orders.Add(order);
            }
            // Server order: created_at DESC, id DESC.
            result.Orders.Sort((a, b) => a.CreatedAt != b.CreatedAt ? b.CreatedAt.CompareTo(a.CreatedAt) : b.Id.CompareTo(a.Id));
            return result;
        }

        /// <summary>delivery_summary as the server sends it to the office while no workshop PC has signed in; null when it sends none.</summary>
        public static DeliverySummary? SummaryWithoutPc(OrderRecord order, string? waveReason = null) =>
            order.DeliverySeq is not > 0 || order.Status == "cancelled" || (order.Status == "done" && order.SeenAt is null) ? null : new DeliverySummary
            {
                DeliverySeq = order.DeliverySeq.Value,
                SentAt = order.LastDispatchedAt,
                AggregateState = order.SeenAt is null ? "waiting_device" : "seen",
                WaveReason = waveReason,
            };

        // Platform-independent PRNG; System.Random's sequence is not a cross-runtime contract.
        private sealed class SplitMix64
        {
            private ulong _state;

            public SplitMix64(ulong seed) => _state = seed;

            public int Next(int maxExclusive)
            {
                _state += 0x9E3779B97F4A7C15UL;
                ulong z = _state;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                z ^= z >> 31;
                return (int)(z % (ulong)maxExclusive);
            }
        }
    }
}
