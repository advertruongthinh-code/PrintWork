using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace PrintWork.Core.Services
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ThemeMode
    {
        Light = 0,
        Dark = 1,
        Auto = 2,
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum DropzoneViewMode
    {
        Details = 0,
        Content = 1,
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum RowAlternationMode
    {
        None = 0,
        Zebra = 1,
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum WorkshopViewMode
    {
        Cards = 0,
        Table = 1,
    }

    public static class ThemePolicy
    {
        public static bool IsAutoThemeSupported(Version osVersion)
        {
            return osVersion.Major >= 10;
        }

        public static ThemeMode NormalizeThemeMode(ThemeMode configured, Version osVersion)
        {
            if (configured == ThemeMode.Auto && !IsAutoThemeSupported(osVersion))
            {
                return ThemeMode.Light;
            }
            return configured;
        }
    }

    /// <summary>Main Web window as it was last left. The size is in px at 100 % scale, so it fits a monitor of another scale.</summary>
    public sealed class SavedWindowPlacement
    {
        public int X { get; set; }
        public int Y { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool Maximized { get; set; }
    }

    public sealed class ClientConfig
    {
        public const string DefaultServerBaseUrl = "https://nas-hq.taila9d995.ts.net";

        public string ServerBaseUrl { get; set; } = DefaultServerBaseUrl;
        public string PinnedCertHost { get; set; } = string.Empty;
        public string PinnedCertSha256 { get; set; } = string.Empty;
        public string DeviceId { get; set; } = LocalConfigStore.SanitizeDeviceId(Environment.MachineName);
        public string WorkshopUncRoot { get; set; } = @"\\192.168.1.10\SanXuat";
        public string OfficeDropzoneUncRoot { get; set; } = @"\\10.0.0.10\XuatFile";
        public string OfficeSanXuatUncRoot { get; set; } = DefaultOfficeSanXuatUncRoot;
        public const string DefaultOfficeSanXuatUncRoot = @"\\10.0.0.10\SanXuat";
        public string EventsTransport { get; set; } = "auto";
        public string SelectedEndpointId { get; set; } = string.Empty;
        public int ConfigSchemaVersion { get; set; }
        public bool RenderSoftwareOnly { get; set; }

        public ClientConfig Clone()
        {
            return new ClientConfig
            {
                ServerBaseUrl = ServerBaseUrl,
                PinnedCertHost = PinnedCertHost,
                PinnedCertSha256 = PinnedCertSha256,
                DeviceId = DeviceId,
                WorkshopUncRoot = WorkshopUncRoot,
                OfficeDropzoneUncRoot = OfficeDropzoneUncRoot,
                OfficeSanXuatUncRoot = OfficeSanXuatUncRoot,
                EventsTransport = EventsTransport,
                SelectedEndpointId = SelectedEndpointId,
                ConfigSchemaVersion = ConfigSchemaVersion,
                RenderSoftwareOnly = RenderSoftwareOnly,
            };
        }
    }

    public sealed class UiPreferences
    {
        public ThemeMode ThemeMode { get; set; } = ThemeMode.Light;
        public bool DropzonePanelOpen { get; set; }
        public double DropzonePanelWidth { get; set; } = 260.0;
        public DropzoneViewMode DropzoneViewMode { get; set; } = DropzoneViewMode.Details;
        public bool FiltersPanelOpen { get; set; }
        public bool DetailPanelOpen { get; set; } = true;
        public double DetailPanelWidth { get; set; } = DefaultDetailPanelWidth;
        public double AdminPrintersPanelWidth { get; set; } = 340.0;
        public double ReportsSnapshotsRowHeight { get; set; } = 106.0;
        public Dictionary<string, double> ColumnWidths { get; set; } = new();
        public int ColumnLayoutSchemaVersion { get; set; }
        public Dictionary<string, ColumnLayoutEntry> ColumnLayouts { get; set; } = new();
        public List<RecentPerformerEntry> RecentPerformers { get; set; } = new();
        public bool ShowHorizontalGridLines { get; set; } = true;
        public bool ShowVerticalGridLines { get; set; } = true;
        public RowAlternationMode RowAlternationMode { get; set; } = RowAlternationMode.None;
        public int FrozenColumnCount { get; set; } = 2;
        public WorkshopViewMode WorkshopViewMode { get; set; } = WorkshopViewMode.Cards;

        public const string DockModeDocked = "docked";
        public const string DockModeFloat = "float";
        public const double DefaultDetailPanelWidth = 364.0;
        public const string DefaultDimUnit = "mm";
        public const string DefaultAreaUnit = "m2";
        public const string DefaultKanbanGroupBy = "none";
        public const string DefaultKanbanSortBy = "updated_at";
        public const string DefaultKanbanCardMode = "full";
        public const string SortAscending = "asc";
        public const string SortDescending = "desc";

        /// <summary>Whose per-account file this is (<see cref="LocalConfigStore.ComputeScopeHash"/>); null in the shared file and in files of early test builds.</summary>
        [JsonPropertyName("scope")]
        public string? Scope { get; set; }

        [JsonPropertyName("inspector_dock_mode")]
        public string InspectorDockMode { get; set; } = DockModeDocked;

        [JsonPropertyName("dropzone_dock_mode")]
        public string DropzoneDockMode { get; set; } = DockModeDocked;

        [JsonPropertyName("display_dim_unit")]
        public string DisplayDimUnit { get; set; } = DefaultDimUnit;

        [JsonPropertyName("display_area_unit")]
        public string DisplayAreaUnit { get; set; } = DefaultAreaUnit;

        [JsonPropertyName("kanban_pinned_order_ids")]
        public List<string> KanbanPinnedOrderIds { get; set; } = new();

        [JsonPropertyName("kanban_collapsed_columns")]
        public List<string> KanbanCollapsedColumns { get; set; } = new();

        [JsonPropertyName("kanban_collapsed_groups")]
        public List<string> KanbanCollapsedGroups { get; set; } = new();

        [JsonPropertyName("kanban_group_by")]
        public string KanbanGroupBy { get; set; } = DefaultKanbanGroupBy;

        [JsonPropertyName("kanban_sort_by")]
        public string KanbanSortBy { get; set; } = DefaultKanbanSortBy;

        [JsonPropertyName("kanban_sort_direction")]
        public string KanbanSortDirection { get; set; } = SortDescending;

        /// <summary>Kind of every card on the Web board; full when missing, as in a file written before this field.</summary>
        [JsonPropertyName("kanban_card_mode")]
        public string KanbanCardMode { get; set; } = DefaultKanbanCardMode;

        /// <summary>Cards with a kind of their own, the one changed last at the end.</summary>
        [JsonPropertyName("kanban_card_modes")]
        public List<CardModeEntry> KanbanCardModes { get; set; } = new();

        /// <summary>Column layout of the Web UI tables by table_id; the WPF grids keep using <see cref="ColumnLayouts"/>.</summary>
        [JsonPropertyName("tables")]
        public Dictionary<string, TableLayout> Tables { get; set; } = new();

        // Shell of the Office Web page. Ranges are the drag limits of WebUI/js/views/shell.js.
        public const string DefaultSidebarMode = "open";
        public const double DefaultSidebarWidth = 248.0;
        public const double DefaultInspectorWidth = 364.0;
        public const double DefaultDropzoneHeight = 164.0;

        [JsonPropertyName("sidebar_mode")]
        public string SidebarMode { get; set; } = DefaultSidebarMode;

        [JsonPropertyName("sidebar_width")]
        public double SidebarWidth { get; set; } = DefaultSidebarWidth;

        [JsonPropertyName("inspector_pinned")]
        public bool InspectorPinned { get; set; } = true;

        [JsonPropertyName("inspector_width")]
        public double InspectorWidth { get; set; } = DefaultInspectorWidth;

        [JsonPropertyName("dropzone_pinned")]
        public bool DropzonePinned { get; set; }

        [JsonPropertyName("dropzone_height")]
        public double DropzoneHeight { get; set; } = DefaultDropzoneHeight;

        [JsonPropertyName("sidebar_closed_groups")]
        public List<string> SidebarClosedGroups { get; set; } = new();

        [JsonPropertyName("calendar_layout")]
        public CalendarPaneLayout CalendarLayout { get; set; } = CalendarPaneLayout.Default;

        [JsonPropertyName("reports_layout")]
        public ReportsPaneLayout ReportsLayout { get; set; } = ReportsPaneLayout.Default;

        [JsonPropertyName("catalog_layout")]
        public CatalogPaneLayout CatalogLayout { get; set; } = CatalogPaneLayout.Default;

        public static bool IsCardMode(string? value) => value is "full" or "compact" or "header";
        public static bool IsSidebarMode(string? value) => value is "open" or "slim" or "shut";
        public static bool IsSidebarWidth(double value) => value is >= 232.0 and <= 360.0;
        public static bool IsInspectorWidth(double value) => value is >= 300.0 and <= 540.0;
        public static bool IsDropzoneHeight(double value) => PaneLayouts.IsSize(value) && value >= 136.0;
        public static bool IsSidebarGroups(List<string>? value) => value is not null && value.Count <= 2 && value.All(g => g is "reports" or "catalog");
    }

    /// <summary>The kind the operator gave one card of the Web board.</summary>
    public sealed class CardModeEntry
    {
        public const int MaxEntries = 200;

        [JsonPropertyName("order_id")]
        public long OrderId { get; set; }

        [JsonPropertyName("mode")]
        public string? Mode { get; set; }

        [JsonIgnore]
        public bool IsValid => OrderId > 0 && UiPreferences.IsCardMode(Mode);
    }

    /// <summary>Shared checks of the Web split panes. A side is where the first pane stands; the page fits a size to its window when it opens.</summary>
    public static class PaneLayouts
    {
        public static bool IsSide(string? value) => value is "top" or "bottom" or "left" or "right";
        public static bool IsHidden(string? value) => value is "none" or "first" or "second";
        public static bool IsSize(double? value) => value is >= 120.0 and <= 4000.0;
    }

    /// <summary>Month pane and agenda of the Web calendar tab; the fields are sent together. Range as calendar-view.js reads it.</summary>
    public sealed class CalendarPaneLayout
    {
        [JsonPropertyName("mode")]
        public string? Mode { get; set; }

        [JsonPropertyName("split_dir")]
        public string? SplitDir { get; set; }

        /// <summary>Height or width of the month pane, by <see cref="SplitDir"/>; null fits it to its content.</summary>
        [JsonPropertyName("left_size")]
        public double? LeftSize { get; set; }

        [JsonPropertyName("hidden")]
        public string? Hidden { get; set; }

        [JsonIgnore]
        public bool IsValid => Mode is "month" or "week" && PaneLayouts.IsSide(SplitDir) && PaneLayouts.IsHidden(Hidden) &&
            (LeftSize is null || PaneLayouts.IsSize(LeftSize));

        public static CalendarPaneLayout Default => new() { Mode = "month", SplitDir = "top", Hidden = "none" };
    }

    /// <summary>Closed-versions pane and charts of the Web reports tab; the fields are sent together. Range as reports-view.js reads it.</summary>
    public sealed class ReportsPaneLayout
    {
        [JsonPropertyName("snap_open")]
        public bool? SnapOpen { get; set; }

        [JsonPropertyName("split_dir")]
        public string? SplitDir { get; set; }

        [JsonPropertyName("snap_size")]
        public double? SnapSize { get; set; }

        /// <summary>Folded when missing, as in a file written before this field.</summary>
        [JsonPropertyName("charts_open")]
        public bool ChartsOpen { get; set; }

        [JsonIgnore]
        public bool IsValid => SnapOpen is not null && PaneLayouts.IsSide(SplitDir) && PaneLayouts.IsSize(SnapSize);

        public static ReportsPaneLayout Default => new() { SnapOpen = true, SplitDir = "bottom", SnapSize = 192.0 };
    }

    /// <summary>Printers pane and finishes pane of the Web catalog tab, the first one in percent. Range as catalog-admin-view.js reads it.</summary>
    public sealed class CatalogPaneLayout
    {
        [JsonPropertyName("split_dir")]
        public string? SplitDir { get; set; }

        [JsonPropertyName("top_size")]
        public double? TopSize { get; set; }

        [JsonPropertyName("hidden")]
        public string? Hidden { get; set; }

        [JsonIgnore]
        public bool IsValid => PaneLayouts.IsSide(SplitDir) && PaneLayouts.IsHidden(Hidden) && TopSize is >= 5.0 and <= 95.0;

        public static CatalogPaneLayout Default => new() { SplitDir = "top", TopSize = 58.0, Hidden = "none" };
    }

    /// <summary>
    /// Immutable layout scope handed to one window. Deferred saves keep this scope; once the session generation
    /// moves on, the window closes or a reset happens after the save was scheduled, the save is dropped.
    /// </summary>
    public sealed class UiLayoutScope
    {
        private readonly LocalConfigStore _store;
        private int _closed;
        private int _resetCount;

        internal UiLayoutScope(LocalConfigStore store, Guid deploymentId, string canonicalUsername, long sessionGeneration,
            long windowTurn, string prefsPath)
        {
            _store = store;
            DeploymentId = deploymentId;
            CanonicalUsername = canonicalUsername;
            SessionGeneration = sessionGeneration;
            WindowTurn = windowTurn;
            PrefsPath = prefsPath;
        }

        public Guid DeploymentId { get; }
        public string CanonicalUsername { get; }
        public long SessionGeneration { get; }
        public long WindowTurn { get; }
        public string PrefsPath { get; }

        /// <summary>Token for a deferred save; pass it back to <see cref="TrySave(UiPreferences, int)"/>.</summary>
        public int ResetCount => Volatile.Read(ref _resetCount);
        public bool IsCurrent => Volatile.Read(ref _closed) == 0 && _store.UiLayoutSessionGeneration == SessionGeneration;

        public UiPreferences Load() => _store.LoadScopedUiPreferences(this);

        public bool TrySave(UiPreferences prefs) => TrySave(prefs, ResetCount);

        public bool TrySave(UiPreferences prefs, int observedResetCount)
            => _store.TrySaveScopedUiPreferences(this, prefs, () => IsCurrent && ResetCount == observedResetCount);

        public UiPreferences? UpdateColumnPreferences(Action<UiPreferences> mutate)
        {
            UiPreferences prefs = Load();
            mutate(prefs);
            prefs.ColumnLayoutSchemaVersion = 3;
            return TrySave(prefs) ? prefs : null;
        }

        /// <summary>Restores layout defaults but keeps theme and display units; cancels saves scheduled before it.</summary>
        public UiPreferences? ResetLayoutToDefaults()
        {
            UiPreferences current = Load();
            var defaults = new UiPreferences
            {
                ThemeMode = current.ThemeMode,
                DisplayDimUnit = current.DisplayDimUnit,
                DisplayAreaUnit = current.DisplayAreaUnit,
            };
            int token = Interlocked.Increment(ref _resetCount);
            return TrySave(defaults, token) ? defaults : null;
        }

        public void Close() => Interlocked.Exchange(ref _closed, 1);
    }

    public sealed class UserEndpointEntry
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;
        [JsonPropertyName("label")]
        public string Label { get; set; } = string.Empty;
        [JsonPropertyName("base_url")]
        public string BaseUrl { get; set; } = string.Empty;
        [JsonPropertyName("kind")]
        public string Kind { get; set; } = "lan";
        [JsonPropertyName("is_default")]
        public bool IsDefault { get; set; }
        [JsonPropertyName("expected_deployment_id")]
        public Guid? ExpectedDeploymentId { get; set; }

        [JsonPropertyName("BaseUrl"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LegacyBaseUrl
        {
            get => null;
            set { if (string.IsNullOrEmpty(BaseUrl) && value is not null) { BaseUrl = value; } }
        }
    }

    public sealed class UserEndpointCatalog
    {
        [JsonPropertyName("schema_version")]
        public int SchemaVersion { get; set; } = 1;
        [JsonPropertyName("endpoints")]
        public List<UserEndpointEntry> Endpoints { get; set; } = new();
    }

    public sealed class TofuPinEntry
    {
        [JsonPropertyName("cert_sha256")]
        public string CertSha256 { get; set; } = string.Empty;
        [JsonPropertyName("first_seen_utc")]
        public string FirstSeenUtc { get; set; } = string.Empty;
        [JsonPropertyName("last_seen_utc")]
        public string LastSeenUtc { get; set; } = string.Empty;

        [JsonPropertyName("CertSha256"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LegacyCertSha256
        {
            get => null;
            set { if (string.IsNullOrEmpty(CertSha256) && value is not null) { CertSha256 = value; } }
        }
        [JsonPropertyName("FirstSeenUtc"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LegacyFirstSeenUtc
        {
            get => null;
            set { if (string.IsNullOrEmpty(FirstSeenUtc) && value is not null) { FirstSeenUtc = value; } }
        }
        [JsonPropertyName("LastSeenUtc"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? LegacyLastSeenUtc
        {
            get => null;
            set { if (string.IsNullOrEmpty(LastSeenUtc) && value is not null) { LastSeenUtc = value; } }
        }
    }

    public sealed class TofuPinStore
    {
        [JsonPropertyName("schema_version")]
        public int SchemaVersion { get; set; } = 1;
        [JsonPropertyName("pins")]
        public Dictionary<string, TofuPinEntry> Pins { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class TableLayout
    {
        public const int MaxColumns = 64;

        [JsonPropertyName("columns")]
        public List<TableLayoutColumn> Columns { get; set; } = new();
    }

    /// <summary>One column, in display order.</summary>
    public sealed class TableLayoutColumn
    {
        [JsonPropertyName("key")]
        public string Key { get; set; } = string.Empty;

        [JsonPropertyName("width")]
        public double Width { get; set; }

        [JsonPropertyName("visible")]
        public bool Visible { get; set; }

        [JsonPropertyName("frozen")]
        public bool Frozen { get; set; }
    }

    public sealed class ColumnLayoutEntry
    {
        public double Width { get; set; }
        public int DisplayIndex { get; set; }
        public bool? IsVisible { get; set; }
    }

    public sealed class RecentPerformerEntry
    {
        public string Username { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;

        [System.Text.Json.Serialization.JsonIgnore]
        public string DisplayLabel =>
            string.IsNullOrWhiteSpace(DisplayName) || string.Equals(DisplayName, Username, StringComparison.OrdinalIgnoreCase)
                ? Username
                : $"{DisplayName} ({Username})";
    }

    public enum DurableLoadStatus { Loaded, Missing, RecoveredFromBackup, Unreadable }

    /// <summary>The file of pending duplicate batches exists but cannot be read; nothing may be sent or saved over it.</summary>
    public sealed class DuplicatePendingUnreadableException : IOException
    {
        public DuplicatePendingUnreadableException()
            : base("Pending duplicate batches are unreadable.")
        {
        }
    }

    public sealed class LocalConfigStore
    {
        internal static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
        };

        private readonly object _logLock = new();
        private readonly object _fileLock = new();
        private readonly HashSet<string> _lostDuplicatePending = new(StringComparer.OrdinalIgnoreCase);
        private readonly Version _osVersion;
        private ClientConfig? _cachedConfig;

        public LocalConfigStore(string? baseDirectory = null, Version? osVersion = null)
        {
            BaseDirectory = ResolveBaseDirectory(
                baseDirectory,
                Environment.GetEnvironmentVariable(DataDirEnvironmentVariable));
            _osVersion = osVersion ?? Environment.OSVersion.Version;
            UpdatesDirectory = Path.Combine(BaseDirectory, "updates");
            LogsDirectory = Path.Combine(BaseDirectory, "logs");
            ConfigPath = Path.Combine(BaseDirectory, "config.json");
            UiPrefsPath = Path.Combine(BaseDirectory, "ui_prefs.json");
            WindowPlacementPath = Path.Combine(BaseDirectory, "window.json");
            LastOperatorSessionPath = Path.Combine(BaseDirectory, "last_operator_session.txt");
            CatalogsCachePath = Path.Combine(BaseDirectory, "catalogs_cache.json");
            PostProcessIndexPath = Path.Combine(BaseDirectory, "post_process_index.json");
            EndpointsPath = Path.Combine(BaseDirectory, "endpoints.json");
            TofuPinsPath = Path.Combine(BaseDirectory, "tofu-pins.json");
        }

        /// <summary>Optional override of the data and log folder (relative paths are resolved against the working directory); used by dev test builds.</summary>
        public const string DataDirEnvironmentVariable = "PRINTWORK_DATA_DIR";

        public static string ResolveBaseDirectory(string? explicitDirectory, string? environmentDirectory)
        {
            if (!string.IsNullOrWhiteSpace(explicitDirectory))
            {
                return explicitDirectory!;
            }

            if (!string.IsNullOrWhiteSpace(environmentDirectory))
            {
                try
                {
                    return Path.GetFullPath(environmentDirectory!.Trim());
                }
                catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
                {
                    // A bad override must not stop the app from starting; use the normal folder.
                }
            }

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "PrintWork");
        }

        /// <summary>
        /// Suffix for the single-instance mutex and wake-event names. Empty unless the data-dir override is set,
        /// so production names never change while dev builds with different folders can run side by side.
        /// </summary>
        public static string InstanceSuffix(string? environmentDirectory)
        {
            if (string.IsNullOrWhiteSpace(environmentDirectory))
            {
                return string.Empty;
            }

            string folder = ResolveBaseDirectory(null, environmentDirectory).TrimEnd('\\', '/').ToUpperInvariant();
            string defaultFolder = ResolveBaseDirectory(null, null).TrimEnd('\\', '/').ToUpperInvariant();
            if (string.Equals(folder, defaultFolder, StringComparison.Ordinal))
            {
                // The override is invalid or points at the normal folder: same data, so same single instance.
                return string.Empty;
            }

            using System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create();
            byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(folder));
            return "_" + BitConverter.ToString(hash, 0, 4).Replace("-", string.Empty);
        }

        public string BaseDirectory { get; }
        public string UpdatesDirectory { get; }
        public string LogsDirectory { get; }
        public string ConfigPath { get; }
        public string UiPrefsPath { get; }
        public string WindowPlacementPath { get; }
        public string LastOperatorSessionPath { get; }
        public string CatalogsCachePath { get; }
        public string PostProcessIndexPath { get; }
        public string EndpointsPath { get; }
        public string TofuPinsPath { get; }

        public ClientConfig LoadConfig()
        {
            lock (_fileLock)
            {
                if (_cachedConfig is null)
                {
                    ClientConfig cfg = LoadJsonOrDefault<ClientConfig>(ConfigPath);
                    cfg.ServerBaseUrl = TryNormalizeBaseUrl(cfg.ServerBaseUrl, out string normalizedUrl)
                        ? normalizedUrl
                        : ClientConfig.DefaultServerBaseUrl;
                    if (TryNormalizeCertPin(cfg.PinnedCertHost, cfg.PinnedCertSha256, out string normHost, out string normSha))
                    {
                        cfg.PinnedCertHost = normHost;
                        cfg.PinnedCertSha256 = normSha;
                    }
                    else
                    {
                        cfg.PinnedCertHost = string.Empty;
                        cfg.PinnedCertSha256 = string.Empty;
                    }
                    cfg.DeviceId = SanitizeDeviceId(string.IsNullOrWhiteSpace(cfg.DeviceId)
                        ? Environment.MachineName
                        : cfg.DeviceId);
                    if (string.IsNullOrWhiteSpace(cfg.WorkshopUncRoot))
                    {
                        cfg.WorkshopUncRoot = @"\\192.168.1.10\SanXuat";
                    }
                    if (string.IsNullOrWhiteSpace(cfg.OfficeDropzoneUncRoot))
                    {
                        cfg.OfficeDropzoneUncRoot = @"\\10.0.0.10\XuatFile";
                    }
                    if (string.IsNullOrWhiteSpace(cfg.OfficeSanXuatUncRoot))
                    {
                        cfg.OfficeSanXuatUncRoot = ClientConfig.DefaultOfficeSanXuatUncRoot;
                    }
                    bool upgraded = cfg.ConfigSchemaVersion < 1;
                    if (upgraded)
                    {
                        cfg.EventsTransport = string.Equals(cfg.EventsTransport, "ws", StringComparison.OrdinalIgnoreCase)
                            ? "ws"
                            : "auto";
                        cfg.ConfigSchemaVersion = 1;
                    }
                    else
                    {
                        cfg.EventsTransport = NormalizeEventsTransport(cfg.EventsTransport);
                    }

                    cfg.SelectedEndpointId ??= string.Empty;
                    if (upgraded && File.Exists(ConfigPath))
                    {
                        try
                        {
                            WriteJson(ConfigPath, cfg);
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            LogWarning("Could not persist the connection configuration migration.");
                        }
                    }
                    _cachedConfig = cfg;
                }

                return _cachedConfig.Clone();
            }
        }

        public void SaveConfig(ClientConfig config)
        {
            if (!TryNormalizeBaseUrl(config.ServerBaseUrl, out string normalizedUrl))
            {
                throw new ArgumentException("ServerBaseUrl must use HTTPS or localhost HTTP.");
            }
            if (!TryNormalizeCertPin(config.PinnedCertHost, config.PinnedCertSha256, out string normHost, out string normSha))
            {
                throw new ArgumentException("Pinned certificate host and SHA-256 must both be valid or both be empty.");
            }
            config.ServerBaseUrl = normalizedUrl;
            config.PinnedCertHost = normHost;
            config.PinnedCertSha256 = normSha;
            config.DeviceId = SanitizeDeviceId(string.IsNullOrWhiteSpace(config.DeviceId)
                ? Environment.MachineName
                : config.DeviceId);
            config.EventsTransport = NormalizeEventsTransport(config.EventsTransport);
            config.ConfigSchemaVersion = Math.Max(config.ConfigSchemaVersion, 1);
            lock (_fileLock)
            {
                WriteJson(ConfigPath, config);
                _cachedConfig = config.Clone();
            }
        }

        private static string NormalizeEventsTransport(string? transport)
        {
            if (string.Equals(transport, "ws", StringComparison.OrdinalIgnoreCase))
            {
                return "ws";
            }

            return string.Equals(transport, "sse", StringComparison.OrdinalIgnoreCase) ? "sse" : "auto";
        }

        public UiPreferences LoadUiPreferences()
        {
            UiPreferences prefs = LoadJsonOrDefault<UiPreferences>(UiPrefsPath);
            NormalizeUiPreferences(prefs);
            return prefs;
        }

        public void SaveUiPreferences(UiPreferences prefs)
        {
            NormalizeUiPreferences(prefs);
            if (prefs.RecentPerformers.Count > 30)
            {
                prefs.RecentPerformers = prefs.RecentPerformers.GetRange(0, 30);
            }
            WriteJson(UiPrefsPath, prefs);
        }

        /// <summary>Per Windows user, whoever signs in; null before the first run or when the file is unusable.</summary>
        public SavedWindowPlacement? LoadWindowPlacement()
        {
            SavedWindowPlacement saved = LoadJsonOrDefault<SavedWindowPlacement>(WindowPlacementPath);
            return saved.Width > 0 && saved.Height > 0 ? saved : null;
        }

        /// <summary>Runs while a window closes, so a full or locked disk costs only the memory of its place.</summary>
        public void SaveWindowPlacement(SavedWindowPlacement placement)
        {
            try
            {
                WriteJson(WindowPlacementPath, placement);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                LogWarning("Could not save the window placement: " + ex.GetType().Name);
            }
        }

        private long _uiLayoutSessionGeneration;

        /// <summary>Called by the host on every login, logout or account switch; older layout scopes stop writing.</summary>
        public long BeginUiLayoutSession() => Interlocked.Increment(ref _uiLayoutSessionGeneration);

        public long UiLayoutSessionGeneration => Interlocked.Read(ref _uiLayoutSessionGeneration);

        public string GetUiPrefsPath(Guid deploymentId, string username)
            => Path.Combine(BaseDirectory, $"ui_prefs_{ComputeScopeHash(deploymentId, username)}.json");

        /// <summary>
        /// Layout store bound to one deployment, canonical account, session generation and window turn.
        /// The first scope for an account takes theme and units from the shared <c>ui_prefs.json</c>, once: nobody knows whose layout that file holds.
        /// </summary>
        public UiLayoutScope CreateUiLayoutScope(Guid deploymentId, string username, long sessionGeneration, long windowTurn)
        {
            string path = GetUiPrefsPath(deploymentId, username);
            lock (_fileLock)
            {
                if (!File.Exists(path) && File.Exists(UiPrefsPath))
                {
                    UiPreferences legacy = LoadJsonOrDefault<UiPreferences>(UiPrefsPath);
                    NormalizeUiPreferences(legacy);
                    WriteJson(path, new UiPreferences
                    {
                        Scope = ComputeScopeHash(deploymentId, username),
                        ThemeMode = legacy.ThemeMode,
                        DisplayDimUnit = legacy.DisplayDimUnit,
                        DisplayAreaUnit = legacy.DisplayAreaUnit,
                    });
                }
            }
            return new UiLayoutScope(this, deploymentId, username.Trim().ToLowerInvariant(), sessionGeneration, windowTurn, path);
        }

        internal UiPreferences LoadScopedUiPreferences(UiLayoutScope scope)
        {
            UiPreferences prefs = LoadJsonOrDefault<UiPreferences>(scope.PrefsPath);
            if (prefs.Scope is not null && prefs.Scope != ComputeScopeHash(scope.DeploymentId, scope.CanonicalUsername))
            {
                LogWarning("The layout file belongs to another account, defaults are used.");
                prefs = new UiPreferences();
            }
            NormalizeUiPreferences(prefs);
            return prefs;
        }

        internal bool TrySaveScopedUiPreferences(UiLayoutScope scope, UiPreferences prefs, Func<bool> stillOwned)
        {
            NormalizeUiPreferences(prefs);
            prefs.Scope = ComputeScopeHash(scope.DeploymentId, scope.CanonicalUsername);
            lock (_fileLock)
            {
                // Re-check control right before the replace; a stale window or account never overwrites.
                if (!stillOwned())
                {
                    return false;
                }
                WriteJson(scope.PrefsPath, prefs);
                return true;
            }
        }

        public UiPreferences UpdateColumnPreferences(Action<UiPreferences> mutate)
        {
            if (mutate is null)
            {
                throw new ArgumentNullException(nameof(mutate));
            }
            lock (_fileLock)
            {
                UiPreferences prefs = LoadUiPreferences();
                mutate(prefs);
                prefs.ColumnLayoutSchemaVersion = 3;
                SaveUiPreferences(prefs);
                return prefs;
            }
        }

        private void NormalizeUiPreferences(UiPreferences prefs)
        {
            prefs.ThemeMode = ThemePolicy.NormalizeThemeMode(prefs.ThemeMode, _osVersion);
            prefs.DropzonePanelWidth = ClampWidth(prefs.DropzonePanelWidth, 160.0, 180.0, 600.0, 260.0);
            prefs.DetailPanelWidth = ClampWidth(prefs.DetailPanelWidth, 240.0, 260.0, 800.0, UiPreferences.DefaultDetailPanelWidth);
            prefs.AdminPrintersPanelWidth = ClampWidth(prefs.AdminPrintersPanelWidth, 200.0, 260.0, 560.0, 340.0);
            prefs.ReportsSnapshotsRowHeight = ClampWidth(prefs.ReportsSnapshotsRowHeight, 60.0, 80.0, 420.0, 106.0);
            prefs.ColumnWidths ??= new Dictionary<string, double>();
            prefs.ColumnLayouts ??= new Dictionary<string, ColumnLayoutEntry>();
            prefs.Tables ??= new Dictionary<string, TableLayout>();
            foreach (string id in prefs.Tables.Where(t => t.Value?.Columns is null).Select(t => t.Key).ToList())
            {
                prefs.Tables.Remove(id);
            }
            foreach (TableLayout table in prefs.Tables.Values)
            {
                table.Columns = table.Columns.Where(c => c is not null && !string.IsNullOrEmpty(c.Key) && c.Key.Length <= 32)
                    .GroupBy(c => c.Key, StringComparer.Ordinal).Select(g => g.First()).Take(TableLayout.MaxColumns).ToList();
                table.Columns.ForEach(c => c.Width = ClampWidth(c.Width, 1.0, 48.0, 780.0, 120.0));
            }
            prefs.RecentPerformers ??= new List<RecentPerformerEntry>();
            prefs.FrozenColumnCount = Math.Max(0, Math.Min(3, prefs.FrozenColumnCount));
            prefs.InspectorDockMode = NormalizeChoice(prefs.InspectorDockMode, UiPreferences.DockModeDocked, UiPreferences.DockModeDocked, UiPreferences.DockModeFloat);
            prefs.DropzoneDockMode = NormalizeChoice(prefs.DropzoneDockMode, UiPreferences.DockModeDocked, UiPreferences.DockModeDocked, UiPreferences.DockModeFloat);
            prefs.DisplayDimUnit = NormalizeChoice(prefs.DisplayDimUnit, UiPreferences.DefaultDimUnit, "mm", "cm", "m");
            prefs.DisplayAreaUnit = NormalizeChoice(prefs.DisplayAreaUnit, UiPreferences.DefaultAreaUnit, "m2", "cm2");
            prefs.SidebarMode = UiPreferences.IsSidebarMode(prefs.SidebarMode) ? prefs.SidebarMode : UiPreferences.DefaultSidebarMode;
            prefs.SidebarWidth = UiPreferences.IsSidebarWidth(prefs.SidebarWidth) ? prefs.SidebarWidth : UiPreferences.DefaultSidebarWidth;
            prefs.InspectorWidth = UiPreferences.IsInspectorWidth(prefs.InspectorWidth) ? prefs.InspectorWidth : UiPreferences.DefaultInspectorWidth;
            prefs.DropzoneHeight = UiPreferences.IsDropzoneHeight(prefs.DropzoneHeight) ? prefs.DropzoneHeight : UiPreferences.DefaultDropzoneHeight;
            prefs.SidebarClosedGroups = UiPreferences.IsSidebarGroups(prefs.SidebarClosedGroups) ? prefs.SidebarClosedGroups : new List<string>();
            prefs.CalendarLayout = prefs.CalendarLayout is { IsValid: true } calendar ? calendar : CalendarPaneLayout.Default;
            prefs.ReportsLayout = prefs.ReportsLayout is { IsValid: true } reports ? reports : ReportsPaneLayout.Default;
            prefs.CatalogLayout = prefs.CatalogLayout is { IsValid: true } catalog ? catalog : CatalogPaneLayout.Default;
            prefs.KanbanSortDirection = NormalizeChoice(prefs.KanbanSortDirection, UiPreferences.SortDescending, UiPreferences.SortAscending, UiPreferences.SortDescending);
            prefs.KanbanGroupBy = NormalizeToken(prefs.KanbanGroupBy, UiPreferences.DefaultKanbanGroupBy);
            prefs.KanbanSortBy = NormalizeToken(prefs.KanbanSortBy, UiPreferences.DefaultKanbanSortBy);
            prefs.KanbanPinnedOrderIds = NormalizeIdList(prefs.KanbanPinnedOrderIds, 200);
            prefs.KanbanCollapsedColumns = NormalizeIdList(prefs.KanbanCollapsedColumns, 50);
            prefs.KanbanCollapsedGroups = NormalizeIdList(prefs.KanbanCollapsedGroups, 200);
            prefs.KanbanCardMode = UiPreferences.IsCardMode(prefs.KanbanCardMode) ? prefs.KanbanCardMode : UiPreferences.DefaultKanbanCardMode;
            // The oldest go first; of two entries for one order the later one counts.
            List<CardModeEntry> own = (prefs.KanbanCardModes ?? new List<CardModeEntry>()).Where(m => m is { IsValid: true })
                .Reverse().GroupBy(m => m.OrderId).Select(g => g.First()).Take(CardModeEntry.MaxEntries).ToList();
            own.Reverse();
            prefs.KanbanCardModes = own;
        }

        private static string NormalizeChoice(string? value, string fallback, params string[] allowed)
        {
            string candidate = (value ?? string.Empty).Trim().ToLowerInvariant();
            return allowed.Contains(candidate, StringComparer.Ordinal) ? candidate : fallback;
        }

        private static string NormalizeToken(string? value, string fallback)
        {
            string candidate = (value ?? string.Empty).Trim().ToLowerInvariant();
            if (candidate.Length == 0 || candidate.Length > 64)
            {
                return fallback;
            }
            return candidate.All(c => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-')
                ? candidate
                : fallback;
        }

        private static List<string> NormalizeIdList(List<string>? values, int maxCount)
        {
            var result = new List<string>();
            if (values is null)
            {
                return result;
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string? raw in values)
            {
                string item = (raw ?? string.Empty).Trim();
                if (item.Length == 0 || item.Length > 128 || !seen.Add(item))
                {
                    continue;
                }
                result.Add(item);
                if (result.Count >= maxCount)
                {
                    break;
                }
            }
            return result;
        }

        public void AddRecentPerformer(string username, string displayName)
        {
            string trimmedUser = (username ?? string.Empty).Trim();
            if (trimmedUser.Length == 0)
            {
                return;
            }
            string trimmedDisplay = string.IsNullOrWhiteSpace(displayName) ? trimmedUser : displayName.Trim();

            lock (_fileLock)
            {
                UiPreferences prefs = LoadUiPreferences();
                prefs.RecentPerformers.RemoveAll(p =>
                    string.Equals(p.Username, trimmedUser, StringComparison.OrdinalIgnoreCase));
                prefs.RecentPerformers.Insert(0, new RecentPerformerEntry
                {
                    Username = trimmedUser,
                    DisplayName = trimmedDisplay,
                });
                if (prefs.RecentPerformers.Count > 30)
                {
                    prefs.RecentPerformers.RemoveRange(30, prefs.RecentPerformers.Count - 30);
                }
                SaveUiPreferences(prefs);
            }
        }

        public void WriteBytesAtomic(string path, byte[] data)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Path is required.", nameof(path));
            }
            if (data is null)
            {
                throw new ArgumentNullException(nameof(data));
            }
            lock (_fileLock)
            {
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                WriteBytesAtomicNoLock(path, data);
            }
        }

        public void LogInfo(string message) => WriteLog("INFO", message);
        public void LogWarning(string message) => WriteLog("WARN", message);
        public void LogError(string message) => WriteLog("ERROR", message);

        public static string SanitizeDeviceId(string? raw)
        {
            string source = string.IsNullOrWhiteSpace(raw) ? Environment.MachineName : raw!.Trim();
            var sb = new StringBuilder(64);
            foreach (char ch in source)
            {
                if (sb.Length >= 64)
                {
                    break;
                }
                if ((ch >= 'A' && ch <= 'Z') ||
                    (ch >= 'a' && ch <= 'z') ||
                    (ch >= '0' && ch <= '9') ||
                    ch == '.' || ch == '_' || ch == '-')
                {
                    sb.Append(ch);
                }
            }
            return sb.Length > 0 ? sb.ToString() : "PC-UNKNOWN";
        }

        public static bool TryNormalizeBaseUrl(string? raw, out string normalized)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                normalized = ClientConfig.DefaultServerBaseUrl;
                return true;
            }

            string trimmed = raw!.Trim();
            foreach (char ch in trimmed)
            {
                if (char.IsWhiteSpace(ch) || ch == '\\')
                {
                    normalized = string.Empty;
                    return false;
                }
            }

            string candidate = trimmed.TrimEnd('/');
            if (candidate.Length == 0)
            {
                normalized = string.Empty;
                return false;
            }

            // Detect explicit scheme before Uri.TryCreate so host:port is never misread as scheme:path.
            bool hasScheme = candidate.IndexOf("://", StringComparison.Ordinal) >= 0;
            Uri? uri;
            if (hasScheme)
            {
                if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? parsed) || parsed is null)
                {
                    normalized = string.Empty;
                    return false;
                }

                bool allowedScheme = string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    || (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && parsed.IsLoopback);
                if (!allowedScheme)
                {
                    normalized = string.Empty;
                    return false;
                }
                uri = parsed;
            }
            else
            {
                if (candidate.StartsWith("/", StringComparison.Ordinal) ||
                    !Uri.TryCreate("https://" + candidate, UriKind.Absolute, out Uri? httpsProbe) ||
                    httpsProbe is null)
                {
                    normalized = string.Empty;
                    return false;
                }

                if (httpsProbe.IsLoopback)
                {
                    if (!Uri.TryCreate("http://" + candidate, UriKind.Absolute, out Uri? httpLoopback) || httpLoopback is null)
                    {
                        normalized = string.Empty;
                        return false;
                    }
                    uri = httpLoopback;
                }
                else
                {
                    uri = httpsProbe;
                }
            }

            if (!string.IsNullOrEmpty(uri.UserInfo) ||
                !string.IsNullOrEmpty(uri.Query) ||
                !string.IsNullOrEmpty(uri.Fragment) ||
                string.IsNullOrWhiteSpace(uri.Host) ||
                Uri.CheckHostName(uri.Host) == UriHostNameType.Unknown ||
                uri.Host.StartsWith(".", StringComparison.Ordinal) ||
                uri.Host.EndsWith(".", StringComparison.Ordinal))
            {
                normalized = string.Empty;
                return false;
            }

            normalized = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            if (!hasScheme && !uri.IsLoopback && uri.IsDefaultPort && IsPrivateOrLocalHost(uri.Host))
            {
                var builder = new UriBuilder(uri) { Port = 8443 };
                normalized = builder.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            }
            return true;
        }

        public static bool TryNormalizeEndpointOrigin(string? raw, out string origin)
        {
            origin = string.Empty;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }
            string candidate = raw!.Trim();
            if (candidate.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch) || ch == '\\'))
            {
                return false;
            }
            if (candidate.IndexOf("://", StringComparison.Ordinal) < 0)
            {
                candidate = "https://" + candidate;
            }
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri? parsed) ||
                (parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp) ||
                parsed.UserInfo.Length != 0 || parsed.HostNameType == UriHostNameType.Unknown ||
                parsed.Host.StartsWith(".", StringComparison.Ordinal) || parsed.Host.EndsWith(".", StringComparison.Ordinal))
            {
                return false;
            }
            string authority = candidate.Substring(candidate.IndexOf("://", StringComparison.Ordinal) + 3)
                .Split('/', '?', '#')[0];
            bool explicitPort = authority.LastIndexOf(':') > authority.LastIndexOf(']');
            bool lan = IsPrivateOrLocalHost(parsed.DnsSafeHost);
            int port = explicitPort ? parsed.Port : lan ? 8443 : 443;
            if (port <= 0)
            {
                return false;
            }
            var builder = new UriBuilder(Uri.UriSchemeHttps, parsed.DnsSafeHost, port);
            origin = builder.Uri.GetLeftPart(UriPartial.Authority);
            if (lan && explicitPort && port == 443)
            {
                // Preserve an explicit TLS default across normalization and subsequent reloads.
                origin += ":443";
            }
            return true;
        }

        public static bool IsPrivateOrLocalHost(string? host)
        {
            if (string.IsNullOrWhiteSpace(host))
            {
                return false;
            }

            string h = host!.Trim().Trim('[', ']').ToLowerInvariant();
            if (IPAddress.TryParse(h, out IPAddress? ip))
            {
                if (IPAddress.IsLoopback(ip))
                {
                    return true;
                }
                if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    return false;
                }
                byte[] b = ip.GetAddressBytes();
                return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                    (b[0] == 192 && b[1] == 168);
            }
            return h.EndsWith(".local", StringComparison.Ordinal) ||
                h.EndsWith(".internal", StringComparison.Ordinal) || h.IndexOf('.') < 0;
        }

        public static IReadOnlyList<UserEndpointEntry> CreateDefaultUserEndpoints()
        {
            return new[]
            {
                new UserEndpointEntry
                {
                    Id = "lan-office",
                    Label = "NAS Van Phong (10.0.0.10)",
                    BaseUrl = "https://10.0.0.10:8443",
                    Kind = "lan",
                    IsDefault = true,
                },
                new UserEndpointEntry
                {
                    Id = "lan-workshop",
                    Label = "NAS Xuong (192.168.1.10)",
                    BaseUrl = "https://192.168.1.10:8443",
                    Kind = "lan",
                    IsDefault = true,
                },
                new UserEndpointEntry
                {
                    Id = "public-tunnel",
                    Label = "Tu xa (pw.truongthinhads.vn)",
                    BaseUrl = "https://pw.truongthinhads.vn",
                    Kind = "tunnel",
                    IsDefault = true,
                },
            };
        }

        private IReadOnlyList<UserEndpointEntry> _endpointDefaults = CreateDefaultUserEndpoints();
        public const int MaxUserEndpoints = 16;

        internal void SetEndpointDefaults(IReadOnlyList<TrustedEndpoint> trusted)
        {
            lock (_fileLock)
            {
                if (trusted.Count != 0)
                {
                    List<UserEndpointEntry> rows = trusted.Select(endpoint => new UserEndpointEntry
                    {
                        Id = endpoint.Id,
                        Label = endpoint.Label,
                        BaseUrl = endpoint.Origin.GetLeftPart(UriPartial.Authority) +
                            (endpoint.IsLanRoute && endpoint.Origin.Port == 443 ? ":443" : string.Empty),
                        IsDefault = true,
                        Kind = endpoint.IsLanRoute ? "lan" : "tunnel",
                        ExpectedDeploymentId = endpoint.ExpectedDeploymentId,
                    }).ToList();
                    // An administrator's catalog may leave the workshop server out; a new workshop PC still needs its row, in its usual place.
                    UserEndpointEntry workshop = CreateDefaultUserEndpoints().Single(row => row.Id == "lan-workshop");
                    if (rows.All(row => row.Id is not ("lan-workshop" or "workshop-lan") && row.BaseUrl != workshop.BaseUrl)) // the Deployer writes workshop-lan
                    {
                        rows.Insert(1, workshop);
                    }
                    _endpointDefaults = rows;
                }
            }
        }

        public List<UserEndpointEntry> LoadUserEndpoints()
        {
            lock (_fileLock)
            {
                UserEndpointCatalog catalog = LoadJsonOrDefault<UserEndpointCatalog>(EndpointsPath);
                List<UserEndpointEntry> valid = SanitizeEndpoints(catalog.Endpoints);
                if (catalog.SchemaVersion == 1 && valid.Count > 0)
                {
                    return valid;
                }

                if (File.Exists(EndpointsPath))
                {
                    LogWarning("Restoring invalid endpoint configuration from the default catalog.");
                }
                List<UserEndpointEntry> defaults = SanitizeEndpoints(_endpointDefaults);
                WriteJson(EndpointsPath, new UserEndpointCatalog { SchemaVersion = 1, Endpoints = defaults });
                return defaults;
            }
        }

        public void SaveUserEndpoints(IEnumerable<UserEndpointEntry> entries)
        {
            List<UserEndpointEntry> valid = SanitizeEndpoints(entries);
            if (valid.Count == 0)
            {
                throw new ArgumentException("Endpoint list cannot be empty.", nameof(entries));
            }
            lock (_fileLock)
            {
                WriteJson(EndpointsPath, new UserEndpointCatalog { SchemaVersion = 1, Endpoints = valid });
            }
        }

        public List<UserEndpointEntry> GetDefaultUserEndpoints()
        {
            lock (_fileLock)
            {
                return SanitizeEndpoints(_endpointDefaults);
            }
        }

        public List<UserEndpointEntry> ResetUserEndpointsToDefault()
        {
            lock (_fileLock)
            {
                List<UserEndpointEntry> defaults = SanitizeEndpoints(_endpointDefaults);
                WriteJson(EndpointsPath, new UserEndpointCatalog { SchemaVersion = 1, Endpoints = defaults });
                return defaults;
            }
        }

        public TofuPinStore LoadTofuPins()
        {
            lock (_fileLock)
            {
                TofuPinStore store = LoadJsonOrDefault<TofuPinStore>(TofuPinsPath);
                store.Pins = new Dictionary<string, TofuPinEntry>(
                    store.Pins ?? new Dictionary<string, TofuPinEntry>(),
                    StringComparer.OrdinalIgnoreCase);
                return store;
            }
        }

        public bool TryGetTofuPin(string hostPort, out TofuPinEntry? entry)
        {
            TofuPinStore store = LoadTofuPins();
            return store.Pins.TryGetValue((hostPort ?? string.Empty).Trim(), out entry) &&
                entry is not null && IsSha256(entry.CertSha256);
        }

        public void SaveTofuPin(string hostPort, string certSha256)
        {
            string key = (hostPort ?? string.Empty).Trim();
            string hex = (certSha256 ?? string.Empty).Trim().ToUpperInvariant();
            if (!Uri.TryCreate("https://" + key, UriKind.Absolute, out Uri? origin) ||
                origin.AbsolutePath != "/" || origin.UserInfo.Length != 0 || origin.Query.Length != 0 ||
                origin.Fragment.Length != 0 || !IsPrivateOrLocalHost(origin.DnsSafeHost) || !IsSha256(hex))
            {
                throw new ArgumentException("Host and certificate SHA-256 are required.");
            }
            if (!AllowsFirstUseTrust(origin.DnsSafeHost))
            {
                throw new ArgumentException("First-use trust needs an IP address or a built-in endpoint host.");
            }
            lock (_fileLock)
            {
                TofuPinStore store = LoadTofuPins();
                string now = DateTime.UtcNow.ToString("O");
                if (store.Pins.TryGetValue(key, out TofuPinEntry? existing) && existing is not null)
                {
                    if (!string.Equals(existing.CertSha256, hex, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException("The existing LAN certificate pin cannot be replaced by first-use approval.");
                    }
                    existing.LastSeenUtc = now;
                }
                else
                {
                    store.Pins[key] = new TofuPinEntry
                    {
                        CertSha256 = hex,
                        FirstSeenUtc = now,
                        LastSeenUtc = now,
                    };
                }
                WriteJson(TofuPinsPath, store);
            }
        }

        /// <summary>
        /// Pins are keyed by the literal host, so single-label, .local and .internal names (LLMNR/mDNS, spoofable) never get
        /// first-use trust unless they are a built-in endpoint. Runs inside the TLS callback: no name lookup here.
        /// </summary>
        public bool AllowsFirstUseTrust(string host)
        {
            string h = host.Trim().Trim('[', ']');
            return IPAddress.TryParse(h, out _) || GetDefaultUserEndpoints().Any(e =>
                Uri.TryCreate(e.BaseUrl, UriKind.Absolute, out Uri? u) && string.Equals(u.DnsSafeHost, h, StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsSha256(string? value) => value is not null && value.Length == 64 && value.All(Uri.IsHexDigit);

        private static List<UserEndpointEntry> SanitizeEndpoints(IEnumerable<UserEndpointEntry>? entries)
        {
            var result = new List<UserEndpointEntry>();
            if (entries is null)
            {
                return result;
            }

            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            int idx = 1;
            foreach (UserEndpointEntry item in entries)
            {
                if (result.Count == MaxUserEndpoints)
                {
                    break;
                }
                if (item is null || !TryNormalizeEndpointOrigin(item.BaseUrl, out string normalizedUrl) || !seenUrls.Add(normalizedUrl))
                {
                    continue;
                }

                string host = Uri.TryCreate(normalizedUrl, UriKind.Absolute, out Uri? u) ? u.Host : string.Empty;
                string kind = IsPrivateOrLocalHost(host) ? "lan" : "tunnel";
                string label = string.IsNullOrWhiteSpace(item.Label) || item.Label.Length > 80 || item.Label.Any(char.IsControl)
                    ? host : item.Label.Trim();
                string id = item.Id?.Trim() ?? string.Empty;
                if (id.Length == 0 || id.Length > 48 ||
                    id.Any(ch => !(ch == '-' || ch == '_' || ch <= 127 && char.IsLetterOrDigit(ch))) || !seenIds.Add(id))
                {
                    do { id = $"custom-{idx++}"; } while (!seenIds.Add(id));
                }
                result.Add(new UserEndpointEntry
                {
                    Id = id,
                    Label = label,
                    BaseUrl = normalizedUrl,
                    Kind = kind,
                    IsDefault = item.IsDefault,
                    ExpectedDeploymentId = item.ExpectedDeploymentId,
                });
            }

            return result;
        }

        private static double ClampWidth(double value, double validMin, double clampMin, double clampMax, double fallback)
        {
            if (double.IsNaN(value) || double.IsInfinity(value) || value < validMin)
            {
                return fallback;
            }
            return Math.Min(Math.Max(value, clampMin), clampMax);
        }

        private void WriteLog(string level, string message)
        {
            try
            {
                Directory.CreateDirectory(LogsDirectory);
                string fileName = $"printwork-{DateTime.UtcNow:yyyyMMdd}.log";
                string fullPath = Path.Combine(LogsDirectory, fileName);
                string line = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:yyyy-MM-ddTHH:mm:ss.fffZ} [{1}] {2}{3}",
                    DateTime.UtcNow,
                    level,
                    message,
                    Environment.NewLine);
                lock (_logLock)
                {
                    File.AppendAllText(fullPath, line, new UTF8Encoding(false));
                }
            }
            catch
            {
                // Logging failure must never crash the desktop client.
            }
        }

        private static readonly byte[] SessionEntropy = Encoding.UTF8.GetBytes("PrintWork.Session.v1");
        private static readonly byte[] DuplicatePendingEntropy = Encoding.UTF8.GetBytes("PrintWork.DuplicatePending.v1");

        public string GetSessionFilePath(string username)
            => Path.Combine(BaseDirectory, $"session_{SanitizeUsernameKey(username)}.dpapi");

        public string GetDuplicatePendingPath(Guid deploymentId, string username)
            => Path.Combine(BaseDirectory, $"duplicate_pending_{ComputeScopeHash(deploymentId, username)}.dpapi");

        public string GetOrdersCachePath(string username)
            => Path.Combine(BaseDirectory, $"orders_cache_{SanitizeUsernameKey(username)}.json");

        public string GetOfflineOutboxPath(string username)
            => Path.Combine(BaseDirectory, $"offline_outbox_{SanitizeUsernameKey(username)}.json");

        public string GetOrdersCachePath(Guid deploymentId, string username)
            => Path.Combine(BaseDirectory, $"orders_cache_{ComputeScopeHash(deploymentId, username)}.json");

        public string GetOfflineOutboxPath(Guid deploymentId, string username)
            => Path.Combine(BaseDirectory, $"offline_outbox_{ComputeScopeHash(deploymentId, username)}.json");

        public string GetSeenAckOutboxPath(Guid deploymentId, string username, string deviceId)
            => Path.Combine(BaseDirectory, $"seen_ack_outbox_{ComputeScopeHash(deploymentId, username.Trim() + "\n" + deviceId)}.json");

        public string GetThumbsCacheDirectory(Guid deploymentId, string username)
            => Path.Combine(BaseDirectory, "thumbs", ComputeScopeHash(deploymentId, username));

        public string GetDefaultThumbsCacheDirectory()
            => Path.Combine(BaseDirectory, "thumbs", "default");

        public bool HasLegacyOfflineOutbox(string username)
            => File.Exists(GetOfflineOutboxPath(username));

        public static string ComputeScopeHash(Guid deploymentId, string username)
        {
            if (deploymentId == Guid.Empty || string.IsNullOrWhiteSpace(username))
            {
                throw new ArgumentException("A verified deployment and canonical username are required.");
            }

            using var sha = SHA256.Create();
            byte[] scope = Encoding.UTF8.GetBytes(deploymentId.ToString("D") + "\n" + username.Trim().ToLowerInvariant());
            return BitConverter.ToString(sha.ComputeHash(scope)).Replace("-", string.Empty).ToLowerInvariant();
        }

        public static string SanitizeUsernameKey(string? username)
        {
            if (string.IsNullOrWhiteSpace(username))
            {
                return "unknown";
            }
            var sb = new StringBuilder(64);
            foreach (char ch in username!.Trim().ToLowerInvariant())
            {
                if (sb.Length >= 64)
                {
                    break;
                }
                if ((ch >= 'a' && ch <= 'z') ||
                    (ch >= '0' && ch <= '9') ||
                    ch == '.' || ch == '_' || ch == '-')
                {
                    sb.Append(ch);
                }
            }
            return sb.Length > 0 ? sb.ToString() : "unknown";
        }

        public static bool TryNormalizeCertPin(
            string? rawHost,
            string? rawSha256,
            out string normalizedHost,
            out string normalizedSha256)
        {
            normalizedHost = string.Empty;
            normalizedSha256 = string.Empty;

            bool emptyHost = string.IsNullOrWhiteSpace(rawHost);
            bool emptySha = string.IsNullOrWhiteSpace(rawSha256);
            if (emptyHost && emptySha)
            {
                return true;
            }
            if (emptyHost || emptySha)
            {
                return false;
            }

            string hostCandidate = rawHost!.Trim();
            if (hostCandidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                hostCandidate = hostCandidate.Substring("https://".Length);
            }
            hostCandidate = hostCandidate.TrimEnd('/');
            if (hostCandidate.Length == 0 || hostCandidate.IndexOf("://", StringComparison.Ordinal) >= 0)
            {
                return false;
            }
            foreach (char ch in hostCandidate)
            {
                if (char.IsWhiteSpace(ch) || ch == '\\')
                {
                    return false;
                }
            }

            if (!Uri.TryCreate("https://" + hostCandidate, UriKind.Absolute, out Uri? parsedHost) ||
                parsedHost is null ||
                parsedHost.AbsolutePath != "/" ||
                !string.IsNullOrEmpty(parsedHost.UserInfo) ||
                !string.IsNullOrEmpty(parsedHost.Query) ||
                !string.IsNullOrEmpty(parsedHost.Fragment) ||
                string.IsNullOrWhiteSpace(parsedHost.Host) ||
                Uri.CheckHostName(parsedHost.Host) == UriHostNameType.Unknown ||
                parsedHost.Host.StartsWith(".", StringComparison.Ordinal) ||
                parsedHost.Host.EndsWith(".", StringComparison.Ordinal))
            {
                return false;
            }

            string[] rawPins = rawSha256!.Trim().Split(',');
            if (rawPins.Length < 1 || rawPins.Length > 2)
            {
                return false;
            }

            var cleanPins = new List<string>(rawPins.Length);
            foreach (string rawPin in rawPins)
            {
                var sb = new StringBuilder(64);
                foreach (char ch in rawPin)
                {
                    if (ch == ':' || char.IsWhiteSpace(ch))
                    {
                        continue;
                    }
                    char upper = char.ToUpperInvariant(ch);
                    bool isHex = (upper >= '0' && upper <= '9') || (upper >= 'A' && upper <= 'F');
                    if (!isHex)
                    {
                        return false;
                    }
                    sb.Append(upper);
                }
                if (sb.Length != 64)
                {
                    return false;
                }
                cleanPins.Add(sb.ToString());
            }

            normalizedHost = parsedHost.Authority.ToLowerInvariant();
            normalizedSha256 = string.Join(",", cleanPins);
            return true;
        }

        public void SavePersistedSession(PersistedSession session)
        {
            string userKey = SanitizeUsernameKey(session.Actor.Username);
            byte[] plainBytes = JsonSerializer.SerializeToUtf8Bytes(session, JsonOptions);
            byte[] protectedBytes = ProtectedData.Protect(plainBytes, SessionEntropy, DataProtectionScope.CurrentUser);
            lock (_fileLock)
            {
                WriteBytesAtomicNoLock(GetSessionFilePath(userKey), protectedBytes);
                if (string.Equals(session.Actor.RoleCode, "operator", StringComparison.Ordinal))
                {
                    WriteBytesAtomicNoLock(LastOperatorSessionPath, Encoding.UTF8.GetBytes(userKey));
                }
            }
        }

        public PersistedSession? LoadPersistedSession(string? username)
        {
            if (string.IsNullOrWhiteSpace(username))
            {
                return null;
            }
            string path = GetSessionFilePath(username!);
            lock (_fileLock)
            {
                if (!File.Exists(path))
                {
                    return null;
                }
                try
                {
                    byte[] protectedBytes = File.ReadAllBytes(path);
                    byte[] plainBytes = ProtectedData.Unprotect(protectedBytes, SessionEntropy, DataProtectionScope.CurrentUser);
                    return JsonSerializer.Deserialize<PersistedSession>(plainBytes, JsonOptions);
                }
                catch
                {
                    return null;
                }
            }
        }

        public PersistedSession? LoadLastOperatorSession()
        {
            string? userKey;
            lock (_fileLock)
            {
                if (!File.Exists(LastOperatorSessionPath))
                {
                    return null;
                }
                try
                {
                    userKey = File.ReadAllText(LastOperatorSessionPath, Encoding.UTF8).Trim();
                }
                catch
                {
                    return null;
                }
            }
            if (string.IsNullOrWhiteSpace(userKey))
            {
                return null;
            }
            PersistedSession? session = LoadPersistedSession(userKey);
            if (session is null ||
                !string.Equals(session.Actor.RoleCode, "operator", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(session.Token))
            {
                return null;
            }
            return session;
        }

        public void ClearPersistedSession(string? username = null)
        {
            lock (_fileLock)
            {
                string? lastUser = null;
                if (File.Exists(LastOperatorSessionPath))
                {
                    try
                    {
                        lastUser = File.ReadAllText(LastOperatorSessionPath, Encoding.UTF8).Trim();
                    }
                    catch
                    {
                        lastUser = null;
                    }
                }

                string? targetKey = !string.IsNullOrWhiteSpace(username)
                    ? SanitizeUsernameKey(username)
                    : lastUser;

                if (!string.IsNullOrWhiteSpace(targetKey))
                {
                    TryDeleteFileNoLock(GetSessionFilePath(targetKey!));
                    if (string.Equals(lastUser, targetKey, StringComparison.Ordinal))
                    {
                        TryDeleteFileNoLock(LastOperatorSessionPath);
                    }
                }
                else if (string.IsNullOrWhiteSpace(username))
                {
                    TryDeleteFileNoLock(LastOperatorSessionPath);
                }
            }
        }

        public void SaveCatalogsCache(CatalogCacheSnapshot snapshot)
            => WriteJson(CatalogsCachePath, snapshot);

        public CatalogCacheSnapshot LoadCatalogsCache()
        {
            CatalogCacheSnapshot snap = LoadJsonOrDefault<CatalogCacheSnapshot>(CatalogsCachePath);
            snap.Printers ??= new List<Contracts.PrinterRecord>();
            snap.Materials ??= new List<Contracts.SimpleCatalogRecord>();
            snap.PostProcesses ??= new List<Contracts.SimpleCatalogRecord>();
            return snap;
        }

        public void SaveOrdersCache(string username, OrdersCacheSnapshot snapshot)
            => WriteJson(GetOrdersCachePath(username), snapshot);

        public OrdersCacheSnapshot LoadOrdersCache(string username)
            => LoadOrdersCacheFrom(GetOrdersCachePath(username));

        public void SaveOrdersCache(Guid deploymentId, string username, OrdersCacheSnapshot snapshot)
            => WriteJson(GetOrdersCachePath(deploymentId, username), snapshot);

        public OrdersCacheSnapshot LoadOrdersCache(Guid deploymentId, string username)
            => LoadOrdersCacheFrom(GetOrdersCachePath(deploymentId, username));

        private OrdersCacheSnapshot LoadOrdersCacheFrom(string path)
        {
            OrdersCacheSnapshot snap = LoadJsonOrDefault<OrdersCacheSnapshot>(path);
            snap.Items ??= new List<Contracts.OrderListItemResponse>();
            snap.CachedOrderDetails ??= new Dictionary<long, Contracts.OrderDetailResponse>();
            return snap;
        }

        public void SaveOfflineOutbox(string username, List<OfflineOutboxItem> items)
            => WriteJson(GetOfflineOutboxPath(username), items);

        public List<OfflineOutboxItem> LoadOfflineOutbox(string username)
            => LoadJsonOrDefault<List<OfflineOutboxItem>>(GetOfflineOutboxPath(username));

        public void SaveOfflineOutbox(Guid deploymentId, string username, List<OfflineOutboxItem> items)
            => WriteBytesDurable(GetOfflineOutboxPath(deploymentId, username), JsonSerializer.SerializeToUtf8Bytes(items, JsonOptions));

        internal static List<OfflineOutboxItem>? DecodeOfflineOutbox(byte[] raw)
            => raw.Length == 0 ? null : JsonSerializer.Deserialize<List<OfflineOutboxItem>>(raw, JsonOptions);

        public List<OfflineOutboxItem> LoadOfflineOutbox(Guid deploymentId, string username)
            => LoadJsonOrDefault<List<OfflineOutboxItem>>(GetOfflineOutboxPath(deploymentId, username));

        /// <summary>
        /// Throws <see cref="DuplicatePendingUnreadableException"/> instead of answering "none": the caller would send the same rows again.
        /// A damaged file is moved aside and its backup tried; without a good backup the scope stays closed until the next start.
        /// </summary>
        public List<DuplicatePendingBatch> LoadPendingDuplicateBatches(Guid deploymentId, string username)
        {
            string path = GetDuplicatePendingPath(deploymentId, username);
            List<DuplicatePendingBatch>? loaded = null;
            lock (_fileLock)
            {
                if (!_lostDuplicatePending.Contains(path))
                {
                    DurableLoadStatus status = ReadBytesDurable(path, raw => (loaded = JsonSerializer.Deserialize<List<DuplicatePendingBatch>>(
                        ProtectedData.Unprotect(raw, DuplicatePendingEntropy, DataProtectionScope.CurrentUser), JsonOptions)) is not null);
                    if (status == DurableLoadStatus.RecoveredFromBackup && loaded is not null)
                    {
                        // The backup is one save older: a batch it calls pending may since have been stopped or settled, so the user decides.
                        foreach (DuplicatePendingBatch batch in loaded)
                        {
                            batch.Status = DuplicatePendingBatch.StatusUncertain;
                            batch.LastError = "duplicate_pending_unreadable";
                        }
                        SavePendingDuplicateBatches(deploymentId, username, loaded);
                    }
                    if (status != DurableLoadStatus.Unreadable)
                    {
                        return loaded ?? new List<DuplicatePendingBatch>();
                    }
                    if (!File.Exists(path))
                    {
                        _lostDuplicatePending.Add(path);
                    }
                }
            }
            throw new DuplicatePendingUnreadableException();
        }

        public void SavePendingDuplicateBatches(Guid deploymentId, string username, List<DuplicatePendingBatch> items)
        {
            string path = GetDuplicatePendingPath(deploymentId, username);
            lock (_fileLock)
            {
                if (items == null || items.Count == 0)
                {
                    // Backup first: left behind alone it would bring settled batches back.
                    TryDeleteFileNoLock(path + ".bak");
                    TryDeleteFileNoLock(path);
                    return;
                }
                string json = JsonSerializer.Serialize(items, JsonOptions);
                byte[] plain = Encoding.UTF8.GetBytes(json);
                byte[] protectedBytes = ProtectedData.Protect(plain, DuplicatePendingEntropy, DataProtectionScope.CurrentUser);
                WriteBytesAtomicFlushedNoLock(path, protectedBytes);
            }
        }

        /// <summary>
        /// Write-through temp file, flushed to disk, then <see cref="File.Replace(string, string, string)"/>
        /// keeping the previous good copy as <c>&lt;path&gt;.bak</c>.
        /// </summary>
        public void WriteBytesDurable(string path, byte[] data)
        {
            lock (_fileLock)
            {
                WriteBytesAtomicFlushedNoLock(path, data);
            }
        }

        /// <summary>
        /// Reads a durable file. A file that is empty or fails <paramref name="accept"/> is renamed to
        /// <c>&lt;path&gt;.corrupt-&lt;utc&gt;</c> and the <c>.bak</c> copy is tried; contents are never logged.
        /// A file another program still holds after a short retry is Unreadable for now: neither moved aside nor replaced by its backup.
        /// </summary>
        public DurableLoadStatus ReadBytesDurable(string path, Func<byte[], bool> accept)
        {
            string backup = path + ".bak";
            lock (_fileLock)
            {
                if (!File.Exists(path) && !File.Exists(backup))
                {
                    return DurableLoadStatus.Missing;
                }
                try
                {
                    if (File.Exists(path))
                    {
                        if (TryAcceptNoLock(path, accept))
                        {
                            return DurableLoadStatus.Loaded;
                        }
                        string quarantine = $"{path}.corrupt-{DateTime.UtcNow:yyyyMMdd'T'HHmmssfff'Z'}";
                        RetryWhileBusy(() => File.Move(path, quarantine));
                        LogWarning($"Unreadable local file moved aside: {Path.GetFileName(quarantine)}");
                    }
                    if (File.Exists(backup) && TryAcceptNoLock(backup, accept))
                    {
                        WriteBytesAtomicFlushedNoLock(path, File.ReadAllBytes(backup));
                        LogWarning($"Local file restored from backup: {Path.GetFileName(path)}");
                        return DurableLoadStatus.RecoveredFromBackup;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    LogWarning($"Local file is held by another program: {Path.GetFileName(path)}");
                    return DurableLoadStatus.Unreadable;
                }
                LogWarning($"Local file and backup are unreadable: {Path.GetFileName(path)}");
                return DurableLoadStatus.Unreadable;
            }
        }

        private static bool TryAcceptNoLock(string path, Func<byte[], bool> accept)
        {
            byte[] raw = Array.Empty<byte>();
            RetryWhileBusy(() => raw = File.ReadAllBytes(path));
            try
            {
                return raw.Length != 0 && accept(raw);
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is CryptographicException ||
                ex is UnauthorizedAccessException || ex is NotSupportedException || ex is ArgumentException)
            {
                return false;
            }
        }

        /// <summary>ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION or ERROR_UNABLE_TO_REMOVE_REPLACED: antivirus or backup holds the file.</summary>
        internal static bool IsBusy(Exception ex) => ex is IOException && (ex.HResult & 0xFFFF) is 32 or 33 or 1175;

        /// <summary>True when another program keeps the file from being read right now.</summary>
        internal static bool IsHeld(string path)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return false;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return IsBusy(ex);
            }
        }

        private static void RetryWhileBusy(Action action)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    action();
                    return;
                }
                catch (IOException ex) when (IsBusy(ex) && attempt < 4)
                {
                    Thread.Sleep(100);
                }
            }
        }

        private void WriteBytesAtomicFlushedNoLock(string path, byte[] data)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? BaseDirectory);
            string tmpPath = $"{path}.tmp.{Guid.NewGuid():N}";
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                fs.Write(data, 0, data.Length);
                fs.Flush(flushToDisk: true);
            }
            try
            {
                if (File.Exists(path))
                {
                    RetryWhileBusy(() => File.Replace(tmpPath, path, path + ".bak"));
                }
                else
                {
                    File.Move(tmpPath, path);
                }
            }
            finally
            {
                TryDeleteFileNoLock(tmpPath);
            }
        }

        private T LoadJsonOrDefault<T>(string path) where T : class, new()
        {
            lock (_fileLock)
            {
                if (!File.Exists(path))
                {
                    return new T();
                }
                try
                {
                    string raw = File.ReadAllText(path, Encoding.UTF8);
                    return JsonSerializer.Deserialize<T>(raw, JsonOptions) ?? new T();
                }
                catch
                {
                    return new T();
                }
            }
        }

        private void WriteJson<T>(string path, T value)
        {
            lock (_fileLock)
            {
                string json = JsonSerializer.Serialize(value, JsonOptions);
                WriteBytesAtomicNoLock(path, Encoding.UTF8.GetBytes(json));
            }
        }

        private void WriteBytesAtomicNoLock(string path, byte[] data)
        {
            Directory.CreateDirectory(BaseDirectory);
            string tmpPath = $"{path}.tmp.{Guid.NewGuid():N}";
            File.WriteAllBytes(tmpPath, data);
            try
            {
                if (File.Exists(path))
                {
                    File.Replace(tmpPath, path, null);
                }
                else
                {
                    File.Move(tmpPath, path);
                }
            }
            finally
            {
                TryDeleteFileNoLock(tmpPath);
            }
        }

        private static void TryDeleteFileNoLock(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Best-effort session file deletion.
            }
        }
    }
}
