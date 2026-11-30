using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Parsing;
using PrintWork.Deployer.Resources;

namespace PrintWork.Deployer
{
    public sealed partial class DeployerSession
    {
        private async Task<bool> AppendPermissionPreviewAsync(ISshSession ssh, IReadOnlyList<DirectoryChoice> directory,
            IReadOnlyList<DirectoryUser> users, RoleMappingFile mapping, CancellationToken ct)
        {
            var environment = Advanced.Settings;
            var layout = Layout();
            string? designSid = DesignGroup?.Sid;
            var subjects = new List<(DirectoryUser User, PermissionSubject Subject)>();
            bool hasWorkshopSubjects = false;
            foreach (DirectoryUser user in users)
            {
                if (!string.IsNullOrEmpty(designSid) && user.EffectiveSids.Contains(designSid, StringComparer.OrdinalIgnoreCase))
                {
                    subjects.Add((user, PermissionSubject.DesignStaff));
                }

                PrintWorkRole? role = mapping.Resolve(user.EffectiveSids).Role;
                if (role is PrintWorkRole.Manager or PrintWorkRole.Coordinator)
                {
                    subjects.Add((user, PermissionSubject.OfficeStaff));
                }
                else if (role == PrintWorkRole.Operator)
                {
                    hasWorkshopSubjects = true;
                }
            }

            if (subjects.All(subject => subject.Subject != PermissionSubject.DesignStaff))
            {
                PermissionRows.Add(LocExtension.Get("PermissionNoDesignMembers"));
            }
            if (hasWorkshopSubjects)
            {
                PermissionRows.Add(LocExtension.Get("WorkshopRightsNotChecked"));
            }

            var acl = new AclCommands(_caps);
            var shares = new Dictionary<string, SynoShareSnapshot>(StringComparer.OrdinalIgnoreCase);
            var principals = directory.Where(entry => entry.Sid.StartsWith("S-1-5-21-", StringComparison.Ordinal))
                .GroupBy(entry => PrincipalKey(entry.Kind, entry.Account), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Select(entry => entry.Sid).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                    StringComparer.OrdinalIgnoreCase);
            bool hasWarnings = hasWorkshopSubjects;
            foreach (var folder in new[]
            {
                (Kind: PermissionFolder.XuatFile, Path: environment.XuatFileHostDir),
                (Kind: PermissionFolder.SanXuat, Path: environment.SanXuatHostDir),
                (Kind: PermissionFolder.DataAndBackup, Path: layout.DataDir),
                (Kind: PermissionFolder.DataAndBackup, Path: layout.BackupDir),
            })
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var control = await ReadFolderAccessAsync(ssh, acl, shares, folder.Path,
                        environment.NasVolumeRoot, principals, _directoryRealm, _directoryNetbios, ct);
                    int mismatches = AppendPermissionFindings(folder.Kind, folder.Path, control, subjects);
                    if (mismatches == 0 && control.SmbKnown)
                    {
                        PermissionRows.Add(LocExtension.Format("PermissionNoMismatch", folder.Path,
                            subjects.Select(subject => subject.User).Distinct().Count()));
                    }
                    hasWarnings |= mismatches != 0 || !control.SmbKnown;
                }
                catch (DeployerException)
                {
                    hasWarnings = true;
                    PermissionRows.Add(LocExtension.Format("PermissionComparisonUnavailable", folder.Path));
                }
            }

