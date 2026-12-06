using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Core.ViewModels;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class DataAndDangerViewModelTests
    {
        private static readonly DateTime T1 = new DateTime(2026, 11, 1, 3, 0, 0, DateTimeKind.Utc);
        private static readonly string Hash = new string('a', 64);

        private static BackupEntry Entry(DateTime created, BackupReason reason, bool verified = true)
        {
            string name = BackupCatalog.BuildName("1.1.0", 5, created);
            var d = new BackupDescriptor("1.1.0", 5, "3f2b8c1e-5a4d-4e6f-9a1b-2c3d4e5f6a7b", created, "deployer", reason, Hash, 100, "ok", Hash);
            return new BackupEntry(name, 100, created, d, verified ? BackupStatus.Verified : BackupStatus.IntegrityFailed);
        }

        private static DataViewModel Vm(List<BackupEntry> store, Action? onBackup = null) => new DataViewModel(
            _ => Task.FromResult<IReadOnlyList<BackupEntry>>(store.ToArray()),
            _ =>
            {
                onBackup?.Invoke();
                store.Add(Entry(T1.AddDays(store.Count + 1), BackupReason.Manual));
                return Task.CompletedTask;
            },
            () => "DS923",
            10,
            T1);

        // ---- DataViewModel --------------------------------------------------------------------------------

        [Fact]
        public async Task Refresh_lists_backups_newest_first()
        {
            var store = new List<BackupEntry> { Entry(T1, BackupReason.Manual), Entry(T1.AddDays(2), BackupReason.PreUpgrade), Entry(T1.AddDays(1), BackupReason.Manual) };
            DataViewModel vm = Vm(store);
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(store.OrderByDescending(e => e.CreatedUtc).Select(e => e.Name).ToArray(), vm.Backups.Select(b => b.Name).ToArray());
            Assert.Equal("ok", vm.Status);
        }

        [Fact]
        public async Task Back_up_now_runs_the_backup_then_shows_the_new_list()
        {
            var store = new List<BackupEntry> { Entry(T1, BackupReason.Manual) };
            int ran = 0;
            DataViewModel vm = Vm(store, () => ran++);
            await vm.BackUpNowCommand.ExecuteAsync(null);
            Assert.Equal(1, ran);
            Assert.Equal(2, vm.Backups.Count);
        }

        [Fact]
        public async Task A_ticked_backup_that_disappeared_is_unticked_on_refresh()
        {
            BackupEntry a = Entry(T1, BackupReason.Manual);
            BackupEntry b = Entry(T1.AddDays(1), BackupReason.Manual);
            var store = new List<BackupEntry> { a, b };
            DataViewModel vm = Vm(store);
            await vm.RefreshCommand.ExecuteAsync(null);
            vm.SelectedNames.Add(a.Name);
            vm.SelectedNames.Add(b.Name);
            store.Remove(a);
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(new[] { b.Name }, vm.SelectedNames.ToArray());
        }

        [Fact]
        public async Task A_failing_list_shows_the_code_and_frees_the_buttons()
        {
            var vm = new DataViewModel(_ => throw new DeployerException(DeployerErrorCode.BackupInvalid, "x"), _ => Task.CompletedTask, () => "DS923", 10, T1);
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(nameof(DeployerErrorCode.BackupInvalid), vm.Status);
            Assert.False(vm.IsBusy);
            Assert.True(vm.RefreshCommand.CanExecute(null));
        }

        [Fact]
        public async Task Plans_refuse_to_run_on_an_unloaded_or_stale_list()
        {
            var store = new List<BackupEntry> { Entry(T1, BackupReason.Manual) };
            bool fail = false;
            var vm = new DataViewModel(
                _ => fail ? throw new DeployerException(DeployerErrorCode.BackupInvalid, "x") : Task.FromResult<IReadOnlyList<BackupEntry>>(store.ToArray()),
                _ => Task.CompletedTask,
                () => "DS923",
                10,
                T1);
            Assert.Equal(DeployerErrorCode.StepFailed, Assert.Throws<DeployerException>(() => vm.PlanUninstall()).Code);

            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.NotNull(vm.PlanUninstall());

            fail = true;
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.Empty(vm.Backups);
            Assert.Throws<DeployerException>(() => vm.PlanUninstall());
            Assert.Throws<DeployerException>(() => vm.PlanWipeDatabase());
            Assert.Throws<DeployerException>(() => vm.PlanDeleteSelected());
        }

        [Fact]
        public async Task A_second_refresh_while_one_runs_is_ignored()
        {
            int calls = 0;
            var release = new TaskCompletionSource<IReadOnlyList<BackupEntry>>();
            var vm = new DataViewModel(_ => { calls++; return release.Task; }, _ => Task.CompletedTask, () => "DS923", 10, T1);
            Task first = vm.RefreshCommand.ExecuteAsync(null);
            Task second = vm.RefreshCommand.ExecuteAsync(null);
            release.SetResult(new BackupEntry[0]);
            await Task.WhenAll(first, second);
            Assert.Equal(1, calls);
        }

        [Fact]
        public void UpdateMaxSchemaVersion_UnlocksValidBackupRestore()
        {
            var vm = new DataViewModel(_ => Task.FromResult<IReadOnlyList<BackupEntry>>(Array.Empty<BackupEntry>()), _ => Task.CompletedTask, () => "DS923", 0, T1);
            BackupEntry backup = Entry(T1, BackupReason.PreUpgrade);
            RestorePlan blocked = vm.PlanRestore(backup);
            Assert.True(blocked.IsBlocked);
            Assert.Equal(RestoreBlockReason.SchemaTooNew, blocked.Blocks[0].Reason);

            vm.UpdateMaxSchemaVersion(7);
            RestorePlan allowed = vm.PlanRestore(backup);
            Assert.False(allowed.IsBlocked);
        }

        [Fact]
        public async Task Plans_use_the_listed_backups_and_the_nas_name()
        {
            BackupEntry only = Entry(T1, BackupReason.Manual);
            DataViewModel vm = Vm(new List<BackupEntry> { only });
            await vm.RefreshCommand.ExecuteAsync(null);

            vm.SelectedNames.Add(only.Name);
            DeletePlan lastOne = vm.PlanDeleteSelected();
            Assert.Contains(lastOne.Blocks, b => b.Reason == DeleteBlockReason.LastVerifiedBackup);

            DeletePlan uninstall = vm.PlanUninstall();
            Assert.Equal("DS923", uninstall.NasName);

            RestorePlan restore = vm.PlanRestore(only);
            Assert.False(restore.IsBlocked);
            Assert.Equal("DS923", restore.NasName);

            BackupEntry bad = Entry(T1.AddDays(1), BackupReason.Manual, verified: false);
            Assert.True(vm.PlanRestore(bad).IsBlocked);
        }

        // ---- DangerConfirmViewModel -----------------------------------------------------------------------

        private static DeletePlan Uninstall() =>
            DeletePlanner.PlanUninstall(
                new[] { Entry(T1, BackupReason.Manual), Entry(T1.AddDays(1), BackupReason.PreDelete) },
                "DS923");

        [Fact]
        public void Confirm_needs_every_layer_the_plan_asks_for()
        {
            DangerConfirmViewModel vm = DangerConfirmViewModel.ForDelete(Uninstall());
            Assert.True(vm.ShowNasNameBox);
            Assert.False(vm.ShowPhraseBox);
            Assert.False(vm.CanConfirm);
            vm.DialogConfirmed = true;
            Assert.False(vm.CanConfirm);
            vm.NasNameTyped = "ds923";
            Assert.False(vm.CanConfirm);
            vm.NasNameTyped = "DS923";
            Assert.True(vm.CanConfirm);
            vm.ConfirmCommand.Execute(null);
            Assert.True(vm.Confirmed);
        }

        [Fact]
        public void Editing_after_confirming_withdraws_the_confirmation()
        {
            DangerConfirmViewModel vm = DangerConfirmViewModel.ForDelete(Uninstall());
            vm.DialogConfirmed = true;
            vm.NasNameTyped = "DS923";
            vm.ConfirmCommand.Execute(null);
            Assert.True(vm.Confirmed);
            vm.NasNameTyped = "DS92";
            Assert.False(vm.Confirmed);
            Assert.False(vm.CanConfirm);
            Assert.False(vm.ConfirmCommand.CanExecute(null));
        }

        [Fact]
        public void A_blocked_plan_can_never_be_confirmed()
        {
            // No pre-delete backup: uninstall is blocked however much is typed.
            DeletePlan blocked = DeletePlanner.PlanUninstall(new[] { Entry(T1, BackupReason.Manual) }, "DS923");
            Assert.True(blocked.IsBlocked);
            DangerConfirmViewModel vm = DangerConfirmViewModel.ForDelete(blocked);
            vm.DialogConfirmed = true;
            vm.NasNameTyped = "DS923";
            Assert.True(vm.IsBlocked);
            Assert.False(vm.CanConfirm);
            vm.ConfirmCommand.Execute(null);
            Assert.False(vm.Confirmed);
        }

        [Fact]
        public void The_wipe_dialog_asks_for_the_phrase_and_the_same_nas_acknowledgement()
        {
            var entries = new[] { Entry(T1.AddHours(1), BackupReason.PreDelete), Entry(T1, BackupReason.Manual) };
            DeletePlan wipe = DeletePlanner.PlanWipeDatabase(entries, T1, "DS923");
            DangerConfirmViewModel vm = DangerConfirmViewModel.ForDelete(wipe);
            Assert.True(vm.ShowPhraseBox);
            Assert.Equal(DeletePlanner.WipePhrase, vm.RequiredPhrase);
            Assert.Equal(wipe.Required, vm.Required);
            vm.DialogConfirmed = true;
            vm.NasNameTyped = "DS923";
            vm.PhraseTyped = "DELETE DATABASE";
            vm.AcknowledgedSameNas = true;
            Assert.False(wipe.IsBlocked);
            Assert.True(vm.CanConfirm);

            // Every layer matters: dropping any one of them turns the confirm off.
            vm.AcknowledgedSameNas = false;
            Assert.False(vm.CanConfirm);
            vm.AcknowledgedSameNas = true;
            vm.PhraseTyped = "delete database";
            Assert.False(vm.CanConfirm);
            vm.PhraseTyped = "DELETE DATABASE";
            vm.NasNameTyped = "other";
            Assert.False(vm.CanConfirm);
            vm.NasNameTyped = "DS923";
            vm.DialogConfirmed = false;
            Assert.False(vm.CanConfirm);
        }

        [Fact]
        public void Restore_asks_for_the_dialog_and_the_typed_nas_name()
        {
            RestorePlan plan = RestorePlanner.Plan(Entry(T1, BackupReason.Manual), 10, "DS923");
            DangerConfirmViewModel vm = DangerConfirmViewModel.ForRestore(plan);
            Assert.True(vm.ShowNasNameBox);
            Assert.False(vm.ShowPhraseBox);
            vm.DialogConfirmed = true;
            Assert.False(vm.CanConfirm);
            vm.NasNameTyped = "DS923";
            Assert.True(vm.CanConfirm);
        }

        // ---- HostKeyViewModel -----------------------------------------------------------------------------

        [Fact]
        public void A_new_host_can_be_trusted_once()
        {
            var vm = new HostKeyViewModel("192.168.1.5", "SHA256:abc", null);
            Assert.False(vm.IsChanged);
            Assert.True(vm.TrustCommand.CanExecute(null));
            vm.TrustCommand.Execute(null);
            Assert.Equal(HostKeyDecision.Trusted, vm.Decision);
            Assert.False(vm.TrustCommand.CanExecute(null));
            Assert.False(vm.RejectCommand.CanExecute(null));
        }

        [Fact]
        public void A_changed_key_can_only_be_rejected()
        {
            var vm = new HostKeyViewModel("192.168.1.5", "SHA256:new", "SHA256:old");
            Assert.True(vm.IsChanged);
            Assert.False(vm.CanTrust);
            Assert.False(vm.TrustCommand.CanExecute(null));
            vm.TrustCommand.Execute(null);
            Assert.Equal(HostKeyDecision.Pending, vm.Decision);
            vm.RejectCommand.Execute(null);
            Assert.Equal(HostKeyDecision.Rejected, vm.Decision);
        }

        [Fact]
        public void A_rejected_key_cannot_be_trusted_afterwards_and_an_empty_fingerprint_is_refused()
        {
            var vm = new HostKeyViewModel("h", "SHA256:a", null);
            vm.RejectCommand.Execute(null);
            vm.TrustCommand.Execute(null);
            Assert.Equal(HostKeyDecision.Rejected, vm.Decision);
            Assert.Throws<ArgumentException>(() => new HostKeyViewModel("h", " ", null));
            Assert.Throws<ArgumentException>(() => new HostKeyViewModel("", "SHA256:a", null));
        }

        [Fact]
        public void The_same_recorded_key_is_not_a_change()
        {
            var vm = new HostKeyViewModel("h", "SHA256:same", "SHA256:same");
            Assert.False(vm.IsChanged);
            Assert.True(vm.CanTrust);
        }
    }
}
