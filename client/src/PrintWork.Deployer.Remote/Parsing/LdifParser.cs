using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Remote.Parsing
{
    public sealed class LdifValue
    {
        public LdifValue(string text, byte[] bytes, bool isBase64)
        {
            Text = text;
            Bytes = bytes;
            IsBase64 = isBase64;
        }

        public string Text { get; }

        public byte[] Bytes { get; }

        public bool IsBase64 { get; }
    }

    public sealed class LdifEntry
    {
        private readonly Dictionary<string, List<LdifValue>> _attributes;

        public LdifEntry(string dn, Dictionary<string, List<LdifValue>> attributes)
        {
            Dn = dn;
            _attributes = attributes;
        }

        public string Dn { get; }

        public IReadOnlyList<LdifValue> Get(string attribute) =>
            _attributes.TryGetValue(attribute, out List<LdifValue>? v) ? v : (IReadOnlyList<LdifValue>)Array.Empty<LdifValue>();

        public string? First(string attribute) => Get(attribute).Select(v => v.Text).FirstOrDefault();

        /// <summary>SID values as S-1-... text. A value that is neither a binary SID nor SID text is an error, never skipped.</summary>
        public IReadOnlyList<string> Sids(string attribute)
        {
            var result = new List<string>();
            foreach (LdifValue v in Get(attribute))
            {
                string sid = v.IsBase64 ? LdifParser.SidFromBytes(v.Bytes) : v.Text.Trim();
                if (!RoleMappingFile.IsValidSid(sid))
                {
                    throw new DeployerException(DeployerErrorCode.RoleMappingInvalid, "a value of " + attribute + " is not a SID");
                }

                result.Add(sid);
            }

            return result;
        }
    }

    /// <summary>Reads the LDIF text of ldbsearch (line folding, comments, base64 values with ::).</summary>
    public static class LdifParser
    {
        public static IReadOnlyList<LdifEntry> Parse(string text)
        {
            var entries = new List<LdifEntry>();
            string? dn = null;
            Dictionary<string, List<LdifValue>>? attrs = null;

            void Flush()
            {
                if (dn is not null && attrs is not null)
                {
                    entries.Add(new LdifEntry(dn, attrs));
                }

                dn = null;
                attrs = null;
            }

            foreach (string line in Unfold(text ?? string.Empty))
            {
                if (line.Length == 0)
                {
                    Flush();
                    continue;
                }

                if (line[0] == '#')
                {
                    continue;
                }

                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the directory output is not LDIF");
                }

                string name = line.Substring(0, colon);
                LdifValue value = ReadValue(line.Substring(colon + 1));
                if (string.Equals(name, "dn", StringComparison.OrdinalIgnoreCase))
                {
                    Flush();
                    if (value.IsBase64 && !IsStrictUtf8(value.Bytes))
                    {
                        throw new DeployerException(DeployerErrorCode.StepFailed, "the directory output has a name that is not valid text");
                    }

                    dn = value.Text;
                    attrs = new Dictionary<string, List<LdifValue>>(StringComparer.OrdinalIgnoreCase);
                    continue;
                }

                if (attrs is null)
                {
                    // Samba may report other naming contexts between entries. The configured local domain is the only authority.
                    if (string.Equals(name, "ref", StringComparison.OrdinalIgnoreCase) && !value.IsBase64 &&
                        Uri.TryCreate(value.Text, UriKind.Absolute, out Uri? referral) && referral.IsWellFormedOriginalString() &&
                        referral.Host.Length > 0 && referral.UserInfo.Length == 0 && referral.Fragment.Length == 0 &&
                        (referral.Scheme == "ldap" || referral.Scheme == "ldaps"))
                    {
                        continue;
                    }

                    throw new DeployerException(DeployerErrorCode.StepFailed, "the directory output has an attribute outside an entry");
                }

                if (!attrs.TryGetValue(name, out List<LdifValue>? list))
                {
                    list = new List<LdifValue>();
                    attrs[name] = list;
                }

                list.Add(value);
            }

            Flush();
            return entries;
        }

        /// <summary>Binary SID: revision, sub-authority count, 6-byte big-endian authority, then little-endian 32-bit sub-authorities.</summary>
        public static string SidFromBytes(byte[] bytes)
        {
            if (bytes is null || bytes.Length < 8 || bytes[0] != 1 || bytes.Length != 8 + (4 * bytes[1]))
            {
                throw new DeployerException(DeployerErrorCode.RoleMappingInvalid, "a binary SID is malformed");
            }

            long authority = 0;
            for (int i = 2; i < 8; i++)
            {
                authority = (authority << 8) | bytes[i];
            }

            var sb = new StringBuilder("S-1-").Append(authority.ToString(System.Globalization.CultureInfo.InvariantCulture));
            for (int i = 0; i < bytes[1]; i++)
            {
                uint sub = BitConverter.ToUInt32(bytes, 8 + (4 * i));
                if (!BitConverter.IsLittleEndian)
                {
                    sub = (sub >> 24) | ((sub >> 8) & 0xFF00) | ((sub << 8) & 0xFF0000) | (sub << 24);
                }

                sb.Append('-').Append(sub.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            return sb.ToString();
        }

        private static bool IsStrictUtf8(byte[] bytes)
        {
            try
            {
                new UTF8Encoding(false, true).GetString(bytes);
                return true;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        private static LdifValue ReadValue(string afterColon)
        {
            if (afterColon.StartsWith(":", StringComparison.Ordinal))
            {
                string b64 = afterColon.Substring(1).Trim();
                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(b64);
                }
                catch (FormatException)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the directory output has bad base64");
                }

                return new LdifValue(Encoding.UTF8.GetString(bytes), bytes, true);
            }

            string text = afterColon.StartsWith(" ", StringComparison.Ordinal) ? afterColon.Substring(1) : afterColon;
            return new LdifValue(text, Encoding.UTF8.GetBytes(text), false);
        }

        // A line that starts with one space continues the line before it.
        private static IEnumerable<string> Unfold(string text)
        {
            string? current = null;
            foreach (string raw in text.Replace("\r\n", "\n").Split('\n'))
            {
                if (raw.Length > 0 && raw[0] == ' ' && !string.IsNullOrEmpty(current))
                {
                    current += raw.Substring(1);
                    continue;
                }

                if (current is not null)
                {
                    yield return current;
                }

                current = raw;
            }

            if (current is not null)
            {
                yield return current;
            }
        }
    }
}
