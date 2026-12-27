using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.Services
{
    public enum RestoreBlockReason
    {
        NotVerified,
        SchemaTooNew,
    }

    public enum RestoreStep
    {
        AcquireLock,
        VerifySha256OnNas,
        BackupBeforeRestoreWithServerStopped,
        ReplaceDatabase,
        RemoveWalAndShm,
        RevokeAllSessions,
        WriteDeploymentId,
        StartServer,
        VerifyHealth,
        ReleaseLock,
    }

    public sealed class RestoreBlock
    {
        public RestoreBlock(RestoreBlockReason reason, string detail)
        {
            Reason = reason;
            Detail = detail;
        }

        public RestoreBlockReason Reason { get; }

        public string Detail { get; }
    }

    public sealed class RestorePlan
    {
        public RestorePlan(BackupEntry entry, IReadOnlyList<RestoreBlock> blocks, IReadOnlyList<RestoreStep> steps, string? deploymentId, string nasName)
        {
            Entry = entry;
            Blocks = blocks;
            Steps = steps;
            DeploymentId = deploymentId;
            NasName = nasName;
        }

        public BackupEntry Entry { get; }

        public IReadOnlyList<RestoreBlock> Blocks { get; }

        public IReadOnlyList<RestoreStep> Steps { get; }

        /// <summary>DEPLOYMENT_ID taken from the backup descriptor; written back to .env.</summary>
        public string? DeploymentId { get; }

        public string NasName { get; }

        public bool IsBlocked => Blocks.Count > 0;

        public void EnsureAllowed()
        {
            if (IsBlocked)
            {
                throw new DeployerException(DeployerErrorCode.RestoreBlocked, "restore is blocked: " + string.Join(", ", Blocks.Select(b => b.Reason)));
            }
        }

        /// <summary>Same two layers as delete level 2: the dialog and the typed NAS name.</summary>
        public bool IsConfirmed(DeleteConfirmationInput input) =>
            !IsBlocked
            && input.DialogConfirmed
            && string.Equals(input.NasNameTyped?.Trim(), NasName, StringComparison.Ordinal);
    }

    public static class RestorePlanner
    {
        /// <summary>Actor written to admin_audit_log for the session revocation after a restore.</summary>
        public const string RestoreActor = "system:deployer-restore";

        public static RestorePlan Plan(BackupEntry entry, int maxSchemaVersion, string nasName)
        {
            if (string.IsNullOrWhiteSpace(nasName))
            {
                throw new ArgumentException("nasName is required", nameof(nasName));
            }

            var blocks = new List<RestoreBlock>();
            if (!entry.IsVerified || entry.Descriptor is null)
            {
                blocks.Add(new RestoreBlock(RestoreBlockReason.NotVerified, "only a backup with a valid descriptor can be restored"));
            }
            else if (entry.Descriptor.SchemaVersion > maxSchemaVersion)
            {
                blocks.Add(new RestoreBlock(RestoreBlockReason.SchemaTooNew, "backup schema is newer than the image can run"));
            }

            var steps = new[]
            {
                RestoreStep.AcquireLock,
                RestoreStep.VerifySha256OnNas,
                RestoreStep.BackupBeforeRestoreWithServerStopped,
                RestoreStep.ReplaceDatabase,
                RestoreStep.RemoveWalAndShm,
                RestoreStep.RevokeAllSessions,
                RestoreStep.WriteDeploymentId,
                RestoreStep.StartServer,
                RestoreStep.VerifyHealth,
                RestoreStep.ReleaseLock,
            };
            return new RestorePlan(entry, blocks, steps, entry.Descriptor?.DeploymentId, nasName);
        }

        /// <summary>First schema version that has the admin_audit_log table (server migration 0005).</summary>
        public const int AuditLogSchemaVersion = 5;

        /// <summary>First schema version that has sessions.ad_sids_json (server migration 0008).</summary>
        public const int AdSidsSchemaVersion = 8;

        /// <summary>
        /// SQL that revokes every live session (clearing ad_sids_json on schema &gt;= 8) and writes one audit row with the count
        /// (zero revoked writes no row). The audit row is only written when the restored schema has admin_audit_log. Run it with
        /// sqlite3 -bail so an error stops it; both statements sit in one transaction.
        /// </summary>
        public static string BuildRevokeAllSessionsSql(long nowMs, int restoredSchemaVersion)
        {
            string now = nowMs.ToString(CultureInfo.InvariantCulture);
            string clearSids = restoredSchemaVersion >= AdSidsSchemaVersion ? ", ad_sids_json = NULL" : string.Empty;
            string sql = "BEGIN IMMEDIATE;\n"
                + "UPDATE sessions SET revoked_at = " + now + ", revoked_by = '" + RestoreActor + "'" + clearSids + " WHERE revoked_at IS NULL;\n";
            if (restoredSchemaVersion >= AuditLogSchemaVersion)
            {
                sql += "INSERT INTO admin_audit_log (created_at, actor_username, action_type, target_type, target_id, network_zone, affected_count)\n"
                    + "SELECT " + now + ", '" + RestoreActor + "', 'revoke_session', 'session', 'all', 'office_lan', changes() WHERE changes() > 0;\n";
            }

            return sql + "COMMIT;\n";
        }
    }
}
