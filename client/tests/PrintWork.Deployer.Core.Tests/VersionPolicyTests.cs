using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class VersionPolicyTests
    {
        [Theory]
        [InlineData(false, false, false, DeployMode.Bootstrap, DeploymentIdSource.Generate)]
        [InlineData(false, true, false, DeployMode.Bootstrap, DeploymentIdSource.Generate)]
        [InlineData(true, true, false, DeployMode.Upgrade, DeploymentIdSource.KeepFromEnv)]
        [InlineData(true, false, false, DeployMode.Bootstrap, DeploymentIdSource.ReadFromDatabase)]
        [InlineData(true, true, true, DeployMode.Upgrade, DeploymentIdSource.FromBackupDescriptor)]
        [InlineData(true, false, true, DeployMode.Upgrade, DeploymentIdSource.FromBackupDescriptor)]
        public void Mode_follows_the_state_of_the_nas(
            bool hasDatabase, bool hasEnv, bool restored, DeployMode mode, DeploymentIdSource source)
        {
            ModeDecision d = VersionPolicy.DecideMode(hasDatabase, hasEnv, restored);
            Assert.Equal(mode, d.Mode);
            Assert.Equal(source, d.IdSource);
        }

        [Theory]
        [InlineData(null, "1.1.0", VersionChange.FreshInstall)]
        [InlineData("1.0.0", "1.1.0", VersionChange.Upgrade)]
        [InlineData("1.1.0", "1.1.0", VersionChange.Rerun)]
        [InlineData("1.1.0-rc.2", "1.1.0", VersionChange.Upgrade)]
        [InlineData("1.1.0-rc.2", "1.1.0-rc.10", VersionChange.Upgrade)]
        public void Allowed_version_changes(string? installed, string target, VersionChange expected)
        {
            Assert.Equal(expected, VersionPolicy.CheckVersionChange(installed, target));
        }

        [Theory]
        [InlineData("1.1.0", "1.0.9")]
        [InlineData("1.1.0", "1.1.0-rc.2")]
        [InlineData("1.1.0-rc.10", "1.1.0-rc.2")]
        public void Downgrades_are_blocked(string installed, string target)
        {
            var ex = Assert.Throws<DeployerException>(() => VersionPolicy.CheckVersionChange(installed, target));
            Assert.Equal(DeployerErrorCode.VersionDowngrade, ex.Code);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        public void Blank_installed_version_is_not_treated_as_a_fresh_install(string installed)
        {
            Assert.Equal(DeployerErrorCode.VersionInvalid, Assert.Throws<DeployerException>(
                () => VersionPolicy.CheckVersionChange(installed, "1.1.0")).Code);
        }

        [Fact]
        public void Unsupported_version_text_is_rejected()
        {
            Assert.Equal(DeployerErrorCode.VersionInvalid, Assert.Throws<DeployerException>(
                () => VersionPolicy.CheckVersionChange("1.0", "1.1.0")).Code);
            Assert.Equal(DeployerErrorCode.VersionInvalid, Assert.Throws<DeployerException>(
                () => VersionPolicy.CheckVersionChange("1.0.0", "latest")).Code);
        }

        [Fact]
        public void Bootstrap_uses_the_package_threshold()
        {
            Assert.Equal("1.1.0", VersionPolicy.DecideMinSupportedVersion(DeployMode.Bootstrap, null, "1.1.0", "1.1.0", false));
            Assert.Equal("1.1.0", VersionPolicy.DecideMinSupportedVersion(DeployMode.Bootstrap, "1.0.0", "1.1.0", "1.1.0", true));
        }

        [Fact]
        public void Upgrade_without_keep_uses_the_package_threshold()
        {
            Assert.Equal("1.1.0", VersionPolicy.DecideMinSupportedVersion(DeployMode.Upgrade, "1.0.0", "1.1.0", "1.1.0", false));
        }

        [Fact]
        public void Upgrade_with_keep_keeps_the_current_threshold_but_never_above_latest()
        {
            Assert.Equal("1.0.0", VersionPolicy.DecideMinSupportedVersion(DeployMode.Upgrade, "1.0.0", "1.1.0", "1.1.0", true));
            Assert.Equal("1.1.0", VersionPolicy.DecideMinSupportedVersion(DeployMode.Upgrade, "1.2.0", "1.1.0", "1.1.0", true));
        }

        [Fact]
        public void Keeping_a_threshold_that_does_not_exist_is_an_error()
        {
            Assert.Equal(DeployerErrorCode.VersionInvalid, Assert.Throws<DeployerException>(
                () => VersionPolicy.DecideMinSupportedVersion(DeployMode.Upgrade, null, "1.1.0", "1.1.0", true)).Code);
        }

        private static DeployRequest Request(DeployMode mode, string? current, string? env, string pkgMin)
        {
            string hash = new string('a', 64);
            string json = "{\"schema_version\":1,\"version\":\"1.1.0\",\"sequence\":7,\"min_deployer_version\":\"1.0.0\",\"created_utc\":\"2026-11-29T00:00:00Z\","
                + "\"packages\":[{\"name\":\"s.tar\",\"size\":10,\"sha256\":\"" + hash + "\"},{\"name\":\"c.zip\",\"size\":20,\"sha256\":\"" + hash + "\"}],\"signature\":\"AAAA\"}";
            var verified = new ManifestVerification(DeployManifest.Parse(json), hash);
            var decision = new ModeDecision(mode, mode == DeployMode.Upgrade ? DeploymentIdSource.KeepFromEnv : DeploymentIdSource.Generate);
            return new DeployRequest(decision, verified, "s.tar", "c.zip", mode == DeployMode.Upgrade ? "1.0.0" : null, current, env, pkgMin, false, 1, "manager", null, false, false);
        }

        [Fact]
        public void The_published_threshold_keeps_the_current_one_and_falls_back_to_the_package_value()
        {
            Assert.Equal("1.0.0", VersionPolicy.PublishedThreshold(Request(DeployMode.Upgrade, "1.0.0", null, "1.1.0")));
            Assert.Equal("1.0.0", VersionPolicy.PublishedThreshold(Request(DeployMode.Upgrade, null, "1.0.0", "1.1.0")));
            Assert.Equal("1.1.0", VersionPolicy.PublishedThreshold(Request(DeployMode.Upgrade, "1.5.0", null, "1.1.0")));
            Assert.Equal("1.1.0", VersionPolicy.PublishedThreshold(Request(DeployMode.Upgrade, null, null, "1.1.0")));
            Assert.Equal("1.1.0", VersionPolicy.PublishedThreshold(Request(DeployMode.Bootstrap, null, null, "1.1.0")));
            Assert.Throws<System.ArgumentNullException>(() => VersionPolicy.PublishedThreshold(null!));
        }

        [Fact]
        public void Package_threshold_above_latest_is_an_error()
        {
            Assert.Equal(DeployerErrorCode.VersionInvalid, Assert.Throws<DeployerException>(
                () => VersionPolicy.DecideMinSupportedVersion(DeployMode.Bootstrap, null, "1.2.0", "1.1.0", false)).Code);
        }
    }
}
