using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;

namespace PrintWork.Deployer.Remote.Nas
{
    /// <summary>The one way an unfinished run can be closed, from the state of the NAS. Every state has one, so no run stays open for ever.</summary>
    public enum RunResolution
    {
        /// <summary>The old server and its database are still there: put the old configuration back and start it again.</summary>
        ResumePrevious,

        /// <summary>The new version runs: it keeps running, with the rights it has now (owner, 2026-12-25).</summary>
        KeepNewVersion,

        /// <summary>The new version does not work: the old version comes back with the backup of P3. Later orders are lost.</summary>
        ReturnToPrevious,

        /// <summary>There is no usable way back: stop, keep the data and close, so that a corrected version can be deployed.</summary>
        RetryInstall,

        /// <summary>A first install failed before it made a database: remove its containers.</summary>
        NothingInstalled,
    }

    /// <summary>What the owner is shown before confirming. The confirmation only counts for exactly this state of the rights.</summary>
    public sealed class RunInspection
    {
        internal RunInspection(string? roleMappingRevision, bool rightsFileInvalid, IReadOnlyList<RoleMappingDifference>? rights)
        {
            RoleMappingRevision = roleMappingRevision;
            RightsFileInvalid = rightsFileInvalid;
            Rights = rights;
        }

        public RunResolution Way { get; internal set; }

        /// <summary>A second way the owner may choose instead, asked separately: the new version works but lets nobody log in.</summary>
        public RunResolution? Alternative { get; internal set; }

        /// <summary>The new version answered with a sound database. What answers is never stopped by a decision made while it did not.</summary>
        public bool NewVersionAnswered { get; internal set; }

        /// <summary>The previous version answered with a sound database.</summary>
        public bool PreviousAnswered { get; internal set; }

        /// <summary>SHA-256 of the role-mapping.json the list of rights was made from; null when there is no such file.</summary>
        public string? RoleMappingRevision { get; }

        /// <summary>Who has another role than before the run; null when that could not be compared.</summary>
        public IReadOnlyList<RoleMappingDifference>? Rights { get; }

        /// <summary>role-mapping.json is missing or cannot be read as one. A server that starts on it lets nobody in.</summary>
        public bool RightsFileInvalid { get; }

        /// <summary>The running server has loaded other rights than the file holds, so the list above is not what is in use.</summary>
        public bool RightsNotLoaded { get; internal set; }

        /// <summary>The previous version runs and does not report which rights it uses, so nobody can tell.</summary>
        public bool RightsNotReported { get; internal set; }

        /// <summary>A login on the new version worked, in P7 or just now.</summary>
        public bool LoginProven { get; internal set; }

        /// <summary>The server's answer to a repeated login that was refused; null when it was not repeated.</summary>
        public string? LoginCode { get; internal set; }

        /// <summary>The configuration saved at P3 is damaged, so the one the run wrote stays until the next deployment.</summary>
        public bool ConfigurationLost { get; internal set; }
    }

    /// <summary>
    /// Brings the previous server back before P6, inside the failed run or for a Deployer that died, and closes unfinished runs.
    /// The caller holds the deploy lock and has the owner's confirmation; every check here is repeated right before the change it guards.
    /// </summary>
    public sealed class RunRecovery
    {
        // Start of the journal's failure once the previous version was started by a resolution and did not work either.
        private const string PreviousFailed = "previous-version-failed: ";
        private const int MaxRoleMappingBytes = 1024 * 1024;

        private static readonly string[] StackContainers = { "printwork-server", "printwork-thumbs", "printwork-cloudflared" };

        // Refusals that say something about the account or its rights. After any other one probably nobody can log in, often because the
        // domain controller does not answer, which is no fault of the new version.
        private static readonly string[] AccountCodes =
            { DeployPlanner.InvalidCredentialsCode, DeployPlanner.AccountLockedCode, "ad_role_unmapped", "ad_role_conflict" };

        private readonly ISshSession _ssh;
        private readonly IServerProbe _probe;
        private readonly RemoteCapabilities _caps;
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
            _caps = caps ?? throw new ArgumentNullException(nameof(caps));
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

