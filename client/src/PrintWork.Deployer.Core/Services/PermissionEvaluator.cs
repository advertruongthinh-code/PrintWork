using System;
using System.Collections.Generic;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    public enum FindingKind
    {
        MissingRights,
        ExcessRights,
    }

    public enum FindingSeverity
    {
        Warning,
        Error,
    }

    public sealed class PermissionFinding
    {
        public PermissionFinding(MatrixCell cell, PermissionRights actual, FindingKind kind, FindingSeverity severity)
        {
            Cell = cell;
            Actual = actual;
            Kind = kind;
            Severity = severity;
        }

        public MatrixCell Cell { get; }

        public PermissionRights Actual { get; }

        public FindingKind Kind { get; }

        public FindingSeverity Severity { get; }
    }

    public sealed class PermissionReport
    {
        public PermissionReport(IReadOnlyList<PermissionFinding> findings, IReadOnlyList<PermissionSubject> skippedSubjects, IReadOnlyList<PermissionFolder> untestedFolders)
        {
            Findings = findings;
            SkippedSubjects = skippedSubjects;
            UntestedFolders = untestedFolders;
        }

        public IReadOnlyList<PermissionFinding> Findings { get; }

        /// <summary>Subjects with no SIDs given (for example the design group left empty in W3): not diagnosed.</summary>
        public IReadOnlyList<PermissionSubject> SkippedSubjects { get; }

        /// <summary>Folders the server account was not probed on (for example the probe could not run).</summary>
        public IReadOnlyList<PermissionFolder> UntestedFolders { get; }

        public bool HasErrors
        {
            get
            {
                foreach (PermissionFinding f in Findings)
                {
                    if (f.Severity == FindingSeverity.Error)
                    {
                        return true;
                    }
                }

                return false;
            }
        }
    }

    /// <summary>
    /// Compares what is set on the folders with the standard matrix. Only the server account has a real test result;
    /// everything else is calculated (deny wins, inheritance and nested groups arrive as the caller's SID set) and
    /// can only warn, never block.
    /// </summary>
    public static class PermissionEvaluator
    {
        /// <summary>Rights a subject really has: what the share list gives and what the ACL gives, both after deny.</summary>
        public static PermissionRights Effective(ISet<string> subjectSids, FolderAccessControl control)
        {
            if (subjectSids is null)
            {
                throw new ArgumentNullException(nameof(subjectSids));
            }

            if (control is null)
            {
                throw new ArgumentNullException(nameof(control));
            }

            PermissionRights acl = FolderAccessControl.Level(control.AclEntries, subjectSids);
            if (control.ShareEntries is null)
            {
                return acl;
            }

            return acl & FolderAccessControl.Level(control.ShareEntries, subjectSids);
        }

        public static PermissionReport Diagnose(
            PermissionStandard standard,
            Func<PermissionSubject, ISet<string>?> sidsFor,
            Func<PermissionFolder, FolderAccessControl> controlFor,
            IReadOnlyDictionary<PermissionFolder, PermissionRights>? serverProbe)
        {
            var findings = new List<PermissionFinding>();
            var skipped = new List<PermissionSubject>();
            var untested = new List<PermissionFolder>();
            foreach (MatrixCell cell in standard.Cells)
            {
                PermissionRights actual;
                if (cell.Source == ResultSource.Tested)
                {
                    if (serverProbe is null || !serverProbe.TryGetValue(cell.Folder, out actual))
                    {
                        untested.Add(cell.Folder);
                        continue;
                    }
                }
                else
                {
                    ISet<string>? sids = sidsFor(cell.Subject);
                    if (sids is null || sids.Count == 0)
                    {
                        if (!skipped.Contains(cell.Subject))
                        {
                            skipped.Add(cell.Subject);
                        }

                        continue;
                    }

                    actual = Effective(sids, controlFor(cell.Folder));
                }

                // Only a real probe can block, and only for rights the server needs but lacks; extra rights never block.
                FindingSeverity missingSeverity = cell.Source == ResultSource.Tested ? FindingSeverity.Error : FindingSeverity.Warning;
                if ((cell.Required & ~actual) != PermissionRights.None)
                {
                    findings.Add(new PermissionFinding(cell, actual, FindingKind.MissingRights, missingSeverity));
                }

                if ((actual & ~cell.Expected) != PermissionRights.None)
                {
                    findings.Add(new PermissionFinding(cell, actual, FindingKind.ExcessRights, FindingSeverity.Warning));
                }
            }

            return new PermissionReport(findings, skipped, untested);
        }
    }
}
