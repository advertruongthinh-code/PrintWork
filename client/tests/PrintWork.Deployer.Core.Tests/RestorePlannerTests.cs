using System;
using System.IO;
using System.Linq;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using Xunit;

namespace PrintWork.Deployer.Core.Tests
{
    public sealed class RestorePlannerTests
    {
        [Fact]
        public void A_verified_backup_is_restorable_and_carries_its_deployment_id()
        {
            var e = BackupFactory.Entries((1, BackupReason.Manual));
            RestorePlan plan = RestorePlanner.Plan(e[0], maxSchemaVersion: 6, nasName: "NAS-1");
            Assert.False(plan.IsBlocked);
            Assert.Equal(BackupFactory.DeploymentId, plan.DeploymentId);
        }

        [Fact]
        public void An_unverified_backup_is_blocked()
        {
            var e = BackupFactory.Entries((1, BackupReason.Manual, "bad", 6));
            RestorePlan plan = RestorePlanner.Plan(e[0], 6, "NAS-1");
            Assert.Equal(RestoreBlockReason.NotVerified, plan.Blocks[0].Reason);
            Assert.Equal(DeployerErrorCode.RestoreBlocked, Assert.Throws<DeployerException>(() => plan.EnsureAllowed()).Code);
        }

        [Fact]
        public void A_backup_with_a_newer_schema_than_the_image_is_blocked_but_equal_is_allowed()
        {
            var e = BackupFactory.Entries((1, BackupReason.Manual, "ok", 7));
            Assert.Equal(RestoreBlockReason.SchemaTooNew, RestorePlanner.Plan(e[0], 6, "NAS-1").Blocks[0].Reason);
            Assert.False(RestorePlanner.Plan(e[0], 7, "NAS-1").IsBlocked);

            var v8 = BackupFactory.Entries((1, BackupReason.Manual, "ok", 8));
            Assert.Equal(RestoreBlockReason.SchemaTooNew, RestorePlanner.Plan(v8[0], 7, "NAS-1").Blocks[0].Reason);
            Assert.False(RestorePlanner.Plan(v8[0], 8, "NAS-1").IsBlocked);
            Assert.False(RestorePlanner.Plan(v8[0], 9, "NAS-1").IsBlocked);

            var v9 = BackupFactory.Entries((1, BackupReason.Manual, "ok", 9));
            Assert.Equal(RestoreBlockReason.SchemaTooNew, RestorePlanner.Plan(v9[0], 8, "NAS-1").Blocks[0].Reason);
            Assert.False(RestorePlanner.Plan(v9[0], 9, "NAS-1").IsBlocked);
        }

        [Fact]
        public void Schema_v8_revoke_sql_clears_ad_sids_json_in_the_same_transaction()
        {
            string sql = RestorePlanner.BuildRevokeAllSessionsSql(1764000000000, 8);
            Assert.Contains("SET revoked_at = 1764000000000, revoked_by = 'system:deployer-restore', ad_sids_json = NULL WHERE revoked_at IS NULL;", sql, StringComparison.Ordinal);

            string v7Sql = RestorePlanner.BuildRevokeAllSessionsSql(1764000000000, 7);
            Assert.DoesNotContain("ad_sids_json", v7Sql, StringComparison.Ordinal);
        }

        [Fact]
        public void Steps_follow_the_design_order_with_the_session_revocation_after_the_file_swap()
        {
            var e = BackupFactory.Entries((1, BackupReason.Manual));
            RestoreStep[] steps = RestorePlanner.Plan(e[0], 6, "NAS-1").Steps.ToArray();
            Assert.Equal(RestoreStep.AcquireLock, steps.First());
            Assert.Equal(RestoreStep.ReleaseLock, steps.Last());
            Assert.True(Array.IndexOf(steps, RestoreStep.VerifySha256OnNas) < Array.IndexOf(steps, RestoreStep.BackupBeforeRestoreWithServerStopped));
            Assert.True(Array.IndexOf(steps, RestoreStep.BackupBeforeRestoreWithServerStopped) < Array.IndexOf(steps, RestoreStep.ReplaceDatabase));
            Assert.True(Array.IndexOf(steps, RestoreStep.ReplaceDatabase) < Array.IndexOf(steps, RestoreStep.RemoveWalAndShm));
            Assert.True(Array.IndexOf(steps, RestoreStep.RemoveWalAndShm) < Array.IndexOf(steps, RestoreStep.RevokeAllSessions));
            Assert.True(Array.IndexOf(steps, RestoreStep.RevokeAllSessions) < Array.IndexOf(steps, RestoreStep.StartServer));
        }

