using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Remote.Commands
{
    /// <summary>
    /// sqlite3 run directly on the NAS (not in a container). Used only when no server image is left to run it from, for example a Bootstrap
    /// that keeps the data after the images were deleted. The database folder belongs to the SSH account, so no sudo is needed.
    /// </summary>
    public sealed class HostSqliteCommands
    {
        private readonly RemoteCapabilities _caps;

        public HostSqliteCommands(RemoteCapabilities caps)
        {
            _caps = caps ?? throw new System.ArgumentNullException(nameof(caps));
        }

        public RemoteCommand Query(string dbPath, string sql) =>
            new RemoteCommand(_caps.SqlitePath, new[] { Arg.AbsolutePath(dbPath, "database"), Arg.Text(sql, "sql") }, null, false);

        public RemoteCommand Backup(string dbPath, string destPath) =>
            new RemoteCommand(_caps.SqlitePath, new[] { Arg.AbsolutePath(dbPath, "database"), ".backup '" + Arg.AbsolutePath(destPath, "destination") + "'" }, null, false);
    }
}
