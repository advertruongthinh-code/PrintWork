using System.Collections.Generic;
using System.Globalization;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Remote.Commands
{
    /// <summary>A host folder mounted into a throwaway container.</summary>
    public sealed class DockerMount
    {
        public DockerMount(string hostPath, string containerPath, bool readOnly)
        {
            HostPath = hostPath;
            ContainerPath = containerPath;
            ReadOnly = readOnly;
        }

        public string HostPath { get; }

        public string ContainerPath { get; }

        public bool ReadOnly { get; }
    }

    /// <summary>Docker and compose commands on the DS923+, as in release-checklist.md. Nothing here depends on sqlite3 or curl existing on DSM.</summary>
    public sealed class DockerCommands
    {
        private readonly RemoteCapabilities _caps;

        public DockerCommands(RemoteCapabilities caps)
        {
            _caps = caps ?? throw new System.ArgumentNullException(nameof(caps));
        }

        public RemoteCommand Load(string tarPath) =>
            Docker("load", "-i", Arg.AbsolutePath(tarPath, "image archive"));

        public RemoteCommand ComposeConfigQuiet(string composeFile, string envFile) => ComposeConfigQuiet(new[] { composeFile }, envFile, null);

        public RemoteCommand ComposeConfigQuiet(IReadOnlyList<string> composeFiles, string envFile, string? profile) =>
            Compose(composeFiles, envFile, profile, "config", "--quiet");

        /// <summary>
        /// up -d --force-recreate (design P6): the container is always recreated, so the server reloads role-mapping.json and its hash
        /// even when only that file changed. The profile (for example "tunnel") is the one the release checklist uses.
        /// </summary>
        public RemoteCommand ComposeUp(IReadOnlyList<string> composeFiles, string envFile, string? profile) =>
            Compose(composeFiles, envFile, profile, "up", "-d", "--force-recreate");

        /// <summary>Exit code 0 when the image tag exists on the NAS, non-zero when it does not.</summary>
        public RemoteCommand ImageExists(string image) => Docker("image", "inspect", "--format", "{{.Id}}", Arg.Image(image));

        /// <summary>Prints true or false; a non-zero exit code means the container does not exist.</summary>
        public RemoteCommand ContainerRunning() => Docker("inspect", "--type", "container", "--format", "{{.State.Running}}", Arg.Name(_caps.ContainerName, "container"));

        /// <summary>One sqlite3 statement against a database inside the running container (for example PRAGMA user_version).</summary>
        public RemoteCommand SqliteQueryRunning(string dbPathInContainer, string sql) =>
            Docker("exec", Arg.Name(_caps.ContainerName, "container"), "sqlite3", Arg.AbsolutePath(dbPathInContainer, "database"), Arg.Text(sql, "sql"));

        /// <summary>One sqlite3 statement from a throwaway container (the server is stopped), with the compose mounts.</summary>
        public RemoteCommand SqliteQueryStopped(string image, int uid, int gid, IReadOnlyList<DockerMount> mounts, string dbPathInContainer, string sql) =>
            Run(image, uid, gid, mounts, "sqlite3", Arg.AbsolutePath(dbPathInContainer, "database"), Arg.Text(sql, "sql"));

        /// <summary>
        /// The sqlite3 name of a finished database copy, opened so that nothing is ever written: a copy keeps the WAL flag of the live
        /// database, and a plain open would create -wal and -shm files next to it.
        /// </summary>
        public static string ReadOnlyDatabase(string dbPath) => "file:" + Arg.AbsolutePath(dbPath, "database") + "?mode=ro&immutable=1";

        /// <summary>One sqlite3 statement against a backup file in the running container, read-only.</summary>
        public RemoteCommand BackupQueryRunning(string backupInContainer, string sql) =>
            Docker("exec", Arg.Name(_caps.ContainerName, "container"), "sqlite3", ReadOnlyDatabase(backupInContainer), Arg.Text(sql, "sql"));

        /// <summary>One sqlite3 statement against a backup file from a throwaway container that mounts only the backup folder, read-only.</summary>
        public RemoteCommand BackupQueryStopped(string image, int uid, int gid, DockerMount backupMount, string backupInContainer, string sql) =>
            Run(image, uid, gid, new[] { new DockerMount(backupMount.HostPath, backupMount.ContainerPath, true) }, "sqlite3",
                ReadOnlyDatabase(backupInContainer), Arg.Text(sql, "sql"));

        public RemoteCommand StopContainer() => Docker("stop", Arg.Name(_caps.ContainerName, "container"));

        /// <summary>Starts the existing container again; restart also waits for a stop that is still running on the NAS after its command was cut off.</summary>
        public RemoteCommand RestartContainer() => Docker("restart", Arg.Name(_caps.ContainerName, "container"));

        public RemoteCommand RemoveContainer() => Docker("rm", "-f", Arg.Name(_caps.ContainerName, "container"));

        /// <summary>Removes any container of the PrintWork stack by name (server, thumbs, cloudflared); it does not touch volumes or data folders.</summary>
        public RemoteCommand RemoveContainer(string name) => Docker("rm", "-f", Arg.Name(name, "container"));

        /// <summary>The image tag the existing server container was created from.</summary>
        public RemoteCommand ContainerImage() => Docker("inspect", "--type", "container", "--format", "{{.Config.Image}}", Arg.Name(_caps.ContainerName, "container"));

        public RemoteCommand RemoveImage(string image) => Docker("rmi", Arg.Image(image));

        /// <summary>Online backup while the server runs: the image has sqlite3, so the backup runs inside the container.</summary>
        public RemoteCommand BackupRunning(string dbPathInContainer, string destInContainer) =>
            Docker("exec", Arg.Name(_caps.ContainerName, "container"), "sqlite3", Arg.AbsolutePath(dbPathInContainer, "database"), BackupDot(destInContainer));

        /// <summary>Backup with the server stopped (pre-delete, pre-restore): a throwaway container from the same image with the compose mounts.</summary>
        public RemoteCommand BackupStopped(string image, int uid, int gid, IReadOnlyList<DockerMount> mounts, string dbPathInContainer, string destInContainer) =>
            Run(image, uid, gid, mounts, "sqlite3", Arg.AbsolutePath(dbPathInContainer, "database"), BackupDot(destInContainer));

        /// <summary>PRAGMA integrity_check on a backup file; the output is the single line ok when it is sound.</summary>
        public RemoteCommand IntegrityCheck(string image, int uid, int gid, IReadOnlyList<DockerMount> mounts, string dbPathInContainer) =>
            Run(image, uid, gid, mounts, "sqlite3", Arg.AbsolutePath(dbPathInContainer, "database"), "PRAGMA integrity_check;");

        /// <summary>A throwaway container with no network: docker run --rm --user U:G --network none --entrypoint program.</summary>
        public RemoteCommand Run(string image, int uid, int gid, IReadOnlyList<DockerMount> mounts, string entrypoint, params string[] args)
        {
            var list = new List<string>
            {
                "run", "--rm", "--pull", "never", "--user", Arg.Id(uid, "uid") + ":" + Arg.Id(gid, "gid"), "--network", "none", "--entrypoint", Arg.Name(entrypoint, "entrypoint"),
            };
            foreach (DockerMount m in mounts)
            {
                list.Add("-v");
                list.Add(Arg.AbsolutePath(m.HostPath, "mount source") + ":" + Arg.AbsolutePath(m.ContainerPath, "mount target") + (m.ReadOnly ? ":ro" : string.Empty));
            }

            list.Add(Arg.Image(image));
            list.AddRange(args);
            return new RemoteCommand(_caps.DockerPath, list, null, _caps.ElevateDocker);
        }

        // The sqlite3 dot-command takes the path inside single quotes, which is safe because the path was checked to have no quote.
        private static string BackupDot(string dest) => string.Format(CultureInfo.InvariantCulture, ".backup '{0}'", Arg.AbsolutePath(dest, "backup file"));

        private RemoteCommand Docker(params string[] args) => new RemoteCommand(_caps.DockerPath, args, null, _caps.ElevateDocker);

        private RemoteCommand Compose(IReadOnlyList<string> composeFiles, string envFile, string? profile, params string[] tail)
        {
            if (composeFiles is null || composeFiles.Count == 0)
            {
                throw new System.ArgumentException("at least one compose file is required", nameof(composeFiles));
            }

            var args = new List<string>();
            if (!_caps.UseComposeV1)
            {
                args.Add("compose");
            }

            args.Add("--env-file");
            args.Add(Arg.AbsolutePath(envFile, "env file"));
            foreach (string file in composeFiles)
            {
                args.Add("-f");
                args.Add(Arg.AbsolutePath(file, "compose file"));
            }

            if (profile is not null)
            {
                args.Add("--profile");
                args.Add(Arg.Name(profile, "profile"));
            }

            args.AddRange(tail);
            return new RemoteCommand(_caps.UseComposeV1 ? _caps.DockerComposeV1Path : _caps.DockerPath, args, null, _caps.ElevateDocker);
        }
    }
}
