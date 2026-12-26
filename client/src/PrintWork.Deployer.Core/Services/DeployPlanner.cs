using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Core.Contracts;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services.Abstractions;

namespace PrintWork.Deployer.Core.Services
{
    /// <summary>
    /// The P1 to P10 deployment state machine (design section 5) for Upgrade and Bootstrap. It owns the order,
    /// the lock renewals and the failure tables; the NAS actions come from <see cref="IDeployOperations"/>.
    /// Recovery always runs with rt so a cancelled run still cleans up.
    /// </summary>
    public sealed class DeployPlanner
    {
        public const int MaxCanaryAttempts = 3;
        public const string InvalidCredentialsCode = "ad_invalid_credentials";
        public const string AccountLockedCode = "ad_account_locked";

        /// <summary>Highest SQLite schema this Deployer can install. Raise it only together with tests for every path to the new schema.</summary>
        public const int MaxSupportedSchema = 10;

        // The server must have GET /api/admin/role-mapping (schema 8), or P7 could only fail after the start.
        private const int MinPackageSchema = 8;
        private const int MinSourceSchema = 7;

        /// <summary>
        /// Upgrade paths from the database schema to the max_schema_version of the server package: 7 or later, up to the package's own.
        /// One start may run several migrations. A package older than the database is never allowed.
        /// </summary>
        public static bool IsSupportedSchemaTransition(int sourceSchemaVersion, int targetMaxSchemaVersion) =>
            IsSupportedPackageSchema(targetMaxSchemaVersion) && sourceSchemaVersion >= MinSourceSchema && sourceSchemaVersion <= targetMaxSchemaVersion;

        private static bool IsSupportedPackageSchema(int maxSchemaVersion) => maxSchemaVersion >= MinPackageSchema && maxSchemaVersion <= MaxSupportedSchema;

        private static readonly Regex ServerCodeRegex = new Regex(@"\A[a-z_]{1,40}\z", RegexOptions.CultureInvariant);

        /// <summary>The error code a server answered with, or "unknown" when the text is none: what is logged or stored is never its free text.</summary>
        public static string ServerCode(string? code) => code is not null && ServerCodeRegex.IsMatch(code) ? code : "unknown";

        private readonly IDeployOperations _ops;
        private readonly IServerProbe _probe;
        private readonly DeployLockService _locks;
        private readonly TimeSpan _recoveryTimeout;
        private readonly Func<CancellationToken, Task>? _validateTarget;
        private readonly Func<DeployResult, CancellationToken, Task>? _captureResult;

        public DeployPlanner(IDeployOperations ops, IServerProbe probe, DeployLockService locks,
            TimeSpan? recoveryTimeout = null, Func<CancellationToken, Task>? validateTarget = null,
            Func<DeployResult, CancellationToken, Task>? captureResult = null)
        {
            _recoveryTimeout = recoveryTimeout ?? TimeSpan.FromMinutes(10);
            _ops = ops ?? throw new ArgumentNullException(nameof(ops));
            _probe = probe ?? throw new ArgumentNullException(nameof(probe));
            _locks = locks ?? throw new ArgumentNullException(nameof(locks));
            _validateTarget = validateTarget;
            _captureResult = captureResult;
        }

        /// <summary>
        /// Runs one deployment. Never throws for a failed step: the result says what happened and what was undone.
        /// canaryCredentials gets the attempt number (1 to 3) and returns the AD account, or null when the user gave up.
        /// </summary>
        public async Task<DeployResult> RunAsync(
            DeployRequest request,
            Func<int, CancellationToken, Task<CanaryAccount?>> canaryCredentials,
            CancellationToken ct,
            IProgress<string>? progress = null)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (canaryCredentials is null)
            {
                throw new ArgumentNullException(nameof(canaryCredentials));
            }

