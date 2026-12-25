using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Core.Services.Abstractions;
using PrintWork.Deployer.Remote.Commands;

namespace PrintWork.Deployer.Remote.Nas
{
    /// <summary>
    /// The NAS actions of one deployment run, built from the NAS services. One instance serves one run: it remembers the temporary
    /// folder, the images it loaded and the DEPLOYMENT_ID it prepared, which the recovery steps need.
    /// </summary>
    public sealed class DeployOperations : IDeployOperations
    {
        private const string ServerImageName = "printwork-server";
        private const string ThumbsImageName = "printwork-thumbs";
        private const string ReleaseManifestName = "release-manifest.json";
        private const int BufferSize = 81920;

        private static readonly string[] StackContainers = { "printwork-server", "printwork-thumbs", "printwork-cloudflared" };

        private readonly ISshSession _ssh;
        private readonly IRemoteFileSystem _files;
        private readonly IPackageSource _source;
        private readonly IServerProbe _probe;
        private readonly IDeployChecks _checks;
        private readonly NasLayout _layout;
        private readonly DeployOperationsOptions _opts;
        private readonly int _uid;
        private readonly int _gid;
        private readonly Func<DateTime> _utcNow;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly DockerCommands _docker;
        private readonly RemoteCapabilities _caps;
        private readonly NasShell _shell;
        private readonly SnapshotService _snapshots;
        private readonly DbBackupService _backup;
        private readonly ConfigWriter _config;
        private readonly DeployStateService _state;
        private readonly DeploymentJournal _journal;
        private readonly List<string> _loadedImages = new List<string>();
        private string? _stamp;
        private string? _deploymentId;
        private byte[]? _releaseManifest;
        private bool _bootstrapStartAttempted;
        private bool _roleMappingWrittenThisRun;
        private bool _startRequested;
        private bool _stoppedServerInP3;
        private DeploymentJournalRecord? _journalRecord;

        public DeploySnapshot? LastSnapshot { get; private set; }

        public DeployOperations(
            ISshSession ssh,
            IRemoteFileSystem files,
            IPackageSource source,
            IServerProbe probe,
            IDeployChecks checks,
            RemoteCapabilities caps,
            NasLayout layout,
            DeployOperationsOptions options)
        {
            _ssh = ssh ?? throw new ArgumentNullException(nameof(ssh));
            _files = files ?? throw new ArgumentNullException(nameof(files));
            _source = source ?? throw new ArgumentNullException(nameof(source));
            _probe = probe ?? throw new ArgumentNullException(nameof(probe));
            _checks = checks ?? throw new ArgumentNullException(nameof(checks));
            _layout = layout ?? throw new ArgumentNullException(nameof(layout));
            _opts = options ?? throw new ArgumentNullException(nameof(options));
            if (caps is null)
            {
                throw new ArgumentNullException(nameof(caps));
            }
            _caps = caps;

            _uid = _opts.Env.PrintworkUid;
            _gid = _opts.Env.PrintworkGid;
            _utcNow = _opts.UtcNow ?? throw new ArgumentNullException(nameof(options));
            _delay = _opts.Delay ?? throw new ArgumentNullException(nameof(options));
            _docker = new DockerCommands(caps);
            _shell = new NasShell(ssh, layout, caps);
            _snapshots = new SnapshotService(_shell, layout, _uid, _gid, _utcNow);
            _backup = new DbBackupService(ssh, _shell, files, layout, _docker, _uid, _gid, _utcNow, _opts.CreatedBy, new HostSqliteCommands(caps));
            _config = new ConfigWriter(files, _shell, layout, _uid, _gid);
            _state = new DeployStateService(_shell, files, layout, _uid, _gid, _utcNow);
            _journal = new DeploymentJournal(ssh, _shell, layout, caps, _uid, _gid);
        }

        public Task<CheckReport> PreflightAsync(DeployRequest request, CancellationToken ct) => _checks.PreflightAsync(Need(request), ct);

        public async Task BeginRunAsync(DeployRequest request, CancellationToken ct)
        {
            Need(request);
            IReadOnlyList<DeploymentJournalRecord> incomplete = await _journal.FindIncompleteJournalsAsync(ct).ConfigureAwait(false);
            if (incomplete.Count > 0)
            {
                throw new DeployerException(
                    DeployerErrorCode.StepFailed,
                    "an unfinished deployment journal exists (" + incomplete[0].RunId + "); resolve it before deploying",
                    DeployPhase.P2);
            }

            string runId = _opts.RunId ?? Guid.NewGuid().ToString("N");
            int? targetSchema = request.Verified.Manifest.FindPackage(request.ServerPackageName)?.MaxSchemaVersion;
            string nowText = _utcNow().ToUniversalTime().ToString(ConfigGenerator.RoleMappingTimeFormat, CultureInfo.InvariantCulture);

            _journalRecord = new DeploymentJournalRecord(
                runId,
                request.Mode.ToString(),
                request.DeploymentId,
                request.InstalledVersion,
                request.TargetVersion,
                request.Verified.PayloadSha256,
                intendedPhase: "P2",
                completedPhase: "None",
                startRequested: false,
                sourceSchemaVersion: null,
                targetSchemaVersion: targetSchema,
                initiallyRunning: null,
                backupId: null,
                snapshotFolder: null,
                roleMappingRevision: request.ExpectedRoleMappingRevision,
                roleMappingHash: request.ExpectedRoleMappingHash,
                roleMappingEntries: request.ExpectedRoleMappingEntries,
                updatedUtc: nowText);

            await _journal.WriteIntentAsync(_journalRecord, ct).ConfigureAwait(false);
            _journalRecord = _journalRecord.WithUpdate("P2", "P2", utcNow: _utcNow());
            await _journal.WriteCompletedAsync(_journalRecord, ct).ConfigureAwait(false);
        }

