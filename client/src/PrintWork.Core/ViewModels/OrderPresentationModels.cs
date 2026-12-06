using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;

namespace PrintWork.Core.ViewModels
{
    public readonly struct ManagedFileNameParts
    {
        public ManagedFileNameParts(bool hasManagedPrefix, string prefixChip, string versionChip, string cleanFileName)
        {
            HasManagedPrefix = hasManagedPrefix;
            PrefixChip = prefixChip;
            VersionChip = versionChip;
            CleanFileName = cleanFileName;
        }

        public bool HasManagedPrefix { get; }
        public string PrefixChip { get; }
        public string VersionChip { get; }
        public string CleanFileName { get; }
    }

    public enum EffectiveOrderStatus
    {
        Draft = 0,
        Pending = 1,
        Done = 2,
        Cancelled = 3,
        SyncingOffline = 4,
        Conflict = 5,
    }

    public sealed class StagedOrderSnapshot
    {
        public long OrderId { get; set; }
        public string OrderCode { get; set; } = string.Empty;
        public long CheckedRevision { get; set; }
        public int CheckedFileVersion { get; set; }
        public string? CheckedManualGeneration { get; set; }
    }

    public sealed class BatchActionReport
    {
        public List<BatchOrderSucceeded> Succeeded { get; set; } = new();
        public List<BatchOrderFailed> Failed { get; set; } = new();
        public List<long> UnprocessedIds { get; set; } = new();
        public string SummaryText { get; set; } = string.Empty;
    }