        [Fact]
        public void Confirmation_needs_the_dialog_and_the_typed_nas_name()
        {
            var e = BackupFactory.Entries((1, BackupReason.Manual));
            RestorePlan plan = RestorePlanner.Plan(e[0], 6, "NAS-1");
            Assert.False(plan.IsConfirmed(new DeleteConfirmationInput(true, "wrong", null, false)));
            Assert.False(plan.IsConfirmed(new DeleteConfirmationInput(false, "NAS-1", null, false)));
            Assert.True(plan.IsConfirmed(new DeleteConfirmationInput(true, "NAS-1", null, false)));
        }

        [Fact]
        public void Revoke_sql_writes_one_summary_audit_row_and_only_when_something_was_revoked()
        {
            string sql = RestorePlanner.BuildRevokeAllSessionsSql(1764000000000, 6);
            Assert.StartsWith("BEGIN IMMEDIATE;", sql, StringComparison.Ordinal);
            Assert.EndsWith("COMMIT;\n", sql, StringComparison.Ordinal);
            Assert.Contains("UPDATE sessions SET revoked_at = 1764000000000, revoked_by = 'system:deployer-restore' WHERE revoked_at IS NULL;", sql, StringComparison.Ordinal);
            Assert.Contains("changes() WHERE changes() > 0;", sql, StringComparison.Ordinal);
            Assert.Equal(1, sql.Split(new[] { "INSERT INTO admin_audit_log" }, StringSplitOptions.None).Length - 1);
        }

        [Fact]
        public void Old_schemas_without_the_audit_table_only_revoke_sessions()
        {
            string sql = RestorePlanner.BuildRevokeAllSessionsSql(1, 4);
            Assert.DoesNotContain("admin_audit_log", sql, StringComparison.Ordinal);
            Assert.Contains("UPDATE sessions", sql, StringComparison.Ordinal);
            Assert.Contains("admin_audit_log", RestorePlanner.BuildRevokeAllSessionsSql(1, RestorePlanner.AuditLogSchemaVersion), StringComparison.Ordinal);
        }

        private static string TableBlock(string migration, string table)
        {
            int start = migration.IndexOf("CREATE TABLE IF NOT EXISTS " + table + " (", StringComparison.Ordinal);
            Assert.True(start >= 0, table + " table not found in the migration");
            int end = migration.IndexOf(");", start, StringComparison.Ordinal);
            return migration.Substring(start, end - start);
        }

        [Fact]
        public void Revoke_sql_columns_exist_in_the_tables_of_the_server_migrations()
        {
            string dir = Path.Combine(AppContext.BaseDirectory, "Fixtures");
            string audit = TableBlock(File.ReadAllText(Path.Combine(dir, "0005_network_zone.sql")), "admin_audit_log");
            string sessions = TableBlock(File.ReadAllText(Path.Combine(dir, "0001_initial_schema.sql")), "sessions");
            string sql = RestorePlanner.BuildRevokeAllSessionsSql(1, 6);

            foreach (string column in new[] { "created_at", "actor_username", "action_type", "target_type", "target_id", "network_zone", "affected_count" })
            {
                Assert.Contains(column + " ", audit, StringComparison.Ordinal);
                Assert.Contains(column, sql, StringComparison.Ordinal);
            }

            foreach (string column in new[] { "revoked_at", "revoked_by" })
            {
                Assert.Contains(column + " ", sessions, StringComparison.Ordinal);
                Assert.Contains(column, sql, StringComparison.Ordinal);
            }

            Assert.Contains("'office_lan'", sql, StringComparison.Ordinal);
            Assert.Contains("'office_lan'", audit, StringComparison.Ordinal);
        }
    }
}
