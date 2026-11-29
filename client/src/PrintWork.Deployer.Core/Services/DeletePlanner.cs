using System;
using System.Collections.Generic;
using System.Linq;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    public enum DeleteLevel
    {
        Backups = 1,
        Uninstall = 2,
        WipeDatabase = 3,
    }

    public enum DeleteBlockReason
    {
        NothingSelected,
        UnknownBackup,
        LastVerifiedBackup,
        PreUpgradeBackup,
        MissingPreDelete,
    }

    public enum DeleteTarget
    {
        Container,
        Image,
        EnvFile,
        ComposeFile,
        ThumbsCache,
        DatabaseFiles,
        DeploymentId,
    }

    public enum KeepTarget
    {
        DataFolder,
        RoleMappingFile,
        BackupFolder,
        DeployState,
        Secrets,
        Krb5Conf,
        UpdatesFolder,
    }

    [Flags]
    public enum DeleteConfirmation
    {
        None = 0,
        Dialog = 1,
        TypeNasName = 2,
        TypePhrase = 4,
        AcknowledgeSameNas = 8,
    }

    public sealed class DeleteBlock
    {
        public DeleteBlock(DeleteBlockReason reason, string detail)
        {
            Reason = reason;
            Detail = detail;
        }

        public DeleteBlockReason Reason { get; }

        public string Detail { get; }
    }

    /// <summary>What the owner typed or ticked in the danger dialog.</summary>
    public sealed class DeleteConfirmationInput
    {
        public DeleteConfirmationInput(bool dialogConfirmed, string? nasNameTyped, string? phraseTyped, bool acknowledgedSameNas)
        {
            DialogConfirmed = dialogConfirmed;
            NasNameTyped = nasNameTyped;
            PhraseTyped = phraseTyped;
            AcknowledgedSameNas = acknowledgedSameNas;
        }

        public bool DialogConfirmed { get; }

        public string? NasNameTyped { get; }

        public string? PhraseTyped { get; }

        public bool AcknowledgedSameNas { get; }
    }

    public sealed class DeletePlan
    {
        public DeletePlan(
            DeleteLevel level,
            string nasName,
            IReadOnlyList<DeleteBlock> blocks,
            IReadOnlyList<string> backupFilesToDelete,
            IReadOnlyList<DeleteTarget> removes,
            IReadOnlyList<KeepTarget> keeps,
            DeleteConfirmation required)
        {
            Level = level;
            NasName = nasName;
            Blocks = blocks;
            BackupFilesToDelete = backupFilesToDelete;
            Removes = removes;
            Keeps = keeps;
            Required = required;
        }

        public DeleteLevel Level { get; }

        public string NasName { get; }

        public IReadOnlyList<DeleteBlock> Blocks { get; }

        /// <summary>Backup and descriptor file names (level 1 only).</summary>
        public IReadOnlyList<string> BackupFilesToDelete { get; }

        public IReadOnlyList<DeleteTarget> Removes { get; }

        public IReadOnlyList<KeepTarget> Keeps { get; }

        public DeleteConfirmation Required { get; }

        public bool IsBlocked => Blocks.Count > 0;

        public void EnsureAllowed()
        {
            if (IsBlocked)
            {
                throw new DeployerException(DeployerErrorCode.DeleteBlocked, "delete is blocked: " + string.Join(", ", Blocks.Select(b => b.Reason)));
            }
        }

        public bool IsConfirmed(DeleteConfirmationInput input)
        {
            if (IsBlocked)
            {
                return false;
            }

            if ((Required & DeleteConfirmation.Dialog) != 0 && !input.DialogConfirmed)
            {
                return false;
            }

            if ((Required & DeleteConfirmation.TypeNasName) != 0
                && !string.Equals(input.NasNameTyped?.Trim(), NasName, StringComparison.Ordinal))
            {
                return false;
            }

            if ((Required & DeleteConfirmation.TypePhrase) != 0
                && !string.Equals(input.PhraseTyped?.Trim(), DeletePlanner.WipePhrase, StringComparison.Ordinal))
            {
                return false;
            }

            return (Required & DeleteConfirmation.AcknowledgeSameNas) == 0 || input.AcknowledgedSameNas;
        }
    }

    /// <summary>The three delete levels and their blocking rules (design section 5b). Pure functions.</summary>
    public static class DeletePlanner
    {
        /// <summary>Phrase typed for level 3. English on purpose; the dialog text itself lives in resources.</summary>
        public const string WipePhrase = "DELETE DATABASE";

        public static DeletePlan PlanBackupDeletion(IReadOnlyList<BackupEntry> entries, IReadOnlyCollection<string> selectedNames)
        {
            var blocks = new List<DeleteBlock>();
            var files = new List<string>();

            if (selectedNames.Count == 0)
            {
                blocks.Add(new DeleteBlock(DeleteBlockReason.NothingSelected, "no backup selected"));
            }

            var selected = new List<BackupEntry>();
            foreach (string name in selectedNames.Distinct(StringComparer.Ordinal))
            {
                BackupEntry? entry = entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.Ordinal));
                if (entry is null)
                {
                    blocks.Add(new DeleteBlock(DeleteBlockReason.UnknownBackup, name));
                    continue;
                }

                selected.Add(entry);
            }

            if (selected.Any(e => e.IsVerified)
                && entries.Count(e => e.IsVerified) == selected.Count(e => e.IsVerified))
            {
                blocks.Add(new DeleteBlock(DeleteBlockReason.LastVerifiedBackup, "at least one verified backup must remain"));
            }

            IReadOnlyList<BackupEntry> protectedEntries = BackupCatalog.Protected(entries);
            BackupEntry? protectedPreUpgrade = protectedEntries.FirstOrDefault(e => e.Descriptor!.Reason == BackupReason.PreUpgrade);
            if (protectedPreUpgrade is not null && selected.Contains(protectedPreUpgrade))
            {
                blocks.Add(new DeleteBlock(DeleteBlockReason.PreUpgradeBackup, protectedPreUpgrade.Name));
            }

            foreach (BackupEntry entry in selected)
            {
                files.Add(entry.Name);
                files.Add(entry.DescriptorName);
            }

            return new DeletePlan(
                DeleteLevel.Backups, string.Empty, blocks, files, Array.Empty<DeleteTarget>(), Array.Empty<KeepTarget>(), DeleteConfirmation.Dialog);
        }

        public static DeletePlan PlanUninstall(IReadOnlyList<BackupEntry> entries, string nasName) =>
            new DeletePlan(
                DeleteLevel.Uninstall,
                RequireName(nasName),
                RequirePreDelete(entries, null),
                Array.Empty<string>(),
                new[] { DeleteTarget.Container, DeleteTarget.Image, DeleteTarget.EnvFile, DeleteTarget.ComposeFile, DeleteTarget.ThumbsCache },
                AllKeeps(),
                DeleteConfirmation.Dialog | DeleteConfirmation.TypeNasName);

        public static DeletePlan PlanWipeDatabase(IReadOnlyList<BackupEntry> entries, DateTime sessionStartUtc, string nasName) =>
            new DeletePlan(
                DeleteLevel.WipeDatabase,
                RequireName(nasName),
                RequirePreDelete(entries, sessionStartUtc),
                Array.Empty<string>(),
                new[]
                {
                    DeleteTarget.Container, DeleteTarget.Image, DeleteTarget.EnvFile, DeleteTarget.ComposeFile, DeleteTarget.ThumbsCache,
                    DeleteTarget.DatabaseFiles, DeleteTarget.DeploymentId,
                },
                AllKeeps(),
                DeleteConfirmation.Dialog | DeleteConfirmation.TypeNasName | DeleteConfirmation.TypePhrase | DeleteConfirmation.AcknowledgeSameNas);

        private static IReadOnlyList<KeepTarget> AllKeeps() => new[]
        {
            KeepTarget.DataFolder, KeepTarget.RoleMappingFile, KeepTarget.BackupFolder, KeepTarget.DeployState,
            KeepTarget.Secrets, KeepTarget.Krb5Conf, KeepTarget.UpdatesFolder,
        };

        private static string RequireName(string nasName) =>
            string.IsNullOrWhiteSpace(nasName) ? throw new ArgumentException("nasName is required", nameof(nasName)) : nasName;

        /// <summary>Level 2 needs any verified pre-delete backup; level 3 needs one taken in the current session.</summary>
        private static IReadOnlyList<DeleteBlock> RequirePreDelete(IReadOnlyList<BackupEntry> entries, DateTime? sessionStartUtc)
        {
            bool found = entries.Any(e => e.IsVerified
                && e.Descriptor!.Reason == BackupReason.PreDelete
                && (sessionStartUtc is null || e.CreatedUtc >= sessionStartUtc.Value));
            return found
                ? Array.Empty<DeleteBlock>()
                : new[] { new DeleteBlock(DeleteBlockReason.MissingPreDelete, "a verified pre-delete backup is required") };
        }
    }
}
