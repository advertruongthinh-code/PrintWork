using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PrintWork.Core.Contracts;

namespace PrintWork.Core.Services
{
    public enum PortableSwapPhase { None, Staged, OldRenamed, NewMoved, Verified, Done, RolledBack, NeedsIntervention }

    public sealed class PortablePackageInfo
    {
        [JsonPropertyName("version")]
        public string Version { get; set; } = string.Empty;

        [JsonPropertyName("sha256")]
        public string Sha256 { get; set; } = string.Empty;
    }

    /// <summary>Persisted at <c>UpdatesDirectory/&lt;run_id&gt;/journal.json</c>; integrity covered by <see cref="ContentSha256"/>.</summary>
    public sealed class PortableSwapJournal
    {
        [JsonPropertyName("format_version")]
        public int FormatVersion { get; set; } = 1;

        [JsonPropertyName("run_id")]
        public string RunId { get; set; } = string.Empty;

        [JsonPropertyName("target_dir")]
        public string TargetDir { get; set; } = string.Empty;

        [JsonPropertyName("staged_dir")]
        public string StagedDir { get; set; } = string.Empty;

        [JsonPropertyName("backup_dir")]
        public string BackupDir { get; set; } = string.Empty;

        [JsonPropertyName("old_package")]
        public PortablePackageInfo OldPackage { get; set; } = new();

        [JsonPropertyName("new_package")]
        public PortablePackageInfo NewPackage { get; set; } = new();

        [JsonPropertyName("nonce")]
        public string Nonce { get; set; } = string.Empty;

        [JsonPropertyName("intended_phase")]
        public PortableSwapPhase IntendedPhase { get; set; }

        [JsonPropertyName("completed_phase")]
        public PortableSwapPhase CompletedPhase { get; set; }

        [JsonPropertyName("content_sha256")]
        public string ContentSha256 { get; set; } = string.Empty;

