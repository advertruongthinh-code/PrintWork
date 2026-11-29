using System;
using System.Linq;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Commands;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    public sealed class HostSqliteCommandsTests
    {
        [Fact]
        public void A_host_query_and_backup_run_without_sudo_and_with_checked_paths()
        {
            var h = new HostSqliteCommands(new RemoteCapabilities());
            RemoteCommand q = h.Query("/volume1/Setup/PrintWork/data/printwork.db", "PRAGMA user_version;");
            Assert.Equal("sqlite3", q.Program);
            Assert.False(q.Elevate);
            Assert.Equal(new[] { "/volume1/Setup/PrintWork/data/printwork.db", "PRAGMA user_version;" }, q.Args.ToArray());

            RemoteCommand b = h.Backup("/volume1/Setup/PrintWork/data/printwork.db", "/volume1/Setup/PrintWork/backup/x.sqlite.partial");
            Assert.False(b.Elevate);
            Assert.Equal(".backup '/volume1/Setup/PrintWork/backup/x.sqlite.partial'", b.Args.Last());
        }

        [Fact]
        public void Paths_with_quotes_or_traversal_and_a_missing_capability_object_are_refused()
        {
            var h = new HostSqliteCommands(new RemoteCapabilities());
            Assert.Throws<DeployerException>(() => h.Backup("/volume1/a.db", "/volume1/x'; rm -rf /"));
            Assert.Throws<DeployerException>(() => h.Query("/volume1/../etc/x.db", "SELECT 1;"));
            Assert.Throws<ArgumentNullException>(() => new HostSqliteCommands(null!));
        }
    }
}
