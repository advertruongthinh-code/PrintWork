using System;

namespace PrintWork.Deployer.Core.Contracts
{
    /// <summary>The /api/health fields the Deployer judges (never the overall status text).</summary>
    public sealed class HealthSnapshot
    {
        public HealthSnapshot(
            bool dbOk,
            bool manifestOk,
            bool roleMappingLoaded,
            int? roleMappingEntries,
            string? deploymentId,
            string? version,
            string? roleMappingHashPrefix = null)
        {
            DbOk = dbOk;
            ManifestOk = manifestOk;
            RoleMappingLoaded = roleMappingLoaded;
            RoleMappingEntries = roleMappingEntries;
            DeploymentId = deploymentId;
            Version = version;
            RoleMappingHashPrefix = roleMappingHashPrefix;
        }

        public bool DbOk { get; }

        public bool ManifestOk { get; }

        public bool RoleMappingLoaded { get; }

        public int? RoleMappingEntries { get; }

        public string? DeploymentId { get; }

        public string? Version { get; }

        /// <summary>First 8 lowercase hex characters of the server's loaded role-mapping canonical hash (office_lan only).</summary>
        public string? RoleMappingHashPrefix { get; }
    }

    /// <summary>Expected P3/P5 role-mapping evidence verified against GET /api/admin/role-mapping in P7.</summary>
    public sealed class RoleMappingExpectation
    {
        public RoleMappingExpectation(string expectedRevision, string expectedHash, int expectedEntries)
        {
            ExpectedRevision = expectedRevision ?? throw new ArgumentNullException(nameof(expectedRevision));
            ExpectedHash = expectedHash ?? throw new ArgumentNullException(nameof(expectedHash));
            ExpectedEntries = expectedEntries;
        }

        public string ExpectedRevision { get; }

        public string ExpectedHash { get; }

        public int ExpectedEntries { get; }

        public string ExpectedHashPrefix => ExpectedHash.Length >= 8 ? ExpectedHash.Substring(0, 8) : ExpectedHash;
    }

    /// <summary>Outcome of checking GET /api/admin/role-mapping with a manager session; never carries tokens or full mapping entries.</summary>
    public sealed class AdminRoleMappingProbeResult
    {
        public AdminRoleMappingProbeResult(bool passed, string? failureReason, string? errorCode = null)
        {
            Passed = passed;
            FailureReason = failureReason;
            ErrorCode = errorCode;
        }

        public bool Passed { get; }

        public string? FailureReason { get; }

        public string? ErrorCode { get; }
    }
}
