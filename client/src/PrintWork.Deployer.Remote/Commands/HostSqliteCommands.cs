using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Remote.Commands
{
    /// <summary>
    /// sqlite3 run directly on the NAS (not in a container). Used only when no server image is left to run it from, for example a Bootstrap
    /// that keeps the data after the images were deleted. It follows the same sudo setting as the other file operations.
    /// </summary>
    public sealed class HostSqliteCommands
    {
        private readonly RemoteCapabilities _caps;

        public HostSqliteCommands(RemoteCapabilities caps)
        {
            _caps = caps ?? throw new System.ArgumentNullException(nameof(caps));
        }

        public RemoteCommand Query(string dbPath, string sql) =>
            new RemoteCommand(_caps.SqlitePath, new[] { Arg.AbsolutePath(dbPath, "database"), Arg.Text(sql, "sql") }, null, _caps.ElevateFiles);

        /// <summary>One statement against a finished backup file, read-only (see <see cref="DockerCommands.ReadOnlyDatabase"/>).</summary>
        public RemoteCommand BackupQuery(string backupPath, string sql) =>
            new RemoteCommand(_caps.SqlitePath, new[] { DockerCommands.ReadOnlyDatabase(backupPath), Arg.Text(sql, "sql") }, null, _caps.ElevateFiles);

        public RemoteCommand Backup(string dbPath, string destPath) =>
            new RemoteCommand(_caps.SqlitePath, new[] { Arg.AbsolutePath(dbPath, "database"), ".backup '" + Arg.AbsolutePath(destPath, "destination") + "'" }, null, _caps.ElevateFiles);
    }
}