    public sealed class OrderRowItem : ObservableObject
    {
        private bool _isStaged;
        private static readonly Regex ManagedFilePrefixRegex = new(
            @"^PW-\d{4}-\d{6}_v(\d+)_(.+)$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public OrderRowItem(
            OrderListItemResponse src,
            ILocalizationProvider loc,
            bool isAlertHighlighted,
            string? statusOverrideText = null,
            bool isConflictHighlighted = false,
            IReadOnlyDictionary<long, string>? postProcessNames = null)
        {
            Source = src;
            Id = src.Id;
            Code = src.Code;
            CustomerName = src.CustomerName ?? "-";
            AssigneeDisplay = src.AssigneeDisplayName;
            PerformerDisplay = src.PerformerDisplayName ?? src.PerformerUsername ?? "-";
            PrinterDisplay = src.PrinterName ?? src.PrinterCode ?? "-";
            MaterialDisplay = src.MaterialName ?? "-";
            DimensionsText = FormatDimensions(src);
            Quantity = src.Quantity ?? 0;
            AreaM2Text = src.AreaMm2.HasValue
                ? (src.AreaMm2.Value / 1_000_000.0).ToString("0.00", CultureInfo.InvariantCulture)
                : "0.00";
            FileVersionBadge = src.PublishedAt is null || src.FileVersion < 1
                ? loc.Get(LocalizationKeys.StatusDraft)
                : $"V{src.FileVersion}";
            StatusText = !string.IsNullOrWhiteSpace(statusOverrideText)
                ? statusOverrideText!
                : (src.PublishedAt is null
                    ? loc.Get(LocalizationKeys.StatusDraft)
                    : loc.Get(LocalizationKeys.OrderStatusKey(src.Status)));
            Ds923Text = loc.Get(LocalizationKeys.NasStateKey(src.NasStatus.Ds923));
            Ds918Text = loc.Get(LocalizationKeys.NasStateKey(src.NasStatus.Ds918));
            Ds923Tone = MapNasTone(src.NasStatus.Ds923);
            Ds918Tone = MapNasTone(src.NasStatus.Ds918);
            SeenAtText = LocalizationKeys.FormatVietnamTime(src.SeenAt);
            UpdatedAtText = LocalizationKeys.FormatVietnamTime(src.UpdatedAt);
            FilePublishedAtText = LocalizationKeys.FormatVietnamTime(src.FilePublishedAt);
            LastNetworkZone = src.LastNetworkZone;
            LastNetworkZoneLabel = loc.Get(LocalizationKeys.NetworkZoneKey(src.LastNetworkZone));
            AreaMm2 = src.AreaMm2 ?? 0;
            AreaM2 = src.AreaMm2.HasValue ? src.AreaMm2.Value / 1_000_000m : (decimal?)null;
            QuantityValue = src.Quantity;
            ExpectedDeliveryAt = src.ExpectedDeliveryAt;
            SeenAtUtc = src.SeenAt;
            UpdatedAtUtc = src.UpdatedAt > 0 ? src.UpdatedAt : (long?)null;
            if (!string.IsNullOrWhiteSpace(src.ReceivedDate) &&
                FilterValueHelper.TryParseVietnamDate(src.ReceivedDate, out DateTimeOffset parsedReceived, out _))
            {
                ReceivedDate = parsedReceived;
                ReceivedDateText = parsedReceived.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
            }
            else
            {
                ReceivedDate = null;
                ReceivedDateText = "-";
            }

            EffectiveStatus = isConflictHighlighted
                ? EffectiveOrderStatus.Conflict
                : (!string.IsNullOrWhiteSpace(statusOverrideText)
                    ? EffectiveOrderStatus.SyncingOffline
                    : (src.PublishedAt is null
                        ? EffectiveOrderStatus.Draft
                        : (string.Equals(src.Status, "done", StringComparison.Ordinal)
                            ? EffectiveOrderStatus.Done
                            : (string.Equals(src.Status, "cancelled", StringComparison.Ordinal)
                                ? EffectiveOrderStatus.Cancelled
                                : EffectiveOrderStatus.Pending))));
            IsDraft = src.PublishedAt is null;
            IsPending = src.PublishedAt.HasValue && string.Equals(src.Status, "pending", StringComparison.Ordinal);
            IsDone = string.Equals(src.Status, "done", StringComparison.Ordinal);
            StatusTone = isConflictHighlighted
                ? "conflict"
                : (!string.IsNullOrWhiteSpace(statusOverrideText)
                    ? "syncing"
                    : (src.PublishedAt is null ? "draft" : src.Status));
            IsAlertHighlighted = isAlertHighlighted ||
                isConflictHighlighted ||
                (src.PublishedAt.HasValue && src.SeenAt is null && src.Status == "pending");
            Revision = src.Revision;
            FileVersion = src.FileVersion;
            FileRelPath = src.FileRelPath;
            PathSourceType = src.PathSourceType;
            Status = src.Status;
            ThumbKey = src.ThumbKey;
            ManagedFileNameParts parsedFile = ParseManagedFileName(src.FileRelPath ?? src.DropzoneRelPath);
            HasManagedFilePrefix = parsedFile.HasManagedPrefix;
            FilePrefixChip = parsedFile.PrefixChip;
            FileVersionChip = parsedFile.VersionChip;
            CleanFileName = parsedFile.CleanFileName;

            var ppChips = new List<string>();
            if (src.PostProcessIds is not null)
            {
                foreach (long ppId in src.PostProcessIds)
                {
                    if (postProcessNames is not null &&
                        postProcessNames.TryGetValue(ppId, out string? name) &&
                        !string.IsNullOrWhiteSpace(name))
                    {
                        ppChips.Add(name.Trim());
                    }
                    else
                    {
                        ppChips.Add($"#{ppId}");
                    }
                }
            }
            AllPostProcessChips = ppChips;
            PostProcessChips = ppChips.Count <= 2 ? ppChips : ppChips.GetRange(0, 2);
            ExtraPostProcessCount = Math.Max(0, ppChips.Count - 2);
            ExtraPostProcessBadge = ExtraPostProcessCount > 0 ? $"+{ExtraPostProcessCount}" : string.Empty;
        }

