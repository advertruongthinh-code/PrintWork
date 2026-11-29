namespace PrintWork.Deployer.Core.Contracts
{
    /// <summary>The /api/health fields the Deployer judges (never the overall status text).</summary>
    public sealed class HealthSnapshot
    {
        public HealthSnapshot(bool dbOk, bool manifestOk, bool roleMappingLoaded, int? roleMappingEntries, string? deploymentId, string? version)
        {
            DbOk = dbOk;
            ManifestOk = manifestOk;
            RoleMappingLoaded = roleMappingLoaded;
            RoleMappingEntries = roleMappingEntries;
            DeploymentId = deploymentId;
            Version = version;
        }

        public bool DbOk { get; }

        public bool ManifestOk { get; }

        public bool RoleMappingLoaded { get; }

        public int? RoleMappingEntries { get; }

        public string? DeploymentId { get; }

        public string? Version { get; }
    }
}
