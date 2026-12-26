using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace PrintWork.Core.Contracts
{
    // Row sent to the embedded Web UI: display values under the 20 column keys, plus *_sort when the sort/filter value differs.
    public sealed class WebOrderRow
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("revision")]
        public long Revision { get; set; }

        [JsonPropertyName("file_version")]
        public int FileVersion { get; set; }

        [JsonPropertyName("file_generation")]
        public string? FileGeneration { get; set; }

        [JsonPropertyName("path_source_type")]
        public string? PathSourceType { get; set; }

        [JsonPropertyName("code")]
        public string Code { get; set; } = string.Empty;

        [JsonPropertyName("version")]
        public string? Version { get; set; }

        [JsonPropertyName("version_sort")]
        public int VersionSort { get; set; }

        [JsonPropertyName("customer")]
        public string? Customer { get; set; }

        // One of draft, sync, ready, done, cancelled.
        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;

        [JsonPropertyName("printer")]
        public string? Printer { get; set; }

        [JsonPropertyName("material")]
        public string? Material { get; set; }

        [JsonPropertyName("performer")]
        public string? Performer { get; set; }

        [JsonPropertyName("area")]
        public string? Area { get; set; }

        [JsonPropertyName("area_sort")]
        public long? AreaSort { get; set; }

        [JsonPropertyName("due")]
        public string? Due { get; set; }

        [JsonPropertyName("due_sort")]
        public long? DueSort { get; set; }

        [JsonPropertyName("seenAt")]
        public string? SeenAt { get; set; }

        [JsonPropertyName("seenAt_sort")]
        public long? SeenAtSort { get; set; }

        /// <summary>State of the current delivery over all workshop PCs; null when the server has none to tell.</summary>
        [JsonPropertyName("delivery")]
        public string? Delivery { get; set; }

        [JsonPropertyName("delivery_summary")]
        public DeliverySummary? DeliverySummary { get; set; }

        /// <summary>Null from a server without delivery milestones: the page then offers no delivery column.</summary>
        [JsonPropertyName("delivery_seq")]
        public int? DeliverySeq { get; set; }

        // Manager only; never written for other roles.
        [JsonPropertyName("zone")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Zone { get; set; }

        [JsonPropertyName("received")]
        public string? Received { get; set; }

        [JsonPropertyName("received_sort")]
        public string? ReceivedSort { get; set; }

        [JsonPropertyName("doneAt")]
        public string? DoneAt { get; set; }

        [JsonPropertyName("doneAt_sort")]
        public long? DoneAtSort { get; set; }

        [JsonPropertyName("dims")]
        public string? Dims { get; set; }

        [JsonPropertyName("qty")]
        public long? Qty { get; set; }

        [JsonPropertyName("finishes")]
        public List<string> Finishes { get; set; } = new();

        [JsonPropertyName("assignee")]
        public string? Assignee { get; set; }

        [JsonPropertyName("ds923")]
        public string Ds923 { get; set; } = string.Empty;

        [JsonPropertyName("ds918")]
        public string Ds918 { get; set; } = string.Empty;

        [JsonPropertyName("note")]
        public string? Note { get; set; }

        [JsonPropertyName("performer_username")]
        public string? PerformerUsername { get; set; }

        [JsonPropertyName("assignee_username")]
        public string AssigneeUsername { get; set; } = string.Empty;
    }

    public sealed class WebOrderListResponse
    {
        // Set only for a complete, stable snapshot; required by the Excel export.
        [JsonPropertyName("load_id")]
        public string? LoadId { get; set; }

        [JsonPropertyName("generation")]
        public long Generation { get; set; }

        [JsonPropertyName("complete")]
        public bool Complete { get; set; }

        [JsonPropertyName("truncated")]
        public bool Truncated { get; set; }

        [JsonPropertyName("unsynced")]
        public bool Unsynced { get; set; }

        // Sent only when true: catalog names in the rows may be old or missing ("#7"), GET catalogs tries again.
        [JsonPropertyName("catalogs_unavailable")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool CatalogsUnavailable { get; set; }

        [JsonPropertyName("rows")]
        public List<WebOrderRow> Rows { get; set; } = new();
    }
}
