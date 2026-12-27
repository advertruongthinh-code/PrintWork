using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PrintWork.Deployer.Core.Contracts
{
    public enum PrintWorkRole
    {
        Manager,
        Coordinator,
        Operator,
    }

    public enum MappingEntryKind
    {
        Group,
        User,
    }

    public enum RoleResolutionOutcome
    {
        Resolved,
        Unmapped,
        Conflict,
    }

    public sealed class RoleResolutionResult
    {
        public RoleResolutionResult(RoleResolutionOutcome outcome, PrintWorkRole? role)
        {
            Outcome = outcome;
            Role = role;
        }

        public RoleResolutionOutcome Outcome { get; }

        public PrintWorkRole? Role { get; }
    }

    public sealed class RoleMappingEntry
    {
        public RoleMappingEntry(string sid, MappingEntryKind kind, PrintWorkRole role, string? displayNameSnapshot)
        {
            Sid = sid;
            Kind = kind;
            Role = role;
            DisplayNameSnapshot = displayNameSnapshot;
        }

        public string Sid { get; }

        public MappingEntryKind Kind { get; }

        public PrintWorkRole Role { get; }

        public string? DisplayNameSnapshot { get; }
    }

    /// <summary>One subject whose role changed between two mappings; a null role means it had, or has, no entry.</summary>
    public sealed class RoleMappingDifference
    {
        public RoleMappingDifference(string name, PrintWorkRole? before, PrintWorkRole? now)
        {
            Name = name;
            Before = before;
            Now = now;
        }

        /// <summary>Display name of the current entry, else of the earlier one, else the SID.</summary>
        public string Name { get; }

        public PrintWorkRole? Before { get; }

        public PrintWorkRole? Now { get; }
    }

    /// <summary>
    /// role-mapping.json as the server reads it (server/src/role_mapping.rs). Validation, resolution and the
    /// canonical hash must stay identical to the server; both sides are tested against the same vectors.
    /// </summary>
    public sealed class RoleMappingFile
    {
        public const int SchemaVersion = 1;
        private const int MaxEntries = 4096;
        private const int MaxFileBytes = 1024 * 1024;
        private const int MaxSubAuthorities = 15;
        private const ulong MaxAuthority = (1UL << 48) - 1;

        private RoleMappingFile(IReadOnlyList<RoleMappingEntry> entries)
        {
            Entries = entries;
        }

        /// <summary>Entries sorted by SID in ordinal (byte) order.</summary>
        public IReadOnlyList<RoleMappingEntry> Entries { get; }

        public static RoleMappingFile Parse(string json)
        {
            if (Encoding.UTF8.GetByteCount(json) > MaxFileBytes)
            {
                throw Invalid("role mapping file is too large");
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(json);
            }
            catch (JsonException ex)
            {
                throw Invalid("invalid role mapping json: " + ex.Message);
            }

            using (doc)
            {
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    throw Invalid("role mapping root must be an object");
                }

                bool hasSchema = false;
                JsonElement entriesElement = default;
                bool hasEntries = false;
                var rootNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonProperty p in root.EnumerateObject())
                {
                    if (!rootNames.Add(p.Name))
                    {
                        throw Invalid("duplicate field: " + p.Name);
                    }

                    switch (p.Name)
                    {
                        case "schema_version":
                            hasSchema = true;
                            if (p.Value.ValueKind != JsonValueKind.Number || p.Value.GetRawText() != "1")
                            {
                                throw Invalid("unsupported schema_version");
                            }

                            break;
                        case "updated_utc":
                            if (p.Value.ValueKind != JsonValueKind.String && p.Value.ValueKind != JsonValueKind.Null)
                            {
                                throw Invalid("updated_utc must be a string");
                            }

                            break;
                        case "entries":
                            hasEntries = true;
                            entriesElement = p.Value;
                            break;
                        default:
                            throw Invalid("unknown field: " + p.Name);
                    }
                }

                if (!hasSchema || !hasEntries || entriesElement.ValueKind != JsonValueKind.Array)
                {
                    throw Invalid("schema_version and entries are required");
                }

                if (entriesElement.GetArrayLength() > MaxEntries)
                {
                    throw Invalid("too many role mapping entries");
                }

                var entries = new List<RoleMappingEntry>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonElement item in entriesElement.EnumerateArray())
                {
                    RoleMappingEntry entry = ParseEntry(item);
                    if (!seen.Add(entry.Sid))
                    {
                        throw Invalid("duplicate sid: " + entry.Sid);
                    }

                    entries.Add(entry);
                }

                if (!entries.Any(e => e.Role == PrintWorkRole.Manager))
                {
                    throw Invalid("role mapping must contain at least one manager");
                }

                entries.Sort((a, b) => string.CompareOrdinal(a.Sid, b.Sid));
                return new RoleMappingFile(entries);
            }
        }

        public static bool IsValidSid(string text)
        {
            string[] parts = text.Split('-');
            if (parts.Length < 4 || parts[0] != "S" || parts[1] != "1")
            {
                return false;
            }

            if (!TryDecimal(parts[2], out ulong authority) || authority > MaxAuthority)
            {
                return false;
            }

            int count = parts.Length - 3;
            if (count < 1 || count > MaxSubAuthorities)
            {
                return false;
            }

            for (int i = 3; i < parts.Length; i++)
            {
                if (!TryDecimal(parts[i], out ulong sub) || sub > uint.MaxValue)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Several entries with the same role are valid; two different roles are a conflict.</summary>
        public RoleResolutionResult Resolve(IEnumerable<string> sids)
        {
            PrintWorkRole? found = null;
            foreach (string sid in sids)
            {
                RoleMappingEntry? hit = Entries.FirstOrDefault(e => string.Equals(e.Sid, sid, StringComparison.Ordinal));
                if (hit is null)
                {
                    continue;
                }

                if (found is null)
                {
                    found = hit.Role;
                }
                else if (found.Value != hit.Role)
                {
                    return new RoleResolutionResult(RoleResolutionOutcome.Conflict, null);
                }
            }

            return found is null
                ? new RoleResolutionResult(RoleResolutionOutcome.Unmapped, null)
                : new RoleResolutionResult(RoleResolutionOutcome.Resolved, found);
        }

        /// <summary>The subjects whose role differs in a later mapping, in SID order. A changed label alone is not a difference.</summary>
        public IReadOnlyList<RoleMappingDifference> DifferencesTo(RoleMappingFile now)
        {
            Dictionary<string, RoleMappingEntry> before = Entries.ToDictionary(e => e.Sid, StringComparer.Ordinal);
            Dictionary<string, RoleMappingEntry> after = now.Entries.ToDictionary(e => e.Sid, StringComparer.Ordinal);
            var result = new List<RoleMappingDifference>();
            foreach (string sid in before.Keys.Union(after.Keys).OrderBy(s => s, StringComparer.Ordinal))
            {
                before.TryGetValue(sid, out RoleMappingEntry? old);
                after.TryGetValue(sid, out RoleMappingEntry? current);
                if (old?.Role != current?.Role)
                {
                    result.Add(new RoleMappingDifference(current?.DisplayNameSnapshot ?? old?.DisplayNameSnapshot ?? sid, old?.Role, current?.Role));
                }
            }

            return result;
        }

        /// <summary>
        /// SHA-256 (lowercase hex) of compact JSON with keys schema_version, entries; entry keys sid, kind, role;
        /// entries sorted by SID in byte order; no updated_utc, no display_name_snapshot, no trailing newline.
        /// </summary>
        public string CanonicalHash()
        {
            var sb = new StringBuilder();
            sb.Append("{\"schema_version\":").Append(SchemaVersion.ToString(CultureInfo.InvariantCulture)).Append(",\"entries\":[");
            for (int i = 0; i < Entries.Count; i++)
            {
                RoleMappingEntry e = Entries[i];
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append("{\"sid\":\"").Append(e.Sid)
                    .Append("\",\"kind\":\"").Append(e.Kind == MappingEntryKind.Group ? "group" : "user")
                    .Append("\",\"role\":\"").Append(RoleName(e.Role)).Append("\"}");
            }

            sb.Append("]}");
            using SHA256 sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(new UTF8Encoding(false).GetBytes(sb.ToString()));
            var hex = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash)
            {
                hex.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            }

            return hex.ToString();
        }

        public static string RoleName(PrintWorkRole role) => role switch
        {
            PrintWorkRole.Manager => "manager",
            PrintWorkRole.Coordinator => "coordinator",
            _ => "operator",
        };

        private static RoleMappingEntry ParseEntry(JsonElement item)
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                throw Invalid("entry must be an object");
            }

            string? sid = null;
            string? kind = null;
            string? role = null;
            string? display = null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonProperty p in item.EnumerateObject())
            {
                if (!names.Add(p.Name))
                {
                    throw Invalid("duplicate entry field: " + p.Name);
                }

                switch (p.Name)
                {
                    case "sid":
                        sid = StringValue(p);
                        break;
                    case "kind":
                        kind = StringValue(p);
                        break;
                    case "role":
                        role = StringValue(p);
                        break;
                    case "display_name_snapshot":
                        display = p.Value.ValueKind == JsonValueKind.Null ? null : StringValue(p);
                        break;
                    default:
                        throw Invalid("unknown entry field: " + p.Name);
                }
            }

            if (sid is null || kind is null || role is null)
            {
                throw Invalid("entry needs sid, kind and role");
            }

            if (!IsValidSid(sid))
            {
                throw Invalid("invalid sid: " + sid);
            }

            MappingEntryKind parsedKind = kind switch
            {
                "group" => MappingEntryKind.Group,
                "user" => MappingEntryKind.User,
                _ => throw Invalid("invalid entry kind: " + kind),
            };
            PrintWorkRole parsedRole = role switch
            {
                "manager" => PrintWorkRole.Manager,
                "coordinator" => PrintWorkRole.Coordinator,
                "operator" => PrintWorkRole.Operator,
                _ => throw Invalid("invalid role: " + role),
            };
            return new RoleMappingEntry(sid, parsedKind, parsedRole, display);
        }

        private static string StringValue(JsonProperty p)
        {
            if (p.Value.ValueKind != JsonValueKind.String)
            {
                throw Invalid("field must be a string: " + p.Name);
            }

            return p.Value.GetString() ?? string.Empty;
        }

        private static bool TryDecimal(string text, out ulong value)
        {
            value = 0;
            if (text.Length == 0 || (text.Length > 1 && text[0] == '0') || text.Any(c => c < '0' || c > '9'))
            {
                return false;
            }

            return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        private static DeployerException Invalid(string message) =>
            new DeployerException(DeployerErrorCode.RoleMappingInvalid, message);
    }
}
