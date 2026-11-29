using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    /// <summary>
    /// settings.json (hand-editable, so unknown or mistyped fields are rejected) and state.json (last manifest
    /// sequence and payload hash) in the Deployer folder on the admin PC.
    /// </summary>
    public sealed class SettingsStore
    {
        private static readonly Regex RepoRegex = new Regex(@"\A(?!\.{1,2}/)[A-Za-z0-9._-]{1,100}/(?!\.{1,2}\z)[A-Za-z0-9._-]{1,100}\z", RegexOptions.CultureInvariant);
        private static readonly Regex PathRegex = new Regex(@"\A/[A-Za-z0-9._/-]{1,300}\z", RegexOptions.CultureInvariant);
        private static readonly Regex HashRegex = new Regex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

        private readonly string _directory;

        public SettingsStore(string directory)
        {
            _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        }

        public string SettingsPath => Path.Combine(_directory, "settings.json");

        public string StatePath => Path.Combine(_directory, "state.json");

        public DeployerSettings LoadSettings()
        {
            if (!File.Exists(SettingsPath))
            {
                return DeployerSettings.Defaults;
            }

            return ParseSettings(ReadText(SettingsPath), Path.GetFileName(SettingsPath));
        }

        private static DeployerSettings ParseSettings(string text, string fileName)
        {
            using JsonDocument doc = Open(text, fileName);
            bool high = false;
            string repo = DeployerSettings.DefaultGitHubRepo;
            string sam = DeployerSettings.DefaultSamLdbPath;
            var cidrs = new List<string>();
            string? external = null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty p in doc.RootElement.EnumerateObject())
            {
                if (!names.Add(p.Name))
                {
                    throw Invalid("duplicate field: " + p.Name);
                }

                switch (p.Name)
                {
                    case "enable_high_risk_features":
                        if (p.Value.ValueKind != JsonValueKind.True && p.Value.ValueKind != JsonValueKind.False)
                        {
                            throw Invalid("enable_high_risk_features must be true or false");
                        }

                        high = p.Value.GetBoolean();
                        break;
                    case "github_repo":
                        repo = Text(p, RepoRegex);
                        break;
                    case "sam_ldb_path":
                        sam = Text(p, PathRegex);
                        break;
                    case "office_lan_cidrs":
                        if (p.Value.ValueKind != JsonValueKind.Array)
                        {
                            throw Invalid("office_lan_cidrs must be an array");
                        }

                        foreach (JsonElement item in p.Value.EnumerateArray())
                        {
                            string? cidr = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                            if (!LanGuard.TryParseCidr(cidr, out _, out _))
                            {
                                throw Invalid("office_lan_cidrs has an invalid range");
                            }

                            cidrs.Add(cidr!.Trim());
                        }

                        break;
                    case "external_health_url":
                        if (p.Value.ValueKind == JsonValueKind.Null)
                        {
                            break;
                        }

                        string url = Text(p, null);
                        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps)
                        {
                            throw Invalid("external_health_url must be an https URL");
                        }

                        external = url;
                        break;
                    default:
                        throw Invalid("unknown field: " + p.Name);
                }
            }

            return new DeployerSettings(high, repo, sam, cidrs, external);
        }

        public SeenManifest? LoadSeen()
        {
            if (!File.Exists(StatePath))
            {
                return null;
            }

            using JsonDocument doc = Open(ReadText(StatePath), Path.GetFileName(StatePath));
            long? sequence = null;
            string? hash = null;
            var seenNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty p in doc.RootElement.EnumerateObject())
            {
                if (!seenNames.Add(p.Name))
                {
                    throw Invalid("duplicate field: " + p.Name);
                }

                switch (p.Name)
                {
                    case "last_sequence":
                        if (p.Value.ValueKind != JsonValueKind.Number || !p.Value.TryGetInt64(out long seq) || seq < 0)
                        {
                            throw Invalid("last_sequence must be a non-negative integer");
                        }

                        sequence = seq;
                        break;
                    case "last_payload_sha256":
                        hash = Text(p, HashRegex);
                        break;
                    default:
                        throw Invalid("unknown field: " + p.Name);
                }
            }

            if (sequence is null || hash is null)
            {
                throw Invalid("state.json needs last_sequence and last_payload_sha256");
            }

            return new SeenManifest(sequence.Value, hash);
        }

        /// <summary>Stores the manifest that was used; a lower sequence, or the same one with another hash, is a replay.</summary>
        public void RecordManifest(long sequence, string payloadSha256)
        {
            if (sequence < 0 || !HashRegex.IsMatch(payloadSha256 ?? string.Empty))
            {
                throw Invalid("the manifest sequence or hash is not valid");
            }

            SeenManifest? seen = LoadSeen();
            if (seen is not null && (sequence < seen.LastSequence
                || (sequence == seen.LastSequence && !string.Equals(payloadSha256, seen.LastPayloadSha256, StringComparison.Ordinal))))
            {
                throw new DeployerException(DeployerErrorCode.ManifestReplay, "the manifest is older than the last one used");
            }

            string json = "{\n  \"last_sequence\": " + sequence.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ",\n  \"last_payload_sha256\": \"" + payloadSha256 + "\"\n}\n";
            WriteAtomic(StatePath, json);
        }

        public void SaveSettings(DeployerSettings settings)
        {
            using var stream = new MemoryStream();
            using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteBoolean("enable_high_risk_features", settings.EnableHighRiskFeatures);
                w.WriteString("github_repo", settings.GitHubRepo);
                w.WriteString("sam_ldb_path", settings.SamLdbPath);
                w.WriteStartArray("office_lan_cidrs");
                foreach (string c in settings.OfficeLanCidrs)
                {
                    w.WriteStringValue(c);
                }

                w.WriteEndArray();
                if (settings.ExternalHealthUrl is null)
                {
                    w.WriteNull("external_health_url");
                }
                else
                {
                    w.WriteString("external_health_url", settings.ExternalHealthUrl);
                }

                w.WriteEndObject();
            }

            string text = new UTF8Encoding(false).GetString(stream.ToArray()) + "\n";

            // Never save what LoadSettings would refuse: a bad file would block every later start.
            ParseSettings(text, "settings.json");
            WriteAtomic(SettingsPath, text);
        }

        private static string ReadText(string path) => File.ReadAllText(path, Encoding.UTF8);

        private static JsonDocument Open(string text, string fileName)
        {
            try
            {
                JsonDocument doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    doc.Dispose();
                    throw Invalid(fileName + " must be a JSON object");
                }

                return doc;
            }
            catch (JsonException ex)
            {
                throw Invalid(fileName + " is not valid JSON: " + ex.Message);
            }
        }

        private static string Text(JsonProperty p, Regex? pattern)
        {
            if (p.Value.ValueKind != JsonValueKind.String)
            {
                throw Invalid(p.Name + " must be a string");
            }

            string value = p.Value.GetString() ?? string.Empty;
            if (pattern is not null && !pattern.IsMatch(value))
            {
                throw Invalid(p.Name + " has an invalid value");
            }

            return value;
        }

        private void WriteAtomic(string path, string content)
        {
            Directory.CreateDirectory(_directory);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] bytes = new UTF8Encoding(false).GetBytes(content);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }

                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        if (File.Exists(path))
                        {
                            File.Replace(temp, path, null);
                        }
                        else
                        {
                            File.Move(temp, path);
                        }

                        return;
                    }
                    catch (IOException) when (attempt < 4)
                    {
                        // A virus scanner can hold the file for a moment.
                        System.Threading.Thread.Sleep(50 * attempt);
                    }
                }
            }
            finally
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
        }

        private static DeployerException Invalid(string message) =>
            new DeployerException(DeployerErrorCode.SettingsInvalid, message);
    }
}
