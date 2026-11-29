namespace PrintWork.Deployer.Core.Contracts
{
    /// <summary>Values the Deployer writes into the server .env. Defaults mirror deploy/.env.example.</summary>
    public sealed class EnvSettings
    {
        public string AppVersion { get; set; } = string.Empty;

        public int PrintworkUid { get; set; } = 1026;

        public int PrintworkGid { get; set; } = 100;

        public string PublicListenAddr { get; set; } = "127.0.0.1:8080";

        public string TailscaleListenAddr { get; set; } = string.Empty;

        public string TunnelListenAddr { get; set; } = "127.0.0.1:8081";

        public string WorkshopProxyTailscaleIp { get; set; } = string.Empty;

        /// <summary>Host path of the volume root (NAS_VOLUME_ROOT); the host folders below must lie under it.</summary>
        public string NasVolumeRoot { get; set; } = "/volume1";

        public string PrintworkHome { get; set; } = "/volume1/Setup/PrintWork";

        public string XuatFileHostDir { get; set; } = "/volume1/XuatFile";

        public string SanXuatHostDir { get; set; } = "/volume1/SanXuat";

        /// <summary>Fallback only; the release manifest is the source of truth.</summary>
        public string MinSupportedVersion { get; set; } = string.Empty;

        public string DeploymentId { get; set; } = string.Empty;

        public string AdRealm { get; set; } = "ADVER-TT.LOCAL";

        public string AdDcHost { get; set; } = string.Empty;

        public string AdDcIp { get; set; } = "127.0.0.1";

        public string AdBaseDn { get; set; } = string.Empty;

        public string Ds923SmbUsername { get; set; } = "printwork-svc";

        public string WorkshopProbeUsername { get; set; } = "printwork-probe";

        /// <summary>Secret: only ever written into the .env on the NAS, never logged or shown.</summary>
        public string CloudflareTunnelToken { get; set; } = string.Empty;

        /// <summary>A copy that can be changed (version, threshold, id) without touching the template the caller holds. All fields are plain values.</summary>
        public EnvSettings Clone() => (EnvSettings)MemberwiseClone();

        public override string ToString() => "EnvSettings (secrets redacted)";
    }
}
