namespace PrintWork.Deployer.Remote.Commands
{
    /// <summary>
    /// What the real NAS allows. Every value here is an assumption until Lat 0 measures it on the DS923+; the defaults are the
    /// cautious ones (use sudo, no port forwarding). Builders read these and never hard-code them.
    /// </summary>
    public sealed class RemoteCapabilities
    {
        /// <summary>Path of the Samba AD database (settings.json: sam_ldb_path).</summary>
        public string SamLdbPath { get; set; } = "/var/lib/samba/private/sam.ldb";

        public bool ElevateAdTools { get; set; } = true;

        public bool ElevateDocker { get; set; } = true;

        public bool ElevateSynoTools { get; set; } = true;

        /// <summary>True when DSM only has the old docker-compose program instead of docker compose.</summary>
        public bool UseComposeV1 { get; set; }

        public string ContainerName { get; set; } = "printwork-server";

        /// <summary>sshd AllowTcpForwarding on the DS923+. False means the probe must run curl on the NAS instead of a local port forward.</summary>
        public bool AllowTcpForwarding { get; set; }

        public bool CurlAvailable { get; set; } = true;
    }
}
