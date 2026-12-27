using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.ViewModels;

namespace PrintWork.Core.Services
{
    // Projects server order rows into WebOrderRow; the table and the Excel export both read this projection.
    public sealed class WebOrderProjector
    {
        public static readonly IReadOnlyList<string> ColumnKeys = Array.AsReadOnly(new[]
        {
            "code", "version", "customer", "status", "delivery", "printer", "material", "performer", "area", "due",
            "seenAt", "zone", "received", "doneAt", "dims", "qty", "finishes", "assignee", "ds923", "ds918", "note",
        });

        private readonly IReadOnlyDictionary<long, string> _postProcessNames;

        public WebOrderProjector(bool includeZone, IReadOnlyDictionary<long, string>? postProcessNames = null)
        {
            IncludeZone = includeZone;
            _postProcessNames = postProcessNames ?? new Dictionary<long, string>();
        }

        public bool IncludeZone { get; }

        /// <summary>The server has no state for a draft without a file; the name is the client's own.</summary>
        public static string Ds923State(OrderRecord order, DualNasStatus nas) =>
            order.PathSourceType is null && StatusGroup(order, nas.Ds918) == "draft" ? "awaiting_file" : nas.Ds923;

        public static string StatusGroup(OrderRecord order, string? ds918)
        {
            if (string.Equals(order.Status, "done", StringComparison.Ordinal))
            {
                return "done";
            }
            if (string.Equals(order.Status, "cancelled", StringComparison.Ordinal))
            {
                return "cancelled";
            }
            if (order.PublishedAt is null)
            {
                return "draft";
            }
            return string.Equals(ds918, "ready", StringComparison.Ordinal) ? "ready" : "sync";
        }

        public WebOrderRow Project(OrderListItemResponse src)
        {
            string status = StatusGroup(src, src.NasStatus.Ds918);
            bool draft = src.PublishedAt is null || src.FileVersion < 1;
            string? receivedIso = null;
            string? receivedText = null;
            if (!string.IsNullOrWhiteSpace(src.ReceivedDate) &&
                FilterValueHelper.TryParseVietnamDate(src.ReceivedDate, out DateTimeOffset received, out _))
            {
                receivedIso = received.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                receivedText = received.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
            }
            string dims = OrderRowItem.FormatDimensions(src);
            return new WebOrderRow
            {
                Id = src.Id,
                Revision = src.Revision,
                FileVersion = src.FileVersion,
                FileGeneration = src.FileGeneration,
                PathSourceType = src.PathSourceType,
                Code = src.Code,
                Version = draft ? null : $"V{src.FileVersion}",
                VersionSort = draft ? 0 : src.FileVersion,
                Customer = Blank(src.CustomerName),
                Status = status,
                Printer = Blank(src.PrinterName) ?? Blank(src.PrinterCode),
                Material = Blank(src.MaterialName),
                Performer = Blank(src.PerformerDisplayName) ?? Blank(src.PerformerUsername),
                Area = src.AreaMm2.HasValue ? FormatAreaM2(src.AreaMm2.Value) : null,
                AreaSort = src.AreaMm2,
                Due = src.ExpectedDeliveryAt.HasValue ? ClientXlsxExporter.FormatExpectedDelivery12h(src.ExpectedDeliveryAt) : null,
                DueSort = src.ExpectedDeliveryAt,
                SeenAt = src.SeenAt.HasValue ? LocalizationKeys.FormatVietnamTime(src.SeenAt) : null,
                SeenAtSort = src.SeenAt,
                Delivery = src.DeliverySummary?.AggregateState,
                DeliverySummary = src.DeliverySummary,
                DeliverySeq = src.DeliverySeq,
                Zone = IncludeZone ? src.LastNetworkZone : null,
                Received = receivedText,
                ReceivedSort = receivedIso,
                DoneAt = src.DoneAt.HasValue ? ViewModelHelpers.FormatDoneAt(src.DoneAt) : null,
                DoneAtSort = src.DoneAt,
                Dims = dims == "-" ? null : dims,
                Qty = src.Quantity,
                Finishes = src.PostProcessIds
                    .Select(id => _postProcessNames.TryGetValue(id, out string? name) && !string.IsNullOrWhiteSpace(name)
                        ? name.Trim()
                        : $"#{id}")
                    .ToList(),
                Assignee = Blank(src.AssigneeDisplayName) ?? Blank(src.AssigneeUsername),
                Ds923 = Ds923State(src, src.NasStatus),
                // Never released, so never at the workshop: for a typed path the server says probe_unavailable, but nothing was lost.
                Ds918 = src.PublishedAt is null ? "in_dropzone" : src.NasStatus.Ds918,
                Note = Blank(src.Notes),
                PerformerUsername = src.PerformerUsername,
                AssigneeUsername = src.AssigneeUsername,
            };
        }

        // Same two-decimal rounding as the WPF table and the Excel metadata total.
        public static string FormatAreaM2(long areaMm2)
            => (areaMm2 / 1_000_000m).ToString("0.00", CultureInfo.InvariantCulture);

        private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
