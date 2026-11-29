using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Remote
{
    public enum HostKeyStatus
    {
        /// <summary>No key on record: ask the owner (trust on first use).</summary>
        Unknown,

        /// <summary>Same key as on record.</summary>
        Trusted,

        /// <summary>A different key than on record: stop. Never accepted by a click.</summary>
        Changed,
    }

    public sealed class HostKeyCheck
    {
        public HostKeyCheck(HostKeyStatus status, string? recordedFingerprint)
        {
            Status = status;
            RecordedFingerprint = recordedFingerprint;
        }

        public HostKeyStatus Status { get; }

        public string? RecordedFingerprint { get; }
    }

    /// <summary>
    /// known_hosts.json of the Deployer: host and port to key algorithm and SHA256 fingerprint. A damaged file is an error, not
    /// an empty list, so a broken file can never silently turn every host back into "first use".
    /// </summary>
    public sealed class HostKeyStore
    {
        private static readonly Regex FingerprintPattern = new Regex(@"\ASHA256:[A-Za-z0-9+/]{43}\z", RegexOptions.CultureInvariant);
        private static readonly Regex AlgorithmPattern = new Regex(@"\A[a-z0-9@.-]{3,64}\z", RegexOptions.CultureInvariant);
        private static readonly Regex HostPattern = new Regex(@"\A[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?\z", RegexOptions.CultureInvariant);

        private readonly string _path;

        public HostKeyStore(string path)
        {
            _path = path ?? throw new ArgumentNullException(nameof(path));
        }

        public HostKeyCheck Check(string host, int port, string fingerprint)
        {
            RequireFingerprint(fingerprint);
            string key = Key(host, port);
            Dictionary<string, (string Algorithm, string Fingerprint)> all = Load();
            if (!all.TryGetValue(key, out (string Algorithm, string Fingerprint) known))
            {
                return new HostKeyCheck(HostKeyStatus.Unknown, null);
            }

            return string.Equals(known.Fingerprint, fingerprint, StringComparison.Ordinal)
                ? new HostKeyCheck(HostKeyStatus.Trusted, known.Fingerprint)
                : new HostKeyCheck(HostKeyStatus.Changed, known.Fingerprint);
        }

        /// <summary>Records the owner's trust. A different key already on record is never overwritten: the owner must Remove the old entry first.</summary>
        public void Pin(string host, int port, string algorithm, string fingerprint)
        {
            RequireFingerprint(fingerprint);
            if (!AlgorithmPattern.IsMatch(algorithm ?? string.Empty))
            {
                throw new DeployerException(DeployerErrorCode.SettingsInvalid, "key algorithm is not valid");
            }

            string key = Key(host, port);
            Dictionary<string, (string Algorithm, string Fingerprint)> all = Load();
            if (all.TryGetValue(key, out (string Algorithm, string Fingerprint) known)
                && !string.Equals(known.Fingerprint, fingerprint, StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.HostKeyChanged, "a different key is on record for this host");
            }

            all[key] = (algorithm!, fingerprint);
            Save(all);
        }

        public bool Remove(string host, int port)
        {
            Dictionary<string, (string Algorithm, string Fingerprint)> all = Load();
            if (!all.Remove(Key(host, port)))
            {
                return false;
            }

            Save(all);
            return true;
        }

        private static string Key(string host, int port)
        {
            if (host is null || !HostPattern.IsMatch(host) || port < 1 || port > 65535)
            {
                throw new DeployerException(DeployerErrorCode.SettingsInvalid, "host or port is not valid");
            }

            return host.ToLowerInvariant() + ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>A hand-edited key in another spelling would never be looked up, so a changed key could read as first use.</summary>
        private static bool IsCanonicalKey(string name)
        {
            int colon = name.LastIndexOf(':');
            if (colon <= 0 || !int.TryParse(name.Substring(colon + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int port))
            {
                return false;
            }

            return port >= 1 && port <= 65535 && HostPattern.IsMatch(name.Substring(0, colon)) && string.Equals(name, Key(name.Substring(0, colon), port), StringComparison.Ordinal);
        }

        private static void RequireFingerprint(string fingerprint)
        {
            if (fingerprint is null || !FingerprintPattern.IsMatch(fingerprint))
            {
                throw new DeployerException(DeployerErrorCode.SettingsInvalid, "fingerprint must look like SHA256:<base64>");
            }
        }

        private Dictionary<string, (string Algorithm, string Fingerprint)> Load()
        {
            var result = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
            if (!File.Exists(_path))
            {
                return result;
            }

            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(_path, Encoding.UTF8));
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    throw Bad();
                }

                bool sawVersion = false;
                bool sawHosts = false;
                foreach (JsonProperty p in root.EnumerateObject())
                {
                    if (p.Name == "schema_version" && !sawVersion && p.Value.ValueKind == JsonValueKind.Number && p.Value.GetRawText() == "1")
                    {
                        sawVersion = true;
                    }
                    else if (p.Name == "hosts" && !sawHosts && p.Value.ValueKind == JsonValueKind.Object)
                    {
                        sawHosts = true;
                        foreach (JsonProperty h in p.Value.EnumerateObject())
                        {
                            if (!IsCanonicalKey(h.Name) || result.ContainsKey(h.Name) || h.Value.ValueKind != JsonValueKind.Object)
                            {
                                throw Bad();
                            }

                            result[h.Name] = ReadHost(h.Value);
                        }
                    }
                    else
                    {
                        throw Bad();
                    }
                }

                if (!sawVersion || !sawHosts)
                {
                    throw Bad();
                }

                return result;
            }
            catch (JsonException)
            {
                throw Bad();
            }
        }

        private static (string, string) ReadHost(JsonElement e)
        {
            string? alg = null;
            string? fp = null;
            foreach (JsonProperty p in e.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String)
                {
                    throw Bad();
                }

                if (p.Name == "algorithm" && alg is null)
                {
                    alg = p.Value.GetString();
                }
                else if (p.Name == "fingerprint" && fp is null)
                {
                    fp = p.Value.GetString();
                }
                else
                {
                    throw Bad();
                }
            }

            if (alg is null || fp is null || !AlgorithmPattern.IsMatch(alg) || !FingerprintPattern.IsMatch(fp))
            {
                throw Bad();
            }

            return (alg, fp);
        }

        private void Save(Dictionary<string, (string Algorithm, string Fingerprint)> all)
        {
            using var stream = new MemoryStream();
            using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteNumber("schema_version", 1);
                w.WriteStartObject("hosts");
                foreach (KeyValuePair<string, (string Algorithm, string Fingerprint)> kv in new SortedDictionary<string, (string Algorithm, string Fingerprint)>(all, StringComparer.Ordinal))
                {
                    w.WriteStartObject(kv.Key);
                    w.WriteString("algorithm", kv.Value.Algorithm);
                    w.WriteString("fingerprint", kv.Value.Fingerprint);
                    w.WriteEndObject();
                }

                w.WriteEndObject();
                w.WriteEndObject();
            }

            AtomicFile.WriteAllText(_path, new UTF8Encoding(false).GetString(stream.ToArray()) + "\n");
        }

        private static DeployerException Bad() => new DeployerException(DeployerErrorCode.SettingsInvalid, "known_hosts.json is damaged");
    }
}
