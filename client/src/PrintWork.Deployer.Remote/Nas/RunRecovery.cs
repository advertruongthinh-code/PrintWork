using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;

namespace PrintWork.Deployer.Remote.Nas
{
    /// <summary>The one way an unfinished run can be closed, from the state of the NAS.</summary>
    public enum RunResolution
    {
        /// <summary>The new version was never asked to start: put the old configuration back and start the old server.</summary>
        ResumePrevious,

        /// <summary>The new version was started and passes the checks again: it keeps running (owner, 2026-12-25).</summary>
        KeepNewVersion,

        /// <summary>A first install failed before it left a database or a container behind.</summary>
        NothingInstalled,

        /// <summary>The new version was asked to start but does not pass: only a confirmed restore of a backup closes the run.</summary>
        RestoreNeeded,
    }

    /// <summary>
    /// Brings the previous server back before P6, inside the failed run or for a Deployer that died, and closes unfinished runs.
    /// The caller holds the deploy lock and has the owner's confirmation; every check here is repeated right before the change it guards.
    /// </summary>
    public sealed class RunRecovery
    {
        private const int MaxRoleMappingBytes = 1024 * 1024;

        private readonly ISshSession _ssh;
        private readonly IServerProbe _probe;
        private readonly NasLayout _layout;
        private readonly DeployOperationsOptions _opts;
        private readonly DockerCommands _docker;
        private readonly NasShell _shell;
        private readonly SnapshotService _snapshots;
        private readonly DbBackupService _backup;
        private readonly DeploymentJournal _journal;

        public RunRecovery(ISshSession ssh, IRemoteFileSystem files, IServerProbe probe, RemoteCapabilities caps, NasLayout layout, DeployOperationsOptions options)
        {
            _ssh = ssh ?? throw new ArgumentNullException(nameof(ssh));
            _probe = probe ?? throw new ArgumentNullException(nameof(probe));
            _layout = layout ?? throw new ArgumentNullException(nameof(layout));
            _opts = options ?? throw new ArgumentNullException(nameof(options));
            _docker = new DockerCommands(caps);
            _shell = new NasShell(ssh, layout, caps);
            int uid = options.Env.PrintworkUid;
            int gid = options.Env.PrintworkGid;
            _snapshots = new SnapshotService(_shell, layout, uid, gid, options.UtcNow);
            _backup = new DbBackupService(ssh, _shell, files, layout, _docker, uid, gid, options.UtcNow, options.CreatedBy, new HostSqliteCommands(caps));
            _journal = new DeploymentJournal(_shell, layout);
        }

        /// <summary>How this run can be closed. Read-only.</summary>
        public async Task<RunResolution> InspectAsync(DeploymentJournalRecord run, CancellationToken ct)
        {
            if (!run.StartRequested)
            {
                return RunResolution.ResumePrevious;
            }

            if (await IsNothingInstalledAsync(run, ct).ConfigureAwait(false))
            {
                return RunResolution.NothingInstalled;
            }

            try
            {
                await CheckNewVersionAsync(run, ct).ConfigureAwait(false);
                return RunResolution.KeepNewVersion;
            }
            catch (DeployerException)
            {
                return RunResolution.RestoreNeeded;
            }
        }

        /// <summary>Carries out the resolution the owner confirmed, after checking again that it still applies, and closes the journal.</summary>
        public async Task ResolveAsync(DeploymentJournalRecord run, RunResolution confirmed, string actor, CancellationToken ct)
        {
            string how;
            switch (confirmed)
            {
                case RunResolution.ResumePrevious:
                    await ResumeAsync(run, ct).ConfigureAwait(false);
                    how = "previous-version-resumed";
                    break;
                case RunResolution.KeepNewVersion:
                    await CheckNewVersionAsync(run, ct).ConfigureAwait(false);
                    // What was still different when the owner closed the run stays readable in the journal.
                    how = "new-version-kept;rights-differences=" + await CountOpenDifferencesAsync(run, ct).ConfigureAwait(false);
                    break;
                case RunResolution.NothingInstalled when await IsNothingInstalledAsync(run, ct).ConfigureAwait(false):
                    how = "nothing-installed";
                    break;
                default:
                    throw new DeployerException(DeployerErrorCode.UnfinishedRun, "this run can only be closed by restoring a backup");
            }

            await CloseAsync(run, actor, how, ct).ConfigureAwait(false);
        }