        public OrderListItemResponse Source { get; }
        public long Id { get; }
        public string Code { get; }
        public string CustomerName { get; }
        public string AssigneeDisplay { get; }
        public string PerformerDisplay { get; }
        public string PrinterDisplay { get; }
        public string MaterialDisplay { get; }
        public string PrinterMaterialDisplay => $"{PrinterDisplay} \u00B7 {MaterialDisplay}";
        public string DimensionsText { get; }
        public long Quantity { get; }
        public long AreaMm2 { get; }
        public decimal? AreaM2 { get; }
        public string AreaM2Text { get; }
        public DateTimeOffset? ReceivedDate { get; }
        public string ReceivedDateText { get; }
        public long? QuantityValue { get; }
        public long? ExpectedDeliveryAt { get; }
        public string ExpectedDeliveryText => ClientXlsxExporter.FormatExpectedDelivery12h(ExpectedDeliveryAt);
        public string DoneAtText => ViewModelHelpers.FormatDoneAt(Source.DoneAt);
        public long? DoneAtUtc => Source.DoneAt;
        public long? SeenAtUtc { get; }
        public long? UpdatedAtUtc { get; }
        public EffectiveOrderStatus EffectiveStatus { get; }
        public string? QuickSearchFilePath => Source.FileRelPath ?? Source.DropzoneRelPath;
        public string FileVersionBadge { get; }
        public string InlineFileVersion => IsDraft || FileVersion < 1 ? string.Empty : $" v{FileVersion}";
        public string StatusText { get; private set; }
        public string StatusTone { get; private set; }
        public bool HasOfflineCompletionState => EffectiveStatus is EffectiveOrderStatus.SyncingOffline or EffectiveOrderStatus.Conflict;
        public string Ds923Text { get; }
        public string Ds918Text { get; }
        public string Ds923Tone { get; }
        public string Ds918Tone { get; }
        public string SeenAtText { get; }
        public string UpdatedAtText { get; }
        public string FilePublishedAtText { get; }
        public string? LastNetworkZone { get; }
        public string LastNetworkZoneLabel { get; }
        public bool IsDraft { get; }
        public bool IsPending { get; }
        public bool IsDone { get; }
        public bool IsAlertHighlighted { get; }
        public bool IsStaged
        {
            get => _isStaged;
            set => SetProperty(ref _isStaged, value);
        }
        public long Revision { get; }
        public int FileVersion { get; }
        public string? FileRelPath { get; }
        public string? PathSourceType { get; }
        public string Status { get; }
        public string? ThumbKey { get; }
        public bool HasManagedFilePrefix { get; }
        public string FilePrefixChip { get; }
        public string FileVersionChip { get; }
        public string CleanFileName { get; }
        public IReadOnlyList<string> PostProcessChips { get; }
        public IReadOnlyList<string> AllPostProcessChips { get; }
        public string PostProcessDisplay => string.Join(", ", AllPostProcessChips);
        public int ExtraPostProcessCount { get; }
        public string ExtraPostProcessBadge { get; }
        public bool HasExtraPostProcess => ExtraPostProcessCount > 0;
        public bool HasPostProcessChips => PostProcessChips.Count > 0;

        internal bool IsUnchangedBy(OrderListItemResponse s, bool isAlert)
            => Source.Revision == s.Revision &&
               Source.UpdatedAt == s.UpdatedAt &&
               Source.FileVersion == s.FileVersion &&
               Source.Status == s.Status &&
               Source.PublishedAt == s.PublishedAt &&
               Source.SeenAt == s.SeenAt &&
               Source.DoneAt == s.DoneAt &&
               Source.NasStatus.Ds923 == s.NasStatus.Ds923 &&
               Source.NasStatus.Ds918 == s.NasStatus.Ds918 &&
               Source.LastNetworkZone == s.LastNetworkZone &&
               (isAlert || !IsAlertHighlighted || (s.PublishedAt.HasValue && s.SeenAt is null && s.Status == "pending")) &&
               (!isAlert || IsAlertHighlighted);

        internal void SetWorkshopReadiness(ILocalizationProvider loc, bool isReady)
        {
            string tone = isReady ? "ready" : "syncing";
            if (EffectiveStatus == EffectiveOrderStatus.Pending && StatusTone != tone)
            {
                StatusTone = tone;
                StatusText = loc.Get(isReady ? LocalizationKeys.KanbanReady : LocalizationKeys.NasStateKey("syncing"));
                OnPropertyChanged(nameof(StatusTone));
                OnPropertyChanged(nameof(StatusText));
            }
        }