            PermissionRows.Add(LocExtension.Get("PermissionPending"));
            return hasWarnings;
        }

        private int AppendPermissionFindings(PermissionFolder folder, string path,
            (FolderAccessControl Lower, FolderAccessControl Upper, bool SmbKnown) control,
            IReadOnlyList<(DirectoryUser User, PermissionSubject Subject)> subjects)
        {
            int count = 0;
            foreach (var account in subjects.GroupBy(subject => subject.User))
            {
                var effective = new HashSet<string>(account.Key.EffectiveSids, StringComparer.OrdinalIgnoreCase)
                {
                    "S-1-1-0",
                    "S-1-5-11",
                };
                PermissionRights lower = PermissionEvaluator.Effective(effective, control.Lower);
                PermissionRights upper = PermissionEvaluator.Effective(effective, control.Upper);
                PermissionSubject[] roles = account.Select(subject => subject.Subject).Distinct().ToArray();
                PermissionRights expected = PermissionStandard.Default.ExpectedFor(folder, roles);
                PermissionRights missing = PermissionStandard.Default.RequiredFor(folder, roles) & ~upper;
                PermissionRights excess = lower & ~expected;
                if (missing != PermissionRights.None || excess != PermissionRights.None)
                {
                    string subjectNames = string.Join(", ", roles.Select(role => LocExtension.Get("PermissionSubject_" + role)));
                    bool inferred = roles.Any(role => PermissionStandard.Default.Cell(role, folder).Inferred);
                    PermissionRows.Add(LocExtension.Format("PermissionFinding", path, account.Key.Account,
                        subjectNames, RightsLabel(missing), RightsLabel(excess),
                        inferred ? LocExtension.Get("PermissionInferred") : string.Empty));
                    count++;
                }

                if (lower != upper)
                {
                    PermissionRows.Add(LocExtension.Format("PermissionRangeUnknown", path, account.Key.Account));
                    count++;
                }
            }

            return count;
        }

        private async Task<(FolderAccessControl Lower, FolderAccessControl Upper, bool SmbKnown)> ReadFolderAccessAsync(ISshSession ssh, AclCommands acl,
            IDictionary<string, SynoShareSnapshot> shares, string path, string volumeRoot,
            IReadOnlyDictionary<string, string[]> principals, string realm, string? netbios, CancellationToken ct)
        {
            string prefix = volumeRoot + "/";
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
            {
                throw Unavailable();
            }

            string relative = path.Substring(prefix.Length);
            string shareName = relative.Split('/')[0];
            if (shareName.Length == 0 || shareName == "." || shareName == "..")
            {
                throw Unavailable();
            }

            if (!shares.TryGetValue(shareName, out SynoShareSnapshot? share))
            {
                string shareText = await RunTextAsync(ssh, acl.GetShare(shareName), ct);
                share = SynoShareParser.Parse(shareText);
                if (!string.Equals(share.Name, shareName, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(share.Path, prefix + shareName, StringComparison.Ordinal))
                {
                    throw Unavailable();
                }

                shares.Add(shareName, share);
            }

            string aclText = await RunTextAsync(ssh, acl.GetAcl(path), ct);
            IReadOnlyList<SynoAclLine> lines = SynoAclParser.Parse(aclText);
            if (!share.CanCompareSmb)
            {
                PermissionRows.Add(LocExtension.Format("PermissionShareUnknown", path));
            }

            return PermissionBounds(share, lines, principals, realm, netbios);
        }

        private static (FolderAccessControl Lower, FolderAccessControl Upper, bool SmbKnown) PermissionBounds(SynoShareSnapshot share,
            IReadOnlyList<SynoAclLine> lines, IReadOnlyDictionary<string, string[]> principals, string realm, string? netbios)
        {
            if (lines.Count == 0)
            {
                throw Unavailable();
            }

            var minShare = new List<AclEntry>();
            var maxShare = new List<AclEntry>();
            foreach (SynoShareEntry entry in share.CanCompareSmb ? share.Entries : Array.Empty<SynoShareEntry>())
            {
                var principal = ResolvePermissionPrincipal(entry.Name, entry.Kind, principals, realm, netbios);
                AddPermissionBounds(minShare, maxShare, principal, entry.Effect, entry.Rights, false);
            }

            var minAcl = new List<AclEntry>();
            var maxAcl = new List<AclEntry>();
            foreach (SynoAclLine line in lines)
            {
                if (line.InheritOnly)
                {
                    continue;
                }

                (string? Sid, bool Ambiguous) principal = line.Kind.ToLowerInvariant() switch
                {
                    "everyone" => ("S-1-1-0", false),
                    "user" => ResolvePermissionPrincipal(line.Name, MappingEntryKind.User, principals, realm, netbios),
                    "group" => ResolvePermissionPrincipal(line.Name, MappingEntryKind.Group, principals, realm, netbios),
                    _ => (null, true),
                };
                AddPermissionBounds(minAcl, maxAcl, principal, line.Effect, line.ToRights(), line.IsInherited);
            }

            return (new FolderAccessControl(minShare, minAcl), new FolderAccessControl(share.CanCompareSmb ? maxShare : null, maxAcl), share.CanCompareSmb);
        }

        private static void AddPermissionBounds(List<AclEntry> lower, List<AclEntry> upper,
            (string? Sid, bool Ambiguous) principal, AclEffect effect, PermissionRights rights, bool inherited)
        {
            if (principal.Sid is string sid)
            {
                var entry = new AclEntry(sid, effect, rights, inherited);
                lower.Add(entry);
                upper.Add(entry);
            }
            else if (principal.Ambiguous)
            {
                // An unresolved allow can only increase access and an unresolved deny can only decrease it.
                var entry = new AclEntry("S-1-1-0", effect, rights, inherited);
                (effect == AclEffect.Deny ? lower : upper).Add(entry);
            }
        }

        private static (string? Sid, bool Ambiguous) ResolvePermissionPrincipal(string name, MappingEntryKind kind,
            IReadOnlyDictionary<string, string[]> principals, string realm, string? netbios)
        {
            if (RoleMappingFile.IsValidSid(name))
            {
                return name is "S-1-1-0" or "S-1-5-11" || principals.Values.Any(ids => ids.Contains(name, StringComparer.OrdinalIgnoreCase))
                    ? (name, false) : (null, true);
            }

            if (string.Equals(name, "NT AUTHORITY\\Authenticated Users", StringComparison.OrdinalIgnoreCase))
            {
                return ("S-1-5-11", false);
            }

            int separator = name.IndexOf('\\');
            if (separator < 0)
            {
                // A local folder ACE cannot be treated as a domain principal with the same account name.
                return (null, principals.ContainsKey(PrincipalKey(kind, name)) || kind == MappingEntryKind.Group ||
                    string.Equals(name, "everyone", StringComparison.OrdinalIgnoreCase));
            }

            string domain = name.Substring(0, separator);
            string account = name.Substring(separator + 1);
            if (!string.Equals(domain, realm, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(domain, netbios, StringComparison.OrdinalIgnoreCase))
            {
                return (null, true);
            }

            return principals.TryGetValue(PrincipalKey(kind, account), out string[]? ids) && ids.Length == 1
                ? (ids[0], false) : (null, true);
        }

        private static string PrincipalKey(MappingEntryKind kind, string account) => kind + ":" + account;

        private static string RightsLabel(PermissionRights rights) => LocExtension.Get(
            "Permissions_" + (rights == (PermissionRights.Read | PermissionRights.Write) ? "ReadWrite" : rights.ToString()));

        private static DeployerException Unavailable() =>
            new DeployerException(DeployerErrorCode.StepFailed, "the share and folder grants could not be compared reliably");
    }
}