        /// <summary>How this run can be closed and what the owner has to know. Changes nothing; a given canary logs in once.</summary>
        public async Task<RunInspection> InspectAsync(DeploymentJournalRecord run, CanaryAccount? canary, CancellationToken ct)
        {
            (string? revision, string? rights, _) = await ReadRoleMappingAsync(ct).ConfigureAwait(false);
            var seen = new RunInspection(revision, rights is null, await CompareRightsAsync(run, revision, ct).ConfigureAwait(false));
            seen.Way = await FindWayAsync(run, seen, canary, ct).ConfigureAwait(false);
            return seen;
        }

        private async Task<RunResolution> FindWayAsync(DeploymentJournalRecord run, RunInspection seen, CanaryAccount? canary, CancellationToken ct)
        {
            if (await IsNothingInstalledAsync(run, ct).ConfigureAwait(false))
            {
                return RunResolution.NothingInstalled;
            }

            // Tried once and not working: the same way again would only fail again.
            bool triedPrevious = run.Failure?.StartsWith(PreviousFailed, StringComparison.Ordinal) == true;
            seen.PreviousAnswered = await HoldsAsync(() => CheckPreviousAsync(run, seen, mustAnswer: true, ct)).ConfigureAwait(false);
            if (seen.PreviousAnswered || (!run.StartRequested && !triedPrevious && await HoldsAsync(() => CheckPreviousAsync(run, seen, mustAnswer: false, ct)).ConfigureAwait(false)))
            {
                seen.ConfigurationLost = !run.StartRequested && run.SnapshotFolder is not null
                    && !await HoldsAsync(() => _snapshots.OpenAsync(run.SnapshotFolder, ct)).ConfigureAwait(false);
                return RunResolution.ResumePrevious;
            }

            if (await HoldsAsync(() => CheckNewVersionAsync(run, seen, canary, ct)).ConfigureAwait(false))
            {
                if (seen.LoginCode is not null && Array.IndexOf(AccountCodes, seen.LoginCode) < 0 && await HoldsAsync(() => CheckWayBackAsync(run, ct)).ConfigureAwait(false))
                {
                    seen.Alternative = RunResolution.ReturnToPrevious;
                }

                return RunResolution.KeepNewVersion;
            }

            return !triedPrevious && await HoldsAsync(() => CheckWayBackAsync(run, ct)).ConfigureAwait(false) ? RunResolution.ReturnToPrevious : RunResolution.RetryInstall;
        }

        /// <summary>
        /// Carries out what the owner confirmed, after checking again that it still applies, and closes the journal. keepAlive renews the
        /// deploy lock before every step that stops, replaces or starts something.
        /// </summary>
        public async Task ResolveAsync(DeploymentJournalRecord run, RunInspection seen, string actor, Func<CancellationToken, Task> keepAlive, CancellationToken ct)
        {
            await RequireSeenRightsAsync(seen, ct).ConfigureAwait(false);
            if (seen.RightsFileInvalid && seen.Way is RunResolution.ResumePrevious or RunResolution.ReturnToPrevious)
            {
                throw new DeployerException(DeployerErrorCode.RightsFileInvalid, "role-mapping.json is missing or invalid, so the old server would let nobody in");
            }

            string how;
            switch (seen.Way)
            {
                case RunResolution.ResumePrevious:
                    RequireLoaded(seen);
                    await ResumeAsync(run, seen, keepAlive, ct).ConfigureAwait(false);
                    how = seen.ConfigurationLost ? "previous-version-resumed;configuration-not-restored" : "previous-version-resumed";
                    break;
                case RunResolution.KeepNewVersion:
                    // Without the canary: the login was judged when the owner looked, and every try counts against the account.
                    await CheckNewVersionAsync(run, seen, null, ct).ConfigureAwait(false);
                    how = "new-version-kept;login=" + (seen.LoginProven ? "ok" : seen.LoginCode ?? "not-repeated");
                    break;
                case RunResolution.ReturnToPrevious:
                    run = await ReturnAsync(run, seen, keepAlive, ct).ConfigureAwait(false);
                    how = "returned-to-previous;before=" + (run.KeptDatabase ?? "none");
                    break;
                case RunResolution.RetryInstall:
                    await keepAlive(ct).ConfigureAwait(false);
                    await RequireStillDownAsync(run, seen, ct).ConfigureAwait(false);
                    await StopServerAsync(ct).ConfigureAwait(false);
                    how = "stopped-with-data-kept";
                    break;
                default:
                    if (!await IsNothingInstalledAsync(run, ct).ConfigureAwait(false))
                    {
                        throw new DeployerException(DeployerErrorCode.UnfinishedRun, "a database appeared, so this is no empty install any more");
                    }

                    await keepAlive(ct).ConfigureAwait(false);
                    foreach (string id in (await ReadProjectContainersAsync(ct).ConfigureAwait(false)).Values)
                    {
                        await RunAsync(_docker.RemoveContainer(id), "a container of the failed install could not be removed", ct).ConfigureAwait(false);
                    }

                    // The rights this run brought along, unless somebody edited them since. Left behind, the next install would keep them.
                    if (run.RoleMappingCreated && seen.RoleMappingRevision == run.RoleMappingRevision
                        && await ReadRoleMappingRevisionAsync(ct).ConfigureAwait(false) == run.RoleMappingRevision)
                    {
                        await _shell.RemoveFileAsync(_layout.RoleMappingFile, ct).ConfigureAwait(false);
                    }

                    how = "nothing-installed";
                    break;
            }

            if (seen.Way is not (RunResolution.RetryInstall or RunResolution.NothingInstalled))
            {
                // Rights saved meanwhile never keep a server down (owner, 2026-12-25): it works with them, and the run stays open until the
                // owner has seen them.
                await RequireSeenRightsAsync(seen, ct).ConfigureAwait(false);
                RequireLoaded(seen);
            }

            // The rights the owner accepted stay readable in the journal.
            how += ";rights=" + (seen.RoleMappingRevision ?? "none")
                + ";rights-differences=" + (seen.Rights is null ? "unknown" : seen.Rights.Count.ToString(CultureInfo.InvariantCulture))
                + (seen.RightsNotReported ? ";rights-in-use=not-reported" : string.Empty);
            await keepAlive(ct).ConfigureAwait(false);
            await _journal.WriteCompletedAsync(run.Resolve(actor, how, _opts.UtcNow()), ct).ConfigureAwait(false);
        }

