using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Commands;

namespace PrintWork.Deployer.Remote.Parsing
{
    public sealed class SynoShareEntry
    {
        public SynoShareEntry(string name, MappingEntryKind kind, AclEffect effect, PermissionRights rights)
        {
            Name = name;
            Kind = kind;
            Effect = effect;
            Rights = rights;
        }

        public string Name { get; }
        public MappingEntryKind Kind { get; }
        public AclEffect Effect { get; }
        public PermissionRights Rights { get; }
    }

    public sealed class SynoShareSnapshot
    {
        public SynoShareSnapshot(string name, string path, bool canCompareSmb, IReadOnlyList<SynoShareEntry> entries)
        {
            Name = name;
            Path = path;
            CanCompareSmb = canCompareSmb;
            Entries = entries;
        }

        public string Name { get; }
        public string Path { get; }
        public bool CanCompareSmb { get; }
        public IReadOnlyList<SynoShareEntry> Entries { get; }
    }

    public static class SynoShareParser
    {
        private static readonly Regex Field = new Regex(
            @"^\s*(?<key>Name|Path|Deny list|RW list|RO list|WinShare|ACL|Skip smb perm|Permit)\s*\.+\s*\[(?<value>[^\[\]\x00-\x1f]*)\]\s*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex RequiredFieldPrefix = new Regex(
            @"^\s*(?:Name|Path|Deny list|RW list|RO list|WinShare|ACL|Skip smb perm|Permit)\s*\.",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static SynoShareSnapshot Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 128 * 1024)
            {
                throw Invalid();
            }

            string[] lines = text.Split('\n');
            if (!string.Equals(lines.FirstOrDefault(line => !string.IsNullOrWhiteSpace(line))?.Trim(), "SYNOSHARE data dump:", StringComparison.Ordinal))
            {
                throw Invalid();
            }

            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in lines)
            {
                Match match = Field.Match(line);
                if (!match.Success)
                {
                    if (RequiredFieldPrefix.IsMatch(line))
                    {
                        throw Invalid();
                    }

                    continue;
                }

                string key = match.Groups["key"].Value;
                if (values.ContainsKey(key))
                {
                    throw Invalid();
                }

                values.Add(key, match.Groups["value"].Value.Trim());
            }

            string Need(string key) => values.TryGetValue(key, out string? value) ? value : throw Invalid();
            bool Enabled(string key, bool fallback)
            {
                if (!values.TryGetValue(key, out string? value))
                {
                    return fallback;
                }

                if (string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(value, "no", StringComparison.OrdinalIgnoreCase)) return false;
                throw Invalid();
            }

            string name = Arg.Name(Need("Name"), "share");
            string path = Arg.AbsolutePath(Need("Path"), "share path");
            const PermissionRights readWrite = PermissionRights.Read | PermissionRights.Write;
            var entries = new List<SynoShareEntry>();
            Add(entries, Need("Deny list"), AclEffect.Deny, readWrite);
            Add(entries, Need("RW list"), AclEffect.Allow, readWrite);
            Add(entries, Need("RO list"), AclEffect.Allow, PermissionRights.Read);
            bool smb = Enabled("WinShare", false);
            bool acl = Enabled("ACL", false);
            bool skipPermissions = Enabled("Skip smb perm", true);
            bool permitted = Enabled("Permit", false);
            return new SynoShareSnapshot(name, path, smb && acl && !skipPermissions && permitted, entries);
        }

        private static void Add(List<SynoShareEntry> entries, string values, AclEffect effect, PermissionRights rights)
        {
            if (values.Length == 0)
            {
                return;
            }

            foreach (string token in values.Split(','))
            {
                string name = token.Trim();
                bool group = name.StartsWith("@", StringComparison.Ordinal);
                if (group)
                {
                    name = name.Substring(1).Trim();
                }

                if (name.Length == 0 || name.Length > 512 || name.Any(char.IsControl))
                {
                    throw Invalid();
                }

                entries.Add(new SynoShareEntry(name, group ? MappingEntryKind.Group : MappingEntryKind.User, effect, rights));
            }
        }

        private static DeployerException Invalid() =>
            new DeployerException(DeployerErrorCode.StepFailed, "the DSM SMB share output could not be verified");
    }
}
