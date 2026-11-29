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

        public RemoteCommand ComposeConfigQuiet(string composeFile, string envFile) => Compose(composeFile, envFile, "config", "--quiet");

        public RemoteCommand ComposeUp(string composeFile, string envFile) => Compose(composeFile, envFile, "up", "-d");

        public RemoteCommand StopContainer() => Docker("stop", Arg.Name(_caps.ContainerName, "container"));

        public RemoteCommand RemoveContainer() => Docker("rm", "-f", Arg.Name(_caps.ContainerName, "container"));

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
                "run", "--rm", "--user", Arg.Id(uid, "uid") + ":" + Arg.Id(gid, "gid"), "--network", "none", "--entrypoint", Arg.Name(entrypoint, "entrypoint"),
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

        private RemoteCommand Compose(string composeFile, string envFile, params string[] tail)
        {
            var args = new List<string>();
            if (!_caps.UseComposeV1)
            {
                args.Add("compose");
            }

            args.Add("--env-file");
            args.Add(Arg.AbsolutePath(envFile, "env file"));
            args.Add("-f");
            args.Add(Arg.AbsolutePath(composeFile, "compose file"));
            args.AddRange(tail);
            return new RemoteCommand(_caps.UseComposeV1 ? _caps.DockerComposeV1Path : _caps.DockerPath, args, null, _caps.ElevateDocker);
        }
    }
}