            var run = new Run { Progress = progress };
            Failure? failure = null;
            try
            {
                await ExecuteAsync(run, request, canaryCredentials, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                failure = Classify(ex, ct);
            }

            if (failure is not null && failure.LockLost)
            {
                // Another Deployer may own the NAS now: no cleanup, no state write, no release.
                return Build(run, request, DeployOutcome.LockLost, failure);
            }

            // Recovery never uses the caller's token (a cancelled run must still clean up) but is bounded so a hung command cannot block it forever.
            using var recoveryCts = new CancellationTokenSource(_recoveryTimeout);
            CancellationToken rt = recoveryCts.Token;
            DeployOutcome outcome = DeployOutcome.Succeeded;
            if (failure is not null)
            {
                try
                {
                    outcome = await RecoverAsync(run, request, failure, rt).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Only a renewal throws out of RecoverAsync: without a proven lock nothing more is touched. The journal stays unfinished.
                    run.Warnings.Add("the run had already failed: " + failure.Message);
                    return Build(run, request, DeployOutcome.LockLost,
                        new Failure(DeployerErrorCode.DeployLockLost, "the deploy lock could not be renewed for the recovery", lockLost: true, attention: false));
                }
            }

            if (run.Lock is null)
            {
                // P1 or P2 stopped: the NAS was never touched, so there is nothing to clean or record.
                return Build(run, request, outcome, failure);
            }

            await TryAsync(run, "clean temp", () => _ops.CleanTempAsync(rt)).ConfigureAwait(false);
            DeployResult result = Build(run, request, outcome, failure);
            if (!await TryAsync(run, "save final state", () => _ops.SaveFinalStateAsync(result, rt)).ConfigureAwait(false))
            {
                result = Build(run, request, outcome, failure);
            }

            if (_captureResult is not null && !await TryAsync(run, "capture final state",
                async () =>
                {
                    await run.Lock.RenewAsync(rt).ConfigureAwait(false);
                    await _captureResult(result, rt).ConfigureAwait(false);
                }).ConfigureAwait(false))
            {
                result = Build(run, request, outcome, failure);
            }

            try
            {
                await run.Lock.ReleaseAsync(rt).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result = result.WithWarning("deploy lock was not released: " + Describe(ex));
            }

            return result;
        }

        private async Task ExecuteAsync(
            Run s,
            DeployRequest r,
            Func<int, CancellationToken, Task<CanaryAccount?>> canaryCredentials,
            CancellationToken ct)
        {
            // P1: nothing on the NAS changes.
            s.EnterPhase(DeployPhase.P1);
            CheckRequest(s, r);
            CheckReport pre = await _ops.PreflightAsync(r, ct).ConfigureAwait(false);
            AddWarnings(s, pre.Warnings);
            if (pre.IsBlocked)
            {
                throw new DeployerException(DeployerErrorCode.PreflightFailed, "preflight failed: " + Join(pre.Errors), DeployPhase.P1);
            }

            // P2: the lock and durable run journal.
            s.EnterPhase(DeployPhase.P2);
            s.Lock = await _locks.AcquireAsync(ct).ConfigureAwait(false);
            if (_validateTarget is not null)
            {
                await _validateTarget(ct).ConfigureAwait(false);
            }

            await _ops.BeginRunAsync(r, ct).ConfigureAwait(false);

            // P3: backup (Upgrade, or Bootstrap that keeps a database) or Bootstrap preparation.
            await BeginPhaseAsync(s, DeployPhase.P3, ct).ConfigureAwait(false);
            await _ops.RecordPhaseAsync(DeployPhase.P3, false, r, s.Snapshot, ct).ConfigureAwait(false);
            if (r.Mode == DeployMode.Upgrade || r.Decision.IdSource == DeploymentIdSource.ReadFromDatabase)
            {
                s.Snapshot = await _ops.BackUpAsync(r, ct).ConfigureAwait(false);
            }

            if (r.Mode == DeployMode.Bootstrap)
            {
                string id = await _ops.PrepareBootstrapAsync(r, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(id))
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "bootstrap preparation returned no DEPLOYMENT_ID", DeployPhase.P3);
                }

