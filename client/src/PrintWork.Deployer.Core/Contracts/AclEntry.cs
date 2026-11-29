using System;
using System.Collections.Generic;
using System.Linq;

namespace PrintWork.Deployer.Core.Contracts
{
    [Flags]
    public enum PermissionRights
    {
        None = 0,
        Read = 1,
        Write = 2,
    }

    public enum AclEffect
    {
        Allow,
        Deny,
    }

    /// <summary>One allow or deny line of a share permission list or a folder ACL, by SID.</summary>
    public sealed class AclEntry
    {
        public AclEntry(string principalSid, AclEffect effect, PermissionRights rights, bool inherited)
        {
            PrincipalSid = principalSid ?? throw new ArgumentNullException(nameof(principalSid));
            Effect = effect;
            Rights = rights;
            Inherited = inherited;
        }

        public string PrincipalSid { get; }

        public AclEffect Effect { get; }

        public PermissionRights Rights { get; }

        /// <summary>Informational: inherited lines count exactly like direct ones.</summary>
        public bool Inherited { get; }
    }

    /// <summary>
    /// What is set on one folder: the SMB share list (null when the folder is not shared, for example the data folder)
    /// and the file-system ACL. A subject only gets the rights that both lists give.
    /// </summary>
    public sealed class FolderAccessControl
    {
        public FolderAccessControl(IReadOnlyList<AclEntry>? shareEntries, IReadOnlyList<AclEntry> aclEntries)
        {
            ShareEntries = shareEntries;
            AclEntries = aclEntries ?? throw new ArgumentNullException(nameof(aclEntries));
        }

        public IReadOnlyList<AclEntry>? ShareEntries { get; }

        public IReadOnlyList<AclEntry> AclEntries { get; }

        public static PermissionRights Level(IEnumerable<AclEntry> entries, ISet<string> subjectSids)
        {
            PermissionRights allowed = PermissionRights.None;
            PermissionRights denied = PermissionRights.None;
            // SIDs compare ignoring case whatever comparer the caller's set uses.
            foreach (AclEntry e in entries.Where(x => subjectSids.Any(s => string.Equals(s, x.PrincipalSid, StringComparison.OrdinalIgnoreCase))))
            {
                if (e.Effect == AclEffect.Deny)
                {
                    denied |= e.Rights;
                }
                else
                {
                    allowed |= e.Rights;
                }
            }

            // A deny always wins, whatever the order of the lines.
            return allowed & ~denied;
        }
    }
}
