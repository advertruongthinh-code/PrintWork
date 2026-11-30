using System.Collections.Generic;
using System.Text;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Remote.Commands
{
    /// <summary>Commands that read the AD (Samba) on the DS923+. All text arguments are checked; none carries a secret.</summary>
    public sealed class AdCommands
    {
        private readonly RemoteCapabilities _caps;

        public AdCommands(RemoteCapabilities caps)
        {
            _caps = caps ?? throw new System.ArgumentNullException(nameof(caps));
        }

        public RemoteCommand GroupList() => new RemoteCommand(_caps.SambaToolPath, new[] { "group", "list" }, null, _caps.ElevateAdTools);

        public RemoteCommand UserList() => new RemoteCommand(_caps.SambaToolPath, new[] { "user", "list" }, null, _caps.ElevateAdTools);

        public RemoteCommand GroupMembers(string group) =>
            new RemoteCommand(_caps.SambaToolPath, new[] { "group", "listmembers", Arg.Text(group, "group") }, null, _caps.ElevateAdTools);

        /// <summary>All groups with their SID, to fill the role mapping table.</summary>
        public RemoteCommand ListGroups() => Search("(objectClass=group)", "sAMAccountName", "objectSid");

        /// <summary>Every user (and computer) account with its SID, to check the SIDs of a role mapping against the directory.</summary>
        public RemoteCommand ListUsers() => Search("(objectClass=user)", "sAMAccountName", "objectSid");

        public RemoteCommand FindUser(string samAccountName) =>
            Search("(&(objectClass=user)(sAMAccountName=" + LdapFilter.Escape(Arg.Text(samAccountName, "account")) + "))", "distinguishedName", "objectSid");

        public RemoteCommand FindGroup(string samAccountName) =>
            Search("(&(objectClass=group)(sAMAccountName=" + LdapFilter.Escape(Arg.Text(samAccountName, "group")) + "))", "distinguishedName", "objectSid");

        /// <summary>Reads the NetBIOS name assigned by AD for this naming context.</summary>
        public RemoteCommand DomainCrossReference(string baseDn)
        {
            string dn = Arg.Text(baseDn, "domain DN");
            return new RemoteCommand(_caps.LdbSearchPath, new[]
            {
                "-H", Arg.AbsolutePath(_caps.SamLdbPath, "sam.ldb path"),
                "-b", "CN=Partitions,CN=Configuration," + dn, "-s", "one",
                "(&(objectClass=crossRef)(nCName=" + LdapFilter.Escape(dn) + "))", "nETBIOSName",
            }, null, _caps.ElevateAdTools);
        }

        /// <summary>The nested group SIDs the server would see (tokenGroups), read at base scope of the user entry.</summary>
        public RemoteCommand TokenGroups(string userDn) =>
            new RemoteCommand(
                _caps.LdbSearchPath,
                new[] { "-H", Arg.AbsolutePath(_caps.SamLdbPath, "sam.ldb path"), "-b", Arg.Text(userDn, "DN"), "-s", "base", "(objectClass=*)", "tokenGroups", "objectSid" },
                null,
                _caps.ElevateAdTools);

        private RemoteCommand Search(string filter, params string[] attributes)
        {
            var args = new List<string> { "-H", Arg.AbsolutePath(_caps.SamLdbPath, "sam.ldb path"), "-s", "sub", filter };
            args.AddRange(attributes);
            return new RemoteCommand(_caps.LdbSearchPath, args, null, _caps.ElevateAdTools);
        }
    }

    /// <summary>RFC 4515 escaping for a value placed inside an LDAP filter.</summary>
    public static class LdapFilter
    {
        public static string Escape(string value)
        {
            var sb = new StringBuilder(value.Length);
            foreach (char c in value)
            {
                switch (c)
                {
                    case '\\': sb.Append("\\5c"); break;
                    case '*': sb.Append("\\2a"); break;
                    case '(': sb.Append("\\28"); break;
                    case ')': sb.Append("\\29"); break;
                    case '\0': sb.Append("\\00"); break;
                    default: sb.Append(c); break;
                }
            }

            return sb.ToString();
        }
    }
}
