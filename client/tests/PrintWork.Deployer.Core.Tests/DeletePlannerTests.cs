using System;
using System.Linq;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class DeletePlannerTests
    {
        private static readonly DateTime Session = BackupFactory.Base.AddDays(10);

        [Fact]
        public void Level1_deletes_both_files_of_a_selected_backup()
        {
            var e = BackupFactory.Entries((1, BackupReason.Manual), (2, BackupReason.Manual));
            DeletePlan plan = DeletePlanner.PlanBackupDeletion(e, new[] { e[1].Name });
            Assert.False(plan.IsBlocked);
            Assert.Equal(new[] { e[1].Name, e[1].DescriptorName }, plan.BackupFilesToDelete.ToArray());
            Assert.Equal(DeleteConfirmation.Dialog, plan.Required);
        }

        [Fact]
        public void Level1_blocks_an_empty_or_unknown_selection()
        {
            var e = BackupFactory.Entries((1, BackupReason.Manual), (2, BackupReason.Manual));
            Assert.Equal(DeleteBlockReason.NothingSelected, DeletePlanner.PlanBackupDeletion(e, new string[0]).Blocks[0].Reason);
            Assert.Contains(DeletePlanner.PlanBackupDeletion(e, new[] { "printwork-db-9.9.9-s1-20250101T000000Z.sqlite" }).Blocks, b => b.Reason == DeleteBlockReason.UnknownBackup);
        }

        [Fact]
        public void Level1_blocks_deleting_the_last_verified_backup()
        {
            var e = BackupFactory.Entries((1, BackupReason.Manual, "ok", 6), (2, BackupReason.Manual, "bad", 6));
            DeletePlan plan = DeletePlanner.PlanBackupDeletion(e, new[] { e.First(x => x.IsVerified).Name });
            Assert.Contains(plan.Blocks, b => b.Reason == DeleteBlockReason.LastVerifiedBackup);
            Assert.Throws<DeployerException>(() => plan.EnsureAllowed());
        }

        [Fact]
        public void Level1_allows_deleting_a_broken_backup_even_when_it_is_the_only_one()
        {
            var e = BackupFactory.Entries((1, BackupReason.Manual, "bad", 6));
            Assert.False(DeletePlanner.PlanBackupDeletion(e, new[] { e[0].Name }).IsBlocked);
        }

        [Fact]
        public void Level1_blocks_the_newest_pre_upgrade_backup()
        {
            var e = BackupFactory.Entries((1, BackupReason.PreUpgrade), (2, BackupReason.Manual), (3, BackupReason.Manual));
            DeletePlan plan = DeletePlanner.PlanBackupDeletion(e, new[] { e.First(x => x.Descriptor!.Reason == BackupReason.PreUpgrade).Name });
            Assert.Contains(plan.Blocks, b => b.Reason == DeleteBlockReason.PreUpgradeBackup);
        }

        [Fact]
        public void Level2_needs_any_verified_pre_delete_backup_and_level3_one_from_this_session()
        {
            var none = BackupFactory.Entries((1, BackupReason.Manual));
            var oldOne = BackupFactory.Entries((1, BackupReason.PreDelete));
            var bad = BackupFactory.Entries((11, BackupReason.PreDelete, "bad", 6));
            var good = BackupFactory.Entries((11, BackupReason.PreDelete));

            foreach (var blocked in new[] { none, bad })
            {
                Assert.Contains(DeletePlanner.PlanUninstall(blocked, "nas").Blocks, b => b.Reason == DeleteBlockReason.MissingPreDelete);
            }

            foreach (var blocked in new[] { none, oldOne, bad })
            {
                Assert.Contains(DeletePlanner.PlanWipeDatabase(blocked, Session, "nas").Blocks, b => b.Reason == DeleteBlockReason.MissingPreDelete);
            }

            Assert.False(DeletePlanner.PlanUninstall(oldOne, "nas").IsBlocked);
            Assert.False(DeletePlanner.PlanUninstall(good, "nas").IsBlocked);
            Assert.False(DeletePlanner.PlanWipeDatabase(good, Session, "nas").IsBlocked);
        }

        [Fact]
        public void A_blank_nas_name_is_rejected()
        {
            var good = BackupFactory.Entries((11, BackupReason.PreDelete));
            Assert.Throws<ArgumentException>(() => DeletePlanner.PlanUninstall(good, " "));
            Assert.Throws<ArgumentException>(() => DeletePlanner.PlanWipeDatabase(good, Session, string.Empty));
            Assert.Throws<ArgumentException>(() => RestorePlanner.Plan(BackupFactory.Entries((1, BackupReason.Manual))[0], 6, " "));
        }

        [Fact]
        public void Level2_removes_the_app_and_keeps_data_backups_state_and_secrets()
        {
            DeletePlan plan = DeletePlanner.PlanUninstall(BackupFactory.Entries((11, BackupReason.PreDelete)), "nas");
            Assert.Equal(
                new[] { DeleteTarget.Container, DeleteTarget.Image, DeleteTarget.EnvFile, DeleteTarget.ComposeFile, DeleteTarget.ThumbsCache },
                plan.Removes.ToArray());
            Assert.Equal(
                new[] { KeepTarget.DataFolder, KeepTarget.RoleMappingFile, KeepTarget.BackupFolder, KeepTarget.DeployState, KeepTarget.Secrets, KeepTarget.Krb5Conf, KeepTarget.UpdatesFolder },
                plan.Keeps.ToArray());
            Assert.DoesNotContain(DeleteTarget.DatabaseFiles, plan.Removes);
            Assert.Equal(DeleteConfirmation.Dialog | DeleteConfirmation.TypeNasName, plan.Required);
        }

        [Fact]
        public void Level3_also_removes_the_database_and_deployment_id_but_keeps_everything_else_level2_keeps()
        {
            DeletePlan l2 = DeletePlanner.PlanUninstall(BackupFactory.Entries((11, BackupReason.PreDelete)), "nas");
            DeletePlan l3 = DeletePlanner.PlanWipeDatabase(BackupFactory.Entries((11, BackupReason.PreDelete)), Session, "nas");
            Assert.Contains(DeleteTarget.DatabaseFiles, l3.Removes);
            Assert.Contains(DeleteTarget.DeploymentId, l3.Removes);
            Assert.Equal(l2.Keeps.ToArray(), l3.Keeps.ToArray());
            Assert.Equal(
                DeleteConfirmation.Dialog | DeleteConfirmation.TypeNasName | DeleteConfirmation.TypePhrase | DeleteConfirmation.AcknowledgeSameNas,
                l3.Required);
        }

        [Fact]
        public void Confirmation_requires_every_layer_for_the_level()
        {
            var e = BackupFactory.Entries((11, BackupReason.PreDelete));
            DeletePlan l2 = DeletePlanner.PlanUninstall(e, "NAS-1");
            Assert.False(l2.IsConfirmed(new DeleteConfirmationInput(false, "NAS-1", null, false)));
            Assert.False(l2.IsConfirmed(new DeleteConfirmationInput(true, "nas-1", null, false)));
            Assert.False(l2.IsConfirmed(new DeleteConfirmationInput(true, null, null, false)));
            Assert.True(l2.IsConfirmed(new DeleteConfirmationInput(true, " NAS-1 ", null, false)));

            DeletePlan l3 = DeletePlanner.PlanWipeDatabase(e, Session, "NAS-1");
            Assert.False(l3.IsConfirmed(new DeleteConfirmationInput(true, "NAS-1", null, true)));
            Assert.False(l3.IsConfirmed(new DeleteConfirmationInput(true, "NAS-1", DeletePlanner.WipePhrase, false)));
            Assert.False(l3.IsConfirmed(new DeleteConfirmationInput(true, "NAS-1", "delete database", true)));
            Assert.True(l3.IsConfirmed(new DeleteConfirmationInput(true, "NAS-1", DeletePlanner.WipePhrase, true)));
        }

        [Fact]
        public void A_blocked_plan_is_never_confirmed()
        {
            DeletePlan blocked = DeletePlanner.PlanWipeDatabase(BackupFactory.Entries((1, BackupReason.Manual)), Session, "NAS-1");
            Assert.False(blocked.IsConfirmed(new DeleteConfirmationInput(true, "NAS-1", DeletePlanner.WipePhrase, true)));
            Assert.Equal(DeployerErrorCode.DeleteBlocked, Assert.Throws<DeployerException>(() => blocked.EnsureAllowed()).Code);
        }
    }
}
