using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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
        public const string DefaultServerBaseUrl = "https://printwork.nas-adver-tt-hq.synology.me";

        public string ServerBaseUrl { get; set; } = DefaultServerBaseUrl;
        public string DeviceId { get; set; } = LocalConfigStore.SanitizeDeviceId(Environment.MachineName);
        public string WorkshopUncRoot { get; set; } = @"\\192.168.1.10\SanXuat";
        public string EventsTransport { get; set; } = "sse";
        public bool RenderSoftwareOnly { get; set; }
    }

    public sealed class UiPreferences
    {
        public ThemeMode ThemeMode { get; set; } = ThemeMode.Light;
        public bool DropzonePanelOpen { get; set; } = true;
        public double DropzonePanelWidth { get; set; } = 260.0;
        public bool FiltersPanelOpen { get; set; } = true;
        public bool DetailPanelOpen { get; set; } = true;
        public double DetailPanelWidth { get; set; } = 360.0;
        public Dictionary<string, double> ColumnWidths { get; set; } = new();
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
        }

        public string BaseDirectory { get; }
        public string UpdatesDirectory { get; }
        public string LogsDirectory { get; }
        public string ConfigPath { get; }
        public string UiPrefsPath { get; }

        public ClientConfig LoadConfig()
        {
            ClientConfig cfg = LoadJsonOrDefault<ClientConfig>(ConfigPath);
            cfg.ServerBaseUrl = TryNormalizeBaseUrl(cfg.ServerBaseUrl, out string normalizedUrl)
                ? normalizedUrl
                : ClientConfig.DefaultServerBaseUrl;
            cfg.DeviceId = SanitizeDeviceId(string.IsNullOrWhiteSpace(cfg.DeviceId)
                ? Environment.MachineName
                : cfg.DeviceId);
            if (string.IsNullOrWhiteSpace(cfg.WorkshopUncRoot))
            {
                cfg.WorkshopUncRoot = @"\\192.168.1.10\SanXuat";
            }
            if (!string.Equals(cfg.EventsTransport, "ws", StringComparison.OrdinalIgnoreCase))
            {
                cfg.EventsTransport = "sse";
            }
            else
            {
                cfg.EventsTransport = "ws";
            }
            return cfg;
        }

        public void SaveConfig(ClientConfig config)
        {
            if (!TryNormalizeBaseUrl(config.ServerBaseUrl, out string normalizedUrl))
            {
                throw new ArgumentException("ServerBaseUrl must use HTTPS or localhost HTTP.");
            }
            config.ServerBaseUrl = normalizedUrl;
            config.DeviceId = SanitizeDeviceId(string.IsNullOrWhiteSpace(config.DeviceId)
                ? Environment.MachineName
                : config.DeviceId);
            WriteJson(ConfigPath, config);
        }

        public UiPreferences LoadUiPreferences()
        {
            UiPreferences prefs = LoadJsonOrDefault<UiPreferences>(UiPrefsPath);
            prefs.ThemeMode = ThemePolicy.NormalizeThemeMode(prefs.ThemeMode, _osVersion);
            prefs.DropzonePanelWidth = ClampWidth(prefs.DropzonePanelWidth, 160.0, 180.0, 600.0, 260.0);
            prefs.DetailPanelWidth = ClampWidth(prefs.DetailPanelWidth, 240.0, 260.0, 800.0, 360.0);
            prefs.ColumnWidths ??= new Dictionary<string, double>();
            return prefs;
        }

        public void SaveUiPreferences(UiPreferences prefs)
        {
            prefs.ThemeMode = ThemePolicy.NormalizeThemeMode(prefs.ThemeMode, _osVersion);
            prefs.DropzonePanelWidth = ClampWidth(prefs.DropzonePanelWidth, 160.0, 180.0, 600.0, 260.0);
            prefs.DetailPanelWidth = ClampWidth(prefs.DetailPanelWidth, 240.0, 260.0, 800.0, 360.0);
            WriteJson(UiPrefsPath, prefs);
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
                Directory.CreateDirectory(BaseDirectory);
                string json = JsonSerializer.Serialize(value, JsonOptions);
                string tmpPath = $"{path}.tmp.{Guid.NewGuid():N}";
                File.WriteAllText(tmpPath, json, new UTF8Encoding(false));
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
                File.Move(tmpPath, path);
            }
        }
    }
}
