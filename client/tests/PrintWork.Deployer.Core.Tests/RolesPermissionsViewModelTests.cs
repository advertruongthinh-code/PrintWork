using System;
using System.Collections.Generic;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Core.ViewModels;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class RolesPermissionsViewModelTests
    {
        private const string ManagerGroup = "S-1-5-21-1111111111-2222222222-3333333333-1105";

        private static RolesPermissionsViewModel Vm(bool highRisk = true)
        {
            var vm = new RolesPermissionsViewModel(highRisk);
            vm.Entries.Add(new RoleMappingEntry(ManagerGroup, MappingEntryKind.Group, PrintWorkRole.Manager, "Managers"));
            return vm;
        }

        private static DirectoryUser[] Users() => new[] { new DirectoryUser("alice", new[] { ManagerGroup }) };

        private static PermissionReport Clean() => new PermissionReport(new PermissionFinding[0], new PermissionSubject[0], new PermissionFolder[0]);

        private static PermissionReport WithError() => new PermissionReport(
            new[] { new PermissionFinding(PermissionStandard.Default.Cell(PermissionSubject.ServerAccount, PermissionFolder.SanXuat), PermissionRights.Read, FindingKind.MissingRights, FindingSeverity.Error) },
            new PermissionSubject[0],
            new PermissionFolder[0]);

        [Fact]
        public void The_step_is_complete_only_with_a_clean_mapping_a_canary_and_a_clean_probe()
        {
            RolesPermissionsViewModel vm = Vm();
            Assert.False(vm.IsComplete);
            vm.AnalyzeRoles(Users(), null);
            Assert.False(vm.RoleReport!.HasErrors);
            Assert.False(vm.IsComplete);
            vm.CanaryUsername = "alice";
            vm.CanaryPassword = "pw";
            Assert.False(vm.IsComplete);
            vm.SetPermissionReport(Clean());
            Assert.True(vm.IsComplete);
        }

        [Fact]
        public void A_failed_server_probe_keeps_the_step_open_but_warnings_do_not()
        {
            RolesPermissionsViewModel vm = Vm();
            vm.AnalyzeRoles(Users(), null);
            vm.CanaryUsername = "alice";
            vm.CanaryPassword = "pw";
            vm.SetPermissionReport(WithError());
            Assert.False(vm.IsComplete);
            vm.SetPermissionReport(new PermissionReport(
                new[] { new PermissionFinding(PermissionStandard.Default.Cell(PermissionSubject.OfficeStaff, PermissionFolder.XuatFile), PermissionRights.None, FindingKind.MissingRights, FindingSeverity.Warning) },
                new PermissionSubject[0],
                new PermissionFolder[0]));
            Assert.True(vm.IsComplete);
        }

        [Fact]
        public void Editing_the_mapping_withdraws_the_earlier_check()
        {
            RolesPermissionsViewModel vm = Vm();
            vm.AnalyzeRoles(Users(), null);
            vm.CanaryUsername = "alice";
            vm.CanaryPassword = "pw";
            vm.SetPermissionReport(Clean());
            Assert.True(vm.IsComplete);
            vm.Entries.Add(new RoleMappingEntry("S-1-5-21-1111111111-2222222222-3333333333-1106", MappingEntryKind.Group, PrintWorkRole.Operator, null));
            Assert.Null(vm.RoleReport);
            Assert.False(vm.IsComplete);
        }

        [Fact]
        public void A_probe_that_could_not_run_keeps_the_step_open()
        {
            RolesPermissionsViewModel vm = Vm();
            vm.AnalyzeRoles(Users(), null);
            vm.CanaryUsername = "alice";
            vm.CanaryPassword = "pw";
            vm.SetPermissionReport(new PermissionReport(new PermissionFinding[0], new PermissionSubject[0], new[] { PermissionFolder.SanXuat }));
            Assert.False(vm.IsComplete);
        }

        [Fact]
        public void A_failing_analysis_leaves_no_old_report_and_reset_withdraws_everything()
        {
            RolesPermissionsViewModel vm = Vm();
            vm.AnalyzeRoles(Users(), null);
            Assert.NotNull(vm.RoleReport);
            vm.Entries.Clear();
            Assert.Throws<DeployerException>(() => vm.AnalyzeRoles(Users(), null));
            Assert.Null(vm.RoleReport);

            vm.Entries.Add(new RoleMappingEntry(ManagerGroup, MappingEntryKind.Group, PrintWorkRole.Manager, null));
            vm.AnalyzeRoles(Users(), null);
            vm.SetPermissionReport(Clean());
            vm.SetMatrixConfirmed(true);
            vm.Reset();
            Assert.Null(vm.RoleReport);
            Assert.Null(vm.PermissionReport);
            Assert.False(vm.IsMatrixConfirmed);
        }

        [Fact]
        public void A_mapping_nobody_resolves_to_a_manager_for_is_an_error()
        {
            RolesPermissionsViewModel vm = Vm();
            // The directory knows other groups but not the mapped manager group.
            vm.AnalyzeRoles(new[] { new DirectoryUser("bob", new[] { "S-1-5-21-9-9-9-500" }) }, new Dictionary<string, string> { ["S-1-5-21-9-9-9-500"] = "Other" });
            Assert.True(vm.RoleReport!.HasErrors);
            Assert.Contains(vm.RoleReport.Issues, i => i.Code == RoleMappingIssueCode.NoResolvableManager);
        }

        [Fact]
        public void The_canary_account_exists_only_when_both_fields_are_filled_and_never_prints_the_password()
        {
            RolesPermissionsViewModel vm = Vm();
            Assert.Null(vm.Canary);
            vm.CanaryUsername = "alice";
            Assert.Null(vm.Canary);
            vm.CanaryPassword = "pw-secret";
            Assert.Equal("alice", vm.Canary!.Username);
            Assert.DoesNotContain("pw-secret", vm.Canary.ToString(), StringComparison.Ordinal);
        }

        [Theory]
        [InlineData(true, true, true)]
        [InlineData(true, false, false)]
        [InlineData(false, true, false)]
        [InlineData(false, false, false)]
        public void Applying_the_standard_needs_the_confirmed_matrix_and_the_high_risk_flag(bool highRisk, bool confirmed, bool expected)
        {
            RolesPermissionsViewModel vm = Vm(highRisk);
            vm.SetMatrixConfirmed(confirmed);
            Assert.Equal(expected, vm.CanApplyStandardPermissions);
        }
    }
}