        private async Task RequireSeenRightsAsync(RunInspection seen, CancellationToken ct)
        {
            if (!string.Equals(await ReadRoleMappingRevisionAsync(ct).ConfigureAwait(false), seen.RoleMappingRevision, StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.RightsChanged, "role-mapping.json changed after the owner saw the rights");
            }
        }

        // The owner was shown the file. While the server works with something else, that confirmation is not about the rights in use.
        private static void RequireLoaded(RunInspection seen)
        {
            if (seen.RightsNotLoaded)
            {
                throw new DeployerException(seen.RightsFileInvalid ? DeployerErrorCode.RightsFileInvalid : DeployerErrorCode.RightsNotLoaded,
                    "the server has loaded other rights than role-mapping.json holds");
            }
        }

        /// <summary>Who has another role now than before the run; null when that cannot be told. Read-only.</summary>
        public async Task<IReadOnlyList<RoleMappingDifference>?> CompareRightsAsync(DeploymentJournalRecord run, CancellationToken ct) =>
            await CompareRightsAsync(run, await ReadRoleMappingRevisionAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);

        private async Task<IReadOnlyList<RoleMappingDifference>?> CompareRightsAsync(DeploymentJournalRecord run, string? revision, CancellationToken ct)
        {
            if (revision is not null && string.Equals(revision, run.RoleMappingRevision, StringComparison.Ordinal))
            {
                return Array.Empty<RoleMappingDifference>();
            }

            if (run.SnapshotFolder is null)
            {
                return null;
            }

            try
            {
                return (await _snapshots.CompareRightsAsync(run.SnapshotFolder, ct).ConfigureAwait(false)).Differences;
            }
            catch (DeployerException ex) when (ex.Code != DeployerErrorCode.ConnectionFailed)
            {
                return null;
            }
        }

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
        internal async Task<string?> ReadRoleMappingRevisionAsync(CancellationToken ct) => (await ReadRoleMappingAsync(ct).ConfigureAwait(false)).Revision;

