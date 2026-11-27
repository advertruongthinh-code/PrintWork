using System.Collections.Generic;
using System.Text.Json.Serialization;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.Services
{
    public sealed class PersistedSession
    {
        [JsonPropertyName("token")]
        public string Token { get; set; } = string.Empty;

        [JsonPropertyName("expires_at")]
        public long ExpiresAt { get; set; }

        [JsonPropertyName("server_base_url")]
        public string ServerBaseUrl { get; set; } = string.Empty;

        [JsonPropertyName("actor")]
        public ActorInfo Actor { get; set; } = new();
    }

    public sealed class CatalogCacheSnapshot
    {
        [JsonPropertyName("cached_at_ms")]
        public long CachedAtMs { get; set; }

        [JsonPropertyName("printers")]
        public List<PrinterRecord> Printers { get; set; } = new();

        [JsonPropertyName("materials")]
        public List<SimpleCatalogRecord> Materials { get; set; } = new();

        [JsonPropertyName("post_processes")]
        public List<SimpleCatalogRecord> PostProcesses { get; set; } = new();
    }

    public sealed class OrdersCacheSnapshot
    {
        [JsonPropertyName("cached_at_ms")]
        public long CachedAtMs { get; set; }

        [JsonPropertyName("items")]
        public List<OrderListItemResponse> Items { get; set; } = new();

        [JsonPropertyName("cached_order_details")]
        public Dictionary<long, OrderDetailResponse> CachedOrderDetails { get; set; } = new();
    }

    public sealed class OfflineOutboxItem
    {
        public const string SyncStatePending = "pending_sync";
        public const string SyncStateConflict = "conflict";

        [JsonPropertyName("client_op_id")]
        public string ClientOpId { get; set; } = string.Empty;

        [JsonPropertyName("username")]
        public string Username { get; set; } = string.Empty;

        [JsonPropertyName("order_id")]
        public long OrderId { get; set; }

        [JsonPropertyName("order_code")]
        public string OrderCode { get; set; } = string.Empty;

        [JsonPropertyName("expected_revision")]
        public long ExpectedRevision { get; set; }

        [JsonPropertyName("expected_file_version")]
        public int ExpectedFileVersion { get; set; }

        [JsonPropertyName("expected_file_generation")]
        public string? ExpectedFileGeneration { get; set; }

        [JsonPropertyName("client_completed_at_ms")]
        public long ClientCompletedAtMs { get; set; }

        [JsonPropertyName("queued_at_ms")]
        public long QueuedAtMs { get; set; }

        [JsonPropertyName("retry_count")]
        public int RetryCount { get; set; }

        [JsonPropertyName("sync_state")]
        public string SyncState { get; set; } = SyncStatePending;

        [JsonPropertyName("last_error")]
        public string? LastError { get; set; }
    }

    public sealed class DuplicatePendingBatch
    {
        public const string StatusPending = "pending";
        public const string StatusUncertain = "uncertain";

        [JsonPropertyName("batch_op_id")]
        public string BatchOpId { get; set; } = string.Empty;

        [JsonPropertyName("created_at_ms")]
        public long CreatedAtMs { get; set; }

        [JsonPropertyName("payload_utf8_base64")]
        public string PayloadUtf8Base64 { get; set; } = string.Empty;

        [JsonPropertyName("source_order_ids")]
        public List<long> SourceOrderIds { get; set; } = new();

        [JsonPropertyName("status")]
        public string Status { get; set; } = StatusPending;

        [JsonPropertyName("last_error")]
        public string? LastError { get; set; }

        [JsonPropertyName("retry_count")]
        public int RetryCount { get; set; }
    }
}
