using System;
using System.Collections.Generic;
using System.Linq;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Core.Contracts
{
    /// <summary>Everything one deployment run needs, decided before P1.</summary>
    public sealed class DeployRequest
    {
        public DeployRequest(
            ModeDecision decision,
            ManifestVerification verified,
            string serverPackageName,
            string clientPackageName,
            string? installedVersion,
            string? currentManifestMinVersion,
            string? envMinSupportedVersion,
            string packageMinSupportedVersion,
            bool keepOldThreshold,
            int expectedRoleMappingEntries,
            string expectedCanaryRole,
            string? deploymentId,
            bool checkWorkshopLan,
            bool checkExternalInternet,
            string? expectedRoleMappingRevision = null,
            string? expectedRoleMappingHash = null,
            IReadOnlyList<string>? canarySids = null)
        {
            Decision = decision ?? throw new ArgumentNullException(nameof(decision));
            Verified = verified ?? throw new ArgumentNullException(nameof(verified));
            ServerPackageName = serverPackageName ?? throw new ArgumentNullException(nameof(serverPackageName));
            ClientPackageName = clientPackageName ?? throw new ArgumentNullException(nameof(clientPackageName));
            InstalledVersion = installedVersion;
            CurrentManifestMinVersion = currentManifestMinVersion;
            EnvMinSupportedVersion = envMinSupportedVersion;
            PackageMinSupportedVersion = packageMinSupportedVersion ?? throw new ArgumentNullException(nameof(packageMinSupportedVersion));
            KeepOldThreshold = keepOldThreshold;
            ExpectedRoleMappingEntries = expectedRoleMappingEntries;
            ExpectedCanaryRole = expectedCanaryRole ?? throw new ArgumentNullException(nameof(expectedCanaryRole));
            DeploymentId = deploymentId;
            CheckWorkshopLan = checkWorkshopLan;
            CheckExternalInternet = checkExternalInternet;
            ExpectedRoleMappingRevision = expectedRoleMappingRevision;
            ExpectedRoleMappingHash = expectedRoleMappingHash;
            CanarySids = canarySids ?? Array.Empty<string>();
        }

        public ModeDecision Decision { get; }

        public DeployMode Mode => Decision.Mode;

        /// <summary>Only a manifest that went through ManifestVerifier.Verify can be planned.</summary>
        public ManifestVerification Verified { get; }

        public string TargetVersion => Verified.Manifest.Version;

        public string ServerPackageName { get; }

        public string ClientPackageName { get; }

        /// <summary>Version running on the NAS now; null on a NAS that never ran PrintWork.</summary>
        public string? InstalledVersion { get; }

        /// <summary>min_supported_version of the running release manifest; null when it cannot be read.</summary>
        public string? CurrentManifestMinVersion { get; }

        /// <summary>MIN_SUPPORTED_VERSION of .env, the fallback when the running manifest cannot be read.</summary>
        public string? EnvMinSupportedVersion { get; }

        /// <summary>min_supported_version inside the client package's release-manifest.json.</summary>
        public string PackageMinSupportedVersion { get; }

        public bool KeepOldThreshold { get; }

        public int ExpectedRoleMappingEntries { get; }

        /// <summary>Role the canary account must receive: manager, the only role that may read GET /api/admin/role-mapping in P7.</summary>
        public string ExpectedCanaryRole { get; }

        /// <summary>The canary account's own and group SIDs read from AD; P5 resolves its role again with them on the mapping that will run.</summary>
        public IReadOnlyList<string> CanarySids { get; }

        /// <summary>DEPLOYMENT_ID for Upgrade; null for Bootstrap, where the preparation step returns it.</summary>
        public string? DeploymentId { get; }

        public bool CheckWorkshopLan { get; }

        public bool CheckExternalInternet { get; }

        /// <summary>Expected SHA-256 of role-mapping.json bytes (used for Bootstrap P7 verification when P3 had no prior file).</summary>
        public string? ExpectedRoleMappingRevision { get; }

        /// <summary>Expected canonical permission hash of role-mapping.json (used for Bootstrap P7 verification).</summary>
        public string? ExpectedRoleMappingHash { get; }
    }

    /// <summary>What P3 captured: identifiers and verification evidence only, never secret contents.</summary>
    public sealed class DeploySnapshot
    {
        public DeploySnapshot(
            string folderName,
            string? backupFileName,
            bool hadRoleMapping,
            bool hadReleaseManifest,
            string? roleMappingRevision = null,
            string? roleMappingHash = null,
            int? roleMappingEntries = null,
            string? deploymentId = null,
            int? sourceSchemaVersion = null,
            string? previousVersion = null,
            bool initiallyRunning = false,
            bool isComplete = true)
        {
            FolderName = folderName ?? throw new ArgumentNullException(nameof(folderName));
            BackupFileName = backupFileName;
            HadRoleMapping = hadRoleMapping;
            HadReleaseManifest = hadReleaseManifest;
            RoleMappingRevision = roleMappingRevision;
            RoleMappingHash = roleMappingHash;
            RoleMappingEntries = roleMappingEntries;
            DeploymentId = deploymentId;
            SourceSchemaVersion = sourceSchemaVersion;
            PreviousVersion = previousVersion;
            InitiallyRunning = initiallyRunning;
            IsComplete = isComplete;
        }

        /// <summary>deploy-state/&lt;timestamp&gt; folder holding .env, compose, release manifest and role mapping copies.</summary>
        public string FolderName { get; }

        /// <summary>printwork-db-... file of the database backup, null when there was no database yet.</summary>
        public string? BackupFileName { get; }

        /// <summary>True when role-mapping.json existed at P3 and was captured in the snapshot folder.</summary>
        public bool HadRoleMapping { get; }

        /// <summary>False means rollback must delete the release-manifest.json that P8 wrote.</summary>
        public bool HadReleaseManifest { get; }

        /// <summary>SHA-256 of the exact role-mapping.json bytes captured at P3.</summary>
        public string? RoleMappingRevision { get; }

        /// <summary>Canonical permission hash of role-mapping.json captured at P3.</summary>
        public string? RoleMappingHash { get; }

        /// <summary>First 8 lowercase hex characters of RoleMappingHash.</summary>
        public string? RoleMappingHashPrefix =>
            RoleMappingHash is not null && RoleMappingHash.Length >= 8 ? RoleMappingHash.Substring(0, 8) : null;

        /// <summary>Number of entries in role-mapping.json captured at P3.</summary>
        public int? RoleMappingEntries { get; }

        /// <summary>DEPLOYMENT_ID verified from the stopped/backed-up SQLite database at P3.</summary>
        public string? DeploymentId { get; }

        /// <summary>PRAGMA user_version verified from the stopped/backed-up SQLite database at P3.</summary>
        public int? SourceSchemaVersion { get; }

        /// <summary>Previous server version captured at P3.</summary>
        public string? PreviousVersion { get; }

        /// <summary>Whether the server container was running when P3 started.</summary>
        public bool InitiallyRunning { get; }

        /// <summary>True only when the P3 completion marker was durably written last.</summary>
        public bool IsComplete { get; }
    }

    /// <summary>Result of a check step: errors block the deployment, warnings are only shown.</summary>
    public sealed class CheckReport
    {
        public CheckReport(IEnumerable<string>? errors, IEnumerable<string>? warnings)
        {
            Errors = (errors ?? Enumerable.Empty<string>()).ToArray();
            Warnings = (warnings ?? Enumerable.Empty<string>()).ToArray();
        }

        public static CheckReport Ok { get; } = new CheckReport(null, null);

        public IReadOnlyList<string> Errors { get; }

        public IReadOnlyList<string> Warnings { get; }

        public bool IsBlocked => Errors.Count > 0;
    }

    /// <summary>Whether docker load added an image that was not there before (so only then may a failure remove it).</summary>
    public sealed class ImageLoadResult
    {
        public ImageLoadResult(bool newlyLoaded)
        {
            NewlyLoaded = newlyLoaded;
        }

        public bool NewlyLoaded { get; }
    }
}