                s.DeploymentId = id;
            }
            else
            {
                s.DeploymentId = s.Snapshot?.DeploymentId ?? r.DeploymentId;
            }

            await CompletePhaseAsync(s, DeployPhase.P3, r, ct).ConfigureAwait(false);

            // P4: packages, docker load, permission probe.
            await BeginPhaseAsync(s, DeployPhase.P4, ct).ConfigureAwait(false);
            await _ops.RecordPhaseAsync(DeployPhase.P4, false, r, s.Snapshot, ct).ConfigureAwait(false);
            Func<CancellationToken, Task> keepAlive = token => s.Lock!.RenewIfDueAsync(token);
            await _ops.DownloadAndVerifyPackagesAsync(r, keepAlive, ct).ConfigureAwait(false);
            ImageLoadResult load = await _ops.LoadImageAsync(r, keepAlive, ct).ConfigureAwait(false);
            s.ImageNewlyLoaded = load.NewlyLoaded;
            CheckReport probe = await _ops.ProbePermissionsAsync(r, ct).ConfigureAwait(false);
            AddWarnings(s, probe.Warnings);
            if (probe.IsBlocked)
            {
                throw new DeployerException(DeployerErrorCode.PermissionProbeFailed, "permission probe failed: " + Join(probe.Errors), DeployPhase.P4);
            }

            await CompletePhaseAsync(s, DeployPhase.P4, r, ct).ConfigureAwait(false);

            // P5: configuration.
            await BeginPhaseAsync(s, DeployPhase.P5, ct).ConfigureAwait(false);
            await _ops.RecordPhaseAsync(DeployPhase.P5, false, r, s.Snapshot, ct).ConfigureAwait(false);
            s.ConfigWriteStarted = true;
            await _ops.WriteConfigAsync(r, s.Snapshot, ct).ConfigureAwait(false);
            await CompletePhaseAsync(s, DeployPhase.P5, r, ct).ConfigureAwait(false);

            // P6: new version. Record start_requested durably before starting the container; from here on auto-rollback is forbidden.
            await BeginPhaseAsync(s, DeployPhase.P6, ct).ConfigureAwait(false);
            await _ops.RecordPhaseAsync(DeployPhase.P6, false, r, s.Snapshot, ct).ConfigureAwait(false);
            await _ops.StartNewVersionAsync(r, ct).ConfigureAwait(false);
            await CompletePhaseAsync(s, DeployPhase.P6, r, ct).ConfigureAwait(false);

            // P7: health, post-start DB/file re-verification, canary and admin GET role-mapping check.
            await BeginPhaseAsync(s, DeployPhase.P7, ct).ConfigureAwait(false);
            await _ops.RecordPhaseAsync(DeployPhase.P7, false, r, s.Snapshot, ct).ConfigureAwait(false);
            await CheckHealthAsync(s, r, requireManifest: r.Mode == DeployMode.Upgrade, ct).ConfigureAwait(false);
            await _ops.VerifyPostStartAsync(r, s.Snapshot, ct).ConfigureAwait(false);
            await RunCanaryAsync(s, r, canaryCredentials, ct).ConfigureAwait(false);
            await CompletePhaseAsync(s, DeployPhase.P7, r, ct).ConfigureAwait(false);

            // P8: client package and release manifest with the old threshold.
            await BeginPhaseAsync(s, DeployPhase.P8, ct).ConfigureAwait(false);
            s.PublishStarted = true;
            await _ops.PublishClientPackageAsync(r, s.PublishedThreshold, ct).ConfigureAwait(false);
            s.FinalMinSupportedVersion = s.PublishedThreshold;
            if (r.Mode == DeployMode.Bootstrap)
            {
                // The manifest exists only from here on, so Bootstrap checks manifest_ok now.
                await CheckHealthAsync(s, r, requireManifest: true, ct).ConfigureAwait(false);
            }

