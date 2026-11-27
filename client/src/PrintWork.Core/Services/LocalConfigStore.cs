using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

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

    public sealed class ClientConfig
    {
        public const string DefaultServerBaseUrl = "https://nas-hq.taila9d995.ts.net";

        public string ServerBaseUrl { get; set; } = DefaultServerBaseUrl;
        public string PinnedCertHost { get; set; } = string.Empty;
        public string PinnedCertSha256 { get; set; } = string.Empty;
        public string DeviceId { get; set; } = LocalConfigStore.SanitizeDeviceId(Environment.MachineName);
        public string WorkshopUncRoot { get; set; } = @"\\192.168.1.10\SanXuat";
        public string OfficeDropzoneUncRoot { get; set; } = @"\\10.0.0.10\XuatFile";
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
        public double DetailPanelWidth { get; set; } = 355.0;
        public Dictionary<string, double> ColumnWidths { get; set; } = new();
        public int ColumnLayoutSchemaVersion { get; set; }
        public Dictionary<string, ColumnLayoutEntry> ColumnLayouts { get; set; } = new();
        public List<RecentPerformerEntry> RecentPerformers { get; set; } = new();
        public bool ShowHorizontalGridLines { get; set; } = true;
        public bool ShowVerticalGridLines { get; set; }
        public RowAlternationMode RowAlternationMode { get; set; } = RowAlternationMode.Zebra;
        public int FrozenColumnCount { get; set; } = 2;
        public WorkshopViewMode WorkshopViewMode { get; set; } = WorkshopViewMode.Cards;
    }

    public sealed class ColumnLayoutEntry
    {
        public double Width { get; set; }
        public int DisplayIndex { get; set; }
        public bool IsVisible { get; set; } = true;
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

    public sealed class LocalConfigStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
        };

        private readonly object _logLock = new();
        private readonly object _fileLock = new();
        private readonly Version _osVersion;
        private ClientConfig? _cachedConfig;

        public LocalConfigStore(string? baseDirectory = null, Version? osVersion = null)
        {
            BaseDirectory = string.IsNullOrWhiteSpace(baseDirectory)
                ? Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PrintWork")
                : baseDirectory!;
            _osVersion = osVersion ?? Environment.OSVersion.Version;
            UpdatesDirectory = Path.Combine(BaseDirectory, "updates");
            LogsDirectory = Path.Combine(BaseDirectory, "logs");
            ConfigPath = Path.Combine(BaseDirectory, "config.json");
            UiPrefsPath = Path.Combine(BaseDirectory, "ui_prefs.json");
            LastOperatorSessionPath = Path.Combine(BaseDirectory, "last_operator_session.txt");
            CatalogsCachePath = Path.Combine(BaseDirectory, "catalogs_cache.json");
            PostProcessIndexPath = Path.Combine(BaseDirectory, "post_process_index.json");
        }

        public string BaseDirectory { get; }
        public string UpdatesDirectory { get; }
        public string LogsDirectory { get; }
        public string ConfigPath { get; }
        public string UiPrefsPath { get; }
        public string LastOperatorSessionPath { get; }
        public string CatalogsCachePath { get; }
        public string PostProcessIndexPath { get; }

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
            prefs.ThemeMode = ThemePolicy.NormalizeThemeMode(prefs.ThemeMode, _osVersion);
            prefs.DropzonePanelWidth = ClampWidth(prefs.DropzonePanelWidth, 160.0, 180.0, 600.0, 260.0);
            prefs.DetailPanelWidth = ClampWidth(prefs.DetailPanelWidth, 240.0, 260.0, 800.0, 360.0);
            prefs.ColumnWidths ??= new Dictionary<string, double>();
            prefs.ColumnLayouts ??= new Dictionary<string, ColumnLayoutEntry>();
            prefs.RecentPerformers ??= new List<RecentPerformerEntry>();
            prefs.FrozenColumnCount = Math.Max(0, Math.Min(3, prefs.FrozenColumnCount));
            return prefs;
        }

        public void SaveUiPreferences(UiPreferences prefs)
        {
            prefs.ThemeMode = ThemePolicy.NormalizeThemeMode(prefs.ThemeMode, _osVersion);
            prefs.DropzonePanelWidth = ClampWidth(prefs.DropzonePanelWidth, 160.0, 180.0, 600.0, 260.0);
            prefs.DetailPanelWidth = ClampWidth(prefs.DetailPanelWidth, 240.0, 260.0, 800.0, 360.0);
            prefs.ColumnWidths ??= new Dictionary<string, double>();
            prefs.ColumnLayouts ??= new Dictionary<string, ColumnLayoutEntry>();
            prefs.RecentPerformers ??= new List<RecentPerformerEntry>();
            prefs.FrozenColumnCount = Math.Max(0, Math.Min(3, prefs.FrozenColumnCount));
            if (prefs.RecentPerformers.Count > 30)
            {
                prefs.RecentPerformers = prefs.RecentPerformers.GetRange(0, 30);
            }
            WriteJson(UiPrefsPath, prefs);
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
            return true;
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
            => WriteJson(GetOfflineOutboxPath(deploymentId, username), items);

        public List<OfflineOutboxItem> LoadOfflineOutbox(Guid deploymentId, string username)
            => LoadJsonOrDefault<List<OfflineOutboxItem>>(GetOfflineOutboxPath(deploymentId, username));

        public List<DuplicatePendingBatch> LoadPendingDuplicateBatches(Guid deploymentId, string username)
        {
            string path = GetDuplicatePendingPath(deploymentId, username);
            lock (_fileLock)
            {
                if (!File.Exists(path))
                {
                    return new List<DuplicatePendingBatch>();
                }
                try
                {
                    byte[] protectedBytes = File.ReadAllBytes(path);
                    byte[] plain = ProtectedData.Unprotect(protectedBytes, DuplicatePendingEntropy, DataProtectionScope.CurrentUser);
                    string json = Encoding.UTF8.GetString(plain);
                    return JsonSerializer.Deserialize<List<DuplicatePendingBatch>>(json, JsonOptions) ?? new List<DuplicatePendingBatch>();
                }
                catch
                {
                    return new List<DuplicatePendingBatch>();
                }
            }
        }

        public void SavePendingDuplicateBatches(Guid deploymentId, string username, List<DuplicatePendingBatch> items)
        {
            string path = GetDuplicatePendingPath(deploymentId, username);
            lock (_fileLock)
            {
                if (items == null || items.Count == 0)
                {
                    TryDeleteFileNoLock(path);
                    return;
                }
                string json = JsonSerializer.Serialize(items, JsonOptions);
                byte[] plain = Encoding.UTF8.GetBytes(json);
                byte[] protectedBytes = ProtectedData.Protect(plain, DuplicatePendingEntropy, DataProtectionScope.CurrentUser);
                WriteBytesAtomicFlushedNoLock(path, protectedBytes);
            }
        }

        private void WriteBytesAtomicFlushedNoLock(string path, byte[] data)
        {
            Directory.CreateDirectory(BaseDirectory);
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
