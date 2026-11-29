using System;
using PrintWork.Core.Contracts;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    public enum DeployMode
    {
        Bootstrap,
        Upgrade,
    }

    public enum DeploymentIdSource
    {
        Generate,
        KeepFromEnv,
        ReadFromDatabase,
        FromBackupDescriptor,
    }

    public enum VersionChange
    {
        FreshInstall,
        Upgrade,
        Rerun,
    }

    public sealed class ModeDecision
    {
        public ModeDecision(DeployMode mode, DeploymentIdSource idSource)
        {
            Mode = mode;
            IdSource = idSource;
        }

        public DeployMode Mode { get; }

        public DeploymentIdSource IdSource { get; }
    }

    /// <summary>Version and mode rules of the Deployer (design section 5). Pure functions.</summary>
    public static class VersionPolicy
    {
        /// <summary>Picks Bootstrap or Upgrade from the state of the NAS, not from .env alone.</summary>
        public static ModeDecision DecideMode(bool hasDatabase, bool hasValidEnv, bool restoredFromBackup)
        {
            if (!hasDatabase)
            {
                return new ModeDecision(DeployMode.Bootstrap, DeploymentIdSource.Generate);
            }

            if (restoredFromBackup)
            {
                return new ModeDecision(DeployMode.Upgrade, DeploymentIdSource.FromBackupDescriptor);
            }

            return hasValidEnv
                ? new ModeDecision(DeployMode.Upgrade, DeploymentIdSource.KeepFromEnv)
                : new ModeDecision(DeployMode.Bootstrap, DeploymentIdSource.ReadFromDatabase);
        }

        /// <summary>Blocks downgrades; the same version is allowed (re-run or role-mapping-only update).</summary>
        public static VersionChange CheckVersionChange(string? installedVersion, string targetVersion)
        {
            PrintWorkSemVer target = Parse(targetVersion, "target version");
            if (installedVersion is null)
            {
                return VersionChange.FreshInstall;
            }

            PrintWorkSemVer installed = Parse(installedVersion, "installed version");
            int cmp = target.CompareTo(installed);
            if (cmp < 0)
            {
                throw new DeployerException(DeployerErrorCode.VersionDowngrade, "downgrading PrintWork is not allowed");
            }

            return cmp == 0 ? VersionChange.Rerun : VersionChange.Upgrade;
        }

        /// <summary>
        /// Value to write as min_supported_version in the update manifest. Only raising it causes HTTP 426
        /// on old clients, so keeping the old threshold never exceeds latest_version.
        /// </summary>
        public static string DecideMinSupportedVersion(
            DeployMode mode,
            string? currentManifestMin,
            string packageMin,
            string latest,
            bool keepOldThreshold)
        {
            PrintWorkSemVer package = Parse(packageMin, "package min_supported_version");
            PrintWorkSemVer latestVersion = Parse(latest, "latest_version");
            if (package.CompareTo(latestVersion) > 0)
            {
                throw new DeployerException(DeployerErrorCode.VersionInvalid, "package min_supported_version exceeds latest_version");
            }

            if (mode == DeployMode.Bootstrap || !keepOldThreshold)
            {
                return package.Raw;
            }

            if (currentManifestMin is null)
            {
                throw new DeployerException(DeployerErrorCode.VersionInvalid, "no current threshold exists to keep");
            }

            PrintWorkSemVer current = Parse(currentManifestMin, "current min_supported_version");
            return current.CompareTo(latestVersion) > 0 ? latestVersion.Raw : current.Raw;
        }

        /// <summary>
        /// The threshold a deployment publishes in P8: the current one is kept (never above latest_version); a first install or an
        /// unreadable current threshold uses the package value. A later raise is a separate P10 step.
        /// </summary>
        public static string PublishedThreshold(DeployRequest request)
        {
            if (request is null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            string? old = request.CurrentManifestMinVersion ?? request.EnvMinSupportedVersion;
            return request.Mode == DeployMode.Bootstrap || old is null
                ? DecideMinSupportedVersion(DeployMode.Bootstrap, null, request.PackageMinSupportedVersion, request.TargetVersion, false)
                : DecideMinSupportedVersion(DeployMode.Upgrade, old, request.PackageMinSupportedVersion, request.TargetVersion, true);
        }

        private static PrintWorkSemVer Parse(string text, string what)
        {
            if (!PrintWorkSemVer.TryParse(text, out PrintWorkSemVer? v) || v is null)
            {
                throw new DeployerException(DeployerErrorCode.VersionInvalid, what + " is not a supported version");
            }

            return v;
        }
    }
}
