using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Commands;

namespace PrintWork.Deployer.Remote.Nas
{
    /// <summary>
    /// Where everything lives on the DS923+ (design DC-6 and the compose mounts). Every path is checked once here, so the services that
    /// use them never join strings themselves.
    /// </summary>
    public sealed class NasLayout
    {
        /// <summary>The database as the server container sees it.</summary>
        public const string ContainerDatabase = "/data/printwork.db";

        /// <summary>The backup folder as the server container sees it.</summary>
        public const string ContainerBackupDir = "/backup";

        /// <summary>The compose profile the release checklist uses for the Cloudflare tunnel.</summary>
        public const string ComposeProfile = "tunnel";

        private static readonly Regex StampPattern = new Regex(@"\A[0-9]{8}T[0-9]{6}Z\z", RegexOptions.CultureInvariant);

        public NasLayout(string home, string volumeRoot)
        {
            Home = Arg.AbsolutePath(home, "PrintWork folder");
            VolumeRoot = Arg.AbsolutePath(volumeRoot, "NAS volume root");
            if (!Home.StartsWith(VolumeRoot + "/", StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.SettingsInvalid, "the PrintWork folder must be inside the NAS volume root");
            }
        }

        public string Home { get; }

        public string VolumeRoot { get; }

        public string EnvFile => Home + "/.env";

        public string ComposeFile => Home + "/docker-compose.yml";

        public string ComposeProductionFile => Home + "/docker-compose.production.yml";

        /// <summary>The two compose files, base first (the release checklist order).</summary>
        public IReadOnlyList<string> ComposeFiles => new[] { ComposeFile, ComposeProductionFile };

        public string DataDir => Home + "/data";

        public string DatabaseFile => DataDir + "/printwork.db";

        public string RoleMappingFile => DataDir + "/role-mapping.json";

        public string BackupDir => Home + "/backup";

        public string UpdatesDir => Home + "/updates";

        public string ReleaseManifestFile => UpdatesDir + "/release-manifest.json";

        public string SecretsDir => Home + "/secrets";

        public string ConfigDir => Home + "/config";

        public string Krb5File => ConfigDir + "/krb5.conf";

        public string ThumbsCacheDir => Home + "/thumbs_cache";

        public string DeployStateDir => Home + "/deploy-state";

        public string DeployLogFile => DeployStateDir + "/deploy.log";

        public string TmpDir => Home + "/tmp";

        /// <summary>The data and backup folders as the stopped-server throwaway container mounts them (same as compose).</summary>
        public IReadOnlyList<DockerMount> DataMounts => new[]
        {
            new DockerMount(DataDir, "/data", false),
            new DockerMount(BackupDir, ContainerBackupDir, false),
        };

        /// <summary>deploy-state/&lt;stamp&gt;: the configuration copies of one run.</summary>
        public string StateFolder(string stamp) => DeployStateDir + "/" + CheckStamp(stamp);

        /// <summary>tmp/&lt;stamp&gt;: downloaded packages of one run.</summary>
        public string TmpFolder(string stamp) => TmpDir + "/" + CheckStamp(stamp);

        public string BackupFile(string name) => BackupDir + "/" + CheckName(name);

        public string ContainerBackupFile(string name) => ContainerBackupDir + "/" + CheckName(name);

        /// <summary>True for a path inside the PrintWork folder (never the folder itself).</summary>
        public bool IsInsideHome(string path) => path is not null && path.StartsWith(Home + "/", StringComparison.Ordinal) && path.IndexOf("/../", StringComparison.Ordinal) < 0 && !path.EndsWith("/..", StringComparison.Ordinal);

        private static string CheckStamp(string stamp)
        {
            if (stamp is null || !StampPattern.IsMatch(stamp))
            {
                throw new DeployerException(DeployerErrorCode.SettingsInvalid, "a run folder name must be a UTC time stamp");
            }

            return stamp;
        }

        private static string CheckName(string name) => Arg.Name(name, "file name");
    }
}
