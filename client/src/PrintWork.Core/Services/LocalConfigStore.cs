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
        public string ServerBaseUrl { get; set; } = "https://printwork.nas-adver-tt-hq.synology.me";
        public string DeviceKey { get; set; } = string.Empty;
        public string DeviceId { get; set; } = string.Empty;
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
            cfg.ServerBaseUrl = NormalizeBaseUrl(cfg.ServerBaseUrl);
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
            config.ServerBaseUrl = NormalizeBaseUrl(config.ServerBaseUrl);
            WriteJson(ConfigPath, config);
        }

        public UiPreferences LoadUiPreferences()
        {
            UiPreferences prefs = LoadJsonOrDefault<UiPreferences>(UiPrefsPath);
            prefs.ThemeMode = ThemePolicy.NormalizeThemeMode(prefs.ThemeMode, _osVersion);
            if (prefs.DropzonePanelWidth < 160.0)
            {
                prefs.DropzonePanelWidth = 260.0;
            }
            if (prefs.DetailPanelWidth < 240.0)
            {
                prefs.DetailPanelWidth = 360.0;
            }
            prefs.ColumnWidths ??= new Dictionary<string, double>();
            return prefs;
        }

        public void SaveUiPreferences(UiPreferences prefs)
        {
            prefs.ThemeMode = ThemePolicy.NormalizeThemeMode(prefs.ThemeMode, _osVersion);
            WriteJson(UiPrefsPath, prefs);
        }

        public void LogInfo(string message) => WriteLog("INFO", message);
        public void LogWarning(string message) => WriteLog("WARN", message);
        public void LogError(string message) => WriteLog("ERROR", message);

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

        private static string NormalizeBaseUrl(string? raw)
        {
            string val = string.IsNullOrWhiteSpace(raw)
                ? "https://printwork.nas-adver-tt-hq.synology.me"
                : raw!.Trim();
            return val.TrimEnd('/');
        }

        private static T LoadJsonOrDefault<T>(string path) where T : class, new()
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

        private void WriteJson<T>(string path, T value)
        {
            Directory.CreateDirectory(BaseDirectory);
            string json = JsonSerializer.Serialize(value, JsonOptions);
            File.WriteAllText(path, json, new UTF8Encoding(false));
        }
    }
}
