using System.Collections.Generic;
using System.Text.RegularExpressions;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Remote.Parsing
{
    /// <summary>One line of synoacltool -get: kind, name, allow or deny, the permission letters and the inheritance flags.</summary>
    public sealed class SynoAclLine
    {
        public SynoAclLine(int index, string kind, string name, AclEffect effect, string permissions, string inheritance,
            int inheritanceLevel = 0)
        {
            Index = index;
            Kind = kind;
            Name = name;
            Effect = effect;
            Permissions = permissions;
            Inheritance = inheritance;
            InheritanceLevel = inheritanceLevel;
        }

        public int Index { get; }

        /// <summary>user, group or everyone.</summary>
        public string Kind { get; }

        public string Name { get; }

        public AclEffect Effect { get; }

        public string Permissions { get; }

        /// <summary>Flags such as fd-- (file and directory inherit); a line with none of them is set directly on the folder.</summary>
        public string Inheritance { get; }

        public int InheritanceLevel { get; }

        public bool InheritOnly => Inheritance.Contains("i");

        public bool IsInherited => InheritanceLevel > 0;

        /// <summary>r (read data) gives Read and w (write data) gives Write.</summary>
        public PermissionRights ToRights()
        {
            PermissionRights r = PermissionRights.None;
            if (Permissions.Contains("r"))
            {
                r |= PermissionRights.Read;
            }

            if (Permissions.Contains("w"))
            {
                r |= PermissionRights.Write;
            }

            return r;
        }
    }

    /// <summary>
    /// Parser for synoacltool -get output. The format here is a SYNTHETIC SAMPLE until Lat 0 captures the real one from the DS923+;
    /// unknown lines are ignored, but a line that looks like an entry and does not parse is an error (a wrong ACL must not read as empty).
    /// </summary>
    public static class SynoAclParser
    {
        private static readonly Regex EntryLine = new Regex(
            @"^\s*\[(?<i>\d+)\]\s+(?<kind>[A-Za-z@]+):(?<name>[^:]*):(?<effect>allow|deny):(?<perm>[A-Za-z-]+):(?<inh>[A-Za-z-]+)(?:\s+\(level:(?<level>\d+)\))?\s*$",
            RegexOptions.CultureInvariant);

        private static readonly Regex Header = new Regex(@"^\s*(Linux|Windows|Synology)\s+ACL\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Multiline);

        private static readonly Regex Candidate = new Regex(@"^\s*\[\d+\]", RegexOptions.CultureInvariant);

        public static IReadOnlyList<SynoAclLine> Parse(string text)
        {
            var result = new List<SynoAclLine>();
            string input = text ?? string.Empty;
            foreach (string raw in input.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (!Candidate.IsMatch(line))
                {
                    continue;
                }

                Match m = EntryLine.Match(line);
                if (!m.Success)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "an ACL line could not be read");
                }

                if (!int.TryParse(m.Groups["i"].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int index))
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "an ACL line has an invalid index");
                }
                int level = 0;
                if (m.Groups["level"].Success && !int.TryParse(m.Groups["level"].Value,
                    System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out level))
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "an ACL line has an invalid inheritance level");
                }

                result.Add(new SynoAclLine(
                    index,
                    m.Groups["kind"].Value,
                    m.Groups["name"].Value,
                    m.Groups["effect"].Value == "deny" ? AclEffect.Deny : AclEffect.Allow,
                    m.Groups["perm"].Value,
                    m.Groups["inh"].Value,
                    level));
            }

            // Text that is not blank but has neither an entry nor a recognised header is an error message, not an empty ACL.
            if (result.Count == 0 && input.Trim().Length > 0 && !Header.IsMatch(input))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the ACL output is not recognised");
            }

            return result;
        }
    }
}