        /// <summary>The SHA-256 of the file's bytes, the hash of the permissions in it (null when it is no valid role mapping) and its text.</summary>
        internal async Task<(string? Revision, string? Rights, string? Text)> ReadRoleMappingAsync(CancellationToken ct)
        {
            string? text = await _shell.ReadTextAsync(_layout.RoleMappingFile, MaxRoleMappingBytes, ct).ConfigureAwait(false);
            if (text is null)
            {
                return (null, null, null);
            }

            string revision = SnapshotService.ComputeRevision(text);
            try
            {
                return (revision, RoleMappingFile.Parse(text).CanonicalHash(), text);
            }
            catch (DeployerException)
            {
                return (revision, null, text);
            }
        }

        /// <summary>
        /// Starts the container that P3 stopped and returns only once it is healthy. It stays stopped when the database is not the one it was
        /// stopped with, or when no valid role-mapping.json is there. Rights edited in between do not keep it down (owner, 2026-12-25): then
        /// the answer is false, and the caller has to tell the owner. null values are not known and not compared.
        /// </summary>
        internal async Task<bool> StartPreviousAsync(string version, string? deploymentId, int? schema, string? rights, bool stopProven, CancellationToken ct)
        {
            try
            {
                await CheckUnchangedAsync(DeployOperations.ServerImage(version), deploymentId, schema, null, mustBeStopped: false, DeployPhase.None, ct).ConfigureAwait(false);
            }
            catch (DeployerException ex) when (ex.Code == DeployerErrorCode.BackupInvalid)
            {
                // It could not be read, which proves no change. The server itself refuses a foreign or newer database.
            }

            string now = (await ReadRoleMappingAsync(ct).ConfigureAwait(false)).Rights
                ?? throw new DeployerException(DeployerErrorCode.RightsFileInvalid, "role-mapping.json is missing or invalid, so the server would let nobody in");

            // Running after a proven stop means that somebody started it. After a lost answer to the stop it may still be going down, and
            // restart waits for that.
            if (!stopProven || !await _backup.IsServerRunningAsync(ct).ConfigureAwait(false))
            {
                await RunAsync(_docker.RestartContainer(), "the previous server container did not start", ct).ConfigureAwait(false);
            }

            await RequireHealthyAsync(version, ct).ConfigureAwait(false);
            return rights is null || string.Equals(rights, now, StringComparison.Ordinal);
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

        // The old container on the database of P3. After start_requested the database may have changed, so then only an old server that already
        // answers again counts: a return that was cut off after its last step, or one made by hand.
        private async Task CheckPreviousAsync(DeploymentJournalRecord run, RunInspection seen, bool mustAnswer, CancellationToken ct)
        {
            bool notLoaded = false;
            bool notReported = false;
            if (run.PreviousVersion is null
                || !await _shell.ExistsAsync(_layout.DatabaseFile, ct).ConfigureAwait(false)
                || !string.Equals(await _backup.ContainerImageAsync(ct).ConfigureAwait(false), DeployOperations.ServerImage(run.PreviousVersion), StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the previous server or its database is not there");
            }

            if (mustAnswer)
            {
                HealthSnapshot health = await _probe.GetHealthAsync(NetworkZone.OfficeLan, ct).ConfigureAwait(false);
                if (!health.DbOk || !string.Equals(health.Version, run.PreviousVersion, StringComparison.Ordinal))
                {
                    throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "the previous server does not run");
                }

                string? rights = (await ReadRoleMappingAsync(ct).ConfigureAwait(false)).Rights;
                notLoaded = rights is null || health.HasOtherRights(rights);
                notReported = health.RoleMappingLoaded is null;
            }

            await CheckUnchangedAsync(DeployOperations.ServerImage(run.PreviousVersion), run.DeploymentId, run.SourceSchemaVersion, null,
                mustBeStopped: false, DeployPhase.None, ct).ConfigureAwait(false);
            seen.RightsNotLoaded = notLoaded;
            seen.RightsNotReported = notReported;
        }

        private async Task ResumeAsync(DeploymentJournalRecord run, RunInspection seen, Func<CancellationToken, Task> keepAlive, CancellationToken ct)
        {
            await CheckPreviousAsync(run, seen, mustAnswer: run.StartRequested, ct).ConfigureAwait(false);
            if (run.StartRequested)
            {
                return;
            }

            string version = run.PreviousVersion!;
            string image = DeployOperations.ServerImage(version);
            bool start = run.InitiallyRunning == true;
            bool running = await _backup.IsServerRunningAsync(ct).ConfigureAwait(false);
            if (run.SnapshotFolder is not null && !seen.ConfigurationLost && !await _snapshots.IsConfigInPlaceAsync(run.SnapshotFolder, ct).ConfigureAwait(false))
            {
                if (running)
                {
                    // It is started again below, on the configuration that is put back.
                    await keepAlive(ct).ConfigureAwait(false);
                    await StopServerAsync(ct).ConfigureAwait(false);
                    start = true;
                    running = false;
                }

                await CheckUnchangedAsync(image, run.DeploymentId, run.SourceSchemaVersion, null, mustBeStopped: true, DeployPhase.None, ct).ConfigureAwait(false);
                await _snapshots.RestoreConfigAsync(await _snapshots.OpenAsync(run.SnapshotFolder, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            }

            if (running)
            {
                await TryPreviousAsync(run, () => RequireHealthyAsync(version, ct), ct).ConfigureAwait(false);
            }
            else if (start)
            {
                await keepAlive(ct).ConfigureAwait(false);

                // Not left to the start below: a database that is not the old one says nothing against the old version.
                await CheckUnchangedAsync(image, run.DeploymentId, run.SourceSchemaVersion, null, mustBeStopped: false, DeployPhase.None, ct).ConfigureAwait(false);
                await TryPreviousAsync(run, () => StartPreviousAsync(version, null, null, null, stopProven: true, ct), ct).ConfigureAwait(false);
            }

            if (running || start)
            {
                await CheckPreviousAsync(run, seen, mustAnswer: true, ct).ConfigureAwait(false);
            }
        }

        // The journal remembers that the previous version does not start or does not work, so that the next look offers another way.
        private async Task TryPreviousAsync(DeploymentJournalRecord run, Func<Task> start, CancellationToken ct)
        {
            try
            {
                await start().ConfigureAwait(false);
            }
            catch (DeployerException ex) when (ex.Code is DeployerErrorCode.HealthCheckFailed or DeployerErrorCode.StepFailed)
            {
                await _journal.WriteIntentAsync(run.WithUpdate("NeedsManualRecovery", run.CompletedPhase, utcNow: _opts.UtcNow(),
                    failure: PreviousFailed + ex.Message + "; before that: " + (run.Failure ?? "none")), ct).ConfigureAwait(false);
                throw;
            }
        }

        private async Task CheckNewVersionAsync(DeploymentJournalRecord run, RunInspection seen, CanaryAccount? canary, CancellationToken ct)
        {
            HealthSnapshot health = await _probe.GetHealthAsync(NetworkZone.OfficeLan, ct).ConfigureAwait(false);
            string? rights = (await ReadRoleMappingAsync(ct).ConfigureAwait(false)).Rights;
            if (!run.StartRequested || run.DeploymentId is null || run.TargetSchemaVersion is null || !health.DbOk
                || health.RoleMappingLoaded is null || (rights is not null && health.RoleMappingLoaded == false)
                || !string.Equals(health.Version, run.TargetVersion, StringComparison.Ordinal)
                || !string.Equals(health.DeploymentId, run.DeploymentId, StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "the new version does not run as this run left it");
            }

            await CheckUnchangedAsync(DeployOperations.ServerImage(run.TargetVersion), run.DeploymentId, run.TargetSchemaVersion, null,
                mustBeStopped: false, DeployPhase.None, ct).ConfigureAwait(false);
            seen.NewVersionAnswered = true;
            seen.RightsNotLoaded = rights is null || health.HasOtherRights(rights);
            if (run.CompletedPhase == "P7")
            {
                seen.LoginProven = true;
            }
            else if (canary is not null)
            {
                CanaryResult login;
                try
                {
                    login = await _probe.LoginCanaryAsync(canary, ct).ConfigureAwait(false);
                }
                catch (DeployerException ex) when (ex.Code == DeployerErrorCode.CanaryFailed)
                {
                    login = new CanaryResult(false, null, "no_answer");
                }

                seen.LoginProven = login.LoggedIn;

                // It goes into the journal, which has to stay readable whatever the server answers.
                seen.LoginCode = login.LoggedIn ? null : DeployPlanner.ServerCode(login.ErrorCode);
            }
        }

        // Right before a stop: a server that did not answer when the owner decided, but answers now, may hold orders taken since.
        private async Task RequireStillDownAsync(DeploymentJournalRecord run, RunInspection seen, CancellationToken ct)
        {
            var now = new RunInspection(seen.RoleMappingRevision, seen.RightsFileInvalid, seen.Rights);
            if ((!seen.NewVersionAnswered && await HoldsAsync(() => CheckNewVersionAsync(run, now, null, ct)).ConfigureAwait(false))
                || (!seen.PreviousAnswered && await HoldsAsync(() => CheckPreviousAsync(run, now, mustAnswer: true, ct)).ConfigureAwait(false)))
            {
                throw new DeployerException(DeployerErrorCode.RunChanged, "a server that was down when the owner decided answers again");
            }
        }

        // Everything the way back needs, checked before the server is stopped.
        private async Task CheckWayBackAsync(DeploymentJournalRecord run, CancellationToken ct)
        {
            if (run.PreviousVersion is null || run.BackupId is null || run.BackupSha256 is null || run.SnapshotFolder is null || run.DeploymentId is null || run.SourceSchemaVersion is null)
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "this run made no backup of a previous version");
            }

            foreach (string image in new[] { DeployOperations.ServerImage(run.PreviousVersion), DeployOperations.ThumbsImage(run.PreviousVersion) })
            {
                await RunAsync(_docker.ImageExists(image), "an image of the previous version is not on the NAS any more", ct).ConfigureAwait(false);
            }

            await _snapshots.OpenAsync(run.SnapshotFolder, ct).ConfigureAwait(false);
            await _shell.RequireSha256Async(_layout.BackupFile(run.BackupId), run.BackupSha256, ct).ConfigureAwait(false);
        }

        // Every step can be repeated: a return that was cut off is offered again and starts over. The answer names the replaced database.
        private async Task<DeploymentJournalRecord> ReturnAsync(DeploymentJournalRecord run, RunInspection seen, Func<CancellationToken, Task> keepAlive, CancellationToken ct)
        {
            await CheckWayBackAsync(run, ct).ConfigureAwait(false);
            string image = DeployOperations.ServerImage(run.PreviousVersion!);
            string stage = _layout.DataDir + "/.restore-" + run.RunId + ".sqlite";

            // The copy is made ready while the server may still run, so a bad backup stops here and nothing was touched.
            string staged = await _backup.StageBackupAsync(image, run.BackupId!, run.BackupSha256!, stage, run.DeploymentId!, run.SourceSchemaVersion!.Value, ct).ConfigureAwait(false);
            await keepAlive(ct).ConfigureAwait(false);
            await RequireStillDownAsync(run, seen, ct).ConfigureAwait(false);
            await StopServerAsync(ct).ConfigureAwait(false);
            if (await KeepCurrentDatabaseAsync(run, image, ct).ConfigureAwait(false) is string kept && run.KeptDatabase?.Contains(kept) != true)
            {
                // Before it is replaced: should the old version not start either, the owner still has to learn where the later orders are.
                run = run.WithUpdate(run.IntendedPhase, run.CompletedPhase, utcNow: _opts.UtcNow(), keptDatabase: run.KeptDatabase is null ? kept : run.KeptDatabase + ", " + kept);
                await _journal.WriteIntentAsync(run, ct).ConfigureAwait(false);
            }

            await keepAlive(ct).ConfigureAwait(false);
            await _shell.RequireSha256Async(stage, staged, ct).ConfigureAwait(false);
            await _shell.RemoveFileAsync(_layout.DatabaseFile + "-wal", ct).ConfigureAwait(false);
            await _shell.RemoveFileAsync(_layout.DatabaseFile + "-shm", ct).ConfigureAwait(false);
            await _shell.ReplaceDatabaseFromStageAsync(stage, ct).ConfigureAwait(false);
            DeploySnapshot snapshot = await _snapshots.OpenAsync(run.SnapshotFolder!, ct).ConfigureAwait(false);
            await _snapshots.RestoreConfigAsync(snapshot, ct).ConfigureAwait(false);
            await _snapshots.RestoreReleaseManifestAsync(snapshot, ct).ConfigureAwait(false);

            await keepAlive(ct).ConfigureAwait(false);
            await TryPreviousAsync(run, async () =>
            {
                await ComposeUpAsync(DeployPhase.None, ct).ConfigureAwait(false);
                await RequireHealthyAsync(run.PreviousVersion!, ct).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
            await CheckPreviousAsync(run, seen, mustAnswer: true, ct).ConfigureAwait(false);
            return run;
        }

        // null: there was none.
        private async Task<string?> KeepCurrentDatabaseAsync(DeploymentJournalRecord run, string image, CancellationToken ct)
        {
            try
            {
                return await _backup.BackUpAsync(run.TargetVersion, run.DeploymentId!, image, BackupReason.PreRestore, ct).ConfigureAwait(false);
            }
            catch (DeployerException ex) when (ex.Code == DeployerErrorCode.BackupInvalid)
            {
                // SQLite cannot back up a damaged database, and that must not close the way out: its bytes are kept instead, the first time only.
                string name = ".before-restore-" + run.RunId + ".sqlite";
                string copy = _layout.DataDir + "/" + name;
                if (!await _shell.ExistsAsync(copy, ct).ConfigureAwait(false))
                {
                    await _shell.CopyAsync(_layout.DatabaseFile + "-wal", copy + "-wal", "0600", _opts.Env.PrintworkUid, _opts.Env.PrintworkGid, ct).ConfigureAwait(false);
                    await _shell.CopyAsync(_layout.DatabaseFile, copy, "0600", _opts.Env.PrintworkUid, _opts.Env.PrintworkGid, ct).ConfigureAwait(false);
                }

                return name;
            }
        }

        // Also for a container that is not running at this moment: one that keeps crashing is started again by Docker until it is stopped.
        private async Task StopServerAsync(CancellationToken ct)
        {
            if (await _backup.ContainerImageAsync(ct).ConfigureAwait(false) is null)
            {
                return;
            }

            await RunAsync(_docker.StopContainer(), "the server container could not be stopped", ct).ConfigureAwait(false);
            if (await _backup.IsServerRunningAsync(ct).ConfigureAwait(false))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the server container still runs after it was stopped");
            }
        }

        internal async Task<IReadOnlyList<string>> ComposeFilesAsync(CancellationToken ct)
        {
            var files = new List<string> { _layout.ComposeFile };
            if (await _shell.ExistsAsync(_layout.ComposeProductionFile, ct).ConfigureAwait(false))
            {
                files.Add(_layout.ComposeProductionFile);
            }

            return files;
        }

        // Decided on the NAS from the .env that is in place now (a restored one after a rollback), so the token never has to come back to this PC.
        internal async Task<string?> ProfileAsync(CancellationToken ct) =>
            await _shell.EnvHasValueAsync(_layout.EnvFile, "CLOUDFLARE_TUNNEL_TOKEN", ct).ConfigureAwait(false) ? NasLayout.ComposeProfile : null;

        internal async Task ComposeUpAsync(DeployPhase phase, CancellationToken ct)
        {
            IReadOnlyList<string> files = await ComposeFilesAsync(ct).ConfigureAwait(false);
            CommandResult up = await _ssh.RunAsync(_docker.ComposeUp(files, _layout.EnvFile, await ProfileAsync(ct).ConfigureAwait(false)), ct).ConfigureAwait(false);
            if (!up.Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "docker compose up failed (exit " + up.ExitCode.ToString(CultureInfo.InvariantCulture) + ")", phase);
            }
        }

        /// <summary>Name and id of the containers that belong to this PrintWork folder.</summary>
        internal async Task<IReadOnlyDictionary<string, string>> ReadProjectContainersAsync(CancellationToken ct)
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

        private async Task<bool> IsNothingInstalledAsync(DeploymentJournalRecord run, CancellationToken ct) =>
            run.Mode == "Bootstrap" && run.BackupId is null && !await _shell.ExistsAsync(_layout.DatabaseFile, ct).ConfigureAwait(false);

        private async Task RunAsync(RemoteCommand command, string failure, CancellationToken ct)
        {
            CommandResult r = await _ssh.RunAsync(command, ct).ConfigureAwait(false);
            if (!r.Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, failure + " (exit " + r.ExitCode.ToString(CultureInfo.InvariantCulture) + ")");
            }
        }

        // A lost connection says nothing about the NAS, so it is never read as "this way is closed".
        private static async Task<bool> HoldsAsync(Func<Task> check)
        {
            try
            {
                await check().ConfigureAwait(false);
                return true;
            }
            catch (DeployerException ex) when (ex.Code != DeployerErrorCode.ConnectionFailed)
            {
                return false;
            }
        }
    }
}
