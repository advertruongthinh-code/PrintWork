using System.Net;
using PrintWork.Deployer.Core.Services;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class LanGuardTests
    {
        [Theory]
        [InlineData("192.168.1.0/24", "192.168.1.77", true)]
        [InlineData("192.168.1.0/24", "192.168.2.77", false)]
        [InlineData("192.168.1.10/32", "192.168.1.10", true)]
        [InlineData("192.168.1.10/32", "192.168.1.11", false)]
        [InlineData("10.0.0.0/8", "10.255.255.255", true)]
        [InlineData("192.168.1.130/25", "192.168.1.200", true)]
        [InlineData("192.168.1.130/25", "192.168.1.5", false)]
        [InlineData("::1/64", "192.168.1.5", false)]
        public void A_range_contains_only_its_own_addresses(string cidr, string address, bool expected)
        {
            Assert.Equal(expected, LanGuard.Contains(cidr, IPAddress.Parse(address)));
        }

        [Theory]
        [InlineData("192.168.010.0/24")]
        [InlineData("0xC0.168.1.0/24")]
        [InlineData("192.168.1.256/24")]
        [InlineData("10.0.0.0/7")]
        [InlineData("0.0.0.0/0")]
        [InlineData("10.0.0/24")]
        [InlineData("10.0.0.0/33")]
        [InlineData("10.0.0.0/-1")]
        [InlineData("10.0.0.0/24/1")]
        [InlineData("::1/64")]
        [InlineData("a/b")]
        [InlineData("")]
        [InlineData(null)]
        public void A_bad_range_is_not_accepted(string? cidr)
        {
            Assert.False(LanGuard.TryParseCidr(cidr, out _, out _));
        }

        [Fact]
        public void An_ipv6_address_is_never_inside_an_ipv4_range()
        {
            Assert.False(LanGuard.Contains("192.168.1.0/24", IPAddress.IPv6Loopback));
        }

        [Fact]
        public void Status_is_unconfigured_without_ranges_and_otherwise_inside_or_outside()
        {
            var here = new[] { IPAddress.Parse("192.168.1.20"), IPAddress.Parse("100.64.0.9") };
            Assert.Equal(LanGuardStatus.NotConfigured, LanGuard.Evaluate(here, new string[0]));
            Assert.Equal(LanGuardStatus.InOfficeLan, LanGuard.Evaluate(here, new[] { "10.0.0.0/8", "192.168.1.0/24" }));
            Assert.Equal(LanGuardStatus.OutsideOfficeLan, LanGuard.Evaluate(here, new[] { "10.0.0.0/8" }));
        }
    }
}
