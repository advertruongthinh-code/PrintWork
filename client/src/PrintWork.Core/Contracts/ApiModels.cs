using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PrintWork.Core.Contracts
{
    public static class ServerCodes
    {
        public static readonly IReadOnlyList<string> ErrorCodes = new[]
        {
            "validation_failed",
            "file_too_long_or_invalid",
            "device_key_required",
            "device_key_invalid",
            "ad_invalid_credentials",
            "session_expired",
            "session_revoked",
            "ad_role_unmapped",
            "ad_role_conflict",
            "forbidden_role",
            "network_zone_forbidden",
            "delivery_device_mismatch",
            "order_not_found",
            "catalog_item_not_found",
            "delivery_not_found",
            "revision_conflict",
            "role_mapping_drift",
            "file_version_conflict",
            "offline_complete_conflict",
            "batch_payload_mismatch",
            "deployment_mismatch",
            "roll_width_exceeded",
            "material_incompatible",
            "printer_change_forbidden_after_publish",
            "order_immutable_in_status",
            "file_writing_in_progress",
            "file_already_attached",
            "file_missing_for_operation",
            "ad_account_locked",
            "client_upgrade_required",
            "auth_rate_limited",
            "internal_error",
            "ad_unavailable",
            "manifest_unavailable",
            "thumbnail_key_changed",
            "thumbnail_unsupported_format",
            "thumbnail_decode_failed",
            "thumbnail_queue_full",
            "thumbnail_unavailable",
        };

        public static readonly IReadOnlyList<string> RoleCodes = new[]
        {
            "manager",
            "coordinator",
            "operator",
        };

        public static readonly IReadOnlyList<string> NasStates = new[]
        {
            "in_dropzone",
            "syncing",
            "ready",
            "cleaned_or_missing",
            "probe_unavailable",
        };

        public static readonly IReadOnlyList<string> ReasonCodes = new[]
        {
            "manager_override",
            "customer_file_updated",
            "print_defect_reprint",
            "printer_maintenance_switch",
            "printer_load_balance",
            "customer_cancelled",
            "duplicate_order",
            "data_entry_correction",
            "late_completion_cover",
            "custom",
        };

        public static readonly IReadOnlyList<string> SelectableReasonCodes = new[]
        {
            "customer_file_updated",
            "print_defect_reprint",
            "printer_maintenance_switch",
            "printer_load_balance",
            "customer_cancelled",
            "duplicate_order",
            "data_entry_correction",
            "late_completion_cover",
            "custom",
        };

        public static readonly IReadOnlyList<string> OrderStatuses = new[]
        {
            "pending",
            "done",
            "cancelled",
        };

        public static readonly IReadOnlyList<string> EventTypes = new[]
        {
            "draft_created",
            "draft_duplicated",
            "published",
            "file_replaced",
            "printer_changed",
            "edited",
            "completed",
            "offline_complete_conflict",
            "reopened",
            "cancelled",
            "soft_deleted",
        };

        public static readonly IReadOnlyList<string> DropzoneFileStates = new[]
        {
            "ready",
            "writing",
            "attached",
            "stale_gt_7d",
            "missing",
        };

        public static readonly IReadOnlyList<string> AlertKinds = new[]
        {
            "file_replaced",
            "printer_changed",
            "order_cancelled",
            "order_reopened",
            "offline_conflict",
        };

        public static readonly IReadOnlyList<string> DimUnits = new[] { "mm", "cm", "m" };
        public static readonly IReadOnlyList<string> AreaUnits = new[] { "mm2", "cm2", "m2" };
        public static readonly IReadOnlyList<string> NetworkZones = new[]
        {
            "office_lan",
            "workshop_lan",
            "external_internet",
        };
    }

    public sealed class PrintWorkSemVer : IComparable<PrintWorkSemVer>, IEquatable<PrintWorkSemVer>
    {
        private static readonly Regex SemVerRegex = new(
            @"^(\d+)\.(\d+)\.(\d+)(?:-rc\.(\d+))?$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private PrintWorkSemVer(int major, int minor, int patch, int? rcNum, string raw)
        {
            Major = major;
            Minor = minor;
            Patch = patch;
            RcNum = rcNum;
            Raw = raw;
        }

        public int Major { get; }
        public int Minor { get; }
        public int Patch { get; }
        public int? RcNum { get; }
        public string Raw { get; }

        public static bool TryParse(string? input, out PrintWorkSemVer? version)
        {
            version = null;
            if (string.IsNullOrWhiteSpace(input))
            {
                return false;
            }

            string trimmed = input!.Trim();
            Match m = SemVerRegex.Match(trimmed);
            if (!m.Success)
            {
                return false;
            }

            if (!int.TryParse(m.Groups[1].Value, out int major) ||
                !int.TryParse(m.Groups[2].Value, out int minor) ||
                !int.TryParse(m.Groups[3].Value, out int patch))
            {
                return false;
            }

            int? rc = null;
            if (m.Groups[4].Success)
            {
                if (!int.TryParse(m.Groups[4].Value, out int parsedRc) || parsedRc < 0)
                {
                    return false;
                }
                rc = parsedRc;
            }

            version = new PrintWorkSemVer(major, minor, patch, rc, trimmed);
            return true;
        }

        public static PrintWorkSemVer Parse(string input)
        {
            if (!TryParse(input, out PrintWorkSemVer? version) || version is null)
            {
                throw new FormatException($"Invalid PrintWork SemVer: '{input}'");
            }
            return version;
        }

        public int CompareTo(PrintWorkSemVer? other)
        {
            if (other is null)
            {
                return 1;
            }
            int c = Major.CompareTo(other.Major);
            if (c != 0)
            {
                return c;
            }
            c = Minor.CompareTo(other.Minor);
            if (c != 0)
            {
                return c;
            }
            c = Patch.CompareTo(other.Patch);
            if (c != 0)
            {
                return c;
            }

            if (RcNum.HasValue && !other.RcNum.HasValue)
            {
                return -1;
            }
            if (!RcNum.HasValue && other.RcNum.HasValue)
            {
                return 1;
            }
            if (RcNum.HasValue && other.RcNum.HasValue)
            {
                return RcNum.Value.CompareTo(other.RcNum.Value);
            }
            return 0;
        }

        public bool Equals(PrintWorkSemVer? other)
        {
            return other is not null && CompareTo(other) == 0;
        }

        public override bool Equals(object? obj)
        {
            return obj is PrintWorkSemVer other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = Major * 397 ^ Minor;
                hash = hash * 397 ^ Patch;
                hash = hash * 397 ^ (RcNum ?? -1);
                return hash;
            }
        }

        public override string ToString() => Raw;

        public static bool operator <(PrintWorkSemVer left, PrintWorkSemVer right) => left.CompareTo(right) < 0;
        public static bool operator >(PrintWorkSemVer left, PrintWorkSemVer right) => left.CompareTo(right) > 0;
        public static bool operator <=(PrintWorkSemVer left, PrintWorkSemVer right) => left.CompareTo(right) <= 0;
        public static bool operator >=(PrintWorkSemVer left, PrintWorkSemVer right) => left.CompareTo(right) >= 0;
        public static bool operator ==(PrintWorkSemVer? left, PrintWorkSemVer? right) => Equals(left, right);
        public static bool operator !=(PrintWorkSemVer? left, PrintWorkSemVer? right) => !Equals(left, right);
    }

    public static class AppVersionInfo
    {
        public static string GetCurrentVersion()
        {
            Assembly asm = typeof(AppVersionInfo).Assembly;
            var attr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            if (attr is not null && !string.IsNullOrWhiteSpace(attr.InformationalVersion))
            {
                int plusIdx = attr.InformationalVersion.IndexOf('+');
                string raw = plusIdx >= 0
                    ? attr.InformationalVersion.Substring(0, plusIdx)
                    : attr.InformationalVersion;
                if (PrintWorkSemVer.TryParse(raw, out PrintWorkSemVer? parsed) && parsed is not null)
                {
                    return parsed.Raw;
                }
            }
            return "0.8.0";
        }
    }

    public sealed class ApiErrorResponse
    {
        [JsonPropertyName("error_code")]
        public string ErrorCode { get; set; } = string.Empty;

        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;
    }

    public sealed class HealthResponse
    {
        [JsonPropertyName("deployment_id")]
        public Guid? DeploymentId { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;

        [JsonPropertyName("db_ok")]
        public bool DbOk { get; set; }

        [JsonPropertyName("manifest_ok")]
        public bool ManifestOk { get; set; }

        [JsonPropertyName("manifest_error")]
        public string? ManifestError { get; set; }

        [JsonPropertyName("nas_probe_last_run_at")]
        public long? NasProbeLastRunAt { get; set; }

        [JsonPropertyName("server_version")]
        public string ServerVersion { get; set; } = string.Empty;
    }

    public sealed class ReleaseManifestResponse
    {
        [JsonPropertyName("latest_version")]
        public string LatestVersion { get; set; } = string.Empty;

        [JsonPropertyName("min_supported_version")]
        public string MinSupportedVersion { get; set; } = string.Empty;

        [JsonPropertyName("filename")]
        public string Filename { get; set; } = string.Empty;

        [JsonPropertyName("download_url")]
        public string DownloadUrl { get; set; } = string.Empty;

        [JsonPropertyName("sha256")]
        public string Sha256 { get; set; } = string.Empty;

        [JsonPropertyName("signature")]
        public string Signature { get; set; } = string.Empty;

        [JsonPropertyName("release_notes")]
        public string ReleaseNotes { get; set; } = string.Empty;

        /// <summary>The route that answered; the package comes from it and no other. Not part of the JSON.</summary>
        internal Services.TrustedEndpoint? Endpoint { get; set; }
    }

    public sealed class LoginRequest
    {
        [JsonPropertyName("username")]
        public string Username { get; set; } = string.Empty;

        [JsonPropertyName("password")]
        public string Password { get; set; } = string.Empty;
    }

    public sealed class ActorInfo
    {
        [JsonPropertyName("username")]
        public string Username { get; set; } = string.Empty;

        [JsonPropertyName("display_name")]
        public string DisplayName { get; set; } = string.Empty;

        [JsonPropertyName("role_code")]
        public string RoleCode { get; set; } = string.Empty;
    }

    public sealed class LoginResponse
    {
        [JsonPropertyName("deployment_id")]
        public Guid DeploymentId { get; set; }

        [JsonPropertyName("session_id")]
        public long SessionId { get; set; }

        [JsonPropertyName("token")]
        public string Token { get; set; } = string.Empty;

        [JsonPropertyName("expires_at")]
        public long ExpiresAt { get; set; }

        [JsonPropertyName("actor")]
        public ActorInfo Actor { get; set; } = new();
    }

    public sealed class MeResponse
    {
        [JsonPropertyName("session_id")]
        public long SessionId { get; set; }

        [JsonPropertyName("username")]
        public string Username { get; set; } = string.Empty;

        [JsonPropertyName("display_name")]
        public string DisplayName { get; set; } = string.Empty;

        [JsonPropertyName("role_code")]
        public string RoleCode { get; set; } = string.Empty;

        [JsonPropertyName("device_id")]
        public string DeviceId { get; set; } = string.Empty;

        [JsonPropertyName("expires_at")]
        public long ExpiresAt { get; set; }
    }

    public sealed class DropzoneFileItem
    {
        [JsonPropertyName("rel_path")]
        public string RelPath { get; set; } = string.Empty;

        [JsonPropertyName("size_bytes")]
        public ulong SizeBytes { get; set; }

        [JsonPropertyName("modified_at")]
        public long ModifiedAt { get; set; }

        [JsonPropertyName("state")]
        public string State { get; set; } = string.Empty;

        [JsonPropertyName("attached_order_code")]
        public string? AttachedOrderCode { get; set; }

        [JsonPropertyName("added_at")]
        public long AddedAt { get; set; }

        [JsonPropertyName("added_by_display_name")]
        public string AddedByDisplayName { get; set; } = string.Empty;

        [JsonPropertyName("thumb_key")]
        public string? ThumbKey { get; set; }
    }

    public sealed class DropzoneFilesResponse
    {
        [JsonPropertyName("items")]
        public List<DropzoneFileItem> Items { get; set; } = new();
    }

    public sealed class StageDropzoneFilesRequest
    {
        [JsonPropertyName("rel_paths")]
        public List<string> RelPaths { get; set; } = new();
    }

    public sealed class DropzoneRejectedItem
    {
        [JsonPropertyName("rel_path")]
        public string RelPath { get; set; } = string.Empty;

        [JsonPropertyName("reason")]
        public string Reason { get; set; } = string.Empty;
    }

    public sealed class StageDropzoneFilesResponse
    {
        [JsonPropertyName("added")]
        public List<string> Added { get; set; } = new();

        [JsonPropertyName("already_present")]
        public List<string> AlreadyPresent { get; set; } = new();

        [JsonPropertyName("rejected")]
        public List<DropzoneRejectedItem> Rejected { get; set; } = new();

        [JsonPropertyName("items")]
        public List<DropzoneFileItem> Items { get; set; } = new();
    }

    public sealed class RemoveDropzoneFilesRequest
    {
        [JsonPropertyName("rel_paths")]
        public List<string> RelPaths { get; set; } = new();
    }

    public sealed class RemoveDropzoneFilesResponse
    {
        [JsonPropertyName("removed")]
        public List<string> Removed { get; set; } = new();

        [JsonPropertyName("skipped_attached")]
        public List<string> SkippedAttached { get; set; } = new();

        [JsonPropertyName("items")]
        public List<DropzoneFileItem> Items { get; set; } = new();
    }

    public sealed class DualNasStatus
    {
        [JsonPropertyName("ds923")]
        public string Ds923 { get; set; } = "probe_unavailable";

        [JsonPropertyName("ds918")]
        public string Ds918 { get; set; } = "probe_unavailable";

        [JsonPropertyName("ds918_checked_at")]
        public long? Ds918CheckedAt { get; set; }
    }

    public class OrderRecord
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("code")]
        public string Code { get; set; } = string.Empty;

        [JsonPropertyName("customer_name")]
        public string? CustomerName { get; set; }

        [JsonPropertyName("assignee_username")]
        public string AssigneeUsername { get; set; } = string.Empty;

        [JsonPropertyName("assignee_display_name")]
        public string AssigneeDisplayName { get; set; } = string.Empty;

        [JsonPropertyName("performer_username")]
        public string? PerformerUsername { get; set; }

        [JsonPropertyName("performer_display_name")]
        public string? PerformerDisplayName { get; set; }

        [JsonPropertyName("received_date")]
        public string? ReceivedDate { get; set; }

        [JsonPropertyName("expected_delivery_at")]
        public long? ExpectedDeliveryAt { get; set; }

        [JsonPropertyName("printer_id")]
        public long? PrinterId { get; set; }

        [JsonPropertyName("printer_code")]
        public string? PrinterCode { get; set; }

        [JsonPropertyName("printer_name")]
        public string? PrinterName { get; set; }

        [JsonPropertyName("material_id")]
        public long? MaterialId { get; set; }

        [JsonPropertyName("material_name")]
        public string? MaterialName { get; set; }

        [JsonPropertyName("width_mm")]
        public long? WidthMm { get; set; }

        [JsonPropertyName("height_mm")]
        public long? HeightMm { get; set; }

        [JsonPropertyName("quantity")]
        public long? Quantity { get; set; }

        [JsonPropertyName("area_mm2")]
        public long? AreaMm2 { get; set; }

        [JsonPropertyName("dim_unit")]
        public string DimUnit { get; set; } = "mm";

        [JsonPropertyName("area_unit")]
        public string AreaUnit { get; set; } = "m2";

        [JsonPropertyName("path_source_type")]
        public string? PathSourceType { get; set; }

        [JsonPropertyName("dropzone_rel_path")]
        public string? DropzoneRelPath { get; set; }

        [JsonPropertyName("pending_dropzone_cleanup_path")]
        public string? PendingDropzoneCleanupPath { get; set; }

        [JsonPropertyName("file_rel_path")]
        public string? FileRelPath { get; set; }

        [JsonPropertyName("file_version")]
        public int FileVersion { get; set; }

        [JsonPropertyName("published_at")]
        public long? PublishedAt { get; set; }

        [JsonPropertyName("file_published_at")]
        public long? FilePublishedAt { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = "pending";

        [JsonPropertyName("seen_at")]
        public long? SeenAt { get; set; }

        [JsonPropertyName("done_at")]
        public long? DoneAt { get; set; }

        [JsonPropertyName("deleted_at")]
        public long? DeletedAt { get; set; }

        [JsonPropertyName("notes")]
        public string? Notes { get; set; }

        [JsonPropertyName("post_process_ids")]
        public List<long> PostProcessIds { get; set; } = new();

        [JsonPropertyName("revision")]
        public long Revision { get; set; }

        [JsonPropertyName("created_at")]
        public long CreatedAt { get; set; }

        [JsonPropertyName("updated_at")]
        public long UpdatedAt { get; set; }

        [JsonPropertyName("thumb_key")]
        public string? ThumbKey { get; set; }

        [JsonPropertyName("last_network_zone")]
        public string? LastNetworkZone { get; set; }

        /// <summary>Delivery wave, 0 for a draft; null from a server without delivery milestones (ADR #211).</summary>
        [JsonPropertyName("delivery_seq")]
        public int? DeliverySeq { get; set; }

        [JsonPropertyName("last_dispatched_at")]
        public long? LastDispatchedAt { get; set; }
    }

    public sealed class OrderListItemResponse : OrderRecord
    {
        [JsonPropertyName("file_generation")]
        public string? FileGeneration { get; set; }

        [JsonPropertyName("nas_status")]
        public DualNasStatus NasStatus { get; set; } = new();

        [JsonPropertyName("delivery_summary")]
        public DeliverySummary? DeliverySummary { get; set; }

        [JsonPropertyName("my_delivery")]
        public MyDelivery? MyDelivery { get; set; }
    }

    /// <summary>Office view of the current delivery wave over all workshop PCs.</summary>
    public sealed class DeliverySummary
    {
        [JsonPropertyName("delivery_seq")]
        public int DeliverySeq { get; set; }

        [JsonPropertyName("sent_at")]
        public long? SentAt { get; set; }

        [JsonPropertyName("target_device_count")]
        public int TargetDeviceCount { get; set; }

        [JsonPropertyName("received_device_count")]
        public int ReceivedDeviceCount { get; set; }

        [JsonPropertyName("seen_device_count")]
        public int SeenDeviceCount { get; set; }

        [JsonPropertyName("first_received_at")]
        public long? FirstReceivedAt { get; set; }

        [JsonPropertyName("first_seen_at")]
        public long? FirstSeenAt { get; set; }

        [JsonPropertyName("seen_queued_offline")]
        public bool SeenQueuedOffline { get; set; }

        /// <summary>One of waiting_device, sent, received, seen.</summary>
        [JsonPropertyName("aggregate_state")]
        public string AggregateState { get; set; } = string.Empty;

        [JsonPropertyName("wave_reason")]
        public string? WaveReason { get; set; }
    }

    /// <summary>Workshop view: the delivery to the PC that asks.</summary>
    public sealed class MyDelivery
    {
        [JsonPropertyName("delivery_id")]
        public string DeliveryId { get; set; } = string.Empty;

        [JsonPropertyName("delivery_seq")]
        public int DeliverySeq { get; set; }

        [JsonPropertyName("file_version")]
        public int FileVersion { get; set; }

        /// <summary>One of sent, received, seen, superseded.</summary>
        [JsonPropertyName("state")]
        public string State { get; set; } = string.Empty;

        [JsonPropertyName("sent_at")]
        public long SentAt { get; set; }

        [JsonPropertyName("received_at")]
        public long? ReceivedAt { get; set; }

        [JsonPropertyName("seen_at")]
        public long? SeenAt { get; set; }

        [JsonPropertyName("seen_queued_offline")]
        public bool SeenQueuedOffline { get; set; }
    }

    /// <summary>Office view of one PC in the current wave.</summary>
    public sealed class DeviceDelivery
    {
        [JsonPropertyName("device_id")]
        public string DeviceId { get; set; } = string.Empty;

        [JsonPropertyName("state")]
        public string State { get; set; } = string.Empty;

        [JsonPropertyName("sent_at")]
        public long SentAt { get; set; }

        [JsonPropertyName("received_at")]
        public long? ReceivedAt { get; set; }

        [JsonPropertyName("seen_at")]
        public long? SeenAt { get; set; }

        [JsonPropertyName("seen_queued_offline")]
        public bool SeenQueuedOffline { get; set; }

        [JsonPropertyName("performer_username")]
        public string PerformerUsername { get; set; } = string.Empty;
    }

    public sealed class DeliveryAckItem
    {
        public const string Received = "received";
        public const string Seen = "seen";

        [JsonPropertyName("delivery_id")]
        public string DeliveryId { get; set; } = string.Empty;

        [JsonPropertyName("order_id")]
        public long OrderId { get; set; }

        [JsonPropertyName("delivery_seq")]
        public int DeliverySeq { get; set; }

        [JsonPropertyName("file_version")]
        public int FileVersion { get; set; }

        [JsonPropertyName("milestone")]
        public string Milestone { get; set; } = string.Empty;

        [JsonPropertyName("queued_offline")]
        public bool QueuedOffline { get; set; }
    }

    public sealed class DeliveryAckRequest
    {
        [JsonPropertyName("items")]
        public IReadOnlyList<DeliveryAckItem> Items { get; set; } = new List<DeliveryAckItem>();
    }

    public sealed class DeliveryAckResponse
    {
        [JsonPropertyName("results")]
        public List<DeliveryAckResult> Results { get; set; } = new();
    }

    public sealed class DeliveryAckResult
    {
        [JsonPropertyName("delivery_id")]
        public string DeliveryId { get; set; } = string.Empty;

        [JsonPropertyName("milestone")]
        public string Milestone { get; set; } = string.Empty;

        /// <summary>One of applied, already_applied, ignored_stale, rejected.</summary>
        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;

        [JsonPropertyName("ignored_stale")]
        public bool IgnoredStale { get; set; }

        [JsonPropertyName("revision")]
        public long? Revision { get; set; }

        [JsonPropertyName("current_file_version")]
        public int? CurrentFileVersion { get; set; }

        [JsonPropertyName("current_delivery_seq")]
        public int? CurrentDeliverySeq { get; set; }

        [JsonPropertyName("status_code")]
        public int? StatusCode { get; set; }

        [JsonPropertyName("error_code")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }
    }

    public sealed class OrderListResponse
    {
        [JsonPropertyName("items")]
        public List<OrderListItemResponse> Items { get; set; } = new();

        [JsonPropertyName("next_cursor")]
        public string? NextCursor { get; set; }

        [JsonPropertyName("alert_events")]
        public List<OrderAlertEventRecord>? AlertEvents { get; set; }

        [JsonPropertyName("alert_cursor")]
        public long? AlertCursor { get; set; }

        [JsonPropertyName("alert_has_more")]
        public bool? AlertHasMore { get; set; }
    }

    public sealed class OrderAlertEventRecord
    {
        [JsonPropertyName("event_id")]
        public long EventId { get; set; }

        [JsonPropertyName("order_id")]
        public long OrderId { get; set; }

        [JsonPropertyName("alert_kind")]
        public string AlertKind { get; set; } = string.Empty;

        [JsonPropertyName("file_version")]
        public int? FileVersion { get; set; }

        [JsonPropertyName("network_zone")]
        public string? NetworkZone { get; set; }
    }

    public sealed class OrderFileVersionRecord
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("order_id")]
        public long OrderId { get; set; }

        [JsonPropertyName("version_no")]
        public int VersionNo { get; set; }

        [JsonPropertyName("path_source_type")]
        public string PathSourceType { get; set; } = string.Empty;

        [JsonPropertyName("file_name")]
        public string FileName { get; set; } = string.Empty;

        [JsonPropertyName("file_rel_path")]
        public string FileRelPath { get; set; } = string.Empty;

        [JsonPropertyName("published_at")]
        public long PublishedAt { get; set; }

        [JsonPropertyName("published_by_display_name")]
        public string PublishedByDisplayName { get; set; } = string.Empty;

        [JsonPropertyName("thumb_key")]
        public string? ThumbKey { get; set; }

        [JsonPropertyName("last_network_zone")]
        public string? LastNetworkZone { get; set; }
    }

    public sealed class OrderEventRecord
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("order_id")]
        public long OrderId { get; set; }

        [JsonPropertyName("event_type")]
        public string EventType { get; set; } = string.Empty;

        [JsonPropertyName("actor_username")]
        public string ActorUsername { get; set; } = string.Empty;

        [JsonPropertyName("actor_display_name")]
        public string ActorDisplayName { get; set; } = string.Empty;

        [JsonPropertyName("reason_code")]
        public string? ReasonCode { get; set; }

        [JsonPropertyName("reason_text")]
        public string? ReasonText { get; set; }

        [JsonPropertyName("before_json")]
        public string? BeforeJson { get; set; }

        [JsonPropertyName("after_json")]
        public string? AfterJson { get; set; }

        [JsonPropertyName("created_at")]
        public long CreatedAt { get; set; }

        [JsonPropertyName("network_zone")]
        public string? NetworkZone { get; set; }
    }

    public sealed class OrderDetailResponse
    {
        [JsonPropertyName("file_generation")]
        public string? FileGeneration { get; set; }

        [JsonPropertyName("order")]
        public OrderRecord Order { get; set; } = new();

        [JsonPropertyName("post_process_ids")]
        public List<long> PostProcessIds { get; set; } = new();

        [JsonPropertyName("file_versions")]
        public List<OrderFileVersionRecord> FileVersions { get; set; } = new();

        [JsonPropertyName("events")]
        public List<OrderEventRecord> Events { get; set; } = new();

        [JsonPropertyName("nas_status")]
        public DualNasStatus NasStatus { get; set; } = new();

        [JsonPropertyName("delivery_summary")]
        public DeliverySummary? DeliverySummary { get; set; }

        [JsonPropertyName("my_delivery")]
        public MyDelivery? MyDelivery { get; set; }

        [JsonPropertyName("deliveries")]
        public List<DeviceDelivery> Deliveries { get; set; } = new();
    }

    public class DraftInput
    {
        [JsonPropertyName("customer_name")]
        public string? CustomerName { get; set; }

        [JsonPropertyName("performer_username")]
        public string? PerformerUsername { get; set; }

        [JsonPropertyName("performer_display_name")]
        public string? PerformerDisplayName { get; set; }

        [JsonPropertyName("received_date")]
        public string? ReceivedDate { get; set; }

        [JsonPropertyName("expected_delivery_at")]
        public long? ExpectedDeliveryAt { get; set; }

        [JsonPropertyName("printer_id")]
        public long? PrinterId { get; set; }

        [JsonPropertyName("material_id")]
        public long? MaterialId { get; set; }

        [JsonPropertyName("width_mm")]
        public long? WidthMm { get; set; }

        [JsonPropertyName("height_mm")]
        public long? HeightMm { get; set; }

        [JsonPropertyName("quantity")]
        public long? Quantity { get; set; }

        [JsonPropertyName("dim_unit")]
        public string? DimUnit { get; set; }

        [JsonPropertyName("area_unit")]
        public string? AreaUnit { get; set; }

        [JsonPropertyName("notes")]
        public string? Notes { get; set; }

        [JsonPropertyName("post_process_ids")]
        public List<long>? PostProcessIds { get; set; }
    }

    public sealed class BatchDraftRequest
    {
        [JsonPropertyName("dropzone_rel_paths")]
        public List<string> DropzoneRelPaths { get; set; } = new();

        [JsonPropertyName("common")]
        public DraftInput Common { get; set; } = new();
    }

    public sealed class BatchDraftResponse
    {
        [JsonPropertyName("items")]
        public List<OrderDetailResponse> Items { get; set; } = new();
    }

    public sealed class CreateManualOrderRequest : DraftInput
    {
        [JsonPropertyName("file_rel_path")]
        public string? FileRelPath { get; set; }
    }

    public abstract class ExpectedDeliveryPatchRequest
    {
        [JsonIgnore]
        public long? ExpectedDeliveryAt
        {
            get => ExpectedDeliveryChange.ValueKind == JsonValueKind.Number ? ExpectedDeliveryChange.GetInt64() : (long?)null;
            set => ExpectedDeliveryChange = value.HasValue ? JsonSerializer.SerializeToElement(value.Value) : default;
        }

        [JsonIgnore]
        public bool ClearExpectedDeliveryAt
        {
            get => ExpectedDeliveryChange.ValueKind == JsonValueKind.Null;
            set
            {
                if (value)
                {
                    ExpectedDeliveryChange = JsonSerializer.SerializeToElement<long?>(null);
                }
                else if (ClearExpectedDeliveryAt)
                {
                    ExpectedDeliveryChange = default;
                }
            }
        }

        // Undefined is omitted. JSON null explicitly clears the saved delivery date.
        [JsonPropertyName("expected_delivery_at")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public JsonElement ExpectedDeliveryChange { get; set; }
    }

    public sealed class OrderPatchRequest : ExpectedDeliveryPatchRequest
    {
        [JsonPropertyName("expected_revision")]
        public long ExpectedRevision { get; set; }

        [JsonIgnore]
        public long? MaterialId
        {
            get => MaterialChange.ValueKind == JsonValueKind.Number ? MaterialChange.GetInt64() : (long?)null;
            set => MaterialChange = value.HasValue ? JsonSerializer.SerializeToElement(value.Value) : default;
        }

        // Undefined is omitted: the server keeps the material. JSON null empties it on a draft; only the web form sends that.
        [JsonPropertyName("material_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public JsonElement MaterialChange
        {
            get => _materialChange;
            set => _materialChange = value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ||
                (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _))
                ? value
                : throw new JsonException("material_id must be an integer or null.");
        }

        private JsonElement _materialChange;

        [JsonPropertyName("customer_name")]
        public string? CustomerName { get; set; }

        [JsonPropertyName("performer_username")]
        public string? PerformerUsername { get; set; }

        [JsonPropertyName("performer_display_name")]
        public string? PerformerDisplayName { get; set; }

        [JsonPropertyName("received_date")]
        public string? ReceivedDate { get; set; }

        [JsonPropertyName("printer_id")]
        public long? PrinterId { get; set; }

        [JsonPropertyName("width_mm")]
        public long? WidthMm { get; set; }

        [JsonPropertyName("height_mm")]
        public long? HeightMm { get; set; }

        [JsonPropertyName("quantity")]
        public long? Quantity { get; set; }

        [JsonPropertyName("dim_unit")]
        public string? DimUnit { get; set; }

        [JsonPropertyName("area_unit")]
        public string? AreaUnit { get; set; }

        [JsonPropertyName("manual_file_rel_path")]
        public string? ManualFileRelPath { get; set; }

        [JsonPropertyName("notes")]
        public string? Notes { get; set; }

        [JsonPropertyName("post_process_ids")]
        public List<long>? PostProcessIds { get; set; }

        [JsonPropertyName("reason_code")]
        public string? ReasonCode { get; set; }

        [JsonPropertyName("reason_text")]
        public string? ReasonText { get; set; }
    }

    public sealed class PublishRequest
    {
        [JsonPropertyName("expected_revision")]
        public long ExpectedRevision { get; set; }
    }

    public sealed class ReplaceFileRequest
    {
        [JsonPropertyName("expected_revision")]
        public long ExpectedRevision { get; set; }

        [JsonPropertyName("dropzone_rel_path")]
        public string DropzoneRelPath { get; set; } = string.Empty;

        [JsonPropertyName("reason_code")]
        public string? ReasonCode { get; set; }

        [JsonPropertyName("reason_text")]
        public string? ReasonText { get; set; }
    }

    public sealed class ChangePrinterRequest
    {
        [JsonPropertyName("expected_revision")]
        public long ExpectedRevision { get; set; }

        [JsonPropertyName("printer_id")]
        public long PrinterId { get; set; }

        /// <summary>Saved with the printer, so only the new pair is checked. Null keeps the material.</summary>
        [JsonPropertyName("material_id")]
        public long? MaterialId { get; set; }

        [JsonPropertyName("reason_code")]
        public string? ReasonCode { get; set; }

        [JsonPropertyName("reason_text")]
        public string? ReasonText { get; set; }
    }

    public sealed class SeenRequest
    {
        [JsonPropertyName("expected_file_version")]
        public int ExpectedFileVersion { get; set; }
    }

    public sealed class SeenResult
    {
        [JsonPropertyName("order_id")]
        public long OrderId { get; set; }

        [JsonPropertyName("file_version")]
        public int FileVersion { get; set; }

        [JsonPropertyName("seen_at")]
        public long? SeenAt { get; set; }

        [JsonPropertyName("revision")]
        public long Revision { get; set; }

        [JsonPropertyName("ignored_stale")]
        public bool IgnoredStale { get; set; }
    }

    public sealed class RevisionReasonRequest
    {
        [JsonPropertyName("expected_revision")]
        public long ExpectedRevision { get; set; }

        [JsonPropertyName("reason_code")]
        public string? ReasonCode { get; set; }

        [JsonPropertyName("reason_text")]
        public string? ReasonText { get; set; }

        [JsonPropertyName("client_op_id")]
        public string? ClientOpId { get; set; }

        [JsonPropertyName("expected_file_version")]
        public int? ExpectedFileVersion { get; set; }

        [JsonPropertyName("client_completed_at_ms")]
        public long? ClientCompletedAtMs { get; set; }

        /// <summary>Soft delete only: also takes a published order that is not cancelled and cancels it first. Unset is not sent, and the server then deletes cancelled orders only.</summary>
        [JsonPropertyName("cancel_first")]
        public bool? CancelFirst { get; set; }
    }

    public sealed class OrderListQuery
    {
        [JsonPropertyName("limit")]
        public long? Limit { get; set; }

        [JsonPropertyName("cursor")]
        public string? Cursor { get; set; }

        [JsonPropertyName("scope")]
        public string? Scope { get; set; }

        [JsonPropertyName("month")]
        public string? Month { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("printer_id")]
        public long? PrinterId { get; set; }

        [JsonPropertyName("assignee")]
        public string? Assignee { get; set; }

        [JsonPropertyName("performer")]
        public string? Performer { get; set; }

        [JsonPropertyName("q")]
        public string? Q { get; set; }

        [JsonPropertyName("alert_after_event_id")]
        public long? AlertAfterEventId { get; set; }

        [JsonPropertyName("alert_through_event_id")]
        public long? AlertThroughEventId { get; set; }
    }

    public sealed class BatchRevisionItem
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("expected_revision")]
        public long ExpectedRevision { get; set; }
    }

    public sealed class BatchCompleteItem
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("expected_revision")]
        public long ExpectedRevision { get; set; }

        [JsonPropertyName("expected_file_version")]
        public int? ExpectedFileVersion { get; set; }

        [JsonPropertyName("expected_file_generation")]
        public string? ExpectedFileGeneration { get; set; }

        [JsonPropertyName("client_op_id")]
        public string? ClientOpId { get; set; }

        [JsonPropertyName("client_completed_at_ms")]
        public long? ClientCompletedAtMs { get; set; }
    }

    public sealed class BatchDuplicateItem
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("expected_revision")]
        public long ExpectedRevision { get; set; }

        [JsonPropertyName("client_op_id")]
        public string ClientOpId { get; set; } = string.Empty;
    }

    public sealed class BatchRevisionItemsRequest
    {
        [JsonPropertyName("items")]
        public List<BatchRevisionItem> Items { get; set; } = new();

        [JsonPropertyName("reason_code")]
        public string? ReasonCode { get; set; }

        [JsonPropertyName("reason_text")]
        public string? ReasonText { get; set; }

        /// <summary>Soft delete only, see <see cref="RevisionReasonRequest.CancelFirst"/>.</summary>
        [JsonPropertyName("cancel_first")]
        public bool? CancelFirst { get; set; }
    }

    public sealed class BatchCompleteItemsRequest
    {
        [JsonPropertyName("items")]
        public List<BatchCompleteItem> Items { get; set; } = new();

        [JsonPropertyName("reason_code")]
        public string? ReasonCode { get; set; }

        [JsonPropertyName("reason_text")]
        public string? ReasonText { get; set; }
    }

    public sealed class BatchDuplicateItemsRequest
    {
        [JsonPropertyName("batch_op_id")]
        public string BatchOpId { get; set; } = string.Empty;

        [JsonPropertyName("received_date")]
        public string? ReceivedDate { get; set; }

        [JsonPropertyName("items")]
        public List<BatchDuplicateItem> Items { get; set; } = new();
    }

    public sealed class BatchChangePrinterRequest
    {
        [JsonPropertyName("printer_id")]
        public long PrinterId { get; set; }

        [JsonPropertyName("items")]
        public List<BatchRevisionItem> Items { get; set; } = new();

        [JsonPropertyName("reason_code")]
        public string? ReasonCode { get; set; }

        [JsonPropertyName("reason_text")]
        public string? ReasonText { get; set; }
    }

    public sealed class BatchPatchFieldsRequest : ExpectedDeliveryPatchRequest
    {
        [JsonPropertyName("items")]
        public List<BatchRevisionItem> Items { get; set; } = new();

        [JsonPropertyName("draft_only")]
        public bool DraftOnly { get; set; }

        [JsonPropertyName("customer_name")]
        public string? CustomerName { get; set; }

        [JsonPropertyName("performer_username")]
        public string? PerformerUsername { get; set; }

        [JsonPropertyName("performer_display_name")]
        public string? PerformerDisplayName { get; set; }

        [JsonPropertyName("received_date")]
        public string? ReceivedDate { get; set; }

        [JsonPropertyName("printer_id")]
        public long? PrinterId { get; set; }

        [JsonPropertyName("material_id")]
        public long? MaterialId { get; set; }

        [JsonPropertyName("post_process_ids")]
        public List<long>? PostProcessIds { get; set; }

        [JsonPropertyName("post_process_mode")]
        public string? PostProcessMode { get; set; }

        [JsonPropertyName("notes")]
        public string? Notes { get; set; }

        [JsonPropertyName("notes_mode")]
        public string? NotesMode { get; set; }

        [JsonPropertyName("reason_code")]
        public string? ReasonCode { get; set; }

        [JsonPropertyName("reason_text")]
        public string? ReasonText { get; set; }
    }

    public sealed class BatchConflictInfo
    {
        [JsonPropertyName("current_revision")]
        public long? CurrentRevision { get; set; }

        [JsonPropertyName("current_file_version")]
        public int? CurrentFileVersion { get; set; }

        [JsonPropertyName("current_status")]
        public string? CurrentStatus { get; set; }
    }

    public sealed class BatchOrderSucceeded
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("code")]
        public string Code { get; set; } = string.Empty;

        [JsonPropertyName("revision")]
        public long Revision { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty;

        [JsonPropertyName("file_version")]
        public int FileVersion { get; set; }

        [JsonPropertyName("source_id")]
        public long? SourceId { get; set; }

        [JsonPropertyName("client_op_id")]
        public string? ClientOpId { get; set; }

        [JsonPropertyName("last_network_zone")]
        public string? LastNetworkZone { get; set; }
    }

    public sealed class BatchOrderFailed
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("code")]
        public string? Code { get; set; }

        [JsonPropertyName("status_code")]
        public int StatusCode { get; set; }

        [JsonPropertyName("error_code")]
        public string ErrorCode { get; set; } = string.Empty;

        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("client_op_id")]
        public string? ClientOpId { get; set; }

        [JsonPropertyName("conflict")]
        public BatchConflictInfo? Conflict { get; set; }
    }

    public sealed class BatchOrderResponse
    {
        [JsonPropertyName("succeeded")]
        public List<BatchOrderSucceeded> Succeeded { get; set; } = new();

        [JsonPropertyName("failed")]
        public List<BatchOrderFailed> Failed { get; set; } = new();

        [JsonPropertyName("unprocessed_ids")]
        public List<long>? UnprocessedIds { get; set; }
    }

    public sealed class BatchRevokeSessionsRequest
    {
        [JsonPropertyName("session_ids")]
        public List<long> SessionIds { get; set; } = new();
    }

    public sealed class BatchRevokeSessionOutcome
    {
        [JsonPropertyName("session_id")]
        public long SessionId { get; set; }

        [JsonPropertyName("outcome")]
        public string Outcome { get; set; } = string.Empty;
    }

    public sealed class BatchRevokeSessionFailed
    {
        [JsonPropertyName("session_id")]
        public long SessionId { get; set; }

        [JsonPropertyName("status_code")]
        public int StatusCode { get; set; }
    }

    public sealed class BatchRevokeSessionsResponse
    {
        [JsonPropertyName("succeeded")]
        public List<BatchRevokeSessionOutcome> Succeeded { get; set; } = new();

        [JsonPropertyName("failed")]
        public List<BatchRevokeSessionFailed> Failed { get; set; } = new();
    }

    public sealed class MonthlyReportRecord
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("year_month")]
        public string YearMonth { get; set; } = string.Empty;

        [JsonPropertyName("revision_no")]
        public long RevisionNo { get; set; }

        [JsonPropertyName("created_by_username")]
        public string CreatedByUsername { get; set; } = string.Empty;

        [JsonPropertyName("created_by_display_name")]
        public string CreatedByDisplayName { get; set; } = string.Empty;

        [JsonPropertyName("total_orders")]
        public long TotalOrders { get; set; }

        [JsonPropertyName("total_area_mm2")]
        public long TotalAreaMm2 { get; set; }

        [JsonPropertyName("has_post_finalize_changes")]
        public bool HasPostFinalizeChanges { get; set; }

        /// <summary>"manual" or "auto"; absent from older servers.</summary>
        [JsonPropertyName("kind")]
        public string? Kind { get; set; }

        /// <summary>Absent from older servers and for versions that had changed before the server counted.</summary>
        [JsonPropertyName("changed_orders")]
        public long? ChangedOrders { get; set; }

        [JsonPropertyName("created_at")]
        public long CreatedAt { get; set; }

        [JsonPropertyName("network_zone")]
        public string? NetworkZone { get; set; }
    }

    public sealed class ReportSnapshotItem
    {
        [JsonPropertyName("order_id")]
        public long OrderId { get; set; }

        [JsonPropertyName("order_code")]
        public string OrderCode { get; set; } = string.Empty;

        [JsonPropertyName("customer_name")]
        public string CustomerName { get; set; } = string.Empty;

        [JsonPropertyName("assignee_username")]
        public string AssigneeUsername { get; set; } = string.Empty;

        [JsonPropertyName("assignee_display_name")]
        public string AssigneeDisplayName { get; set; } = string.Empty;

        [JsonPropertyName("performer_username")]
        public string PerformerUsername { get; set; } = string.Empty;

        [JsonPropertyName("performer_display_name")]
        public string PerformerDisplayName { get; set; } = string.Empty;

        [JsonPropertyName("printer_code")]
        public string PrinterCode { get; set; } = string.Empty;

        [JsonPropertyName("printer_name")]
        public string PrinterName { get; set; } = string.Empty;

        [JsonPropertyName("material_name")]
        public string MaterialName { get; set; } = string.Empty;

        [JsonPropertyName("width_mm")]
        public long WidthMm { get; set; }

        [JsonPropertyName("height_mm")]
        public long HeightMm { get; set; }

        [JsonPropertyName("quantity")]
        public long Quantity { get; set; }

        [JsonPropertyName("area_mm2")]
        public long AreaMm2 { get; set; }

        [JsonPropertyName("done_at")]
        public long DoneAt { get; set; }

        /// <summary>Live items only: closed snapshots and older servers do not send it.</summary>
        [JsonPropertyName("file_version")]
        public int? FileVersion { get; set; }

        /// <summary>Unix seconds as on orders; live items only, absent from older servers.</summary>
        [JsonPropertyName("expected_delivery_at")]
        public long? ExpectedDeliveryAt { get; set; }

        [JsonPropertyName("last_network_zone")]
        public string? LastNetworkZone { get; set; }
    }

    public sealed class MonthlyReportsView
    {
        [JsonPropertyName("year_month")]
        public string YearMonth { get; set; } = string.Empty;

        [JsonPropertyName("reports")]
        public List<MonthlyReportRecord> Reports { get; set; } = new();

        [JsonPropertyName("live_total_orders")]
        public long LiveTotalOrders { get; set; }

        [JsonPropertyName("live_total_area_mm2")]
        public long LiveTotalAreaMm2 { get; set; }

        [JsonPropertyName("live_items")]
        public List<ReportSnapshotItem> LiveItems { get; set; } = new();
    }

    public sealed class MonthlyReportDetail
    {
        [JsonPropertyName("report")]
        public MonthlyReportRecord Report { get; set; } = new();

        [JsonPropertyName("items")]
        public List<ReportSnapshotItem> Items { get; set; } = new();
    }

    public sealed class ExportLabels
    {
        [JsonPropertyName("sheet_summary")]
        public string SheetSummary { get; set; } = string.Empty;

        [JsonPropertyName("sheet_details")]
        public string SheetDetails { get; set; } = string.Empty;

        [JsonPropertyName("col_operator")]
        public string ColOperator { get; set; } = string.Empty;

        [JsonPropertyName("col_completed_orders")]
        public string ColCompletedOrders { get; set; } = string.Empty;

        [JsonPropertyName("col_total_area_m2")]
        public string ColTotalAreaM2 { get; set; } = string.Empty;

        [JsonPropertyName("col_order_code")]
        public string ColOrderCode { get; set; } = string.Empty;

        [JsonPropertyName("col_customer")]
        public string ColCustomer { get; set; } = string.Empty;

        [JsonPropertyName("col_coordinator")]
        public string ColCoordinator { get; set; } = string.Empty;

        [JsonPropertyName("col_printer")]
        public string ColPrinter { get; set; } = string.Empty;

        [JsonPropertyName("col_material")]
        public string ColMaterial { get; set; } = string.Empty;

        [JsonPropertyName("col_post_processes")]
        public string ColPostProcesses { get; set; } = string.Empty;

        [JsonPropertyName("col_width_mm")]
        public string ColWidthMm { get; set; } = string.Empty;

        [JsonPropertyName("col_height_mm")]
        public string ColHeightMm { get; set; } = string.Empty;

        [JsonPropertyName("col_quantity")]
        public string ColQuantity { get; set; } = string.Empty;

        [JsonPropertyName("col_area_m2")]
        public string ColAreaM2 { get; set; } = string.Empty;

        [JsonPropertyName("col_file_version")]
        public string ColFileVersion { get; set; } = string.Empty;

        [JsonPropertyName("col_received_date")]
        public string ColReceivedDate { get; set; } = string.Empty;

        [JsonPropertyName("col_expected_delivery")]
        public string ColExpectedDelivery { get; set; } = string.Empty;

        [JsonPropertyName("col_completed_at")]
        public string ColCompletedAt { get; set; } = string.Empty;

        [JsonPropertyName("col_notes")]
        public string ColNotes { get; set; } = string.Empty;

        [JsonPropertyName("col_network_zone")]
        public string ColNetworkZone { get; set; } = string.Empty;

        [JsonPropertyName("summary_finalize_zone")]
        public string SummaryFinalizeZone { get; set; } = string.Empty;
    }

    public sealed class ExportXlsxRequest
    {
        [JsonPropertyName("filters")]
        public OrderListQuery Filters { get; set; } = new();

        [JsonPropertyName("labels")]
        public ExportLabels Labels { get; set; } = new();
    }

    /// <summary>File of a closed month. Without columns and sort the server writes every column in its own order; older servers ignore both.</summary>
    public sealed class MonthlyXlsxRequest
    {
        [JsonPropertyName("labels")]
        public ExportLabels Labels { get; set; } = new();

        [JsonPropertyName("columns")]
        public List<string>? Columns { get; set; }

        [JsonPropertyName("sort")]
        public List<ExportSortLevel>? Sort { get; set; }
    }

    public sealed class ExportSortLevel
    {
        [JsonPropertyName("key")]
        public string Key { get; set; } = string.Empty;

        /// <summary>asc or desc.</summary>
        [JsonPropertyName("dir")]
        public string Dir { get; set; } = string.Empty;
    }

    public sealed class PrinterRecord
    {
        [JsonPropertyName("read_token")]
        public string ReadToken { get; set; } = string.Empty;

        [JsonPropertyName("delete_action")]
        public string DeleteAction { get; set; } = string.Empty;

        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("code")]
        public string Code { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("max_width_mm")]
        public long MaxWidthMm { get; set; }

        [JsonPropertyName("active")]
        public bool Active { get; set; }

        [JsonPropertyName("sort_order")]
        public long SortOrder { get; set; }

        [JsonPropertyName("created_at")]
        public long CreatedAt { get; set; }
    }

    public sealed class SimpleCatalogRecord
    {
        [JsonPropertyName("read_token")]
        public string ReadToken { get; set; } = string.Empty;

        [JsonPropertyName("delete_action")]
        public string DeleteAction { get; set; } = string.Empty;

        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("active")]
        public bool Active { get; set; }

        [JsonPropertyName("sort_order")]
        public long SortOrder { get; set; }

        [JsonPropertyName("created_at")]
        public long CreatedAt { get; set; }
    }

    public sealed class CatalogListResponse<T>
    {
        [JsonPropertyName("items")]
        public List<T> Items { get; set; } = new();
    }

    public sealed class CatalogDeleteResult
    {
        [JsonPropertyName("action")]
        public string Action { get; set; } = string.Empty;

        [JsonPropertyName("id")]
        public long Id { get; set; }
    }

    public sealed class CreateCatalogPayload
    {
        [JsonPropertyName("code")]
        public string? Code { get; set; }

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("max_width_mm")]
        public uint? MaxWidthMm { get; set; }

        [JsonPropertyName("sort_order")]
        public long SortOrder { get; set; }
    }

    public sealed class UpdateCatalogPayload
    {
        [JsonPropertyName("expected_token")]
        public string ExpectedToken { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("max_width_mm")]
        public uint? MaxWidthMm { get; set; }

        [JsonPropertyName("active")]
        public bool? Active { get; set; }

        [JsonPropertyName("sort_order")]
        public long? SortOrder { get; set; }
    }

    public sealed class PrinterMaterialsPayload
    {
        [JsonPropertyName("read_token")]
        public string ReadToken { get; set; } = string.Empty;

        [JsonPropertyName("expected_token")]
        public string ExpectedToken { get; set; } = string.Empty;

        [JsonPropertyName("material_ids")]
        public List<long> MaterialIds { get; set; } = new();
    }

    public sealed class AdminSettingsPayload
    {
        /// <summary>Always in an answer; left out of a change that is not about it.</summary>
        [JsonPropertyName("file_retention_days")]
        public long? FileRetentionDays { get; set; }

        /// <summary>Absent from older servers; left out of a change that is not about it.</summary>
        [JsonPropertyName("monthly_auto_close")]
        public bool? MonthlyAutoClose { get; set; }

        [JsonPropertyName("network_zone")]
        public string? NetworkZone { get; set; }
    }

    public sealed class SessionRecord
    {
        [JsonPropertyName("id")]
        public long Id { get; set; }

        [JsonPropertyName("username")]
        public string Username { get; set; } = string.Empty;

        [JsonPropertyName("display_name")]
        public string DisplayName { get; set; } = string.Empty;

        [JsonPropertyName("role_code")]
        public string RoleCode { get; set; } = string.Empty;

        [JsonPropertyName("device_id")]
        public string DeviceId { get; set; } = string.Empty;

        [JsonPropertyName("created_at")]
        public long CreatedAt { get; set; }

        [JsonPropertyName("expires_at")]
        public long ExpiresAt { get; set; }

        [JsonPropertyName("revoked_at")]
        public long? RevokedAt { get; set; }

        [JsonPropertyName("revoked_by")]
        public string? RevokedBy { get; set; }

        [JsonPropertyName("created_network_zone")]
        public string? CreatedNetworkZone { get; set; }

        [JsonPropertyName("last_network_zone")]
        public string? LastNetworkZone { get; set; }
    }

    public sealed class SessionsListResponse
    {
        [JsonPropertyName("items")]
        public List<SessionRecord> Items { get; set; } = new();
    }

    public sealed class RoleMappingEntryRecord
    {
        [JsonPropertyName("sid")]
        public string Sid { get; set; } = string.Empty;

        [JsonPropertyName("kind")]
        public string Kind { get; set; } = string.Empty;

        [JsonPropertyName("role")]
        public string Role { get; set; } = string.Empty;

        [JsonPropertyName("display_name_snapshot")]
        public string? DisplayNameSnapshot { get; set; }
    }

    public class RoleMappingResponse
    {
        /// <summary>True when a save signs out only the people whose role it changes; an older server sends nothing and signs out everyone.</summary>
        [JsonPropertyName("revokes_changed_only")]
        public bool? RevokesChangedOnly { get; set; }

        [JsonPropertyName("schema_version")]
        public int SchemaVersion { get; set; }

        [JsonPropertyName("updated_utc")]
        public string? UpdatedUtc { get; set; }

        [JsonPropertyName("revision")]
        public string Revision { get; set; } = string.Empty;

        [JsonPropertyName("hash")]
        public string Hash { get; set; } = string.Empty;

        [JsonPropertyName("entries")]
        public List<RoleMappingEntryRecord> Entries { get; set; } = new();
    }

    public sealed class PutRoleMappingRequest
    {
        [JsonPropertyName("schema_version")]
        public int SchemaVersion { get; set; }

        [JsonPropertyName("expected_revision")]
        public string ExpectedRevision { get; set; } = string.Empty;

        [JsonPropertyName("entries")]
        public List<RoleMappingEntryRecord> Entries { get; set; } = new();
    }

    public sealed class PutRoleMappingResponse : RoleMappingResponse
    {
        [JsonPropertyName("reauth_required")]
        public bool ReauthRequired { get; set; }

        [JsonPropertyName("sessions_revoked")]
        public int SessionsRevoked { get; set; }
    }

    public sealed class RevokeAllResponse
    {
        [JsonPropertyName("revoked_count")]
        public int RevokedCount { get; set; }
    }

    public sealed class AdminDiagnosticsResponse
    {
        [JsonPropertyName("server_version")]
        public string ServerVersion { get; set; } = string.Empty;

        [JsonPropertyName("deployment_id")]
        public Guid DeploymentId { get; set; }

        [JsonPropertyName("thumbs_status")]
        public string ThumbsStatus { get; set; } = string.Empty;

        [JsonPropertyName("thumbs_cache_bytes")]
        public long? ThumbsCacheBytes { get; set; }

        [JsonPropertyName("active_sse_connections")]
        public int ActiveSseConnections { get; set; }

        [JsonPropertyName("active_ws_connections")]
        public int ActiveWsConnections { get; set; }

        [JsonPropertyName("ad_realm")]
        public string AdRealm { get; set; } = string.Empty;

        [JsonPropertyName("ad_ldap_configured")]
        public bool AdLdapConfigured { get; set; }

        [JsonPropertyName("nas_state")]
        public string NasState { get; set; } = string.Empty;

        [JsonPropertyName("nas_last_probe_ms")]
        public long? NasLastProbeMs { get; set; }
    }

    public sealed class ServerEventMessage
    {
        [JsonPropertyName("deployment_id")]
        public string? DeploymentId { get; set; }

        [JsonPropertyName("type")]
        public string Type { get; set; } = string.Empty;

        [JsonPropertyName("order_id")]
        public long? OrderId { get; set; }

        [JsonPropertyName("order_ids")]
        public List<long>? OrderIds { get; set; }

        [JsonPropertyName("event_id")]
        public long? EventId { get; set; }

        [JsonPropertyName("alert_through_event_id")]
        public long? AlertThroughEventId { get; set; }

        [JsonPropertyName("target_username")]
        public string? TargetUsername { get; set; }

        [JsonPropertyName("old_performer_username")]
        public string? OldPerformerUsername { get; set; }

        [JsonPropertyName("session_id")]
        public long? SessionId { get; set; }

        [JsonPropertyName("file_version")]
        public int? FileVersion { get; set; }

        [JsonPropertyName("alert_kind")]
        public string? AlertKind { get; set; }

        [JsonPropertyName("network_zone")]
        public string? NetworkZone { get; set; }
    }
}