        public async Task RecordPhaseAsync(DeployPhase phase, bool completed, DeployRequest request, DeploySnapshot? snapshot, CancellationToken ct)
        {
            Need(request);
            if (phase == DeployPhase.P6 && !completed)
            {
                _startRequested = true;
            }

            if (_journalRecord is null)
            {
                return;
            }

            string phaseName = phase.ToString();
            string nextIntended = completed ? _journalRecord.IntendedPhase : phaseName;
            string nextCompleted = completed ? phaseName : _journalRecord.CompletedPhase;
            bool markStartRequested = phase == DeployPhase.P6 && !completed;

            _journalRecord = _journalRecord.WithUpdate(
                intendedPhase: nextIntended,
                completedPhase: nextCompleted,
                startRequested: markStartRequested ? true : (bool?)null,
                deploymentId: snapshot?.DeploymentId ?? _deploymentId ?? request.DeploymentId,
                sourceSchemaVersion: snapshot?.SourceSchemaVersion,
                initiallyRunning: snapshot?.InitiallyRunning,
                backupId: snapshot?.BackupFileName,
                snapshotFolder: snapshot?.FolderName,
                roleMappingRevision: snapshot?.RoleMappingRevision ?? request.ExpectedRoleMappingRevision,
                roleMappingHash: snapshot?.RoleMappingHash ?? request.ExpectedRoleMappingHash,
                roleMappingEntries: snapshot?.RoleMappingEntries ?? request.ExpectedRoleMappingEntries,
                utcNow: _utcNow());

            if (completed)
            {
                await _journal.WriteCompletedAsync(_journalRecord, ct).ConfigureAwait(false);
            }
            else
            {
                await _journal.WriteIntentAsync(_journalRecord, ct).ConfigureAwait(false);
            }
        }

        public Task<CheckReport> ProbePermissionsAsync(DeployRequest request, CancellationToken ct) => _checks.ProbePermissionsAsync(Need(request), ct);

        public Task<CheckReport> CheckWorkshopNasAsync(DeployRequest request, CancellationToken ct) => _checks.CheckWorkshopNasAsync(Need(request), ct);

        public async Task<DeploySnapshot> BackUpAsync(DeployRequest request, CancellationToken ct)
        {
            Need(request);
            if (request.Mode == DeployMode.Upgrade && _opts.RoleMappingJson is not null)
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "role-mapping.json cannot be provided in Upgrade mode", DeployPhase.P3);
            }

            string? image = await ResolveServerImageAsync(request, ct).ConfigureAwait(false);

