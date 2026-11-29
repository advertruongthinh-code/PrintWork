namespace PrintWork.Deployer.Remote.Commands
{
    /// <summary>
    /// What the real NAS allows. The defaults are the values measured on the DS923+ in Lat 0 (2026-11-29): sudo with a password is
    /// needed for the Docker, Samba and Synology tools, which sit outside the SSH PATH, and sshd refuses port forwarding for the
    /// SSH account. Builders read these and never hard-code them.
    /// </summary>
    public sealed class RemoteCapabilities
    {
        /// <summary>Path of the Samba AD database (settings.json: sam_ldb_path).</summary>
        public string SamLdbPath { get; set; } = "/var/packages/DirectoryServerForWindowsDomain/var/private/sam.ldb";

        /// <summary>Absolute program paths: /usr/local/bin and /usr/syno/* are not on the PATH of an SSH exec channel.</summary>
        public string DockerPath { get; set; } = "/usr/local/bin/docker";

        public string DockerComposeV1Path { get; set; } = "/usr/local/bin/docker-compose";

        public string SambaToolPath { get; set; } = "/usr/local/bin/samba-tool";

        public string LdbSearchPath { get; set; } = "/usr/local/bin/ldbsearch";

        /// <summary>sqlite3 on the NAS host (no sudo needed); only used when no server image is available to run it in a container.</summary>
        public string SqlitePath { get; set; } = "sqlite3";

        public string SynoAclToolPath { get; set; } = "/usr/syno/bin/synoacltool";

        public string SynoSharePath { get; set; } = "/usr/syno/sbin/synoshare";

        public string TailscalePath { get; set; } = "/var/packages/Tailscale/target/bin/tailscale";

        public bool ElevateAdTools { get; set; } = true;

        public bool ElevateDocker { get; set; } = true;

        public bool ElevateSynoTools { get; set; } = true;

        /// <summary>File work inside the PrintWork folder (copy, remove, read of 0600 files) runs with sudo unless the SSH account owns it.</summary>
        public bool ElevateFiles { get; set; } = true;

        /// <summary>True when DSM only has the old docker-compose program instead of docker compose.</summary>
        public bool UseComposeV1 { get; set; }

        public string ContainerName { get; set; } = "printwork-server";

        /// <summary>sshd AllowTcpForwarding on the DS923+. False means the probe must run curl on the NAS instead of a local port forward.</summary>
        public bool AllowTcpForwarding { get; set; }

        public bool CurlAvailable { get; set; } = true;
    }
}
