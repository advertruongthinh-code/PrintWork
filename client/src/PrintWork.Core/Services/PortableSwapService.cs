using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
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

        /// <summary>Same pattern as the dependency-free launcher (LauncherTarget); a test keeps the two equal.</summary>
        public const string AppDirPattern = @"^app-\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?(\+[0-9A-Za-z.-]+)?$";

        private static readonly Regex AppDir = new(AppDirPattern, RegexOptions.CultureInvariant);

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

        /// <summary>Reads current.json, falling back to the .bak copy WriteBytesDurable keeps, like the launcher.</summary>
        public static CurrentPointer? ReadCurrent(string installRoot)
        {
            string path = Path.Combine(installRoot, CurrentFileName);
            return ReadPointer(path) ?? ReadPointer(path + ".bak");
        }

        private static CurrentPointer? ReadPointer(string path)
        {
            try
            {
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

        /// <summary>
        /// Folder the launcher should start: the root itself when a flat Desktop unzipped there by hand is strictly newer than
        /// current, else current if complete, else previous, else null (show recovery).
        /// </summary>
        public static string? ResolveAppDirectory(string installRoot)
        {
            CurrentPointer? pointer = ReadCurrent(installRoot);
            return pointer is null ? null
                : IsFlatNewer(installRoot, pointer.Current) ? installRoot
                : IsComplete(installRoot, pointer.Current) ? Path.Combine(installRoot, pointer.Current)
                : pointer.Previous is not null && IsComplete(installRoot, pointer.Previous) ? Path.Combine(installRoot, pointer.Previous)
                : null;
        }

        private static bool IsFlatNewer(string installRoot, string currentAppDir)
        {
            string flat = Path.Combine(installRoot, AppExeName);
            return File.Exists(flat) &&
                PrintWorkSemVer.TryParse((FileVersionInfo.GetVersionInfo(flat).ProductVersion ?? string.Empty).Split('+')[0], out PrintWorkSemVer? candidate) &&
                PrintWorkSemVer.TryParse(currentAppDir.Substring(AppDirPrefix.Length).Split('+')[0], out PrintWorkSemVer? current) &&
                candidate! > current!;
        }

        internal static bool IsComplete(string installRoot, string appDir)
            => File.Exists(Path.Combine(installRoot, appDir, AppExeName));

        internal static bool IsAppDirName(string? name) => name is not null && AppDir.IsMatch(name);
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

        private readonly string _appDir;

        /// <param name="store">Owner of the updates folder.</param>
        /// <param name="appDir">Folder this process runs from; defaults to the running executable's folder.</param>
        public PortableSwapService(LocalConfigStore store, string? appDir = null)
        {
            _store = store;
            _appDir = NormalizeDir(appDir ?? AppDomain.CurrentDomain.BaseDirectory);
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
        /// While another program holds the journal, returns the phase reached; startup recovery continues from the file.
        /// </summary>
        public PortableSwapPhase ApplyRun(string runId, string expectedTargetDir, string? publicKeyXmlOverride = null)
        {
            PortableSwapJournal? journal = Guid.TryParseExact(runId, "N", out _) ? LoadJournal(runId, expectedTargetDir) : null;
            if (journal is null)
            {
                return Guid.TryParseExact(runId, "N", out _) && LocalConfigStore.IsHeld(Path.Combine(RunDirectory(runId), "journal.json"))
                    ? PortableSwapPhase.None
                    : PortableSwapPhase.NeedsIntervention;
            }
            ReleaseManifestResponse? manifest = null;
            _store.ReadBytesDurable(Path.Combine(RunDirectory(runId), "manifest.json"),
                raw => (manifest = JsonSerializer.Deserialize<ReleaseManifestResponse>(raw)) is not null);
            try
            {
                return manifest is null
                    ? Finish(journal, PortableSwapPhase.RolledBack)
                    : Apply(journal, PackagePath(runId), manifest, publicKeyXmlOverride);
            }
            catch (IOException ex) when (LocalConfigStore.IsBusy(ex))
            {
                _store.LogWarning($"Portable update journal is held for run {runId}");
                return journal.CompletedPhase;
            }
        }

        /// <summary>
        /// Copies only the running Desktop's own files (.exe, .dll, .config, also in plain subfolders) outside the target
        /// so it can finish or undo a run; null when the copy does not match byte for byte.
        /// </summary>
        public string? PrepareRecoveryCopy(PortableSwapJournal journal, string currentAppDir)
        {
            string recovery = RecoveryDirectory(journal.RunId);
            CopyAppFiles(currentAppDir, recovery);
            bool same = File.Exists(Path.Combine(recovery, PortableLayout.AppExeName)) &&
                Directory.GetFiles(recovery, "*", SearchOption.AllDirectories).All(copy => string.Equals(
                    UpdateService.ComputeFileSha256Hex(copy),
                    UpdateService.ComputeFileSha256Hex(Path.Combine(currentAppDir, copy.Substring(recovery.Length + 1))),
                    StringComparison.Ordinal));
            return same ? recovery : null;
        }

        /// <summary>
        /// A target must carry a PrintWork marker (flat Desktop exe or current.json), or be the existing root named by the verified
        /// journal of the recovery copy this process runs from. It must not hold, or sit inside, the data or updates folder,
        /// also when one of them is a junction or symlink into it.
        /// </summary>
        public bool IsSafeTarget(string installRoot)
        {
            string root = RealPath(installRoot);
            if (string.Equals(Path.GetPathRoot(root), root, StringComparison.OrdinalIgnoreCase) ||
                (!File.Exists(Path.Combine(installRoot, PortableLayout.AppExeName)) && PortableLayout.ReadCurrent(installRoot) is null &&
                    !(Directory.Exists(installRoot) && string.Equals(LoadRecoveryJournal(_appDir)?.TargetDir, NormalizeDir(installRoot), StringComparison.OrdinalIgnoreCase))))
            {
                return false;
            }
            string data = RealPath(_store.BaseDirectory);
            return !IsInside(data, root) && !IsInside(RealPath(_store.UpdatesDirectory), root) && !IsInside(root, data);
        }

        /// <summary>The install a Desktop in <paramref name="appDir"/> serves; a recovery copy serves the root in its verified journal.</summary>
        public string InstallRootOf(string appDir) => LoadRecoveryJournal(appDir)?.TargetDir ?? UpdateService.FindInstallRoot(appDir);

        /// <summary>The run whose recovery copy runs from <paramref name="appDir"/>; the target comes from its verified journal.</summary>
        public PortableSwapJournal? LoadRecoveryJournal(string appDir)
        {
            string dir = NormalizeDir(appDir);
            string? runId = Path.GetFileName(Path.GetDirectoryName(dir));
            if (runId is null || !Guid.TryParseExact(runId, "N", out _) ||
                !string.Equals(dir, NormalizeDir(RecoveryDirectory(runId)), StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            PortableSwapJournal? raw = null;
            _store.ReadBytesDurable(Path.Combine(RunDirectory(runId), "journal.json"),
                bytes => (raw = JsonSerializer.Deserialize<PortableSwapJournal>(bytes, JournalJson)) is not null);
            try
            {
                return raw is null || raw.TargetDir.Length == 0 ? null : LoadJournal(runId, raw.TargetDir);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                return null;
            }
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

        /// <summary>
        /// Deletes run folders that reached done or rolled_back; keeps needs_intervention and the run this process runs from.
        /// The journal goes last: without it a folder with a locked file would never be found again.
        /// </summary>
        public void CleanupFinishedRuns(string expectedTargetDir)
        {
            foreach (PortableSwapJournal run in FindRuns(expectedTargetDir).Where(run =>
                run.CompletedPhase is PortableSwapPhase.Done or PortableSwapPhase.RolledBack &&
                !string.Equals(NormalizeDir(RecoveryDirectory(run.RunId)), _appDir, StringComparison.OrdinalIgnoreCase)))
            {
                string dir = RunDirectory(run.RunId);
                try
                {
                    if (Directory.Exists(RecoveryDirectory(run.RunId)))
                    {
                        Directory.Delete(RecoveryDirectory(run.RunId), recursive: true);
                    }
                    foreach (string file in Directory.GetFiles(dir).Where(file => !Path.GetFileName(file).StartsWith("journal.json", StringComparison.Ordinal)))
                    {
                        File.Delete(file);
                    }
                    Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    _store.LogWarning($"Finished update run kept because it is in use: {run.RunId}");
                }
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
            if (!Directory.Exists(root) || !IsSafeTarget(root))
            {
                return Finish(journal, PortableSwapPhase.RolledBack);
            }
            FileStream package;
            try
            {
                package = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return Finish(journal, PortableSwapPhase.RolledBack);
            }

            // One read-shared handle for verify, extract and the final file check: the package cannot change in between.
            using (package)
            {
                if (!string.Equals(manifest.LatestVersion, journal.NewPackage.Version, StringComparison.Ordinal) ||
                    !string.Equals(manifest.Sha256.Trim(), journal.NewPackage.Sha256, StringComparison.OrdinalIgnoreCase) ||
                    !UpdateService.VerifyPackageStreamIntegrity(package, manifest.LatestVersion, manifest.Sha256, manifest.Signature,
                        publicKeyXmlOverride))
                {
                    return Finish(journal, PortableSwapPhase.RolledBack);
                }

                PortableLayout.CurrentPointer? before = PortableLayout.ReadCurrent(root);
                if (before?.Current == appDir && UpdateService.MatchesPackage(package, finalDir))
                {
                    return Finish(journal, PortableSwapPhase.Done);
                }

                try
                {
                    if (!UpdateService.ExtractPortablePackageSafe(package, journal.StagedDir))
                    {
                        TryDeleteDirectory(journal.StagedDir);
                        return Finish(journal, PortableSwapPhase.RolledBack);
                    }
                    Step(journal, PortableSwapPhase.Staged, PortableSwapPhase.NewMoved);

                    if (Directory.Exists(finalDir))
                    {
                        Directory.Move(finalDir, journal.BackupDir);
                        Step(journal, PortableSwapPhase.OldRenamed, PortableSwapPhase.NewMoved);
                    }

                    Directory.Move(journal.StagedDir, finalDir);
                    Step(journal, PortableSwapPhase.NewMoved, PortableSwapPhase.Verified);
                    if (!UpdateService.MatchesPackage(package, finalDir))
                    {
                        Directory.Move(finalDir, journal.StagedDir);
                        TryDeleteDirectory(journal.StagedDir);
                        if (Directory.Exists(journal.BackupDir))
                        {
                            Directory.Move(journal.BackupDir, finalDir);
                        }
                        return Finish(journal, PortableSwapPhase.RolledBack);
                    }
                    return SwitchCurrent(journal, before);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    _store.LogWarning($"Portable update step failed for run {journal.RunId}: {ex.GetType().Name}");
                    return Recover(journal);
                }
            }
        }

        /// <summary>
        /// Completes or undoes an interrupted run from its journal; safe to run repeatedly. While another program holds
        /// one of its files the run stays unfinished and the unchanged phase is returned; the next start continues it.
        /// </summary>
        public PortableSwapPhase Recover(PortableSwapJournal journal)
        {
            PortableSwapPhase before = journal.CompletedPhase;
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
                        TryDeleteDirectory(journal.StagedDir);
                        if (Directory.Exists(journal.BackupDir) && NewVersionInPlace(journal))
                        {
                            // Power was lost after the new folder moved in but before that step was written.
                            return SwitchCurrent(journal, PortableLayout.ReadCurrent(root));
                        }
                        if (!Directory.Exists(finalDir) && Directory.Exists(journal.BackupDir))
                        {
                            Directory.Move(journal.BackupDir, finalDir);
                        }
                        return Finish(journal, Directory.Exists(finalDir) && !Directory.Exists(journal.BackupDir)
                            ? PortableSwapPhase.RolledBack
                            : PortableSwapPhase.NeedsIntervention);
                    case PortableSwapPhase.NewMoved:
                    case PortableSwapPhase.Verified:
                        return NewVersionInPlace(journal)
                            ? SwitchCurrent(journal, PortableLayout.ReadCurrent(root))
                            : Finish(journal, PortableSwapPhase.NeedsIntervention);
                    default:
                        return journal.CompletedPhase;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                _store.LogWarning($"Portable update recovery failed for run {journal.RunId}: {ex.GetType().Name}");
                if (LocalConfigStore.IsBusy(ex))
                {
                    return before;
                }
                try
                {
                    return Finish(journal, PortableSwapPhase.NeedsIntervention);
                }
                catch (Exception save) when (save is IOException || save is UnauthorizedAccessException)
                {
                    return before; // the journal itself cannot be written now
                }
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
            // Only the version that drops out of current.json history, only a complete Desktop folder, never one in use.
            string? dropped = before?.Previous;
            if (dropped is not null && dropped != pointer.Current && dropped != pointer.Previous && PortableLayout.IsComplete(root, dropped))
            {
                string retired = Path.Combine(root, $".{dropped}.del-{journal.RunId}");
                try
                {
                    // A folder with a running exe or open file cannot be renamed, so another session keeps its copy.
                    Directory.Move(Path.Combine(root, dropped), retired);
                    TryDeleteDirectory(retired);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    _store.LogWarning($"Previous Portable version kept because it is in use: {dropped}");
                }
            }
            return Finish(journal, PortableSwapPhase.Done);
        }

        /// <summary>The final folder holds exactly the files of this run's verified package.</summary>
        private bool NewVersionInPlace(PortableSwapJournal journal)
        {
            try
            {
                using var package = new FileStream(PackagePath(journal.RunId), FileMode.Open, FileAccess.Read, FileShare.Read);
                return string.Equals(UpdateService.ComputeStreamSha256Hex(package), journal.NewPackage.Sha256, StringComparison.OrdinalIgnoreCase) &&
                    UpdateService.MatchesPackage(package, Path.Combine(journal.TargetDir, PortableLayout.AppDirName(journal.NewPackage.Version)));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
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

        private static bool IsInside(string path, string dir)
            => string.Equals(path, dir, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

        private static void CopyAppFiles(string source, string destination)
        {
            foreach (string file in Directory.GetFiles(source).Where(file =>
                Path.GetExtension(file) is string ext && AppFileExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)))
            {
                Directory.CreateDirectory(destination);
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
            }
            foreach (string dir in Directory.GetDirectories(source))
            {
                string name = Path.GetFileName(dir);
                // Never follow a junction, and skip version folders, work folders and current.json neighbours of a flat root.
                if (!name.StartsWith(".", StringComparison.Ordinal) && !PortableLayout.IsAppDirName(name) &&
                    (File.GetAttributes(dir) & FileAttributes.ReparsePoint) == 0)
                {
                    CopyAppFiles(dir, Path.Combine(destination, name));
                }
            }
        }

        private static readonly string[] AppFileExtensions = { ".exe", ".dll", ".config" };

        /// <summary>Full path with junctions and symlinks of the deepest existing folder resolved; the lexical path if that fails.</summary>
        private static string RealPath(string path)
        {
            string full = NormalizeDir(path);
            string existing = full;
            while (!Directory.Exists(existing))
            {
                string? up = Path.GetDirectoryName(existing);
                if (up is null)
                {
                    return full;
                }
                existing = up;
            }
            using SafeFileHandle handle = NativeMethods.CreateFileW(existing, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
                FileMode.Open, NativeMethods.FileFlagBackupSemantics, IntPtr.Zero);
            var buffer = new StringBuilder(1024);
            int length = handle.IsInvalid ? 0 : NativeMethods.GetFinalPathNameByHandleW(handle, buffer, buffer.Capacity, 0);
            if (length <= 0 || length >= buffer.Capacity)
            {
                return full;
            }
            string real = buffer.ToString();
            real = real.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + real.Substring(8)
                : real.StartsWith(@"\\?\", StringComparison.Ordinal) ? real.Substring(4)
                : real;
            return NormalizeDir(real + full.Substring(existing.TrimEnd(Path.DirectorySeparatorChar).Length));
        }

        private static class NativeMethods
        {
            internal const int FileFlagBackupSemantics = 0x02000000;

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            internal static extern SafeFileHandle CreateFileW(string fileName, int desiredAccess, FileShare shareMode,
                IntPtr securityAttributes, FileMode creationDisposition, int flagsAndAttributes, IntPtr templateFile);

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
            [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
            internal static extern int GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, int pathLength, int flags);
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
