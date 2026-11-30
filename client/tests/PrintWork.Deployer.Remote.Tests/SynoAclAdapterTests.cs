using System;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Nas;
using Xunit;

namespace PrintWork.Deployer.Remote.Tests
{
    public sealed class SynoAclAdapterTests
    {
        private const string Baseline = "ACL version: 1\nArchive: has_ACL,is_support_ACL\nOwner: [root(user)]\n" +
            "         [0] group:DOMAIN\\Design:allow:rwxpdDaARWc--:fd-- (level:0)\n" +
            "         [1] user:server:allow:rwxpdDaARWc--:fd-- (level:0)\n";
        private static readonly NasLayout Layout = new NasLayout("/volume1/Setup/PrintWork", "/volume1");

        [Fact]
        public void Replaces_only_a_verified_direct_entry_and_never_grants_read_for_no_write()
        {
            var plan = SynoAclPlan.Build(Baseline, new[]
            {
                new SynoAclTarget("group", "DOMAIN\\Design", PermissionRights.None, removeWriteOnly: true),
                new SynoAclTarget("group", "DOMAIN\\Office", PermissionRights.Read),
                new SynoAclTarget("group", "DOMAIN\\OtherDesign", PermissionRights.None, removeWriteOnly: true),
            });

            Assert.Equal(2, plan.Changes.Count);
            Assert.Equal(0, plan.Changes[0].Index);
            Assert.Equal("group:DOMAIN\\Design:allow:r-x---a-R-c--:fd--", plan.Changes[0].Entry);
            Assert.Null(plan.Changes[1].Index);
            Assert.Equal("group:DOMAIN\\Office:allow:r-x---a-R-c--:fd--", plan.Changes[1].Entry);
            Assert.Contains("user:server:allow:rwxpdDaARWc--:fd-- (level:0)", plan.ExpectedEntries);
        }

        [Fact]
        public void Refuses_ambiguous_entries_and_inherited_write()
        {
            var targets = new[] { new SynoAclTarget("group", "DOMAIN\\Design", PermissionRights.Read) };
            Assert.Throws<DeployerException>(() => SynoAclPlan.Build(Baseline + Baseline, targets));
            Assert.Throws<DeployerException>(() => SynoAclPlan.Build(Baseline.Replace("(level:0)", "(level:1)"), targets));
        }

        [Theory]
        [InlineData("/volume1/Setup/PrintWork/data")]
        [InlineData("/volume1/SanXuat/a")]
        public async Task Refuses_any_target_except_a_share_root(string folder)
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Ok());
            var adapter = new SynoAclAdapter(ssh, new RemoteCapabilities(), Layout);
            var plan = SynoAclPlan.Build(Baseline, new[] { new SynoAclTarget("group", "DOMAIN\\Office", PermissionRights.Read) });
            await Assert.ThrowsAsync<DeployerException>(() => adapter.ApplyAsync(folder, "share metadata", plan,
                Guid.Empty, CancellationToken.None));
            Assert.Empty(ssh.Commands);
        }

        [Fact]
        public async Task Change_or_failed_verification_is_not_a_successful_undo()
        {
            var ssh = new FakeSshSession(_ => FakeSshSession.Exit(31));
            var adapter = new SynoAclAdapter(ssh, new RemoteCapabilities(), Layout);
            await Assert.ThrowsAsync<DeployerException>(() => adapter.UndoAsync("/volume1/SanXuat", Guid.Empty, CancellationToken.None));
            Assert.True(Assert.Single(ssh.Commands).Elevate);
        }
    }
}