        public static ManagedFileNameParts ParseManagedFileName(string? relPath)
        {
            if (string.IsNullOrWhiteSpace(relPath))
            {
                return new ManagedFileNameParts(false, string.Empty, string.Empty, string.Empty);
            }
            string normalized = relPath!.Trim().Replace('\\', '/');
            int slashIdx = normalized.LastIndexOf('/');
            string fileName = slashIdx >= 0 && slashIdx + 1 < normalized.Length
                ? normalized.Substring(slashIdx + 1)
                : normalized;
            Match match = ManagedFilePrefixRegex.Match(fileName);
            if (!match.Success)
            {
                return new ManagedFileNameParts(false, string.Empty, string.Empty, fileName);
            }
            return new ManagedFileNameParts(
                true,
                "PW",
                $"v{match.Groups[1].Value}",
                match.Groups[2].Value);
        }

        public static string MapNasTone(string? nasState)
        {
            return nasState switch
            {
                "ready" => "done",
                "syncing" => "syncing",
                "in_dropzone" => "draft",
                "cleaned_or_missing" => "cancelled",
                _ => "syncing",
            };
        }

        private static string FormatDimensions(OrderRecord r)
        {
            if (!r.WidthMm.HasValue || !r.HeightMm.HasValue)
            {
                return "-";
            }
            string unit = string.IsNullOrWhiteSpace(r.DimUnit) ? "mm" : r.DimUnit;
            string w = ViewModelHelpers.FormatMmInUnit(r.WidthMm, unit);
            string h = ViewModelHelpers.FormatMmInUnit(r.HeightMm, unit);
            return $"{w} x {h} {unit}";
        }
    }

    public sealed class DropzoneRowItem : ObservableObject
    {
        private bool _isSelected;

        public DropzoneRowItem(DropzoneFileItem src, ILocalizationProvider loc)
        {
            Source = src;
            RelPath = src.RelPath;
            int slashIdx = src.RelPath.LastIndexOfAny(new[] { '/', '\\' });
            FileNameOnly = slashIdx >= 0 && slashIdx + 1 < src.RelPath.Length
                ? src.RelPath.Substring(slashIdx + 1)
                : src.RelPath;
            FolderPrefix = slashIdx > 0 ? src.RelPath.Substring(0, slashIdx) : string.Empty;
            State = src.State;
            StateText = loc.Get(LocalizationKeys.DropzoneStateKey(src.State));
            StateTone = MapDropzoneTone(src.State);
            IsMissing = string.Equals(src.State, "missing", StringComparison.Ordinal);
            SizeText = IsMissing ? "-" : FormatBytes(src.SizeBytes);
            ModifiedAtText = IsMissing ? "-" : LocalizationKeys.FormatVietnamTime(src.ModifiedAt);
            AttachedOrderCode = src.AttachedOrderCode ?? "-";
            HasAttachedOrder = !string.IsNullOrWhiteSpace(src.AttachedOrderCode);
            IsSelectableForDraft = src.State == "ready" || src.State == "stale_gt_7d";
            IsAlertHighlighted = IsMissing;
            ThumbKey = src.ThumbKey;
            SizeBytes = src.SizeBytes;
            ModifiedAt = src.ModifiedAt;
        }

        public DropzoneFileItem Source { get; }
        public string RelPath { get; }
        public string FileNameOnly { get; }
        public string FolderPrefix { get; }
        public string State { get; }
        public string StateText { get; }
        public string StateTone { get; }
        public bool IsMissing { get; }
        public bool IsAlertHighlighted { get; }
        public string SizeText { get; }
        public string ModifiedAtText { get; }
        public string AttachedOrderCode { get; }
        public bool HasAttachedOrder { get; }
        public bool IsSelectableForDraft { get; }
        public bool IsSelectableForExplorer => IsSelectableForDraft || !HasAttachedOrder;
        public string? ThumbKey { get; }
        public ulong SizeBytes { get; }
        public long ModifiedAt { get; }

        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }

        public static string MapDropzoneTone(string? state)
        {
            return state switch
            {
                "ready" => "done",
                "writing" => "syncing",
                "stale_gt_7d" => "syncing",
                "attached" => "pending",
                "missing" => "cancelled",
                _ => "draft",
            };
        }