            // P9: test download at office_lan (required); other zones only warn.
            await BeginPhaseAsync(s, DeployPhase.P9, ct).ConfigureAwait(false);
            UpdateProbeResult update = await _probe.TryDownloadUpdateAsync(NetworkZone.OfficeLan, ct).ConfigureAwait(false);
            if (!update.Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.UpdateProbeFailed, "the test download of the update package failed at office_lan", DeployPhase.P9);
            }

            if (r.CheckWorkshopLan)
            {
                await SoftHealthAsync(s, NetworkZone.WorkshopLan, "workshop_lan", ct).ConfigureAwait(false);
            }

            if (r.CheckExternalInternet)
            {
                await SoftHealthAsync(s, NetworkZone.ExternalInternet, "external_internet", ct).ConfigureAwait(false);
            }

            // P10: DS918+ check, then raise the threshold; the lock is released by the caller after the final state is saved.
            await BeginPhaseAsync(s, DeployPhase.P10, ct).ConfigureAwait(false);
            CheckReport nas = await _ops.CheckWorkshopNasAsync(r, ct).ConfigureAwait(false);
            AddWarnings(s, nas.Warnings);
            if (nas.IsBlocked)
            {
                throw new DeployerException(DeployerErrorCode.WorkshopCheckFailed, "the DS918+ check found problems: " + Join(nas.Errors), DeployPhase.P10);
            }

            if (s.RaiseTo is not null)
            {
                s.RaiseStarted = true;
                await _ops.SetMinSupportedVersionAsync(s.RaiseTo, ct).ConfigureAwait(false);
                s.FinalMinSupportedVersion = s.RaiseTo;
            }
        }

        private static void CheckRequest(Run s, DeployRequest r)
        {
            s.Change = VersionPolicy.CheckVersionChange(r.InstalledVersion, r.TargetVersion);
            if (r.Mode == DeployMode.Upgrade && r.InstalledVersion is null)
            {
                throw new DeployerException(DeployerErrorCode.VersionInvalid, "an upgrade needs the installed version", DeployPhase.P1);
            }

            if (r.Mode == DeployMode.Bootstrap && r.KeepOldThreshold)
            {
                throw new DeployerException(DeployerErrorCode.VersionInvalid, "a bootstrap has no old threshold to keep", DeployPhase.P1);
            }

            DeployManifestPackage? server = r.Verified.Manifest.FindPackage(r.ServerPackageName);
            if (server is null || r.Verified.Manifest.FindPackage(r.ClientPackageName) is null)
            {
                throw new DeployerException(DeployerErrorCode.ManifestPackageMismatch, "the manifest does not list both the server and the client package", DeployPhase.P1);
            }

            if (server.MaxSchemaVersion is not int packageSchema)
            {
                throw new DeployerException(DeployerErrorCode.ManifestInvalid, "server package in manifest has no max_schema_version", DeployPhase.P1);
            }

            if (!IsSupportedPackageSchema(packageSchema))
            {
                throw new DeployerException(DeployerErrorCode.ManifestInvalid, "this Deployer has no tested upgrade path to the schema of the server package", DeployPhase.P1);
            }

            // P7 reads the admin role mapping with this account, and the server only lets a manager do that.
            if (r.ExpectedCanaryRole != "manager" || r.CanarySids.Count == 0)
            {
                throw new DeployerException(DeployerErrorCode.PreflightFailed, "the canary must be a manager whose SIDs were read from AD", DeployPhase.P1);
            }

            if (r.ExpectedRoleMappingEntries < 1)
            {
                throw new DeployerException(DeployerErrorCode.PreflightFailed, "the role mapping must have at least one entry", DeployPhase.P1);
            }

            if (r.Mode == DeployMode.Upgrade && string.IsNullOrWhiteSpace(r.DeploymentId))
            {
                throw new DeployerException(DeployerErrorCode.PreflightFailed, "an upgrade needs the DEPLOYMENT_ID", DeployPhase.P1);
            }

            string latest = r.TargetVersion;
            string? old = r.CurrentManifestMinVersion ?? r.EnvMinSupportedVersion;
            if (r.Mode == DeployMode.Upgrade && old is null && r.KeepOldThreshold)
            {
                throw new DeployerException(DeployerErrorCode.VersionInvalid, "keeping the old threshold needs a readable one (manifest or .env)", DeployPhase.P1);
            }

            if (r.Mode == DeployMode.Bootstrap || old is null)
            {
                s.PublishedThreshold = VersionPolicy.PublishedThreshold(r);
                s.RaiseTo = null;
                return;
            }

            s.PublishedThreshold = VersionPolicy.PublishedThreshold(r);
            string raised = VersionPolicy.DecideMinSupportedVersion(DeployMode.Upgrade, old, r.PackageMinSupportedVersion, latest, false);
            // Only a higher value is a raise; a package minimum below the current threshold must never lower it.
            bool higher = PrintWorkSemVer.TryParse(raised, out PrintWorkSemVer? newMin)
                && PrintWorkSemVer.TryParse(s.PublishedThreshold, out PrintWorkSemVer? published)
                && newMin!.CompareTo(published!) > 0;
            s.RaiseTo = !r.KeepOldThreshold && higher ? raised : null;
        }

        private static async Task BeginPhaseAsync(Run s, DeployPhase next, CancellationToken ct)
        {
            // Renew first: when the renew fails the run is still in the previous phase and recovery matches it.
            await s.Lock!.RenewAsync(ct).ConfigureAwait(false);
            s.EnterPhase(next);
        }

        private async Task CompletePhaseAsync(Run s, DeployPhase phase, DeployRequest r, CancellationToken ct)
        {
            // Renew before writing phase completion so a stolen lock stops before touching the journal.
            await s.Lock!.RenewAsync(ct).ConfigureAwait(false);
            await _ops.RecordPhaseAsync(phase, true, r, s.Snapshot, ct).ConfigureAwait(false);
        }

        private async Task CheckHealthAsync(Run s, DeployRequest r, bool requireManifest, CancellationToken ct)
        {
            int expectedEntries = s.Snapshot?.RoleMappingEntries ?? r.ExpectedRoleMappingEntries;
            string? expectedHashPrefix = s.Snapshot?.RoleMappingHashPrefix
                ?? (r.ExpectedRoleMappingHash is not null && r.ExpectedRoleMappingHash.Length >= 8
                    ? r.ExpectedRoleMappingHash.Substring(0, 8)
                    : null);
            if (r.Mode == DeployMode.Upgrade && string.IsNullOrWhiteSpace(expectedHashPrefix))
            {
                throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "health check failed: missing P3 role-mapping hash prefix", s.Phase);
            }

            HealthSnapshot health = await _probe.GetHealthAsync(NetworkZone.OfficeLan, ct).ConfigureAwait(false);
            IReadOnlyList<string> failed = HealthEvaluator.Evaluate(
                health, r.Mode, r.TargetVersion, expectedEntries, s.DeploymentId, requireManifest, expectedHashPrefix);
            if (failed.Count > 0)
            {
                throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "health check failed: " + string.Join(", ", failed), s.Phase);
            }
        }

        private async Task RunCanaryAsync(
            Run s,
            DeployRequest r,
            Func<int, CancellationToken, Task<CanaryAccount?>> canaryCredentials,
            CancellationToken ct)
        {
            for (int attempt = 1; attempt <= MaxCanaryAttempts; attempt++)
            {
                // A password dialog can stay open longer than the lock lifetime.
                await s.Lock!.RenewAsync(ct).ConfigureAwait(false);
                CanaryAccount? account = await canaryCredentials(attempt, ct).ConfigureAwait(false);
                await s.Lock.RenewAsync(ct).ConfigureAwait(false);
                if (account is null)
                {
                    throw new CanaryAttentionException("the canary login was cancelled");
                }

                CanaryResult result = await _probe.LoginCanaryAsync(account, ct).ConfigureAwait(false);
                if (result.LoggedIn)
                {
                    if (!string.Equals(result.Role, r.ExpectedCanaryRole, StringComparison.Ordinal))
                    {
                        throw new DeployerException(DeployerErrorCode.CanaryFailed, "the canary account got an unexpected role", DeployPhase.P7);
                    }

                    RoleMappingExpectation? expectation = BuildRoleMappingExpectation(s, r);
                    if (r.Mode == DeployMode.Upgrade && expectation is null)
                    {
                        throw new DeployerException(DeployerErrorCode.CanaryFailed, "missing P3 role-mapping evidence for admin verification", DeployPhase.P7);
                    }

                    if (expectation is not null)
                    {
                        AdminRoleMappingProbeResult admin = await _probe.VerifyAdminRoleMappingAsync(account, expectation, ct).ConfigureAwait(false);
                        if (!admin.Passed)
                        {
                            string reason = Clean(admin.FailureReason ?? admin.ErrorCode ?? "unknown");
                            throw new DeployerException(DeployerErrorCode.CanaryFailed, "admin role-mapping check failed: " + reason, DeployPhase.P7);
                        }
                    }

                    return;
                }

                if (string.Equals(result.ErrorCode, AccountLockedCode, StringComparison.Ordinal))
                {
                    throw new CanaryAttentionException("the canary account is locked; wait before trying again");
                }

                if (string.Equals(result.ErrorCode, InvalidCredentialsCode, StringComparison.Ordinal))
                {
                    continue;
                }

                throw new DeployerException(DeployerErrorCode.CanaryFailed, "the canary login failed: " + ServerCode(result.ErrorCode), DeployPhase.P7);
            }

            throw new CanaryAttentionException("the canary credentials were rejected " + MaxCanaryAttempts + " times");
        }

        private static RoleMappingExpectation? BuildRoleMappingExpectation(Run s, DeployRequest r)
        {
            if (s.Snapshot?.RoleMappingRevision is string snapRev && s.Snapshot.RoleMappingHash is string snapHash)
            {
                return new RoleMappingExpectation(snapRev, snapHash, s.Snapshot.RoleMappingEntries ?? r.ExpectedRoleMappingEntries);
            }

            if (!string.IsNullOrWhiteSpace(r.ExpectedRoleMappingRevision) && !string.IsNullOrWhiteSpace(r.ExpectedRoleMappingHash))
            {
                return new RoleMappingExpectation(r.ExpectedRoleMappingRevision!, r.ExpectedRoleMappingHash!, r.ExpectedRoleMappingEntries);
            }

            return null;
        }

        private async Task SoftHealthAsync(Run s, NetworkZone zone, string label, CancellationToken ct)
        {
            try
            {
                HealthSnapshot health = await _probe.GetHealthAsync(zone, ct).ConfigureAwait(false);
                if (!health.DbOk || !health.ManifestOk || health.RoleMappingLoaded is null)
                {
                    s.Warnings.Add(label + " health is not fully ok");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // A timeout (TaskCanceledException without a cancelled token) is an unreachable zone, not a cancel.
                s.Warnings.Add(label + " could not be checked");
            }
        }

        private async Task<DeployOutcome> RecoverAsync(Run s, DeployRequest r, Failure f, CancellationToken rt)
        {
            if (s.Lock is not null)
            {
                // Before anything else: another Deployer may have taken the NAS while the failed step ran.
                await s.Lock.RenewAsync(rt).ConfigureAwait(false);
            }

            if (f.Attention)
            {
                return DeployOutcome.CanaryNeedsAttention;
            }

            bool ok = true;
            switch (s.Phase)
            {
                case DeployPhase.P3:
                case DeployPhase.P4:
                case DeployPhase.P5:
                    if (s.ImageNewlyLoaded && s.Change != VersionChange.Rerun)
                    {
                        ok &= await TryAsync(s, "unload image", () => _ops.UnloadImageAsync(r, rt)).ConfigureAwait(false);
                    }

                    if (r.Mode == DeployMode.Upgrade && s.ConfigWriteStarted && s.Snapshot is not null)
                    {
                        DeploySnapshot snap = s.Snapshot;
                        ok &= await TryAsync(s, "restore config", () => _ops.RestoreConfigAsync(r, snap, rt)).ConfigureAwait(false);
                    }

                    // P3 stopped the server, so every failure before P6 has to bring it back, also when the config could not be put back: its
                    // container keeps the configuration it was made with, and the run stays open for the owner.
                    await s.Lock!.RenewAsync(rt).ConfigureAwait(false);
                    bool sameRights = true;
                    ok &= await TryAsync(s, "start the previous server", async () => sameRights = await _ops.ResumePreviousAsync(r, rt).ConfigureAwait(false)).ConfigureAwait(false);
                    if (!sameRights)
                    {
                        // Owner decision 2026-12-25: the workshop works on with the current rights, and the run stays open until somebody looked.
                        ok = false;
                        s.Warnings.Add("the rights changed while the server was down; it runs with the current ones");
                        await TryAsync(s, "compare the rights with P3", () => WarnAboutRightsAsync(s, rt)).ConfigureAwait(false);
                    }

                    return ok ? DeployOutcome.Failed : DeployOutcome.RollbackFailed;

                case DeployPhase.P6:
                case DeployPhase.P7:
                    // Post-P6 stop rule: once start_requested has been durably recorded before P6,
                    // automatic rollback of config, DB or role mapping is forbidden to avoid losing post-start writes.
                    s.Warnings.Add("automatic rollback is forbidden after start_requested; preserve evidence and follow manual recovery");
                    if (s.Phase == DeployPhase.P7)
                    {
                        await TryAsync(s, "compare the rights with P3", () => WarnAboutRightsAsync(s, rt)).ConfigureAwait(false);
                    }

                    return DeployOutcome.Failed;

                case DeployPhase.P8:
                case DeployPhase.P9:
                    if (s.PublishStarted)
                    {
                        ok = await TryAsync(s, "restore release manifest", () => _ops.RestoreReleaseManifestAsync(s.Snapshot, rt)).ConfigureAwait(false);

                        // The threshold now served is whatever the restored manifest holds; this run does not know it.
                        s.FinalMinSupportedVersion = null;
                    }

                    return ok ? DeployOutcome.KeptNewVersion : DeployOutcome.RollbackFailed;

                case DeployPhase.P10:
                    if (s.RaiseStarted)
                    {
                        ok = await TryAsync(s, "put the old threshold back", () => _ops.SetMinSupportedVersionAsync(s.PublishedThreshold, rt)).ConfigureAwait(false);
                        s.FinalMinSupportedVersion = ok ? s.PublishedThreshold : null;
                    }

                    return ok ? DeployOutcome.KeptNewVersion : DeployOutcome.RollbackFailed;

                default:
                    return DeployOutcome.Failed;
            }
        }

        // Owner decision 2026-12-25: a rights mismatch never stops the server, so the warning has to say what differs and that it is still open.
        private async Task WarnAboutRightsAsync(Run s, CancellationToken rt)
        {
            RightsComparison? rights = await _ops.CompareRightsAsync(s.Snapshot, rt).ConfigureAwait(false);
            if (rights is null)
            {
                return;
            }

            foreach (RoleMappingDifference d in rights.Differences)
            {
                s.Warnings.Add("rights differ for " + Clean(d.Name) + ": " + RoleText(d.Before) + " before, " + RoleText(d.Now) + " now");
            }

            if (rights.Differences.Count > 0)
            {
                s.Warnings.Add("the server is still running with the current rights; handle the difference after the shift, then close this run");
            }

            // The list describes the file. What counts is what the server loaded, and somebody may have changed the file since.
            if ((await _probe.GetHealthAsync(NetworkZone.OfficeLan, rt).ConfigureAwait(false)).HasOtherRights(rights.CurrentHash))
            {
                s.Warnings.Add("the server has loaded other rights than role-mapping.json on the NAS holds");
            }
        }

        private static string RoleText(PrintWorkRole? role) => role is PrintWorkRole known ? RoleMappingFile.RoleName(known) : "no role";

        private static async Task<bool> TryAsync(Run s, string name, Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                s.Warnings.Add("step failed: " + name + ": " + Describe(ex));
                return false;
            }
        }

        private static DeployResult Build(Run s, DeployRequest r, DeployOutcome outcome, Failure? failure) =>
            new DeployResult(
                outcome,
                s.Phase,
                failure?.Code,
                failure?.Message,
                s.Warnings,
                s.Snapshot?.BackupFileName,
                s.Phase >= DeployPhase.P3 ? r.Verified.PayloadSha256 : null,
                s.FinalMinSupportedVersion);

        private static Failure Classify(Exception ex, CancellationToken ct)
        {
            switch (ex)
            {
                case DeployerException de when de.Code == DeployerErrorCode.DeployLockLost:
                    return new Failure(de.Code, Clean(de.Message), lockLost: true, attention: false);
                case CanaryAttentionException ca:
                    return new Failure(DeployerErrorCode.CanaryFailed, ca.Message, lockLost: false, attention: true);
                case OperationCanceledException _ when ct.IsCancellationRequested:
                    return new Failure(DeployerErrorCode.Cancelled, "the deployment was cancelled", lockLost: false, attention: false);
                case DeployerException de:
                    return new Failure(de.Code, Clean(de.Message), lockLost: false, attention: false);
                default:
                    return new Failure(DeployerErrorCode.StepFailed, "step failed: " + ex.GetType().Name, lockLost: false, attention: false);
            }
        }

        private static string Describe(Exception ex) =>
            ex is DeployerException de ? de.Code + ": " + Clean(de.Message) : ex.GetType().Name;

        // Messages come from adapters and from text read off the NAS: strip control characters and cap the length
        // so nothing can forge log lines or bloat deploy.log.
        private static string Clean(string text)
        {
            var sb = new System.Text.StringBuilder(Math.Min(text.Length, 300));
            foreach (char c in text)
            {
                if (sb.Length >= 300)
                {
                    break;
                }

                sb.Append(char.IsControl(c) ? ' ' : c);
            }

            return sb.ToString().Trim();
        }

        private static string Join(IEnumerable<string> lines)
        {
            var parts = new List<string>();
            foreach (string line in lines)
            {
                parts.Add(Clean(line));
            }

            return string.Join("; ", parts);
        }

        private static void AddWarnings(Run s, IEnumerable<string> warnings)
        {
            foreach (string w in warnings)
            {
                s.Warnings.Add(Clean(w));
            }
        }

        private sealed class Failure
        {
            public Failure(DeployerErrorCode code, string message, bool lockLost, bool attention)
            {
                Code = code;
                Message = message;
                LockLost = lockLost;
                Attention = attention;
            }

            public DeployerErrorCode Code { get; }

            public string Message { get; }

            public bool LockLost { get; }

            public bool Attention { get; }
        }

        private sealed class CanaryAttentionException : Exception
        {
            public CanaryAttentionException(string message)
                : base(message)
            {
            }
        }

        /// <summary>Facts recorded while the run goes, so recovery only undoes what really happened.</summary>
        private sealed class Run
        {
            public DeployPhase Phase { get; set; }

            public IProgress<string>? Progress { get; set; }

            public void EnterPhase(DeployPhase phase)
            {
                Phase = phase;
                Progress?.Report(phase.ToString());
            }

            public DeployLockHandle? Lock { get; set; }

            public DeploySnapshot? Snapshot { get; set; }

            public VersionChange Change { get; set; }

            public string? DeploymentId { get; set; }

            public bool ImageNewlyLoaded { get; set; }

            public bool ConfigWriteStarted { get; set; }

            public bool PublishStarted { get; set; }

            public bool RaiseStarted { get; set; }

            public string PublishedThreshold { get; set; } = string.Empty;

            public string? RaiseTo { get; set; }

            public string? FinalMinSupportedVersion { get; set; }

            public List<string> Warnings { get; } = new List<string>();
        }
    }
}
