using System.Linq;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Nas;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    public sealed class NasLayoutTests
    {
        private static NasLayout Layout() => new NasLayout("/volume1/Setup/PrintWork", "/volume1");

        [Fact]
        public void Paths_follow_the_real_ds923_layout()
        {
            NasLayout l = Layout();
            Assert.Equal("/volume1/Setup/PrintWork/.env", l.EnvFile);
            Assert.Equal("/volume1/Setup/PrintWork/docker-compose.yml", l.ComposeFile);
            Assert.Equal("/volume1/Setup/PrintWork/docker-compose.production.yml", l.ComposeProductionFile);
            Assert.Equal(new[] { l.ComposeFile, l.ComposeProductionFile }, l.ComposeFiles.ToArray());
            Assert.Equal("/volume1/Setup/PrintWork/data/printwork.db", l.DatabaseFile);
            Assert.Equal("/volume1/Setup/PrintWork/data/role-mapping.json", l.RoleMappingFile);
            Assert.Equal("/volume1/Setup/PrintWork/updates/release-manifest.json", l.ReleaseManifestFile);
            Assert.Equal("/volume1/Setup/PrintWork/deploy-state/deploy.log", l.DeployLogFile);
            Assert.Equal("/volume1/Setup/PrintWork/config/krb5.conf", l.Krb5File);
            Assert.Equal("/volume1/Setup/PrintWork/secrets", l.SecretsDir);
        }

        [Fact]
        public void The_data_mounts_match_the_compose_file()
        {
            NasLayout l = Layout();
            Assert.Equal(new[] { "/volume1/Setup/PrintWork/data>/data", "/volume1/Setup/PrintWork/backup>/backup" }, l.DataMounts.Select(m => m.HostPath + ">" + m.ContainerPath).ToArray());
            Assert.All(l.DataMounts, m => Assert.False(m.ReadOnly));
        }

        [Fact]
        public void Run_folders_need_a_utc_time_stamp()
        {
            NasLayout l = Layout();
            Assert.Equal("/volume1/Setup/PrintWork/deploy-state/20261129T130000Z", l.StateFolder("20261129T130000Z"));
            Assert.Equal("/volume1/Setup/PrintWork/tmp/20261129T130000Z", l.TmpFolder("20261129T130000Z"));
            foreach (string bad in new[] { "../x", "2026", "20261129T130000", "20261129T130000Z/../..", string.Empty })
            {
                Assert.Equal(DeployerErrorCode.SettingsInvalid, Assert.Throws<DeployerException>(() => l.StateFolder(bad)).Code);
            }
        }

        [Fact]
        public void The_backup_file_name_cannot_carry_a_path()
        {
            NasLayout l = Layout();
            Assert.Equal("/volume1/Setup/PrintWork/backup/printwork-db-1.1.0-s7-20261129T130000Z.sqlite", l.BackupFile("printwork-db-1.1.0-s7-20261129T130000Z.sqlite"));
            Assert.Equal("/backup/x.sqlite", l.ContainerBackupFile("x.sqlite"));
            Assert.ThrowsAny<DeployerException>(() => l.BackupFile("../x.sqlite"));
            Assert.ThrowsAny<DeployerException>(() => l.BackupFile("a/b.sqlite"));
        }

        [Fact]
        public void The_folder_must_be_inside_the_volume_root_and_a_trailing_slash_is_refused()
        {
            Assert.ThrowsAny<DeployerException>(() => new NasLayout("/volume1/Setup/PrintWork/", "/volume1"));
            Assert.Equal(DeployerErrorCode.SettingsInvalid, Assert.Throws<DeployerException>(() => new NasLayout("/volume2/PrintWork", "/volume1")).Code);
            Assert.Equal(DeployerErrorCode.SettingsInvalid, Assert.Throws<DeployerException>(() => new NasLayout("/volume1", "/volume1")).Code);
            Assert.Equal(DeployerErrorCode.SettingsInvalid, Assert.Throws<DeployerException>(() => new NasLayout("/volume10/PrintWork", "/volume1")).Code);
        }

        [Theory]
        [InlineData("/volume1/Setup/PrintWork/data/x", true)]
        [InlineData("/volume1/Setup/PrintWork", false)]
        [InlineData("/volume1/Setup/PrintWorkX/a", false)]
        [InlineData("/volume1/Setup/PrintWork/../Other/a", false)]
        [InlineData("/volume1/Setup/PrintWork/a/..", false)]
        [InlineData("/etc/passwd", false)]
        public void Only_paths_below_the_home_folder_count_as_inside(string path, bool inside)
        {
            Assert.Equal(inside, Layout().IsInsideHome(path));
        }
    }
}