        private static string FormatBytes(ulong bytes)
        {
            if (bytes >= 1024UL * 1024UL * 1024UL)
            {
                return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB";
            }
            if (bytes >= 1024UL * 1024UL)
            {
                return $"{bytes / (1024.0 * 1024.0):0.0} MB";
            }
            if (bytes >= 1024UL)
            {
                return $"{bytes / 1024.0:0.0} KB";
            }
            return $"{bytes} B";
        }
    }

    public sealed class SelectableIdItem : ObservableObject
    {
        private bool _isSelected;

        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;

        public bool IsSelected
        {
            get => _isSelected;
            set => SetProperty(ref _isSelected, value);
        }
    }

    public sealed class FileVersionDisplayItem
    {
        public FileVersionDisplayItem(OrderFileVersionRecord src, ILocalizationProvider? loc = null)
        {
            VersionNo = src.VersionNo;
            VersionLabel = $"V{src.VersionNo}";
            FileName = src.FileName;
            FileRelPath = src.FileRelPath;
            PublishedAtText = LocalizationKeys.FormatVietnamTime(src.PublishedAt);
            PublishedByDisplay = src.PublishedByDisplayName;
            ThumbKey = src.ThumbKey;
            NetworkZoneLabel = loc is not null
                ? loc.Get(LocalizationKeys.NetworkZoneKey(src.LastNetworkZone))
                : (src.LastNetworkZone ?? string.Empty);
        }

        public int VersionNo { get; }
        public string VersionLabel { get; }
        public string FileName { get; }
        public string FileRelPath { get; }
        public string PublishedAtText { get; }
        public string PublishedByDisplay { get; }
        public string? ThumbKey { get; }
        public string NetworkZoneLabel { get; }
    }

    public sealed class OrderEventDisplayItem
    {
        public OrderEventDisplayItem(OrderEventRecord src, ILocalizationProvider loc)
        {
            TimestampText = LocalizationKeys.FormatVietnamTime(src.CreatedAt);
            EventLabel = loc.Get(LocalizationKeys.EventTypeKey(src.EventType));
            ActorDisplay = src.ActorDisplayName;
            ReasonDisplay = FormatReason(src, loc);
            NetworkZoneLabel = loc.Get(LocalizationKeys.NetworkZoneKey(src.NetworkZone));
        }

        public string TimestampText { get; }
        public string EventLabel { get; }
        public string ActorDisplay { get; }
        public string ReasonDisplay { get; }
        public string NetworkZoneLabel { get; }

        private static string FormatReason(OrderEventRecord src, ILocalizationProvider loc)
        {
            if (string.IsNullOrWhiteSpace(src.ReasonCode) && string.IsNullOrWhiteSpace(src.ReasonText))
            {
                return "-";
            }

            string codeText = string.Empty;
            if (!string.IsNullOrWhiteSpace(src.ReasonCode))
            {
                string key = LocalizationKeys.ReasonKey(src.ReasonCode!);
                string label = loc.Get(key);
                codeText = src.ReasonCode == "manager_override"
                    ? $"{label} ({src.ActorDisplayName})"
                    : label;
            }

            if (string.IsNullOrWhiteSpace(src.ReasonText))
            {
                return codeText;
            }
            return string.IsNullOrEmpty(codeText)
                ? src.ReasonText!
                : $"{codeText}: {src.ReasonText}";
        }
    }

    public sealed class MonthlyReportDisplayItem
    {
        public MonthlyReportDisplayItem(MonthlyReportRecord src, ILocalizationProvider loc)
        {
            Source = src;
            Id = src.Id;
            RevisionNo = src.RevisionNo;
            CreatedAtMs = src.CreatedAt;
            TotalAreaM2Decimal = src.TotalAreaMm2 / 1_000_000m;
            RevisionText = $"#{src.RevisionNo}";
            CreatedByDisplay = src.CreatedByDisplayName;
            TotalOrders = src.TotalOrders;
            TotalAreaM2Text = (src.TotalAreaMm2 / 1_000_000.0).ToString("0.00", CultureInfo.InvariantCulture);
            CreatedAtText = LocalizationKeys.FormatVietnamTime(src.CreatedAt);
            DivergenceText = src.HasPostFinalizeChanges
                ? loc.Get(LocalizationKeys.ReportDivergenceFlag)
                : "-";
            HasPostFinalizeChanges = src.HasPostFinalizeChanges;
            NetworkZoneLabel = loc.Get(LocalizationKeys.NetworkZoneKey(src.NetworkZone));
        }

        public MonthlyReportRecord Source { get; }
        public long Id { get; }
        public long RevisionNo { get; }
        public long CreatedAtMs { get; }
        public decimal TotalAreaM2Decimal { get; }
        public string RevisionText { get; }
        public string CreatedByDisplay { get; }
        public long TotalOrders { get; }
        public string TotalAreaM2Text { get; }
        public string CreatedAtText { get; }
        public string DivergenceText { get; }
        public string DivergenceTone => HasPostFinalizeChanges ? "conflict" : "done";
        public bool HasPostFinalizeChanges { get; }
        public string NetworkZoneLabel { get; }
    }

    public sealed class ReportSnapshotDisplayItem
    {
        public ReportSnapshotDisplayItem(ReportSnapshotItem src, ILocalizationProvider? loc = null)
        {
            Source = src;
            OrderId = src.OrderId;
            OrderCode = src.OrderCode;
            CustomerName = src.CustomerName;
            AssigneeDisplay = src.AssigneeDisplayName;
            PerformerDisplay = src.PerformerDisplayName;
            PrinterName = src.PrinterName;
            MaterialName = src.MaterialName;
            DimensionsText = $"{src.WidthMm} x {src.HeightMm} mm";
            Quantity = src.Quantity;
            AreaMm2 = src.AreaMm2;
            AreaM2 = src.AreaMm2 / 1_000_000.0;
            AreaM2Decimal = src.AreaMm2 / 1_000_000m;
            AreaM2Text = AreaM2.ToString("0.00", CultureInfo.InvariantCulture);
            DoneAtMs = src.DoneAt;
            DoneAtText = ViewModelHelpers.FormatDoneAt(src.DoneAt);
            LastNetworkZoneLabel = loc is not null
                ? loc.Get(LocalizationKeys.NetworkZoneKey(src.LastNetworkZone))
                : (src.LastNetworkZone ?? "-");
        }

        public ReportSnapshotItem Source { get; }
        public long OrderId { get; }
        public string OrderCode { get; }
        public string CustomerName { get; }
        public string AssigneeDisplay { get; }
        public string PerformerDisplay { get; }
        public string PrinterName { get; }
        public string MaterialName { get; }
        public string DimensionsText { get; }
        public long Quantity { get; }
        public long AreaMm2 { get; }
        public double AreaM2 { get; }
        public decimal AreaM2Decimal { get; }
        public string AreaM2Text { get; }
        public long DoneAtMs { get; }
        public string DoneAtText { get; }
        public string LastNetworkZoneLabel { get; }
    }

    public sealed class ChartBucket
    {
        public ChartBucket(string label, double areaM2, int orderCount)
        {
            Label = label;
            AreaM2 = areaM2;
            OrderCount = orderCount;
        }

        public string Label { get; }
        public double AreaM2 { get; }
        public int OrderCount { get; }
    }

    public sealed class LocalizedChoice
    {
        public LocalizedChoice(string code, string label)
        {
            Code = code;
            Label = label;
        }

        public string Code { get; }
        public string Label { get; }
    }

    public sealed class PrinterFilterChoice
    {
        public PrinterFilterChoice(long? id, string label)
        {
            Id = id;
            Label = label;
        }

        public long? Id { get; }
        public string Label { get; }
    }

    public static class ViewModelHelpers
    {
        internal static string FormatDoneAt(long? milliseconds)
            => milliseconds is long timestamp
                ? ClientXlsxExporter.FormatExpectedDelivery12h(DateTimeOffset.FromUnixTimeMilliseconds(timestamp).ToUnixTimeSeconds())
                : "-";

        public static string TranslateException(Exception ex, ILocalizationProvider loc, string? serverUrl = null)
        {
            if (ex is Services.ApiException apiEx)
            {
                if ((apiEx.StatusCode == HttpStatusCode.BadGateway ||
                     apiEx.StatusCode == HttpStatusCode.ServiceUnavailable) &&
                    string.Equals(apiEx.ErrorCode, "internal_error", StringComparison.Ordinal))
                {
                    string host = string.IsNullOrWhiteSpace(serverUrl) ? "-" : serverUrl!.Trim();
                    return loc.Format(LocalizationKeys.NetUnreachable, host);
                }
                if (apiEx.StatusCode == HttpStatusCode.GatewayTimeout &&
                    string.Equals(apiEx.ErrorCode, "internal_error", StringComparison.Ordinal))
                {
                    string host = string.IsNullOrWhiteSpace(serverUrl) ? "-" : serverUrl!.Trim();
                    return loc.Format(LocalizationKeys.NetTimeout, host);
                }
                if (Services.ApiClient.IsNetworkZoneForbidden(apiEx))
                {
                    return loc.Get(LocalizationKeys.ErrorNetworkZoneForbiddenLogin);
                }
                string localized = loc.Get(LocalizationKeys.ErrorKey(apiEx.ErrorCode));
                return string.IsNullOrWhiteSpace(localized) ? apiEx.ServerMessage : localized;
            }

            WebException? webEx = null;
            SocketException? socketEx = null;
            AuthenticationException? authEx = null;
            bool isTimeout = false;
            Exception innermost = ex;

            for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
            {
                innermost = cur;
                if (cur is WebException w && webEx is null)
                {
                    webEx = w;
                }
                if (cur is SocketException s && socketEx is null)
                {
                    socketEx = s;
                }
                if (cur is AuthenticationException a && authEx is null)
                {
                    authEx = a;
                }
                if (cur is TaskCanceledException || cur is TimeoutException)
                {
                    isTimeout = true;
                }
            }

            string target = string.IsNullOrWhiteSpace(serverUrl) ? "-" : serverUrl!.Trim();
            if (isTimeout || webEx?.Status == WebExceptionStatus.Timeout)
            {
                return loc.Format(LocalizationKeys.NetTimeout, target);
            }
            if (authEx is not null ||
                webEx?.Status == WebExceptionStatus.TrustFailure ||
                webEx?.Status == WebExceptionStatus.SecureChannelFailure)
            {
                return loc.Format(LocalizationKeys.NetTlsFailed, target);
            }
            if (webEx?.Status == WebExceptionStatus.NameResolutionFailure ||
                socketEx?.SocketErrorCode == SocketError.HostNotFound)
            {
                return loc.Format(LocalizationKeys.NetDnsFailed, target);
            }
            if (webEx?.Status == WebExceptionStatus.ConnectFailure ||
                webEx?.Status == WebExceptionStatus.ConnectionClosed ||
                webEx?.Status == WebExceptionStatus.ReceiveFailure ||
                webEx?.Status == WebExceptionStatus.SendFailure ||
                socketEx is not null)
            {
                return loc.Format(LocalizationKeys.NetUnreachable, target);
            }
            if (ex is HttpRequestException)
            {
                string detail = string.IsNullOrWhiteSpace(innermost.Message) ? ex.Message : innermost.Message;
                return loc.Format(LocalizationKeys.NetGeneric, target, detail);
            }

            return ex.Message;
        }

        public static bool TryParseDimensionToMm(string? raw, string unit, out long mm)
        {
            mm = 0;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }
            string clean = raw!.Trim().Replace(',', '.');
            if (!decimal.TryParse(clean, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal val) || val <= 0m)
            {
                return false;
            }
            decimal factor = unit switch
            {
                "cm" => 10m,
                "m" => 1000m,
                _ => 1m,
            };
            decimal scaled = decimal.Round(val * factor, 0, MidpointRounding.AwayFromZero);
            if (scaled < 1m || scaled > 1_000_000m)
            {
                return false;
            }
            mm = (long)scaled;
            return true;
        }

        public static string FormatMmInUnit(long? mm, string unit)
        {
            if (!mm.HasValue || mm.Value <= 0)
            {
                return string.Empty;
            }
            decimal v = mm.Value;
            return unit switch
            {
                "cm" => (v / 10m).ToString("0.##", CultureInfo.InvariantCulture),
                "m" => (v / 1000m).ToString("0.###", CultureInfo.InvariantCulture),
                _ => mm.Value.ToString(CultureInfo.InvariantCulture),
            };
        }
    }
}
