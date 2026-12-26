using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Remote.Nas
{
    /// <summary>
    /// P3 and the recovery steps: copies .env, compose, role-mapping.json and release-manifest.json into deploy-state/&lt;stamp&gt; (root only,
    /// outside backup/) and puts them back. All copying happens on the NAS, so no secret passes through this PC.
    /// </summary>
    public sealed class SnapshotService
    {
        private const string SecretMode = "0600";
        private const string ComposeMode = "0644";
        private const string RoleMappingMode = "0640";
        private const string ManifestMode = "0644";
        private const int MaxRoleMappingBytes = 1024 * 1024;
        private const int MaxMarkerBytes = 4096;
        private const int HashLength = 64;
        private const string CompleteMarkerName = "snapshot.complete";
        private const string SavedEnv = ".env";
        private const string SavedCompose = "docker-compose.yml";
        private const string SavedProduction = "docker-compose.production.yml";
        private const string SavedRoleMapping = "role-mapping.json";
        private const string SavedManifest = "release-manifest.json";

        private static readonly string[] SavedNames = { SavedEnv, SavedCompose, SavedProduction, SavedRoleMapping, SavedManifest };

        private readonly NasShell _shell;
        private readonly NasLayout _layout;
        private readonly int _uid;
        private readonly int _gid;
        private readonly Func<DateTime> _utcNow;

        public SnapshotService(NasShell shell, NasLayout layout, int uid, int gid, Func<DateTime> utcNow)
        {
            _shell = shell ?? throw new ArgumentNullException(nameof(shell));
            _layout = layout ?? throw new ArgumentNullException(nameof(layout));
            _uid = uid;
            _gid = gid;
            _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
        }

        /// <summary>P3: copies what exists. .env and compose are required (an Upgrade always has them).</summary>
        public Task<DeploySnapshot> CaptureAsync(string? backupFileName, CancellationToken ct) =>
            CaptureAsync(backupFileName, true, null, null, null, false, false, null, ct);

        /// <summary>
        /// P3. With requireConfig false (a Bootstrap that keeps an existing database, whose .env was lost) a missing .env or compose file
        /// is not an error; the snapshot then only carries what exists.
        /// </summary>
        public Task<DeploySnapshot> CaptureAsync(string? backupFileName, bool requireConfig, CancellationToken ct) =>
            CaptureAsync(backupFileName, requireConfig, null, null, null, false, false, null, ct);

        /// <summary>
        /// Full P3 capture: copies config files, optionally verifies and extracts role-mapping revision/hash/entries,
        /// and writes the completion marker with the SHA-256 of every copy last. roleMapping is the role-mapping.json that was read when the
        /// server was stopped: it is kept instead of the file, which somebody may have edited since. null: the file as it is.
        /// </summary>
        public async Task<DeploySnapshot> CaptureAsync(
            string? backupFileName,
            bool requireConfig,
            string? deploymentId,
            int? sourceSchemaVersion,
            string? previousVersion,
            bool initiallyRunning,
            bool captureRoleMappingEvidence,
            string? roleMapping,
            CancellationToken ct)
        {
            string stamp = _utcNow().ToUniversalTime().ToString(BackupCatalog.TimeFormat, CultureInfo.InvariantCulture);
            string folder = _layout.StateFolder(stamp);

            // The run folder must be new: one that already exists could have been planted while the PrintWork account still owned deploy-state.
            await _shell.MakeStateDirectoryAsync(ct).ConfigureAwait(false);
            await _shell.MakeNewFolderAsync(folder, "0700", ct, asRoot: true).ConfigureAwait(false);
            bool complete = false;
            try
            {
                var marker = new StringBuilder();
                async Task<bool> SaveAsync(string source, string name, string? text = null)
                {
                    // Copied in any case, because that refuses a link.
                    bool copied = await _shell.CopyToStateAsync(source, folder + "/" + name, ct).ConfigureAwait(false);
                    if (text is not null)
                    {
                        await _shell.WriteStateFileAsync(folder + "/" + name, text, ct).ConfigureAwait(false);
                    }
                    else if (!copied)
                    {
                        return false;
                    }

                    marker.Append(await _shell.Sha256Async(folder + "/" + name, ct).ConfigureAwait(false)).Append("  ").Append(name).Append('\n');
                    return true;
                }

                if (!await SaveAsync(_layout.EnvFile, SavedEnv).ConfigureAwait(false) && requireConfig)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "there is no .env to back up");
                }

                if (!await SaveAsync(_layout.ComposeFile, SavedCompose).ConfigureAwait(false) && requireConfig)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "there is no compose file to back up");
                }

                // The production overlay may not exist yet on a NAS that was set up by hand; a restore then removes the one a run added.
                await SaveAsync(_layout.ComposeProductionFile, SavedProduction).ConfigureAwait(false);
                bool role = await SaveAsync(_layout.RoleMappingFile, SavedRoleMapping, roleMapping).ConfigureAwait(false);
                bool manifest = await SaveAsync(_layout.ReleaseManifestFile, SavedManifest).ConfigureAwait(false);

                string? roleRevision = null;
                string? roleHash = null;
                int? roleEntries = null;
                if (captureRoleMappingEvidence && role)
                {
                    string? roleText = await _shell.ReadTextAsync(folder + "/" + SavedRoleMapping, MaxRoleMappingBytes, ct).ConfigureAwait(false);
                    if (roleText is null)
                    {
                        throw new DeployerException(DeployerErrorCode.RoleMappingInvalid, "captured role-mapping.json could not be read");
                    }

                    RoleMappingFile parsed = RoleMappingFile.Parse(roleText);
                    roleRevision = ComputeRevision(roleText);
                    roleHash = parsed.CanonicalHash();
                    roleEntries = parsed.Entries.Count;
                }

                await _shell.WriteStateFileAsync(folder + "/" + CompleteMarkerName, marker.ToString(), ct).ConfigureAwait(false);
                complete = true;
                return new DeploySnapshot(
                    stamp,
                    backupFileName,
                    role,
                    manifest,
                    roleRevision,
                    roleHash,
                    roleEntries,
                    deploymentId,
                    sourceSchemaVersion,
                    previousVersion,
                    initiallyRunning,
                    isComplete: true);
            }
            finally
            {
                if (!complete)
                {
                    await RemoveQuietlyAsync(folder).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Recovery P3 to P5: puts .env and compose back. Never touches role-mapping.json unless the caller explicitly
        /// states this exact run wrote it (tracked from ConfigWriter.WriteAsync). Safe to run twice.
        /// </summary>
        public Task RestoreConfigAsync(DeploySnapshot snapshot, CancellationToken ct) =>
            RestoreConfigAsync(snapshot, roleMappingWrittenThisRun: false, ct);

        /// <summary>
        /// Recovery P3 to P5: puts .env and compose back, and restores/removes role-mapping.json ONLY when
        /// <paramref name="roleMappingWrittenThisRun"/> is true. Refuses incomplete snapshots and copies that no longer have the hash
        /// recorded at P3, before anything is put back. Safe to run twice.
        /// </summary>
        public async Task RestoreConfigAsync(DeploySnapshot snapshot, bool roleMappingWrittenThisRun, CancellationToken ct)
        {
            if (snapshot is null)
            {
                throw new ArgumentNullException(nameof(snapshot));
            }

            if (!snapshot.IsComplete)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "cannot restore from an incomplete snapshot");
            }

            string folder = _layout.StateFolder(snapshot.FolderName);
            HashSet<string> saved = await VerifyConfigAsync(folder, ct).ConfigureAwait(false);
            await PutBackAsync(folder, SavedEnv, _layout.EnvFile, SecretMode, ct).ConfigureAwait(false);
            await PutBackAsync(folder, SavedCompose, _layout.ComposeFile, ComposeMode, ct).ConfigureAwait(false);
            if (saved.Contains(SavedProduction))
            {
                await PutBackAsync(folder, SavedProduction, _layout.ComposeProductionFile, ComposeMode, ct).ConfigureAwait(false);
            }
            else
            {
                // The snapshot had no production overlay, so the one this run wrote must not stay next to the restored base file.
                await _shell.RemoveFileAsync(_layout.ComposeProductionFile, ct).ConfigureAwait(false);
            }

            if (roleMappingWrittenThisRun)
            {
                if (saved.Contains(SavedRoleMapping))
                {
                    await PutBackAsync(folder, SavedRoleMapping, _layout.RoleMappingFile, RoleMappingMode, ct).ConfigureAwait(false);
                }
                else
                {
                    await _shell.RemoveFileAsync(_layout.RoleMappingFile, ct).ConfigureAwait(false);
                }
            }
        }

        /// <summary>Recovery P8 to P9: the manifest from the snapshot, or no manifest when there was none. Safe to run twice.</summary>
        public async Task RestoreReleaseManifestAsync(DeploySnapshot? snapshot, CancellationToken ct)
        {
            if (snapshot is not null && snapshot.HadReleaseManifest)
            {
                string folder = _layout.StateFolder(snapshot.FolderName);
                if (!(await VerifySavedAsync(folder, ct).ConfigureAwait(false)).Contains(SavedManifest))
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the saved release manifest is missing");
                }

                await PutBackAsync(folder, SavedManifest, _layout.ReleaseManifestFile, ManifestMode, ct).ConfigureAwait(false);
                return;
            }

            await _shell.RemoveFileAsync(_layout.ReleaseManifestFile, ct).ConfigureAwait(false);
        }

        /// <summary>Who has another role in the active role-mapping.json than in the one captured at P3. Read-only.</summary>
        public async Task<RightsComparison> CompareRightsAsync(string folderName, CancellationToken ct)
        {
            string folder = _layout.StateFolder(folderName);
            string? before = (await VerifySavedAsync(folder, ct).ConfigureAwait(false)).Contains(SavedRoleMapping)
                ? await _shell.ReadTextAsync(folder + "/" + SavedRoleMapping, MaxRoleMappingBytes, ct).ConfigureAwait(false)
                : null;
            string? now = await _shell.ReadTextAsync(_layout.RoleMappingFile, MaxRoleMappingBytes, ct).ConfigureAwait(false);
            if (before is null || now is null)
            {
                throw new DeployerException(DeployerErrorCode.RoleMappingInvalid, "role-mapping.json is missing, so the rights could not be compared");
            }

            RoleMappingFile current = RoleMappingFile.Parse(now);
            return new RightsComparison(RoleMappingFile.Parse(before).DifferencesTo(current), current.CanonicalHash());
        }

        public static string ComputeRevision(string utf8Text)
        {
            byte[] bytes = new UTF8Encoding(false).GetBytes(utf8Text);
            using SHA256 sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(bytes);
            var sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash)
            {
                sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            }

            return sb.ToString();
        }

        /// <summary>The snapshot of an earlier run, after every copy was hashed again. Throws when it cannot put the configuration back.</summary>
        public async Task<DeploySnapshot> OpenAsync(string folderName, CancellationToken ct)
        {
            HashSet<string> saved = await VerifyConfigAsync(_layout.StateFolder(folderName), ct).ConfigureAwait(false);
            return new DeploySnapshot(folderName, null, saved.Contains(SavedRoleMapping), saved.Contains(SavedManifest));
        }

        /// <summary>True when the configuration on the NAS already is the saved one, so putting it back would only interrupt the server.</summary>
        public async Task<bool> IsConfigInPlaceAsync(string folderName, CancellationToken ct)
        {
            string folder = _layout.StateFolder(folderName);
            HashSet<string> saved = await VerifyConfigAsync(folder, ct).ConfigureAwait(false);
            foreach ((string name, string target) in new[] { (SavedEnv, _layout.EnvFile), (SavedCompose, _layout.ComposeFile), (SavedProduction, _layout.ComposeProductionFile) })
            {
                bool there = await _shell.ExistsAsync(target, ct).ConfigureAwait(false);
                if (there != saved.Contains(name)
                    || (there && await _shell.Sha256Async(target, ct).ConfigureAwait(false) != await _shell.Sha256Async(folder + "/" + name, ct).ConfigureAwait(false)))
                {
                    return false;
                }
            }

            return true;
        }

        private async Task<HashSet<string>> VerifyConfigAsync(string folder, CancellationToken ct)
        {
            HashSet<string> saved = await VerifySavedAsync(folder, ct).ConfigureAwait(false);
            return saved.Contains(SavedEnv) && saved.Contains(SavedCompose)
                ? saved
                : throw new DeployerException(DeployerErrorCode.StepFailed, "the snapshot has no .env or no compose file");
        }

        // The names the marker lists ("<sha256>  <name>" per line), after every copy was hashed again and matched.
        private async Task<HashSet<string>> VerifySavedAsync(string folder, CancellationToken ct)
        {
            string marker = await _shell.ReadTextAsync(folder + "/" + CompleteMarkerName, MaxMarkerBytes, ct).ConfigureAwait(false)
                ?? throw new DeployerException(DeployerErrorCode.StepFailed, "snapshot completion marker is missing; refusing to restore");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (string line in marker.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string name = line.Length > HashLength + 2 ? line.Substring(HashLength + 2) : string.Empty;
                if (Array.IndexOf(SavedNames, name) < 0 || !names.Add(name))
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "snapshot completion marker is damaged; refusing to restore");
                }

                if (!string.Equals(await _shell.Sha256Async(folder + "/" + name, ct).ConfigureAwait(false), line.Substring(0, HashLength), StringComparison.Ordinal))
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the saved " + name + " is not the file captured at P3; refusing to restore");
                }
            }

            return names;
        }

        private async Task PutBackAsync(string folder, string name, string target, string mode, CancellationToken ct)
        {
            if (!await _shell.CopyAsync(folder + "/" + name, target, mode, _uid, _gid, ct).ConfigureAwait(false))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the saved " + name + " is missing");
            }
        }

        // A half-made snapshot folder is removed on its own short timeout, so a cancelled run does not leave one behind.
        private async Task RemoveQuietlyAsync(string folder)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await _shell.RemoveRunFolderAsync(folder, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DeployerException || ex is OperationCanceledException)
            {
                // Nothing more can be done from here.
            }
        }
    }
}
