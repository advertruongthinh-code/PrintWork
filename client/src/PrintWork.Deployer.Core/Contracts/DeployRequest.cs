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
            bool checkExternalInternet)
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

        /// <summary>Role the canary account must receive (manager or coordinator; operator is blocked on office_lan).</summary>
        public string ExpectedCanaryRole { get; }

        /// <summary>DEPLOYMENT_ID for Upgrade; null for Bootstrap, where the preparation step returns it.</summary>
        public string? DeploymentId { get; }

        public bool CheckWorkshopLan { get; }

        public bool CheckExternalInternet { get; }
    }

    /// <summary>What P3 captured so a failed run can go back: names only, never contents.</summary>
    public sealed class DeploySnapshot
    {
        public DeploySnapshot(string folderName, string? backupFileName, bool hadRoleMapping, bool hadReleaseManifest)
        {
            FolderName = folderName ?? throw new ArgumentNullException(nameof(folderName));
            BackupFileName = backupFileName;
            HadRoleMapping = hadRoleMapping;
            HadReleaseManifest = hadReleaseManifest;
        }

        /// <summary>deploy-state/&lt;timestamp&gt; folder holding .env, compose, release manifest and role mapping copies.</summary>
        public string FolderName { get; }

        /// <summary>printwork-db-... file of the database backup, null when there was no database yet.</summary>
        public string? BackupFileName { get; }

        /// <summary>False means rollback must delete the role-mapping.json that P5 wrote.</summary>
        public bool HadRoleMapping { get; }

        /// <summary>False means rollback must delete the release-manifest.json that P8 wrote.</summary>
        public bool HadReleaseManifest { get; }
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