            // 0.0.0 labels a backup of a database whose version is unknown (no installed version and no image left to read it from).
            string appVersion = request.InstalledVersion ?? (image is null ? "0.0.0" : TagOf(image));
            bool initiallyRunning = image is not null && await _backup.IsServerRunningAsync(ct).ConfigureAwait(false);
            if (initiallyRunning)
            {
                CommandResult stop = await _ssh.RunAsync(_docker.StopContainer(), ct).ConfigureAwait(false);
                if (!stop.Succeeded || await _backup.IsServerRunningAsync(ct).ConfigureAwait(false))
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "could not stop the server container before P3 backup", DeployPhase.P3);
                }

                _stoppedServerInP3 = true;
            }

            DbBackupVerified? verified = await _backup.BackUpStoppedVerifiedAsync(appVersion, request.DeploymentId, image, BackupReason.PreUpgrade, ct).ConfigureAwait(false);
            if (verified is null)
            {
                if (request.Mode == DeployMode.Upgrade)
                {
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the database is missing during Upgrade P3 backup", DeployPhase.P3);
                }

                LastSnapshot = await _snapshots.CaptureAsync(null, false, request.DeploymentId, null, appVersion, initiallyRunning, true, ct).ConfigureAwait(false);
                return LastSnapshot;
            }

            ValidateSchemaTransition(request, verified.SchemaVersion, DeployPhase.P3);

            // A Bootstrap that keeps a database has lost its .env; the copies of the config are then only taken when they exist.
            DeploySnapshot snapshot = await _snapshots.CaptureAsync(
                verified.FileName,
                requireConfig: request.Mode == DeployMode.Upgrade,
                verified.DeploymentId,
                verified.SchemaVersion,
                appVersion,
                initiallyRunning,
                captureRoleMappingEvidence: true,
                ct).ConfigureAwait(false);

            if (request.Mode == DeployMode.Upgrade && (!snapshot.HadRoleMapping || snapshot.RoleMappingRevision is null || snapshot.RoleMappingHash is null))
            {
                throw new DeployerException(DeployerErrorCode.RoleMappingInvalid, "active role-mapping.json is missing or unreadable at P3", DeployPhase.P3);
            }

            _deploymentId = verified.DeploymentId;
            LastSnapshot = snapshot;
            return LastSnapshot;
        }

        public async Task<string> PrepareBootstrapAsync(DeployRequest request, CancellationToken ct)
        {
            Need(request);
            if (request.Mode != DeployMode.Bootstrap)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "only a bootstrap prepares a new folder tree", DeployPhase.P3);
            }

            NasSecrets secrets = _opts.Secrets ?? throw new DeployerException(DeployerErrorCode.SettingsInvalid, "a bootstrap needs the service passwords", DeployPhase.P3);
            bool hasDatabase = await _shell.ExistsAsync(_layout.DatabaseFile, ct).ConfigureAwait(false);
            string id;
            switch (request.Decision.IdSource)
            {
                case DeploymentIdSource.Generate:
                    if (hasDatabase)
                    {
                        // A new id next to an existing database would make the server refuse to start.
                        throw new DeployerException(DeployerErrorCode.StepFailed, "a database exists, so DEPLOYMENT_ID must be read from it, not generated", DeployPhase.P3);
                    }

                    id = Guid.NewGuid().ToString("D");
                    break;
                case DeploymentIdSource.ReadFromDatabase:
                    id = await _backup.ReadDeploymentIdAsync(await ResolveServerImageAsync(request, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                    break;
                default:
                    throw new DeployerException(DeployerErrorCode.StepFailed, "this DEPLOYMENT_ID source does not belong to a bootstrap", DeployPhase.P3);
            }

            await _config.PrepareTreeAsync(_opts.Env.AdRealm, _opts.Env.AdDcHost, secrets, ct).ConfigureAwait(false);
            _deploymentId = id;
            return id;
        }

        // The lock is renewed between every two long steps; a DeployLockLost thrown by keepAlive is never caught here, so it reaches the planner unchanged.
        public async Task DownloadAndVerifyPackagesAsync(DeployRequest request, Func<CancellationToken, Task> keepAlive, CancellationToken ct)
        {
            Need(request);
            if (keepAlive is null)
            {
                throw new ArgumentNullException(nameof(keepAlive));
            }

            string[] names = { request.ServerPackageName, ThumbsPackage(request), request.ClientPackageName, ReleaseManifestName };
            foreach (string name in names)
            {
                if (request.Verified.Manifest.FindPackage(name) is null)
                {
                    throw new DeployerException(DeployerErrorCode.ManifestPackageMismatch, "the signed manifest does not list " + name, DeployPhase.P4);
                }
            }

            string folder = await _state.PrepareTmpFolderAsync(Stamp(), ct).ConfigureAwait(false);
            foreach (string name in names)
            {
                await keepAlive(ct).ConfigureAwait(false);
                await FetchAsync(request, name, folder, ct).ConfigureAwait(false);
            }

            CheckClientReleaseManifest(request);
            await keepAlive(ct).ConfigureAwait(false);
        }

        public async Task<ImageLoadResult> LoadImageAsync(DeployRequest request, Func<CancellationToken, Task> keepAlive, CancellationToken ct)
        {
            Need(request);
            if (keepAlive is null)
            {
                throw new ArgumentNullException(nameof(keepAlive));
            }

            string folder = TmpFolder();
            var loadedNow = new List<string>();
            try
            {
                foreach ((string package, string image) in new[] { (request.ServerPackageName, ServerImage(request.TargetVersion)), (ThumbsPackage(request), ThumbsImage(request.TargetVersion)) })
                {
                    await keepAlive(ct).ConfigureAwait(false);
                    if (await ImageExistsAsync(image, ct).ConfigureAwait(false))
                    {
                        continue;
                    }

                    // The folder is reachable by the server's account, so the file is hashed once more right before it is loaded.
                    DeployManifestPackage entry = request.Verified.Manifest.FindPackage(package)
                        ?? throw new DeployerException(DeployerErrorCode.ManifestPackageMismatch, "the signed manifest does not list " + package, DeployPhase.P4);
                    if (!string.Equals(await _shell.Sha256Async(folder + "/" + package, ct).ConfigureAwait(false), entry.Sha256, StringComparison.Ordinal))
                    {
                        throw new DeployerException(DeployerErrorCode.ManifestPackageMismatch, "the package " + package + " changed after the upload", DeployPhase.P4);
                    }

                    CommandResult r = await _ssh.RunAsync(_docker.Load(folder + "/" + package), ct).ConfigureAwait(false);
                    if (!r.Succeeded)
                    {
                        throw new DeployerException(DeployerErrorCode.StepFailed, "docker load failed for " + package + " (exit " + r.ExitCode.ToString(CultureInfo.InvariantCulture) + ")", DeployPhase.P4);
                    }

                    loadedNow.Add(image);
                    if (!await ImageExistsAsync(image, ct).ConfigureAwait(false))
                    {
                        throw new DeployerException(DeployerErrorCode.StepFailed, "the package " + package + " did not provide the image " + image, DeployPhase.P4);
                    }

                    await keepAlive(ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!IsLockLost(ex))
            {
                // Nothing half-done: the planner only unloads after a load that returned, so a failed load removes its own images here.
                // Not when the lock was lost: another Deployer may own the NAS now, and it must not be touched.
                await RemoveImagesQuietlyAsync(loadedNow).ConfigureAwait(false);
                throw;
            }

            _loadedImages.AddRange(loadedNow);
            return new ImageLoadResult(loadedNow.Count > 0);
        }

        public async Task WriteConfigAsync(DeployRequest request, DeploySnapshot? snapshot, CancellationToken ct)
        {
            Need(request);
            if (request.Mode == DeployMode.Upgrade && _opts.RoleMappingJson is not null)
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "role-mapping.json cannot be written during an Upgrade", DeployPhase.P5);
            }

            if (snapshot is not null)
            {
                await ReverifyBeforeWriteAsync(request, snapshot, ct).ConfigureAwait(false);
            }

            string id = snapshot?.DeploymentId ?? request.DeploymentId ?? _deploymentId
                ?? throw new DeployerException(DeployerErrorCode.StepFailed, "no DEPLOYMENT_ID is known for the .env", DeployPhase.P5);
            EnvSettings env = _opts.Env.Clone();
            env.AppVersion = request.TargetVersion;
            env.MinSupportedVersion = VersionPolicy.PublishedThreshold(request);
            env.DeploymentId = id;
            _roleMappingWrittenThisRun = await _config.WriteAsync(env, _opts.RoleMappingJson, request.Mode, ct).ConfigureAwait(false);

            IReadOnlyList<string> files = await ComposeFilesAsync(ct).ConfigureAwait(false);
            CommandResult check = await _ssh.RunAsync(_docker.ComposeConfigQuiet(files, _layout.EnvFile, await ProfileAsync(ct).ConfigureAwait(false)), ct).ConfigureAwait(false);
            if (!check.Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "docker compose rejected the new configuration (exit " + check.ExitCode.ToString(CultureInfo.InvariantCulture) + ")", DeployPhase.P5);
            }
        }

        public async Task StartNewVersionAsync(DeployRequest request, CancellationToken ct)
        {
            Need(request);
            if (LastSnapshot?.SourceSchemaVersion is int sourceSchema)
            {
                ValidateSchemaTransition(request, sourceSchema, DeployPhase.P6);
            }

            _startRequested = true;
            if (request.Mode == DeployMode.Bootstrap)
            {
                if ((await ReadProjectContainersAsync(ct).ConfigureAwait(false)).Count != 0)
                {
                    throw new DeployerException(DeployerErrorCode.ConfigInvalid, "the bootstrap project already owns containers", DeployPhase.P6);
                }

                _bootstrapStartAttempted = true;
            }

            await ComposeUpAsync(DeployPhase.P6, ct).ConfigureAwait(false);
            await WaitForHealthAsync(request.TargetVersion, DeployPhase.P6, ct).ConfigureAwait(false);
        }

        public async Task VerifyPostStartAsync(DeployRequest request, DeploySnapshot? snapshot, CancellationToken ct)
        {
            Need(request);
            string serverImage = ServerImage(request.TargetVersion);
            string expectedId = snapshot?.DeploymentId ?? request.DeploymentId ?? _deploymentId
                ?? throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "no expected DEPLOYMENT_ID is available for P7 verification", DeployPhase.P7);

            string actualId = await _backup.ReadDeploymentIdAsync(serverImage, ct).ConfigureAwait(false);
            if (!string.Equals(actualId, expectedId, StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "running database DEPLOYMENT_ID does not match expected deployment", DeployPhase.P7);
            }

            int actualSchema = await _backup.ReadSchemaVersionAsync(serverImage, ct).ConfigureAwait(false);
            int? packageMaxSchema = request.Verified.Manifest.FindPackage(request.ServerPackageName)?.MaxSchemaVersion;
            if (packageMaxSchema is int expectedTargetSchema)
            {
                if (actualSchema != expectedTargetSchema)
                {
                    throw new DeployerException(
                        DeployerErrorCode.HealthCheckFailed,
                        "running database schema v" + actualSchema.ToString(CultureInfo.InvariantCulture)
                        + " does not match expected target schema v" + expectedTargetSchema.ToString(CultureInfo.InvariantCulture),
                        DeployPhase.P7);
                }
            }

            string? expectedRevision = snapshot?.RoleMappingRevision ?? request.ExpectedRoleMappingRevision;
            string? expectedHash = snapshot?.RoleMappingHash ?? request.ExpectedRoleMappingHash;
            int expectedEntries = snapshot?.RoleMappingEntries ?? request.ExpectedRoleMappingEntries;

            string? onDisk = await _shell.ReadTextAsync(_layout.RoleMappingFile, 1024 * 1024, ct).ConfigureAwait(false);
            if (onDisk is null)
            {
                throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "role-mapping.json is missing on disk at P7", DeployPhase.P7);
            }

            RoleMappingFile parsed = RoleMappingFile.Parse(onDisk);
            string actualRevision = SnapshotService.ComputeRevision(onDisk);
            string actualHash = parsed.CanonicalHash();
            if (parsed.Entries.Count != expectedEntries)
            {
                throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "on-disk role-mapping entry count changed before P7", DeployPhase.P7);
            }

            if (expectedHash is not null && !string.Equals(actualHash, expectedHash, StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "on-disk role-mapping canonical hash changed before P7", DeployPhase.P7);
            }

            if (expectedRevision is not null && !string.Equals(actualRevision, expectedRevision, StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "on-disk role-mapping revision changed before P7", DeployPhase.P7);
            }
        }

        public async Task PublishClientPackageAsync(DeployRequest request, string minSupportedVersion, CancellationToken ct)
        {
            Need(request);
            if (!PrintWorkSemVer.TryParse(minSupportedVersion, out PrintWorkSemVer? min) || min is null)
            {
                throw new DeployerException(DeployerErrorCode.VersionInvalid, "min_supported_version is not a PrintWork version", DeployPhase.P8);
            }

            byte[] manifest = _releaseManifest ?? throw new DeployerException(DeployerErrorCode.StepFailed, "the client release manifest was not downloaded", DeployPhase.P8);
            string package = request.ClientPackageName;

            // The package first, the manifest last: clients never see a manifest that points at a file which is not there yet.
            if (!await _shell.CopyAsync(TmpFolder() + "/" + package, _layout.UpdatesDir + "/" + package, "0644", _uid, _gid, ct).ConfigureAwait(false))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the client package is missing from the temporary folder", DeployPhase.P8);
            }

            byte[] edited = ReleaseManifestEditor.WithMinSupportedVersion(new UTF8Encoding(false).GetString(manifest), min);
            await _files.WriteAtomicAsync(_layout.ReleaseManifestFile, edited, "0644", _uid, _gid, ct).ConfigureAwait(false);
        }

        public Task SetMinSupportedVersionAsync(string version, CancellationToken ct) => _state.SetMinSupportedVersionAsync(version, ct);

        public async Task UnloadImageAsync(DeployRequest request, CancellationToken ct)
        {
            Need(request);
            int failed = 0;
            foreach (string image in _loadedImages.ToArray())
            {
                if (await ImageExistsAsync(image, ct).ConfigureAwait(false))
                {
                    CommandResult r = await _ssh.RunAsync(_docker.RemoveImage(image), ct).ConfigureAwait(false);
                    if (!r.Succeeded)
                    {
                        failed++;
                        continue;
                    }
                }

                _loadedImages.Remove(image);
            }

            if (failed > 0)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, failed.ToString(CultureInfo.InvariantCulture) + " image(s) loaded by this run could not be removed");
            }
        }

        public async Task RestoreConfigAsync(DeployRequest request, DeploySnapshot snapshot, CancellationToken ct)
        {
            Need(request);
            if (_startRequested)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "automatic config restore is forbidden after start_requested");
            }

            if (snapshot.RoleMappingRevision is not null && !_roleMappingWrittenThisRun)
            {
                string? onDisk = await _shell.ReadTextAsync(_layout.RoleMappingFile, 1024 * 1024, ct).ConfigureAwait(false);
                if (onDisk is null || !string.Equals(SnapshotService.ComputeRevision(onDisk), snapshot.RoleMappingRevision, StringComparison.Ordinal))
                {
                    throw new DeployerException(DeployerErrorCode.RoleMappingInvalid, "role-mapping.json changed before pre-P6 config restore");
                }
            }

            await _snapshots.RestoreConfigAsync(snapshot, _roleMappingWrittenThisRun, ct).ConfigureAwait(false);

            if (snapshot.InitiallyRunning && _stoppedServerInP3 && snapshot.PreviousVersion is string previous)
            {
                await ComposeUpAsync(DeployPhase.P5, ct).ConfigureAwait(false);
                await WaitForHealthAsync(previous, DeployPhase.P5, ct).ConfigureAwait(false);
            }
        }

        public async Task RollBackToPreviousAsync(DeployRequest request, DeploySnapshot snapshot, CancellationToken ct)
        {
            Need(request);
            if (_startRequested)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "automatic rollback is forbidden after start_requested");
            }

            string previous = request.InstalledVersion ?? throw new DeployerException(DeployerErrorCode.StepFailed, "the previous version is not known");

            // The previous images are checked first: without them the config must not be put back while the new containers still run.
            foreach (string image in new[] { ServerImage(previous), ThumbsImage(previous) })
            {
                if (!await ImageExistsAsync(image, ct).ConfigureAwait(false))
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "the previous image " + image + " is no longer on the NAS");
                }
            }

            await _snapshots.RestoreConfigAsync(snapshot, _roleMappingWrittenThisRun, ct).ConfigureAwait(false);

            await ComposeUpAsync(DeployPhase.P7, ct).ConfigureAwait(false);
            await WaitForHealthAsync(previous, DeployPhase.P7, ct).ConfigureAwait(false);
        }

        public async Task RemoveNewContainerAsync(DeployRequest request, CancellationToken ct)
        {
            Need(request);
            if (request.Mode != DeployMode.Bootstrap || !_bootstrapStartAttempted)
            {
                return;
            }

            IReadOnlyDictionary<string, string> owned = await ReadProjectContainersAsync(ct).ConfigureAwait(false);
            int failed = 0;
            foreach (string name in StackContainers)
            {
                if (!owned.TryGetValue(name, out string? id))
                {
                    continue;
                }

                CommandResult r = await _ssh.RunAsync(_docker.RemoveContainer(id), ct).ConfigureAwait(false);
                if (!r.Succeeded && r.Stderr.IndexOf("No such container", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    failed++;
                }
            }

            if (failed > 0)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, failed.ToString(CultureInfo.InvariantCulture) + " container(s) could not be removed");
            }
        }

        private async Task<IReadOnlyDictionary<string, string>> ReadProjectContainersAsync(CancellationToken ct)
        {
            var list = new RemoteCommand(_caps.DockerPath, new[]
            {
                "ps", "-a", "--no-trunc", "--filter", "label=com.docker.compose.project.working_dir=" + _layout.Home,
                "--format", "{{.ID}}|{{.Names}}",
            }, elevate: _caps.ElevateDocker);
            CommandResult result = await _ssh.RunAsync(list, ct).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "could not verify Bootstrap containers");
            }

            var found = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in result.Stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] fields = line.Split('|');
                if (fields.Length != 2 || fields[0].Length != 64 || !System.Linq.Enumerable.All(fields[0], Uri.IsHexDigit))
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "Docker returned an invalid container identity");
                }

                if (Array.IndexOf(StackContainers, fields[1]) >= 0)
                {
                    found.Add(fields[1], fields[0]);
                }
            }

            return found;
        }

        public Task RestoreReleaseManifestAsync(DeploySnapshot? snapshot, CancellationToken ct) => _snapshots.RestoreReleaseManifestAsync(snapshot, ct);

        public Task CleanTempAsync(CancellationToken ct) => _state.CleanTempAsync(_stamp, ct);

        public async Task SaveFinalStateAsync(DeployResult result, CancellationToken ct)
        {
            await _state.AppendLogAsync(result, ct).ConfigureAwait(false);
            if (_journalRecord is null)
            {
                return;
            }

            if (result.Succeeded || result.Outcome == DeployOutcome.KeptNewVersion)
            {
                _journalRecord = _journalRecord.WithUpdate("Done", "Done", utcNow: _utcNow());
                await _journal.WriteCompletedAsync(_journalRecord, ct).ConfigureAwait(false);
            }
            else if (!_startRequested && result.Outcome == DeployOutcome.Failed)
            {
                _journalRecord = _journalRecord.WithUpdate("Aborted", "Aborted", utcNow: _utcNow());
                await _journal.WriteCompletedAsync(_journalRecord, ct).ConfigureAwait(false);
            }
            else
            {
                _journalRecord = _journalRecord.WithUpdate("NeedsManualRecovery", _journalRecord.CompletedPhase, startRequested: _startRequested, utcNow: _utcNow());
                await _journal.WriteIntentAsync(_journalRecord, ct).ConfigureAwait(false);
            }
        }

        private async Task ReverifyBeforeWriteAsync(DeployRequest request, DeploySnapshot snapshot, CancellationToken ct)
        {
            string? image = await ResolveServerImageAsync(request, ct).ConfigureAwait(false);
            if (image is not null && await _backup.IsServerRunningAsync(ct).ConfigureAwait(false))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "server container started unexpectedly before P5 config write", DeployPhase.P5);
            }

            if (snapshot.DeploymentId is not null)
            {
                string currentId = await _backup.ReadDeploymentIdAsync(image, ct).ConfigureAwait(false);
                if (!string.Equals(currentId, snapshot.DeploymentId, StringComparison.Ordinal))
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "database DEPLOYMENT_ID changed between P3 and P5", DeployPhase.P5);
                }
            }

            if (snapshot.SourceSchemaVersion is int expectedSchema)
            {
                int currentSchema = await _backup.ReadSchemaVersionAsync(image, ct).ConfigureAwait(false);
                if (currentSchema != expectedSchema)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "database schema version changed between P3 and P5", DeployPhase.P5);
                }

                ValidateSchemaTransition(request, currentSchema, DeployPhase.P5);
            }

            if (snapshot.RoleMappingRevision is not null)
            {
                string? onDisk = await _shell.ReadTextAsync(_layout.RoleMappingFile, 1024 * 1024, ct).ConfigureAwait(false);
                if (onDisk is null || !string.Equals(SnapshotService.ComputeRevision(onDisk), snapshot.RoleMappingRevision, StringComparison.Ordinal))
                {
                    throw new DeployerException(DeployerErrorCode.RoleMappingInvalid, "role-mapping.json changed between P3 and P5; reload and retry", DeployPhase.P5);
                }
            }
        }

        private static void ValidateSchemaTransition(DeployRequest request, int sourceSchema, DeployPhase phase)
        {
            int? maxSchema = request.Verified.Manifest.FindPackage(request.ServerPackageName)?.MaxSchemaVersion;
            if (maxSchema is null)
            {
                throw new DeployerException(DeployerErrorCode.ManifestInvalid, "server package in manifest has no max_schema_version", phase);
            }

            if (maxSchema.Value < sourceSchema)
            {
                throw new DeployerException(
                    DeployerErrorCode.ManifestInvalid,
                    "server package max_schema_version (" + maxSchema.Value.ToString(CultureInfo.InvariantCulture)
                    + ") cannot run database schema v" + sourceSchema.ToString(CultureInfo.InvariantCulture),
                    phase);
            }

            if (!DeployPlanner.IsSupportedSchemaTransition(sourceSchema, maxSchema.Value))
            {
                throw new DeployerException(
                    DeployerErrorCode.ManifestInvalid,
                    "unsupported schema transition v" + sourceSchema.ToString(CultureInfo.InvariantCulture)
                    + " to v" + maxSchema.Value.ToString(CultureInfo.InvariantCulture),
                    phase);
            }
        }

        private static DeployRequest Need(DeployRequest request) => request ?? throw new ArgumentNullException(nameof(request));

        internal static string ServerImage(string version) => ServerImageName + ":" + version;

        private static string ThumbsImage(string version) => ThumbsImageName + ":" + version;

        // The signer names the packages printwork-server-V.tar.gz and printwork-thumbs-V.tar.gz; the thumbs one must be in the signed list too.
        private static string ThumbsPackage(DeployRequest request) => ThumbsImageName + "-" + request.TargetVersion + ".tar.gz";

        private static string TagOf(string image)
        {
            int colon = image.LastIndexOf(':');
            string tag = colon >= 0 ? image.Substring(colon + 1) : string.Empty;
            if (!PrintWorkSemVer.TryParse(tag, out _))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the version of the existing server image is not known");
            }

            return tag;
        }

        private string Stamp() => _stamp ??= _utcNow().ToUniversalTime().ToString(BackupCatalog.TimeFormat, CultureInfo.InvariantCulture);

        private string TmpFolder() => _layout.TmpFolder(_stamp ?? throw new DeployerException(DeployerErrorCode.StepFailed, "the packages were not downloaded yet"));

        // Decided on the NAS from the .env that is in place now (a restored one after a rollback), so the token never has to come back to this PC.
        private async Task<string?> ProfileAsync(CancellationToken ct) =>
            await _shell.EnvHasValueAsync(_layout.EnvFile, "CLOUDFLARE_TUNNEL_TOKEN", ct).ConfigureAwait(false) ? NasLayout.ComposeProfile : null;

        private static bool IsLockLost(Exception ex) => ex is DeployerException de && de.Code == DeployerErrorCode.DeployLockLost;

        // null means no server image is left (for example after a level 2 uninstall): the database is then read with sqlite3 on the NAS itself.
        private async Task<string?> ResolveServerImageAsync(DeployRequest request, CancellationToken ct)
        {
            if (request.InstalledVersion is not null)
            {
                return ServerImage(request.InstalledVersion);
            }

            CommandResult r = await _ssh.RunAsync(_docker.ContainerImage(), ct).ConfigureAwait(false);
            if (r.Succeeded)
            {
                string image = r.Stdout.Trim();
                return image.Length == 0 ? null : image;
            }

            // Only "there is no such container" means no image is left; a refused sudo or a busy daemon must not pick the host fallback.
            if (r.Stderr.IndexOf("No such object", StringComparison.OrdinalIgnoreCase) >= 0 || r.Stderr.IndexOf("No such container", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return null;
            }

            throw new DeployerException(DeployerErrorCode.StepFailed, "docker could not report the server image (exit " + r.ExitCode.ToString(CultureInfo.InvariantCulture) + ")", DeployPhase.P3);
        }

        private async Task<bool> ImageExistsAsync(string image, CancellationToken ct) =>
            (await _ssh.RunAsync(_docker.ImageExists(image), ct).ConfigureAwait(false)).Succeeded;

        private async Task<IReadOnlyList<string>> ComposeFilesAsync(CancellationToken ct)
        {
            var files = new List<string> { _layout.ComposeFile };
            if (await _shell.ExistsAsync(_layout.ComposeProductionFile, ct).ConfigureAwait(false))
            {
                files.Add(_layout.ComposeProductionFile);
            }

            return files;
        }

        private async Task ComposeUpAsync(DeployPhase phase, CancellationToken ct)
        {
            IReadOnlyList<string> files = await ComposeFilesAsync(ct).ConfigureAwait(false);
            CommandResult up = await _ssh.RunAsync(_docker.ComposeUp(files, _layout.EnvFile, await ProfileAsync(ct).ConfigureAwait(false)), ct).ConfigureAwait(false);
            if (!up.Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "docker compose up failed (exit " + up.ExitCode.ToString(CultureInfo.InvariantCulture) + ")", phase);
            }
        }

        // Bounded by attempts (not by the clock) so a test can run it instantly. Only the right version counts: the old container must not satisfy it.
        private async Task WaitForHealthAsync(string version, DeployPhase phase, CancellationToken ct)
        {
            int max = Math.Max(1, _opts.HealthMaxAttempts);
            DateTime started = _utcNow();
            for (int attempt = 1; attempt <= max; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    HealthSnapshot health = await _probe.GetHealthAsync(NetworkZone.OfficeLan, ct).ConfigureAwait(false);
                    if (string.Equals(health.Version, version, StringComparison.Ordinal))
                    {
                        return;
                    }
                }
                catch (DeployerException ex) when (ex.Code != DeployerErrorCode.DeployLockLost)
                {
                    // The server does not answer yet.
                }

                if (attempt < max)
                {
                    if (_utcNow() - started >= _opts.HealthMaxWait)
                    {
                        break;
                    }

                    await _delay(_opts.HealthPollInterval, ct).ConfigureAwait(false);
                }
            }

            throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "the server did not report version " + version + " within the allowed time", phase);
        }

        private async Task FetchAsync(DeployRequest request, string name, string remoteFolder, CancellationToken ct)
        {
            DeployManifestPackage entry = request.Verified.Manifest.FindPackage(name)
                ?? throw new DeployerException(DeployerErrorCode.ManifestPackageMismatch, "the signed manifest does not list " + name, DeployPhase.P4);
            if (string.IsNullOrWhiteSpace(_opts.LocalSpoolDir))
            {
                throw new DeployerException(DeployerErrorCode.SettingsInvalid, "no local folder is set for downloaded packages", DeployPhase.P4);
            }

            Directory.CreateDirectory(_opts.LocalSpoolDir);
            SweepOldSpoolFiles();
            string local = Path.Combine(_opts.LocalSpoolDir, Guid.NewGuid().ToString("N") + ".part");
            try
            {
                using (Stream source = await _source.OpenPackageAsync(request.TargetVersion, name, ct).ConfigureAwait(false))
                using (var target = new FileStream(local, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, true))
                {
                    await source.CopyToAsync(target, BufferSize, ct).ConfigureAwait(false);
                }

                // The hash is checked on this PC before anything is uploaded, and again on the NAS after the upload. The small client
                // release manifest is read once and the very bytes that were checked are the ones kept for P8.
                if (string.Equals(name, ReleaseManifestName, StringComparison.Ordinal))
                {
                    byte[] data = File.ReadAllBytes(local);
                    using (var memory = new MemoryStream(data, false))
                    {
                        ManifestVerifier.VerifyPackage(request.Verified, name, memory);
                    }

                    _releaseManifest = data;
                }
                else
                {
                    using (FileStream check = File.OpenRead(local))
                    {
                        ManifestVerifier.VerifyPackage(request.Verified, name, check);
                    }
                }

                string remote = remoteFolder + "/" + name;
                await _ssh.UploadAsync(local, remote, ct).ConfigureAwait(false);
                long size = await _shell.SizeAsync(remote, ct).ConfigureAwait(false);
                string sha = await _shell.Sha256Async(remote, ct).ConfigureAwait(false);
                if (size != entry.Size || !string.Equals(sha, entry.Sha256, StringComparison.Ordinal))
                {
                    throw new DeployerException(DeployerErrorCode.ManifestPackageMismatch, "the package " + name + " changed during the upload", DeployPhase.P4);
                }
            }
            finally
            {
                try
                {
                    File.Delete(local);
                }
                catch (IOException)
                {
                    // The spool file is private and small enough to leave for the next cleanup.
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        // Spool files of a run that was killed are removed after a day; the files of the current run are always deleted by the run itself.
        private void SweepOldSpoolFiles()
        {
            try
            {
                foreach (string file in Directory.GetFiles(_opts.LocalSpoolDir, "*.part"))
                {
                    if (File.GetLastWriteTimeUtc(file) < _utcNow().ToUniversalTime().AddDays(-1))
                    {
                        File.Delete(file);
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        // The client's own release-manifest.json must describe exactly the signed client package of this version.
        private void CheckClientReleaseManifest(DeployRequest request)
        {
            DeployManifestPackage client = request.Verified.Manifest.FindPackage(request.ClientPackageName)
                ?? throw new DeployerException(DeployerErrorCode.ManifestPackageMismatch, "the signed manifest does not list the client package", DeployPhase.P4);
            try
            {
                using JsonDocument doc = JsonDocument.Parse(_releaseManifest ?? throw new DeployerException(DeployerErrorCode.StepFailed, "the client release manifest was not downloaded", DeployPhase.P4));
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object
                    || !StringIs(root, "latest_version", request.TargetVersion)
                    || !StringIs(root, "filename", request.ClientPackageName)
                    || !StringIs(root, "sha256", client.Sha256))
                {
                    throw new DeployerException(DeployerErrorCode.ManifestPackageMismatch, "the client release manifest does not match the signed package list", DeployPhase.P4);
                }
            }
            catch (JsonException)
            {
                throw new DeployerException(DeployerErrorCode.ManifestPackageMismatch, "the client release manifest is not valid JSON", DeployPhase.P4);
            }
        }

        private static bool StringIs(JsonElement obj, string property, string expected) =>
            obj.TryGetProperty(property, out JsonElement value)
            && value.ValueKind == JsonValueKind.String
            && string.Equals(value.GetString(), expected, StringComparison.Ordinal);

        // Images this call loaded are removed on its own short timeout, so a cancelled run still cleans up.
        private async Task RemoveImagesQuietlyAsync(List<string> images)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            foreach (string image in images)
            {
                try
                {
                    await _ssh.RunAsync(_docker.RemoveImage(image), cts.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is DeployerException || ex is OperationCanceledException)
                {
                    // Nothing more can be done from here.
                }
            }
        }
    }
}