        /// <summary>Writes the terminal state of a run a person resolved: who and how.</summary>
        public Task CloseAsync(DeploymentJournalRecord run, string actor, string resolution, CancellationToken ct) =>
            _journal.WriteCompletedAsync(run.Resolve(actor, resolution, _opts.UtcNow()), ct);

        /// <summary>
        /// Throws unless the database and role mapping are still the ones recorded at P3 (null values are not known and not compared) and,
        /// when asked for, no server runs that could write them.
        /// </summary>
        internal async Task CheckUnchangedAsync(
            string? image, string? deploymentId, int? schema, string? revision, bool mustBeStopped, DeployPhase phase, CancellationToken ct)
        {
            if (mustBeStopped && await _backup.IsServerRunningAsync(ct).ConfigureAwait(false))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the server container runs although it must be stopped", phase);
            }

            if (deploymentId is not null
                && !string.Equals(await _backup.ReadDeploymentIdAsync(image, ct).ConfigureAwait(false), deploymentId, StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "database DEPLOYMENT_ID changed since P3", phase);
            }

            if (schema is int expectedSchema && await _backup.ReadSchemaVersionAsync(image, ct).ConfigureAwait(false) != expectedSchema)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "database schema version is not the expected one", phase);
            }

            if (revision is not null
                && !string.Equals(await ReadRoleMappingRevisionAsync(ct).ConfigureAwait(false), revision, StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.RoleMappingInvalid, "role-mapping.json changed since P3; reload and retry", phase);
            }
        }

        /// <summary>SHA-256 of the active role-mapping.json; null when there is none.</summary>
        internal async Task<string?> ReadRoleMappingRevisionAsync(CancellationToken ct)
        {
            string? text = await _shell.ReadTextAsync(_layout.RoleMappingFile, MaxRoleMappingBytes, ct).ConfigureAwait(false);
            return text is null ? null : SnapshotService.ComputeRevision(text);
        }

        /// <summary>Starts the container that P3 stopped, on the mapping it had then, and returns only once it is healthy.</summary>
        internal async Task StartPreviousAsync(string version, string? revision, CancellationToken ct)
        {
            await CheckUnchangedAsync(null, null, null, revision, mustBeStopped: false, DeployPhase.None, ct).ConfigureAwait(false);
            CommandResult r = await _ssh.RunAsync(_docker.RestartContainer(), ct).ConfigureAwait(false);
            if (!r.Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the previous server container did not start (exit " + r.ExitCode.ToString(CultureInfo.InvariantCulture) + ")");
            }

            await RequireHealthyAsync(version, ct).ConfigureAwait(false);
        }

        // Bounded by attempts (not by the clock) so a test can run it instantly. Only the right version counts: the old container must not satisfy it.
        internal async Task<HealthSnapshot> WaitForHealthAsync(string version, DeployPhase phase, CancellationToken ct)
        {
            int max = Math.Max(1, _opts.HealthMaxAttempts);
            DateTime started = _opts.UtcNow();
            for (int attempt = 1; attempt <= max; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    HealthSnapshot health = await _probe.GetHealthAsync(NetworkZone.OfficeLan, ct).ConfigureAwait(false);
                    if (string.Equals(health.Version, version, StringComparison.Ordinal))
                    {
                        return health;
                    }
                }
                catch (DeployerException ex) when (ex.Code != DeployerErrorCode.DeployLockLost)
                {
                    // The server does not answer yet.
                }

                if (attempt < max)
                {
                    if (_opts.UtcNow() - started >= _opts.HealthMaxWait)
                    {
                        break;
                    }

                    await _opts.Delay(_opts.HealthPollInterval, ct).ConfigureAwait(false);
                }
            }

            throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "the server did not report version " + version + " within the allowed time", phase);
        }

        private async Task RequireHealthyAsync(string version, CancellationToken ct)
        {
            if (!(await WaitForHealthAsync(version, DeployPhase.None, ct).ConfigureAwait(false)).DbOk)
            {
                throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "the previous server answers but its database is not ok");
            }
        }

        private async Task ResumeAsync(DeploymentJournalRecord run, CancellationToken ct)
        {
            if (run.StartRequested)
            {
                throw new DeployerException(DeployerErrorCode.UnfinishedRun, "the start of the new version was already requested");
            }

            bool upgrade = run.Mode == "Upgrade";
            bool restore = upgrade && run.SnapshotFolder is not null;
            bool start = run.InitiallyRunning == true;
            if (!await _shell.ExistsAsync(_layout.DatabaseFile, ct).ConfigureAwait(false))
            {
                if (upgrade || start)
                {
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the database is missing");
                }

                // A first install that stopped before P6: there is nothing to put back or start.
                return;
            }

            string? image = run.PreviousVersion is null ? null : DeployOperations.ServerImage(run.PreviousVersion);

            // Only what will run again is held against the mapping of P3; a Bootstrap record may name a mapping that was never written.
            string? revision = restore || start ? run.RoleMappingRevision : null;
            await CheckUnchangedAsync(image, run.DeploymentId, run.SourceSchemaVersion, revision, mustBeStopped: false, DeployPhase.None, ct).ConfigureAwait(false);
            if (image is null || !(restore || start))
            {
                return;
            }

            if (!string.Equals(await _backup.ContainerImageAsync(ct).ConfigureAwait(false), image, StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the server container is not the previous version");
            }

            bool running = await _backup.IsServerRunningAsync(ct).ConfigureAwait(false);
            if (restore)
            {
                if (running)
                {
                    // Somebody started it by hand in the meantime; it is started again below on the configuration that is put back.
                    await _ssh.RunAsync(_docker.StopContainer(), ct).ConfigureAwait(false);
                    start = true;
                    running = false;
                }

                await CheckUnchangedAsync(image, run.DeploymentId, run.SourceSchemaVersion, revision, mustBeStopped: true, DeployPhase.None, ct).ConfigureAwait(false);
                await _snapshots.RestoreConfigAsync(new DeploySnapshot(run.SnapshotFolder!, run.BackupId, true, true), ct).ConfigureAwait(false);
            }

            if (running)
            {
                await RequireHealthyAsync(run.PreviousVersion!, ct).ConfigureAwait(false);
            }
            else if (start)
            {
                await StartPreviousAsync(run.PreviousVersion!, revision, ct).ConfigureAwait(false);
            }
        }

        private async Task CheckNewVersionAsync(DeploymentJournalRecord run, CancellationToken ct)
        {
            HealthSnapshot health = await _probe.GetHealthAsync(NetworkZone.OfficeLan, ct).ConfigureAwait(false);
            if (!run.StartRequested || run.DeploymentId is null || run.TargetSchemaVersion is null || !health.DbOk || !health.RoleMappingLoaded
                || !string.Equals(health.Version, run.TargetVersion, StringComparison.Ordinal)
                || !string.Equals(health.DeploymentId, run.DeploymentId, StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "the new version does not run as this run left it");
            }

            await CheckUnchangedAsync(DeployOperations.ServerImage(run.TargetVersion), run.DeploymentId, run.TargetSchemaVersion, null,
                mustBeStopped: false, DeployPhase.None, ct).ConfigureAwait(false);
        }

        private async Task<string> CountOpenDifferencesAsync(DeploymentJournalRecord run, CancellationToken ct)
        {
            if (run.SnapshotFolder is null)
            {
                return "unknown";
            }

            try
            {
                return (await _snapshots.CompareRightsAsync(run.SnapshotFolder, ct).ConfigureAwait(false)).Count.ToString(CultureInfo.InvariantCulture);
            }
            catch (DeployerException)
            {
                // A damaged snapshot must not keep a healthy server's run open for ever.
                return "unknown";
            }
        }

        private async Task<bool> IsNothingInstalledAsync(DeploymentJournalRecord run, CancellationToken ct) =>
            run.Mode == "Bootstrap"
            && !await _shell.ExistsAsync(_layout.DatabaseFile, ct).ConfigureAwait(false)
            && await _backup.ContainerImageAsync(ct).ConfigureAwait(false) is null;
    }
}
