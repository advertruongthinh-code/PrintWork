using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.ViewModels
{
    public sealed class OrderRowItem
    {
        public OrderRowItem(
            OrderListItemResponse src,
            ILocalizationProvider loc,
            bool isAlertHighlighted,
            string? statusOverrideText = null,
            bool isConflictHighlighted = false)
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
            SeenAtText = LocalizationKeys.FormatVietnamTime(src.SeenAt);
            UpdatedAtText = LocalizationKeys.FormatVietnamTime(src.UpdatedAt);
            FilePublishedAtText = LocalizationKeys.FormatVietnamTime(src.FilePublishedAt);
            IsAlertHighlighted = isAlertHighlighted ||
                isConflictHighlighted ||
                (src.PublishedAt.HasValue && src.SeenAt is null && src.Status == "pending");
            Revision = src.Revision;
            FileVersion = src.FileVersion;
            FileRelPath = src.FileRelPath;
            PathSourceType = src.PathSourceType;
            Status = src.Status;
        }

        public OrderListItemResponse Source { get; }
        public long Id { get; }
        public string Code { get; }
        public string CustomerName { get; }
        public string AssigneeDisplay { get; }
        public string PerformerDisplay { get; }
        public string PrinterDisplay { get; }
        public string MaterialDisplay { get; }
        public string DimensionsText { get; }
        public long Quantity { get; }
        public string AreaM2Text { get; }
        public string FileVersionBadge { get; }
        public string StatusText { get; }
        public string Ds923Text { get; }
        public string Ds918Text { get; }
        public string SeenAtText { get; }
        public string UpdatedAtText { get; }
        public string FilePublishedAtText { get; }
        public bool IsAlertHighlighted { get; }
        public long Revision { get; }
        public int FileVersion { get; }
        public string? FileRelPath { get; }
        public string? PathSourceType { get; }
        public string Status { get; }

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

    public sealed class DropzoneRowItem
    {
        public DropzoneRowItem(DropzoneFileItem src, ILocalizationProvider loc)
        {
            Source = src;
            RelPath = src.RelPath;
            State = src.State;
            StateText = loc.Get(LocalizationKeys.DropzoneStateKey(src.State));
            IsMissing = string.Equals(src.State, "missing", StringComparison.Ordinal);
            SizeText = IsMissing ? "-" : FormatBytes(src.SizeBytes);
            ModifiedAtText = IsMissing ? "-" : LocalizationKeys.FormatVietnamTime(src.ModifiedAt);
            AttachedOrderCode = src.AttachedOrderCode ?? "-";
            IsSelectableForDraft = src.State == "ready" || src.State == "stale_gt_7d";
            IsAlertHighlighted = IsMissing;
        }

        public DropzoneFileItem Source { get; }
        public string RelPath { get; }
        public string State { get; }
        public string StateText { get; }
        public bool IsMissing { get; }
        public bool IsAlertHighlighted { get; }
        public string SizeText { get; }
        public string ModifiedAtText { get; }
        public string AttachedOrderCode { get; }
        public bool IsSelectableForDraft { get; }
        public bool IsSelected { get; set; }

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
        public FileVersionDisplayItem(OrderFileVersionRecord src)
        {
            VersionLabel = $"V{src.VersionNo}";
            FileName = src.FileName;
            FileRelPath = src.FileRelPath;
            PublishedAtText = LocalizationKeys.FormatVietnamTime(src.PublishedAt);
            PublishedByDisplay = src.PublishedByDisplayName;
        }

        public string VersionLabel { get; }
        public string FileName { get; }
        public string FileRelPath { get; }
        public string PublishedAtText { get; }
        public string PublishedByDisplay { get; }
    }

    public sealed class OrderEventDisplayItem
    {
        public OrderEventDisplayItem(OrderEventRecord src, ILocalizationProvider loc)
        {
            TimestampText = LocalizationKeys.FormatVietnamTime(src.CreatedAt);
            EventLabel = loc.Get(LocalizationKeys.EventTypeKey(src.EventType));
            ActorDisplay = src.ActorDisplayName;
            ReasonDisplay = FormatReason(src, loc);
        }

        public string TimestampText { get; }
        public string EventLabel { get; }
        public string ActorDisplay { get; }
        public string ReasonDisplay { get; }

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
            RevisionText = $"#{src.RevisionNo}";
            CreatedByDisplay = src.CreatedByDisplayName;
            TotalOrders = src.TotalOrders;
            TotalAreaM2Text = (src.TotalAreaMm2 / 1_000_000.0).ToString("0.00", CultureInfo.InvariantCulture);
            CreatedAtText = LocalizationKeys.FormatVietnamTime(src.CreatedAt);
            DivergenceText = src.HasPostFinalizeChanges
                ? loc.Get(LocalizationKeys.ReportDivergenceFlag)
                : "-";
            HasPostFinalizeChanges = src.HasPostFinalizeChanges;
        }

        public MonthlyReportRecord Source { get; }
        public long Id { get; }
        public string RevisionText { get; }
        public string CreatedByDisplay { get; }
        public long TotalOrders { get; }
        public string TotalAreaM2Text { get; }
        public string CreatedAtText { get; }
        public string DivergenceText { get; }
        public bool HasPostFinalizeChanges { get; }
    }

    public sealed class ReportSnapshotDisplayItem
    {
        public ReportSnapshotDisplayItem(ReportSnapshotItem src)
        {
            OrderCode = src.OrderCode;
            CustomerName = src.CustomerName;
            AssigneeDisplay = src.AssigneeDisplayName;
            PerformerDisplay = src.PerformerDisplayName;
            PrinterName = src.PrinterName;
            MaterialName = src.MaterialName;
            DimensionsText = $"{src.WidthMm} x {src.HeightMm} mm";
            Quantity = src.Quantity;
            AreaM2Text = (src.AreaMm2 / 1_000_000.0).ToString("0.00", CultureInfo.InvariantCulture);
            DoneAtText = LocalizationKeys.FormatVietnamTime(src.DoneAt);
        }

        public string OrderCode { get; }
        public string CustomerName { get; }
        public string AssigneeDisplay { get; }
        public string PerformerDisplay { get; }
        public string PrinterName { get; }
        public string MaterialName { get; }
        public string DimensionsText { get; }
        public long Quantity { get; }
        public string AreaM2Text { get; }
        public string DoneAtText { get; }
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