        internal string ComputeContentSha256()
        {
            string canonical = string.Join("\n", FormatVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                RunId, TargetDir, StagedDir, BackupDir, OldPackage.Version, OldPackage.Sha256, NewPackage.Version,
                NewPackage.Sha256, Nonce, IntendedPhase.ToString(), CompletedPhase.ToString());
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(canonical))).Replace("-", string.Empty).ToLowerInvariant();
        }
    }

    /// <summary>
    /// Fixed-launcher layout (owner decision 2026-12-25): <c>&lt;install&gt;\PrintWork.exe</c> is never replaced,
    /// <c>current.json</c> names the active <c>app-&lt;version&gt;</c> folder and the previous one for recovery.
    /// Switching versions is one atomic file replace, so there is no window where the target folder is missing.
    /// </summary>
    public static class PortableLayout
    {
        public const string LauncherFileName = "PrintWork.exe";
        public const string CurrentFileName = "current.json";
        public const string AppExeName = "PrintWork.Desktop.exe";
        public const string AppDirPrefix = "app-";

        public sealed class CurrentPointer
        {
            [JsonPropertyName("format_version")]
            public int FormatVersion { get; set; } = 1;

            [JsonPropertyName("current")]
            public string Current { get; set; } = string.Empty;

            [JsonPropertyName("previous")]
            public string? Previous { get; set; }
        }

        public static string AppDirName(string version) => AppDirPrefix + version;

        public static CurrentPointer? ReadCurrent(string installRoot)
        {
            try
            {
                string path = Path.Combine(installRoot, CurrentFileName);
                if (!File.Exists(path))
                {
                    return null;
                }
                CurrentPointer? pointer = JsonSerializer.Deserialize<CurrentPointer>(File.ReadAllBytes(path));
                return pointer is { FormatVersion: 1 } && IsAppDirName(pointer.Current) &&
                    (pointer.Previous is null || IsAppDirName(pointer.Previous)) ? pointer : null;
            }
            catch (Exception ex) when (ex is IOException || ex is JsonException || ex is UnauthorizedAccessException)
            {
                return null;
            }
        }

        /// <summary>Folder the launcher should start: current if complete, else previous, else null (show recovery).</summary>
        public static string? ResolveAppDirectory(string installRoot)
        {
            CurrentPointer? pointer = ReadCurrent(installRoot);
            return pointer is null ? null
                : IsComplete(installRoot, pointer.Current) ? Path.Combine(installRoot, pointer.Current)
                : pointer.Previous is not null && IsComplete(installRoot, pointer.Previous) ? Path.Combine(installRoot, pointer.Previous)
                : null;
        }

        internal static bool IsComplete(string installRoot, string appDir)
            => File.Exists(Path.Combine(installRoot, appDir, AppExeName));

        internal static bool IsAppDirName(string? name)
            => name is not null && name.StartsWith(AppDirPrefix, StringComparison.Ordinal) && name.Length > AppDirPrefix.Length &&
               name.Skip(AppDirPrefix.Length).All(ch => char.IsLetterOrDigit(ch) || ch == '.' || ch == '-' || ch == '+') &&
               !name.Contains("..");
    }

    /// <summary>
    /// Replace and recovery steps of the two-phase Portable update. The handoff process (Desktop
    /// <c>PortableUpdateHandoff</c>) holds <see cref="UpdateLockName"/> and calls <see cref="Apply"/> only after
    /// the parent process has exited; startup calls <see cref="Recover"/> for unfinished runs.
    /// </summary>
    public sealed class PortableSwapService
    {
        public static readonly TimeSpan HandoffTimeout = TimeSpan.FromSeconds(15);
        public static readonly TimeSpan ParentExitTimeout = TimeSpan.FromSeconds(15);
        private static readonly JsonSerializerOptions JournalJson = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) } };

        private readonly LocalConfigStore _store;

        public PortableSwapService(LocalConfigStore store)
        {
            _store = store;
        }

        /// <summary>Test hook: runs after each persisted step to simulate power loss.</summary>
        internal Action<PortableSwapPhase>? AfterStep { get; set; }

        public static string UpdateLockName(string targetDir)
        {
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(NormalizeDir(targetDir).ToLowerInvariant()));
            return @"Local\PrintWorkUpdate_" + BitConverter.ToString(hash, 0, 8).Replace("-", string.Empty);
        }

        public string RunDirectory(string runId) => Path.Combine(_store.UpdatesDirectory, runId);

        public string RecoveryDirectory(string runId) => Path.Combine(RunDirectory(runId), "recovery");

        public PortableSwapJournal BeginRun(string installRoot, PortablePackageInfo oldPackage, PortablePackageInfo newPackage)
        {
            string root = NormalizeDir(installRoot);
            string runId = Guid.NewGuid().ToString("N");
            byte[] nonce = new byte[32];
            using (var rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(nonce);
            }
            string appDir = PortableLayout.AppDirName(newPackage.Version);
            if (!PortableLayout.IsAppDirName(appDir) || Path.GetPathRoot(root) == root)
            {
                throw new ArgumentException("Invalid update target or version.");
            }
            var journal = new PortableSwapJournal
            {
                RunId = runId,
                TargetDir = root,
                StagedDir = Path.Combine(root, $".{appDir}.new-{runId}"),
                BackupDir = Path.Combine(root, $".{appDir}.old-{runId}"),
                OldPackage = oldPackage,
                NewPackage = newPackage,
                Nonce = BitConverter.ToString(nonce).Replace("-", string.Empty).ToLowerInvariant(),
                IntendedPhase = PortableSwapPhase.Staged,
                CompletedPhase = PortableSwapPhase.None,
            };
            Save(journal);
            return journal;
        }

        public string PackagePath(string runId) => Path.Combine(RunDirectory(runId), "package.zip");

        public void SaveManifest(string runId, ReleaseManifestResponse manifest)
            => _store.WriteBytesDurable(Path.Combine(RunDirectory(runId), "manifest.json"), JsonSerializer.SerializeToUtf8Bytes(manifest));

        /// <summary>
        /// Entry for the replacer started with <c>--apply-portable-update --run-id</c>: the target comes from the
        /// verified journal and must equal <paramref name="expectedTargetDir"/> (the parent's folder), never from arguments.
        /// </summary>
        public PortableSwapPhase ApplyRun(string runId, string expectedTargetDir, string? publicKeyXmlOverride = null)
        {
            PortableSwapJournal? journal = Guid.TryParseExact(runId, "N", out _) ? LoadJournal(runId, expectedTargetDir) : null;
            if (journal is null)
            {
                return PortableSwapPhase.NeedsIntervention;
            }
            ReleaseManifestResponse? manifest = null;
            _store.ReadBytesDurable(Path.Combine(RunDirectory(runId), "manifest.json"),
                raw => (manifest = JsonSerializer.Deserialize<ReleaseManifestResponse>(raw)) is not null);
            return manifest is null
                ? Finish(journal, PortableSwapPhase.RolledBack)
                : Apply(journal, PackagePath(runId), manifest, publicKeyXmlOverride);
        }

        /// <summary>Copies the running Desktop folder outside the target so it can finish or undo a run.</summary>
        public string PrepareRecoveryCopy(PortableSwapJournal journal, string currentAppDir)
        {
            string recovery = RecoveryDirectory(journal.RunId);
            CopyDirectory(currentAppDir, recovery);
            return recovery;
        }

        public PortableSwapJournal? LoadJournal(string runId, string expectedTargetDir)
        {
            PortableSwapJournal? journal = null;
            string path = Path.Combine(RunDirectory(runId), "journal.json");
            DurableLoadStatus status = _store.ReadBytesDurable(path, raw =>
                (journal = JsonSerializer.Deserialize<PortableSwapJournal>(raw, JournalJson)) is not null);
            if (status is DurableLoadStatus.Missing or DurableLoadStatus.Unreadable || journal is null)
            {
                return null;
            }

            string root = NormalizeDir(expectedTargetDir);
            bool valid = journal.FormatVersion == 1 && journal.RunId == runId &&
                string.Equals(journal.ContentSha256, journal.ComputeContentSha256(), StringComparison.Ordinal) &&
                string.Equals(journal.TargetDir, root, StringComparison.OrdinalIgnoreCase) &&
                IsHiddenChild(root, journal.StagedDir) && IsHiddenChild(root, journal.BackupDir);
            return valid ? journal : null;
        }

        public IReadOnlyList<PortableSwapJournal> FindRuns(string expectedTargetDir)
        {
            if (!Directory.Exists(_store.UpdatesDirectory))
            {
                return Array.Empty<PortableSwapJournal>();
            }
            return Directory.GetDirectories(_store.UpdatesDirectory)
                .Select(Path.GetFileName)
                .Where(name => name is not null && name.Length == 32 && Guid.TryParseExact(name, "N", out _))
                .Select(name => LoadJournal(name!, expectedTargetDir))
                .OfType<PortableSwapJournal>()
                .ToList();
        }

        /// <summary>Deletes run folders that reached done or rolled_back; keeps needs_intervention.</summary>
        public void CleanupFinishedRuns(string expectedTargetDir)
        {
            foreach (PortableSwapJournal run in FindRuns(expectedTargetDir).Where(run =>
                run.CompletedPhase is PortableSwapPhase.Done or PortableSwapPhase.RolledBack))
            {
                TryDeleteDirectory(RunDirectory(run.RunId));
            }
        }

        /// <summary>True only when the process matches PID and start time and exits within the timeout.</summary>
        public static bool ConfirmParentExited(Process parent, DateTime expectedStartUtc, TimeSpan timeout)
        {
            try
            {
                if (parent.HasExited)
                {
                    return true;
                }
                if (parent.StartTime.ToUniversalTime() != expectedStartUtc)
                {
                    return false;
                }
                return parent.WaitForExit((int)timeout.TotalMilliseconds) && parent.HasExited;
            }
            catch (Exception ex) when (ex is InvalidOperationException || ex is System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Phase 2: re-verifies the signed package, extracts it next to the target, moves it into
        /// <c>app-&lt;version&gt;</c> and switches <c>current.json</c>. Never mixes files of two versions.
        /// </summary>
        public PortableSwapPhase Apply(PortableSwapJournal journal, string packagePath, ReleaseManifestResponse manifest,
            string? publicKeyXmlOverride = null)
        {
            string root = journal.TargetDir;
            string appDir = PortableLayout.AppDirName(journal.NewPackage.Version);
            string finalDir = Path.Combine(root, appDir);
            if (journal.CompletedPhase != PortableSwapPhase.None)
            {
                return journal.CompletedPhase; // a finished or interrupted run is never replaced again; use Recover
            }
            if (!Directory.Exists(root) ||
                !string.Equals(manifest.LatestVersion, journal.NewPackage.Version, StringComparison.Ordinal) ||
                !string.Equals(manifest.Sha256.Trim(), journal.NewPackage.Sha256, StringComparison.OrdinalIgnoreCase) ||
                !UpdateService.VerifyPackageIntegrity(packagePath, manifest.LatestVersion, manifest.Sha256, manifest.Signature,
                    publicKeyXmlOverride))
            {
                return Finish(journal, PortableSwapPhase.RolledBack);
            }

            PortableLayout.CurrentPointer? before = PortableLayout.ReadCurrent(root);
            if (before?.Current == appDir && PortableLayout.IsComplete(root, appDir))
            {
                return Finish(journal, PortableSwapPhase.Done);
            }

            try
            {
                using (var stream = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (!UpdateService.ExtractPortablePackageSafe(stream, journal.StagedDir))
                    {
                        TryDeleteDirectory(journal.StagedDir);
                        return Finish(journal, PortableSwapPhase.RolledBack);
                    }
                }
                Step(journal, PortableSwapPhase.Staged, PortableSwapPhase.NewMoved);

                if (Directory.Exists(finalDir))
                {
                    Directory.Move(finalDir, journal.BackupDir);
                    Step(journal, PortableSwapPhase.OldRenamed, PortableSwapPhase.NewMoved);
                }

                Directory.Move(journal.StagedDir, finalDir);
                Step(journal, PortableSwapPhase.NewMoved, PortableSwapPhase.Verified);
                return SwitchCurrent(journal, before);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _store.LogWarning($"Portable update step failed for run {journal.RunId}: {ex.GetType().Name}");
                return Recover(journal);
            }
        }

        /// <summary>Completes or undoes an interrupted run from its journal; safe to run repeatedly.</summary>
        public PortableSwapPhase Recover(PortableSwapJournal journal)
        {
            string root = journal.TargetDir;
            string appDir = PortableLayout.AppDirName(journal.NewPackage.Version);
            string finalDir = Path.Combine(root, appDir);
            try
            {
                switch (journal.CompletedPhase)
                {
                    case PortableSwapPhase.None:
                    case PortableSwapPhase.Staged:
                        TryDeleteDirectory(journal.StagedDir);
                        return Finish(journal, PortableSwapPhase.RolledBack);
                    case PortableSwapPhase.OldRenamed:
                        if (!Directory.Exists(finalDir) && Directory.Exists(journal.BackupDir))
                        {
                            Directory.Move(journal.BackupDir, finalDir);
                        }
                        TryDeleteDirectory(journal.StagedDir);
                        return Finish(journal, Directory.Exists(finalDir) && !Directory.Exists(journal.BackupDir)
                            ? PortableSwapPhase.RolledBack
                            : PortableSwapPhase.NeedsIntervention);
                    case PortableSwapPhase.NewMoved:
                    case PortableSwapPhase.Verified:
                        if (!PortableLayout.IsComplete(root, appDir))
                        {
                            return Finish(journal, PortableSwapPhase.NeedsIntervention);
                        }
                        PortableLayout.CurrentPointer? pointer = PortableLayout.ReadCurrent(root);
                        return pointer?.Current == appDir ? Finish(journal, PortableSwapPhase.Done) : SwitchCurrent(journal, pointer);
                    default:
                        return journal.CompletedPhase;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _store.LogWarning($"Portable update recovery failed for run {journal.RunId}: {ex.GetType().Name}");
                return Finish(journal, PortableSwapPhase.NeedsIntervention);
            }
        }

        private PortableSwapPhase SwitchCurrent(PortableSwapJournal journal, PortableLayout.CurrentPointer? before)
        {
            string root = journal.TargetDir;
            string appDir = PortableLayout.AppDirName(journal.NewPackage.Version);
            var pointer = new PortableLayout.CurrentPointer
            {
                Current = appDir,
                Previous = before?.Current != appDir ? before?.Current : before?.Previous,
            };
            _store.WriteBytesDurable(Path.Combine(root, PortableLayout.CurrentFileName), JsonSerializer.SerializeToUtf8Bytes(pointer));
            Step(journal, PortableSwapPhase.Verified, PortableSwapPhase.Done);

            // The launcher is never replaced; it is only placed once when an old flat install has none.
            string launcher = Path.Combine(root, PortableLayout.LauncherFileName);
            string shipped = Path.Combine(root, appDir, PortableLayout.LauncherFileName);
            if (!File.Exists(launcher) && File.Exists(shipped))
            {
                File.Copy(shipped, launcher + ".tmp", overwrite: true);
                File.Move(launcher + ".tmp", launcher);
            }

            TryDeleteDirectory(journal.BackupDir);
            foreach (string dir in Directory.GetDirectories(root, PortableLayout.AppDirPrefix + "*"))
            {
                string name = Path.GetFileName(dir);
                if (name != pointer.Current && name != pointer.Previous && PortableLayout.IsAppDirName(name))
                {
                    TryDeleteDirectory(dir);
                }
            }
            return Finish(journal, PortableSwapPhase.Done);
        }

        private void Step(PortableSwapJournal journal, PortableSwapPhase completed, PortableSwapPhase intended)
        {
            journal.CompletedPhase = completed;
            journal.IntendedPhase = intended;
            Save(journal);
            AfterStep?.Invoke(completed);
        }

        private PortableSwapPhase Finish(PortableSwapJournal journal, PortableSwapPhase phase)
        {
            journal.CompletedPhase = phase;
            journal.IntendedPhase = phase;
            Save(journal);
            return phase;
        }

        private void Save(PortableSwapJournal journal)
        {
            journal.ContentSha256 = journal.ComputeContentSha256();
            string dir = RunDirectory(journal.RunId);
            Directory.CreateDirectory(dir);
            _store.WriteBytesDurable(Path.Combine(dir, "journal.json"), JsonSerializer.SerializeToUtf8Bytes(journal, JournalJson));
        }

        private static string NormalizeDir(string dir)
        {
            string full = Path.GetFullPath(dir);
            string? root = Path.GetPathRoot(full);
            return string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
                ? full
                : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static bool IsHiddenChild(string root, string path)
            => string.Equals(Path.GetDirectoryName(path), root, StringComparison.OrdinalIgnoreCase) &&
               Path.GetFileName(path).StartsWith(".", StringComparison.Ordinal);

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (string file in Directory.GetFiles(source))
            {
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
            }
            foreach (string dir in Directory.GetDirectories(source))
            {
                CopyDirectory(dir, Path.Combine(destination, Path.GetFileName(dir)));
            }
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // A locked leftover folder is retried by the next cleanup.
            }
        }
    }
}
