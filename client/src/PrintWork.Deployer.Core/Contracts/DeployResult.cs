using System.Collections.Generic;
using System.Linq;

namespace PrintWork.Deployer.Core.Contracts
{
    public enum DeployOutcome
    {
        /// <summary>P1 to P10 all passed.</summary>
        Succeeded,

        /// <summary>Stopped; the NAS is unchanged or was cleaned (Bootstrap keeps its data folder).</summary>
        Failed,

        /// <summary>The new version failed in P6 or P7 and the previous one runs again.</summary>
        RolledBack,

        /// <summary>A recovery step itself failed; the NAS needs a manual look.</summary>
        RollbackFailed,

        /// <summary>P8 to P10 failed: the new server keeps running, the release manifest or threshold was put back.</summary>
        KeptNewVersion,

        /// <summary>The canary login was rejected for credentials (not a deployment failure): the server runs, P8 did not start.</summary>
        CanaryNeedsAttention,

        /// <summary>Another Deployer took the lock; this run stopped touching the NAS at once.</summary>
        LockLost,
    }

    public sealed class DeployResult
    {
        public DeployResult(
            DeployOutcome outcome,
            DeployPhase lastPhase,
            DeployerErrorCode? code,
            string? message,
            IEnumerable<string>? warnings,
            string? backupFileName,
            string? payloadSha256,
            string? finalMinSupportedVersion)
        {
            Outcome = outcome;
            LastPhase = lastPhase;
            Code = code;
            Message = message;
            Warnings = (warnings ?? Enumerable.Empty<string>()).ToArray();
            BackupFileName = backupFileName;
            PayloadSha256 = payloadSha256;
            FinalMinSupportedVersion = finalMinSupportedVersion;
        }

        public DeployOutcome Outcome { get; }

        public bool Succeeded => Outcome == DeployOutcome.Succeeded;

        /// <summary>The phase that failed, or P10 for a successful run.</summary>
        public DeployPhase LastPhase { get; }

        public DeployerErrorCode? Code { get; }

        /// <summary>Safe text only: DeployerException messages or an exception type name, never command output.</summary>
        public string? Message { get; }

        public IReadOnlyList<string> Warnings { get; }

        public string? BackupFileName { get; }

        /// <summary>Signing payload hash of the manifest used; set once the run touched the NAS (P3 or later), for the caller to store as last_payload_sha256.</summary>
        public string? PayloadSha256 { get; }

        /// <summary>min_supported_version the NAS serves after the run, when this run knows it (null after a restored manifest or a failure before P8).</summary>
        public string? FinalMinSupportedVersion { get; }

        public DeployResult WithWarning(string warning) =>
            new DeployResult(Outcome, LastPhase, Code, Message, Warnings.Concat(new[] { warning }), BackupFileName, PayloadSha256, FinalMinSupportedVersion);
    }
}
