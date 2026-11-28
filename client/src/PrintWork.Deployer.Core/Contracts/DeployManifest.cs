using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PrintWork.Deployer.Core.Contracts
{
    /// <summary>One package line of the signing payload, all fields as the exact text that is signed.</summary>
    public sealed class PayloadPackage
    {
        public PayloadPackage(string name, string size, string sha256, string? maxSchemaVersion)
        {
            Name = name;
            Size = size;
            Sha256 = sha256;
            MaxSchemaVersion = maxSchemaVersion;
        }

        public string Name { get; }

        public string Size { get; }

        public string Sha256 { get; }

        public string? MaxSchemaVersion { get; }
    }

    /// <summary>
    /// Builds the canonical signing payload of deploy-manifest.json (design DC-1). The same rules are
    /// implemented by scripts/release/deploy-manifest-lib.ps1 and checked against shared vectors.
    /// </summary>
    public static class DeployManifestPayload
    {
        public const string DomainTag = "PRINTWORK-DEPLOY-MANIFEST/1";

        // \z, not $: in .NET "$" also matches before a final line feed.
        private static readonly Regex SemVerRegex = new(
            @"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-rc\.(0|[1-9][0-9]*))?\z",
            RegexOptions.CultureInvariant);

        private static readonly Regex NameRegex = new(@"\A[A-Za-z0-9._-]+\z", RegexOptions.CultureInvariant);
        private static readonly Regex NumberRegex = new(@"\A(0|[1-9][0-9]*)\z", RegexOptions.CultureInvariant);
        private static readonly Regex Sha256Regex = new(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

        public static bool IsValidNumber(string text) => NumberRegex.IsMatch(text);

        public static string Build(
            string version,
            string sequence,
            string minDeployerVersion,
            IReadOnlyList<PayloadPackage> packages)
        {
            Require(SemVerRegex.IsMatch(version), "invalid version");
            Require(SemVerRegex.IsMatch(minDeployerVersion), "invalid min_deployer_version");
            Require(NumberRegex.IsMatch(sequence), "invalid sequence");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (PayloadPackage p in packages)
            {
                Require(NameRegex.IsMatch(p.Name), "invalid package name");
                Require(NumberRegex.IsMatch(p.Size), "invalid package size");
                Require(Sha256Regex.IsMatch(p.Sha256), "invalid package sha256");
                Require(p.MaxSchemaVersion is null || NumberRegex.IsMatch(p.MaxSchemaVersion), "invalid max_schema_version");
                Require(seen.Add(p.Name), "duplicate package name");
            }

            var sb = new StringBuilder();
            sb.Append(DomainTag).Append('\n');
            sb.Append("version=").Append(version).Append('\n');
            sb.Append("sequence=").Append(sequence).Append('\n');
            sb.Append("min_deployer_version=").Append(minDeployerVersion).Append('\n');
            foreach (PayloadPackage p in packages.OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                sb.Append("package=").Append(p.Name).Append('|').Append(p.Size).Append('|')
                    .Append(p.Sha256).Append('|').Append(p.MaxSchemaVersion ?? string.Empty).Append('\n');
            }

            return sb.ToString();
        }

        private static void Require(bool condition, string message)
        {
            if (!condition)
            {
                throw new DeployerException(DeployerErrorCode.ManifestInvalid, message);
            }
        }
    }

    public sealed class DeployManifestPackage
    {
        public DeployManifestPackage(string name, long size, string sha256, int? maxSchemaVersion)
        {
            Name = name;
            Size = size;
            Sha256 = sha256;
            MaxSchemaVersion = maxSchemaVersion;
        }

        public string Name { get; }

        public long Size { get; }

        public string Sha256 { get; }

        public int? MaxSchemaVersion { get; }
    }

    /// <summary>Parsed deploy-manifest.json. The signing payload is always rebuilt from these fields.</summary>
    public sealed class DeployManifest
    {
        private DeployManifest(
            string version,
            long sequence,
            string minDeployerVersion,
            IReadOnlyList<DeployManifestPackage> packages,
            string signature)
        {
            Version = version;
            Sequence = sequence;
            MinDeployerVersion = minDeployerVersion;
            Packages = packages;
            Signature = signature;
        }

        public string Version { get; }

        public long Sequence { get; }

        public string MinDeployerVersion { get; }

        public IReadOnlyList<DeployManifestPackage> Packages { get; }

        public string Signature { get; }

        public string BuildSigningPayload()
        {
            var lines = new List<PayloadPackage>(Packages.Count);
            foreach (DeployManifestPackage p in Packages)
            {
                lines.Add(new PayloadPackage(
                    p.Name,
                    p.Size.ToString(CultureInfo.InvariantCulture),
                    p.Sha256,
                    p.MaxSchemaVersion?.ToString(CultureInfo.InvariantCulture)));
            }

            return DeployManifestPayload.Build(
                Version,
                Sequence.ToString(CultureInfo.InvariantCulture),
                MinDeployerVersion,
                lines);
        }

        public DeployManifestPackage? FindPackage(string name) =>
            Packages.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal));

        public static DeployManifest Parse(string json)
        {
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(json);
            }
            catch (JsonException ex)
            {
                throw Invalid("manifest is not valid JSON: " + ex.Message);
            }

            using (doc)
            {
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    throw Invalid("manifest root must be an object");
                }

                if (!string.Equals(IntegerText(root, "schema_version"), "1", StringComparison.Ordinal))
                {
                    throw Invalid("unsupported schema_version");
                }

                string version = StringField(root, "version");
                string minDeployer = StringField(root, "min_deployer_version");
                string sequence = IntegerText(root, "sequence");
                string signature = StringField(root, "signature");

                if (!root.TryGetProperty("packages", out JsonElement pkgs) || pkgs.ValueKind != JsonValueKind.Array)
                {
                    throw Invalid("packages must be an array");
                }

                var packages = new List<DeployManifestPackage>();
                foreach (JsonElement item in pkgs.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        throw Invalid("package entry must be an object");
                    }

                    string size = IntegerText(item, "size");
                    string? max = item.TryGetProperty("max_schema_version", out _)
                        ? IntegerText(item, "max_schema_version")
                        : null;
                    packages.Add(new DeployManifestPackage(
                        StringField(item, "name"),
                        ParseLong(size),
                        StringField(item, "sha256"),
                        max is null ? (int?)null : ParseInt(max)));
                }

                var manifest = new DeployManifest(version, ParseLong(sequence), minDeployer, packages, signature);

                // Validates every field and rejects duplicates; the result is discarded.
                _ = manifest.BuildSigningPayload();
                return manifest;
            }
        }

        private static string StringField(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.String)
            {
                throw Invalid("missing or non-string field: " + name);
            }

            return value.GetString() ?? string.Empty;
        }

        // Accepts only a plain JSON integer token (no fraction, no exponent, no sign, no leading zero).
        private static string IntegerText(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Number)
            {
                throw Invalid("missing or non-numeric field: " + name);
            }

            string raw = value.GetRawText();
            if (!DeployManifestPayload.IsValidNumber(raw))
            {
                throw Invalid("field is not a plain integer: " + name);
            }

            return raw;
        }

        private static long ParseLong(string text) =>
            long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long v)
                ? v
                : throw Invalid("integer out of range");

        private static int ParseInt(string text) =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int v)
                ? v
                : throw Invalid("integer out of range");

        private static DeployerException Invalid(string message) =>
            new DeployerException(DeployerErrorCode.ManifestInvalid, message);
    }

    /// <summary>The highest manifest the Deployer has accepted before (state.json, design DC-6).</summary>
    public sealed class SeenManifest
    {
        public SeenManifest(long lastSequence, string lastPayloadSha256)
        {
            LastSequence = lastSequence;
            LastPayloadSha256 = lastPayloadSha256;
        }

        public long LastSequence { get; }

        public string LastPayloadSha256 { get; }
    }
}
