using System.Linq;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.ViewModels;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class AdvancedViewModelTests
    {
        private static EnvSettings Env() => new EnvSettings
        {
            AppVersion = "1.1.0",
            MinSupportedVersion = "1.0.0",
            DeploymentId = "3f2b8c1e-5a4d-4e6f-9a1b-2c3d4e5f6a7b",
            TailscaleListenAddr = "100.100.99.123:8080",
            WorkshopProxyTailscaleIp = "100.111.97.82",
            AdDcHost = "NAS.adver-tt.local",
            AdBaseDn = "OU=BENTRE,DC=adver-tt,DC=local",
            CloudflareTunnelToken = "tok_ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789",
        };

        [Fact]
        public void Valid_values_pass_and_invalid_ones_show_the_generator_message()
        {
            var vm = new AdvancedViewModel(Env(), new[] { "192.168.1.0/24" });
            Assert.True(vm.IsValid);
            Assert.Equal(string.Empty, vm.Error);

            vm.Settings.PrintworkUid = 0;
            vm.Validate();
            Assert.False(vm.IsValid);
            Assert.Contains("PRINTWORK_UID", vm.Error, System.StringComparison.Ordinal);

            vm.Settings.PrintworkUid = 1026;
            vm.Validate();
            Assert.True(vm.IsValid);
        }

        [Fact]
        public void A_bad_lan_range_is_reported_by_name_and_clears_when_fixed()
        {
            var vm = new AdvancedViewModel(Env(), new string[0]);
            vm.OfficeLanCidrsText = "192.168.1.0/24\n10.0.0.0/4\n";
            Assert.False(vm.IsValid);
            Assert.Contains("10.0.0.0/4", vm.CidrError, System.StringComparison.Ordinal);
            vm.OfficeLanCidrsText = "192.168.1.0/24";
            Assert.True(vm.IsValid);
            Assert.Equal(new[] { "192.168.1.0/24" }, vm.OfficeLanCidrs.ToArray());
        }

        [Fact]
        public void Blank_lines_and_spaces_in_the_range_list_are_ignored()
        {
            var vm = new AdvancedViewModel(Env(), new string[0]);
            vm.OfficeLanCidrsText = "  192.168.1.0/24  \r\n\r\n 10.1.0.0/16\n";
            Assert.Equal(new[] { "192.168.1.0/24", "10.1.0.0/16" }, vm.OfficeLanCidrs.ToArray());
            Assert.True(vm.IsValid);
        }

        [Fact]
        public void Keeping_the_old_threshold_is_an_upgrade_only_choice()
        {
            var vm = new AdvancedViewModel(Env(), new string[0]);
            vm.KeepOldMinSupportedVersion = true;
            Assert.False(vm.KeepOldMinSupportedVersion);
            vm.IsUpgrade = true;
            Assert.True(vm.KeepOldMinSupportedVersion);
            vm.IsUpgrade = false;
            Assert.False(vm.KeepOldMinSupportedVersion);
        }

        [Fact]
        public void The_secret_token_never_shows_in_the_validation_error()
        {
            var vm = new AdvancedViewModel(Env(), new string[0]);
            vm.Settings.CloudflareTunnelToken = "bad token with spaces and \"quotes\" 0123456789";
            vm.Validate();
            Assert.False(vm.IsValid);
            Assert.DoesNotContain("0123456789", vm.Error, System.StringComparison.Ordinal);
        }
    }
}
