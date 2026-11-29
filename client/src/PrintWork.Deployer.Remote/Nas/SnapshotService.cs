using System;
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
        public Task<DeploySnapshot> CaptureAsync(string? backupFileName, CancellationToken ct) => CaptureAsync(backupFileName, true, ct);

        /// <summary>
        /// P3. With requireConfig false (a Bootstrap that keeps an existing database, whose .env was lost) a missing .env or compose file
        /// is not an error; the snapshot then only carries what exists.
        /// </summary>
        public async Task<DeploySnapshot> CaptureAsync(string? backupFileName, bool requireConfig, CancellationToken ct)
        {
            string stamp = _utcNow().ToUniversalTime().ToString(BackupCatalog.TimeFormat, System.Globalization.CultureInfo.InvariantCulture);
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
                complete = true;
                return new DeploySnapshot(stamp, backupFileName, role, manifest);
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
        /// Recovery P3 to P5: puts .env, compose and role-mapping.json back. A role-mapping.json that the snapshot did not have is removed.
        /// Safe to run twice.
        /// </summary>
        public async Task RestoreConfigAsync(DeploySnapshot snapshot, CancellationToken ct)
        {
            if (snapshot is null)
            {
                throw new ArgumentNullException(nameof(snapshot));
            }

            string folder = _layout.StateFolder(snapshot.FolderName);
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
