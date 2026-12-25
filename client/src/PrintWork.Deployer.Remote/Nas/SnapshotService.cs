using System;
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
    /// P3 and the recovery steps: copies .env, compose, role-mapping.json and release-manifest.json into deploy-state/&lt;stamp&gt; (0700, files 0600,
    /// outside backup/) and puts them back. All copying happens on the NAS, so no secret passes through this PC.
    /// </summary>
    public sealed class SnapshotService
    {
        private const string FolderMode = "0700";
        private const string SecretMode = "0600";
        private const string ComposeMode = "0644";
        private const string RoleMappingMode = "0640";
        private const string ManifestMode = "0644";
        private const int MaxRoleMappingBytes = 1024 * 1024;
        private const string CompleteMarkerName = "snapshot.complete";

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
            CaptureAsync(backupFileName, true, null, null, null, false, false, ct);

        /// <summary>
        /// P3. With requireConfig false (a Bootstrap that keeps an existing database, whose .env was lost) a missing .env or compose file
        /// is not an error; the snapshot then only carries what exists.
        /// </summary>
        public Task<DeploySnapshot> CaptureAsync(string? backupFileName, bool requireConfig, CancellationToken ct) =>
            CaptureAsync(backupFileName, requireConfig, null, null, null, false, false, ct);

        /// <summary>
        /// Full P3 capture: copies config files, optionally verifies and extracts role-mapping revision/hash/entries,
        /// and records the completion marker last.
        /// </summary>
        public async Task<DeploySnapshot> CaptureAsync(
            string? backupFileName,
            bool requireConfig,
            string? deploymentId,
            int? sourceSchemaVersion,
            string? previousVersion,
            bool initiallyRunning,
            bool captureRoleMappingEvidence,
            CancellationToken ct)
        {
            string stamp = _utcNow().ToUniversalTime().ToString(BackupCatalog.TimeFormat, CultureInfo.InvariantCulture);
            string folder = _layout.StateFolder(stamp);

            // deploy-state is made first, owned by the PrintWork account: a parent that install -d creates on its own would belong to root.
            await _shell.MakeDirectoryAsync(_layout.DeployStateDir, FolderMode, _uid, _gid, ct).ConfigureAwait(false);
            await _shell.MakeDirectoryAsync(folder, FolderMode, _uid, _gid, ct).ConfigureAwait(false);
            bool complete = false;
            try
            {
                if (!await Copy(_layout.EnvFile, folder + "/.env", SecretMode, ct).ConfigureAwait(false) && requireConfig)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "there is no .env to back up");
                }

                if (!await Copy(_layout.ComposeFile, folder + "/docker-compose.yml", ComposeMode, ct).ConfigureAwait(false) && requireConfig)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "there is no compose file to back up");
                }

                // The production overlay may not exist yet on a NAS that was set up by hand; a restore then removes the one a run added.
                await Copy(_layout.ComposeProductionFile, folder + "/docker-compose.production.yml", ComposeMode, ct).ConfigureAwait(false);
                bool role = await Copy(_layout.RoleMappingFile, folder + "/role-mapping.json", RoleMappingMode, ct).ConfigureAwait(false);
                bool manifest = await Copy(_layout.ReleaseManifestFile, folder + "/release-manifest.json", ManifestMode, ct).ConfigureAwait(false);

                string? roleRevision = null;
                string? roleHash = null;
                int? roleEntries = null;
                if (captureRoleMappingEvidence && role)
                {
                    string? roleText = await _shell.ReadTextAsync(folder + "/role-mapping.json", MaxRoleMappingBytes, ct).ConfigureAwait(false);
                    if (roleText is null)
                    {
                        throw new DeployerException(DeployerErrorCode.RoleMappingInvalid, "captured role-mapping.json could not be read");
                    }

                    RoleMappingFile parsed = RoleMappingFile.Parse(roleText);
                    roleRevision = ComputeRevision(roleText);
                    roleHash = parsed.CanonicalHash();
                    roleEntries = parsed.Entries.Count;
                }

                // Write the completion marker last by copying a verified file marker (or creating marker via Copy/MakeDirectory).
                await WriteCompleteMarkerAsync(folder, ct).ConfigureAwait(false);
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
        /// <paramref name="roleMappingWrittenThisRun"/> is true. Refuses incomplete snapshots. Safe to run twice.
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
            if (!await _shell.ExistsAsync(folder + "/" + CompleteMarkerName, ct).ConfigureAwait(false))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "snapshot completion marker is missing; refusing to restore");
            }

            if (!await Copy(folder + "/.env", _layout.EnvFile, SecretMode, ct).ConfigureAwait(false))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the saved .env is missing");
            }

            if (!await Copy(folder + "/docker-compose.yml", _layout.ComposeFile, ComposeMode, ct).ConfigureAwait(false))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the saved compose file is missing");
            }

            if (!await Copy(folder + "/docker-compose.production.yml", _layout.ComposeProductionFile, ComposeMode, ct).ConfigureAwait(false))
            {
                // The snapshot had no production overlay, so the one this run wrote must not stay next to the restored base file.
                await _shell.RemoveFileAsync(_layout.ComposeProductionFile, ct).ConfigureAwait(false);
            }

            if (roleMappingWrittenThisRun)
            {
                if (snapshot.HadRoleMapping)
                {
                    if (!await Copy(folder + "/role-mapping.json", _layout.RoleMappingFile, RoleMappingMode, ct).ConfigureAwait(false))
                    {
                        throw new DeployerException(DeployerErrorCode.StepFailed, "the saved role-mapping.json is missing");
                    }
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
                if (!await Copy(_layout.StateFolder(snapshot.FolderName) + "/release-manifest.json", _layout.ReleaseManifestFile, ManifestMode, ct).ConfigureAwait(false))
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the saved release manifest is missing");
                }

                return;
            }

            await _shell.RemoveFileAsync(_layout.ReleaseManifestFile, ct).ConfigureAwait(false);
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

        private Task WriteCompleteMarkerAsync(string folder, CancellationToken ct) =>
            _shell.MakeDirectoryAsync(folder + "/" + CompleteMarkerName, FolderMode, _uid, _gid, ct);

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

        private Task<bool> Copy(string source, string target, string mode, CancellationToken ct) =>
            _shell.CopyAsync(source, target, mode, _uid, _gid, ct);
    }
}
