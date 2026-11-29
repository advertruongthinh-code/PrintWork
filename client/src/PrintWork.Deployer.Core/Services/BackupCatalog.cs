using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    public enum BackupStatus
    {
        /// <summary>Descriptor is valid and agrees with the file name and size and reports integrity ok. The SHA-256 is re-checked on the NAS before any restore.</summary>
        Verified,
        MissingDescriptor,
        InvalidDescriptor,
        DescriptorMismatch,
        IntegrityFailed,
    }

    public sealed class BackupEntry
    {
        public BackupEntry(string name, long size, DateTime createdUtc, BackupDescriptor? descriptor, BackupStatus status)
        {
            Name = name;
            Size = size;
            CreatedUtc = createdUtc;
            Descriptor = descriptor;
            Status = status;
        }

        /// <summary>The .sqlite file name.</summary>
        public string Name { get; }

        public string DescriptorName => BackupCatalog.DescriptorNameFor(Name);

        public long Size { get; }

        /// <summary>Time taken from the file name (the descriptor must agree, or the entry is not verified).</summary>
        public DateTime CreatedUtc { get; }

        public BackupDescriptor? Descriptor { get; }

        public BackupStatus Status { get; }

        public bool IsVerified => Status == BackupStatus.Verified;
    }

    /// <summary>
    /// Reads the backup folder listing. Only files with the printwork-db- prefix belong to the Deployer;
    /// archive/, acl/ and files written by the DSM script are ignored (design section 5b). Pure functions.
    /// </summary>
    public static class BackupCatalog
    {
        public const string Prefix = "printwork-db-";
        public const string TimeFormat = "yyyyMMdd'T'HHmmss'Z'";

        private static readonly Regex NamePattern = new Regex(
            @"\Aprintwork-db-(?<ver>(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-rc\.(0|[1-9][0-9]*))?)-s(?<schema>0|[1-9][0-9]*)-(?<ts>[0-9]{8}T[0-9]{6}Z)\.sqlite\z",
            RegexOptions.CultureInvariant);

        private static readonly Regex StateFolderPattern = new Regex(@"\A[0-9]{8}T[0-9]{6}Z\z", RegexOptions.CultureInvariant);

        public static string BuildName(string appVersion, int schemaVersion, DateTime createdUtc) =>
            Prefix + appVersion + "-s" + schemaVersion.ToString(CultureInfo.InvariantCulture) + "-"
            + createdUtc.ToUniversalTime().ToString(TimeFormat, CultureInfo.InvariantCulture) + ".sqlite";

        /// <summary>The descriptor sits next to the backup and keeps the full backup name plus .json.</summary>
        public static string DescriptorNameFor(string backupName) => backupName + ".json";

        public static IReadOnlyList<BackupEntry> Build(
            IReadOnlyList<RemoteFileInfo> files, IReadOnlyDictionary<string, string> descriptorTexts)
        {
            var entries = new List<BackupEntry>();
            foreach (RemoteFileInfo file in files)
            {
                if (file.IsDirectory)
                {
                    continue;
                }

                Match m = NamePattern.Match(file.Name);
                if (!m.Success)
                {
                    continue;
                }

                if (!DateTime.TryParseExact(
                        m.Groups["ts"].Value,
                        TimeFormat,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out DateTime created))
                {
                    continue;
                }

                entries.Add(Classify(file, m, created, descriptorTexts));
            }

            return entries.OrderByDescending(e => e.CreatedUtc).ThenByDescending(e => e.Name, StringComparer.Ordinal).ToList();
        }

        /// <summary>
        /// Verified backups that retention may delete: everything beyond the newest <paramref name="keep"/>, except the
        /// protected ones. Broken backups are never removed automatically; the owner removes them by name.
        /// </summary>
        public static IReadOnlyList<BackupEntry> PlanRetention(IReadOnlyList<BackupEntry> entries, int keep)
        {
            if (keep < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(keep), "at least one backup must be kept");
            }

            var protectedNames = new HashSet<string>(Protected(entries).Select(e => e.Name), StringComparer.Ordinal);
            return entries
                .Where(e => e.IsVerified)
                .OrderByDescending(e => e.CreatedUtc)
                .ThenByDescending(e => e.Name, StringComparer.Ordinal)
                .Skip(keep)
                .Where(e => !protectedNames.Contains(e.Name))
                .ToList();
        }

        /// <summary>Backups the Deployer must never delete: the newest verified one and the newest verified pre-upgrade one.</summary>
        public static IReadOnlyList<BackupEntry> Protected(IReadOnlyList<BackupEntry> entries)
        {
            var result = new List<BackupEntry>();
            List<BackupEntry> verified = entries.Where(e => e.IsVerified).OrderByDescending(e => e.CreatedUtc).ThenByDescending(e => e.Name, StringComparer.Ordinal).ToList();
            if (verified.Count > 0)
            {
                result.Add(verified[0]);
            }

            BackupEntry? preUpgrade = verified.FirstOrDefault(e => e.Descriptor!.Reason == BackupReason.PreUpgrade);
            if (preUpgrade is not null && !result.Contains(preUpgrade))
            {
                result.Add(preUpgrade);
            }

            return result;
        }

        /// <summary>Timestamped deploy-state folders to delete, keeping the newest <paramref name="keep"/>. Other names are ignored.</summary>
        public static IReadOnlyList<string> DeployStateFoldersToDelete(IReadOnlyList<RemoteFileInfo> entries, int keep)
        {
            if (keep < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(keep), "at least one folder must be kept");
            }

            return entries
                .Where(e => e.IsDirectory && StateFolderPattern.IsMatch(e.Name))
                .Select(e => e.Name)
                .OrderByDescending(n => n, StringComparer.Ordinal)
                .Skip(keep)
                .ToList();
        }

        private static BackupEntry Classify(RemoteFileInfo file, Match name, DateTime created, IReadOnlyDictionary<string, string> descriptorTexts)
        {
            if (!descriptorTexts.TryGetValue(DescriptorNameFor(file.Name), out string? text))
            {
                return new BackupEntry(file.Name, file.Size, created, null, BackupStatus.MissingDescriptor);
            }

            BackupDescriptor descriptor;
            try
            {
                descriptor = BackupDescriptor.Parse(text);
            }
            catch (DeployerException)
            {
                return new BackupEntry(file.Name, file.Size, created, null, BackupStatus.InvalidDescriptor);
            }

            bool matches = string.Equals(descriptor.AppVersion, name.Groups["ver"].Value, StringComparison.Ordinal)
                && descriptor.SchemaVersion.ToString(CultureInfo.InvariantCulture) == name.Groups["schema"].Value
                && descriptor.CreatedUtc == created
                && descriptor.Size == file.Size;
            if (!matches)
            {
                return new BackupEntry(file.Name, file.Size, created, descriptor, BackupStatus.DescriptorMismatch);
            }

            if (!string.Equals(descriptor.IntegrityCheck, "ok", StringComparison.Ordinal))
            {
                return new BackupEntry(file.Name, file.Size, created, descriptor, BackupStatus.IntegrityFailed);
            }

            return new BackupEntry(file.Name, file.Size, created, descriptor, BackupStatus.Verified);
        }
    }
}
