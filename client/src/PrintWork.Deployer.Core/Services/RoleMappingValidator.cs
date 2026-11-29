using System;
using System.Collections.Generic;
using System.Linq;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    public enum RoleMappingIssueCode
    {
        UserConflict,
        UserUnmapped,
        BroadGroup,
        OrphanSid,
        NoResolvableManager,
    }

    public sealed class RoleMappingIssue
    {
        public RoleMappingIssue(RoleMappingIssueCode code, bool isError, string subject, string detail)
        {
            Code = code;
            IsError = isError;
            Subject = subject;
            Detail = detail;
        }

        public RoleMappingIssueCode Code { get; }

        public bool IsError { get; }

        public string Subject { get; }

        public string Detail { get; }
    }

    public sealed class RoleMappingReport
    {
        public RoleMappingReport(IReadOnlyList<RoleMappingIssue> issues)
        {
            Issues = issues;
        }

        public IReadOnlyList<RoleMappingIssue> Issues { get; }

        public bool HasErrors => Issues.Any(i => i.IsError);
    }

    /// <summary>A directory user with the effective SIDs the server would see: objectSid plus tokenGroups.</summary>
    public sealed class DirectoryUser
    {
        public DirectoryUser(string account, IReadOnlyList<string> effectiveSids)
        {
            Account = account;
            EffectiveSids = effectiveSids;
        }

        public string Account { get; }

        public IReadOnlyList<string> EffectiveSids { get; }
    }

    /// <summary>Checks a role mapping against the real directory, using the same resolution as the server.</summary>
    public sealed class RoleMappingValidator
    {
        private static readonly string[] WellKnownBroadSids =
        {
            "S-1-1-0",      // Everyone
            "S-1-5-11",     // Authenticated Users
            "S-1-5-32-545", // BUILTIN\Users
        };

        /// <param name="mapping">The mapping to check.</param>
        /// <param name="users">Directory users with their effective SIDs.</param>
        /// <param name="knownSids">SIDs that exist in the directory now, with display names; null skips orphan checks.</param>
        public RoleMappingReport Analyze(
            RoleMappingFile mapping,
            IEnumerable<DirectoryUser> users,
            IReadOnlyDictionary<string, string>? knownSids)
        {
            var issues = new List<RoleMappingIssue>();

            foreach (DirectoryUser user in users)
            {
                RoleResolutionResult result = mapping.Resolve(user.EffectiveSids);
                if (result.Outcome == RoleResolutionOutcome.Conflict)
                {
                    issues.Add(new RoleMappingIssue(
                        RoleMappingIssueCode.UserConflict, true, user.Account, "matches two different roles; the server rejects this login"));
                }
                else if (result.Outcome == RoleResolutionOutcome.Unmapped)
                {
                    issues.Add(new RoleMappingIssue(
                        RoleMappingIssueCode.UserUnmapped, false, user.Account, "matches no entry; this user cannot log in"));
                }
            }

            foreach (RoleMappingEntry entry in mapping.Entries.Where(e => IsBroad(e.Sid)))
            {
                issues.Add(new RoleMappingIssue(
                    RoleMappingIssueCode.BroadGroup, false, entry.Sid, "a very broad group is mapped; every member of the domain gets this role"));
            }

            if (knownSids is not null)
            {
                bool managerResolvable = false;
                foreach (RoleMappingEntry entry in mapping.Entries)
                {
                    if (knownSids.ContainsKey(entry.Sid))
                    {
                        managerResolvable |= entry.Role == PrintWorkRole.Manager;
                    }
                    else
                    {
                        issues.Add(new RoleMappingIssue(
                            RoleMappingIssueCode.OrphanSid, false, entry.Sid, entry.DisplayNameSnapshot ?? string.Empty));
                    }
                }

                if (!managerResolvable)
                {
                    issues.Add(new RoleMappingIssue(
                        RoleMappingIssueCode.NoResolvableManager, true, string.Empty, "no manager entry resolves in the directory"));
                }
            }

            return new RoleMappingReport(issues);
        }

        private static bool IsBroad(string sid)
        {
            if (WellKnownBroadSids.Contains(sid, StringComparer.Ordinal))
            {
                return true;
            }

            // Domain Users (RID 513) and Domain Guests (RID 514) of any domain.
            return sid.StartsWith("S-1-5-21-", StringComparison.Ordinal)
                && (sid.EndsWith("-513", StringComparison.Ordinal) || sid.EndsWith("-514", StringComparison.Ordinal));
        }
    }
}
