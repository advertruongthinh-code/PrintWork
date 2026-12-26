using System;

namespace PrintWork.Deployer.Core.Contracts
{
    /// <summary>Stable error codes raised by the Deployer core. Never localised text.</summary>
    public enum DeployerErrorCode
    {
        ManifestInvalid,
        ManifestSignatureInvalid,
        ManifestReplay,
        ManifestPackageMismatch,
        DeployerTooOld,
        VersionInvalid,
        VersionDowngrade,
        RoleMappingInvalid,
        BackupInvalid,
        DeployLockHeld,
        DeployLockLost,
        DeleteBlocked,
        RestoreBlocked,
        PreflightFailed,
        PermissionProbeFailed,
        HealthCheckFailed,
        CanaryFailed,
        UpdateProbeFailed,
        WorkshopCheckFailed,
        StepFailed,
        Cancelled,
        SettingsInvalid,
        ConfigInvalid,
        SourceUnavailable,
        ConnectionFailed,
        HostKeyRejected,
        HostKeyChanged,
        AuthenticationFailed,
        UnfinishedRun,
        DeployStateLost,
        DeployStateNewer,
        RightsChanged,
        RightsNotLoaded,
        RightsFileInvalid,
        RunChanged,
        AutoCloseInvalid,
    }

    /// <summary>The deployment phase an error belongs to (P1 to P10 in the design).</summary>
    public enum DeployPhase
    {
        None = 0,
        P1 = 1,
        P2 = 2,
        P3 = 3,
        P4 = 4,
        P5 = 5,
        P6 = 6,
        P7 = 7,
        P8 = 8,
        P9 = 9,
        P10 = 10,
    }

    public sealed class DeployerException : Exception
    {
        public DeployerException(DeployerErrorCode code, string message, DeployPhase phase = DeployPhase.None)
            : base(message)
        {
            Code = code;
            Phase = phase;
        }

        public DeployerErrorCode Code { get; }

        public DeployPhase Phase { get; }
    }
}
