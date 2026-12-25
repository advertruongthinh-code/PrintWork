using System;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services.Abstractions
{
    /// <summary>
    /// The NAS actions of one deployment, one method per step. The planner owns order, locking and recovery;
    /// the Synology adapters of the remote layer own the commands. A method throws when its step failed and
    /// must leave nothing half-done that it could have undone itself. Recovery methods are idempotent.
    /// </summary>
    public interface IDeployOperations
    {
        // P1 (read-only): LAN, SSH, host key, directory permissions, role-mapping SIDs against AD, DSM base packages.
        Task<CheckReport> PreflightAsync(DeployRequest request, CancellationToken ct);

        // P2 (under lock): inspect DeploymentJournal for unfinished/corrupt runs and record the start of this run.
        Task BeginRunAsync(DeployRequest request, CancellationToken ct);

        // P3 to P7 (under lock): durably record phase intent (before side effects; P6 sets start_requested=true) or completion.
        Task RecordPhaseAsync(DeployPhase phase, bool completed, DeployRequest request, DeploySnapshot? snapshot, CancellationToken ct);

        // P3 Upgrade (and Bootstrap that keeps an existing database): stop server, verify DB and sqlite backup, capture P3 snapshot.
        Task<DeploySnapshot> BackUpAsync(DeployRequest request, CancellationToken ct);

        // P3 Bootstrap: directory tree, secrets, krb5.conf and DEPLOYMENT_ID; returns the DEPLOYMENT_ID in use.
        Task<string> PrepareBootstrapAsync(DeployRequest request, CancellationToken ct);

        // P4: download into tmp/<timestamp> and check SHA-256 against the verified manifest; keepAlive renews the lock.
        // An adapter must let a DeployLockLost thrown by keepAlive pass unchanged (never wrap it): the planner then stops touching the NAS.
        Task DownloadAndVerifyPackagesAsync(DeployRequest request, Func<CancellationToken, Task> keepAlive, CancellationToken ct);

        // P4: docker load. Must report NewlyLoaded = false when the image tag already existed.
        Task<ImageLoadResult> LoadImageAsync(DeployRequest request, Func<CancellationToken, Task> keepAlive, CancellationToken ct);

        // P4: FICLONE and read/write probe in a temporary container from the loaded image.
        Task<CheckReport> ProbePermissionsAsync(DeployRequest request, CancellationToken ct);

        // P5: .env and compose (plus role-mapping.json ONLY in Bootstrap; Upgrade rejects non-null RoleMappingJson).
        Task WriteConfigAsync(DeployRequest request, DeploySnapshot? snapshot, CancellationToken ct);

        // P6: docker compose up -d --force-recreate. Returns only once the container answers /api/health, or throws after a bounded wait.
        Task StartNewVersionAsync(DeployRequest request, CancellationToken ct);

        // P7: re-verify DB deployment_id, target schema version, and on-disk role-mapping.json revision/hash/entries against P3/P5.
        Task VerifyPostStartAsync(DeployRequest request, DeploySnapshot? snapshot, CancellationToken ct);

        // P8: copy the client package to /updates and write release-manifest.json with the given min_supported_version.
        Task PublishClientPackageAsync(DeployRequest request, string minSupportedVersion, CancellationToken ct);

        // P10 (read-only): DS918+ SMB, ACL, Tailscale peer and health.
        Task<CheckReport> CheckWorkshopNasAsync(DeployRequest request, CancellationToken ct);

        // P10: rewrite min_supported_version atomically (raise, or put the old value back).
        Task SetMinSupportedVersionAsync(string version, CancellationToken ct);

        // Recovery P3 to P5: remove the image this run loaded.
        Task UnloadImageAsync(DeployRequest request, CancellationToken ct);

        // Recovery P5 (Upgrade): check that nothing changed since P3 and no writer runs, then put .env and compose back from the snapshot.
        Task RestoreConfigAsync(DeployRequest request, DeploySnapshot snapshot, CancellationToken ct);

        // Recovery P3 to P5, also after a failed config restore: start the server this run stopped, unless its database changed since or no valid
        // role-mapping.json is there, and return only once it is healthy again. false: it runs, but somebody has another role than before the stop.
        // Does nothing when this run stopped nothing; throws when the start of the new version was already requested.
        Task<bool> ResumePreviousAsync(DeployRequest request, CancellationToken ct);

        // P7 failure (read-only): who has another role now than at P3; null without a snapshot. The server keeps running with the current rights
        // (owner, 2026-12-25).
        Task<RightsComparison?> CompareRightsAsync(DeploySnapshot? snapshot, CancellationToken ct);

        // Recovery P8 to P9: restore release-manifest.json from the snapshot, or delete it when there was none (snapshot null or HadReleaseManifest false).
        Task RestoreReleaseManifestAsync(DeploySnapshot? snapshot, CancellationToken ct);

        // End of every run: remove tmp/<timestamp>.
        Task CleanTempAsync(CancellationToken ct);

        // Last step before the lock is released: close the run journal, then append the outcome to deploy-state/deploy.log (no secrets).
        Task SaveFinalStateAsync(DeployResult result, CancellationToken ct);
    }
}
