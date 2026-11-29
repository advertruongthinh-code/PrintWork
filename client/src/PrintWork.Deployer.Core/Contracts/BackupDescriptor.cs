using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PrintWork.Deployer.Core.Contracts
{
    public enum BackupReason
    {
        Manual,
        PreUpgrade,
        PreDelete,
        PreRestore,
    }

    /// <summary>Descriptor file written last next to every database backup (design section 5b).</summary>
    public sealed class BackupDescriptor
    {
        private const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

        public BackupDescriptor(
            string appVersion,
            int schemaVersion,
            string deploymentId,
            DateTime createdUtc,
            string createdBy,
            BackupReason reason,
            string sha256,
            long size,
            string integrityCheck,
            string roleMappingSha256)
        {
            AppVersion = appVersion;
            SchemaVersion = schemaVersion;
            DeploymentId = deploymentId;
            CreatedUtc = createdUtc;
            CreatedBy = createdBy;
            Reason = reason;
            Sha256 = sha256;
            Size = size;
            IntegrityCheck = integrityCheck;
            RoleMappingSha256 = roleMappingSha256;
        }

        public string AppVersion { get; }

        public int SchemaVersion { get; }

        public string DeploymentId { get; }

        public DateTime CreatedUtc { get; }

        public string CreatedBy { get; }

        public BackupReason Reason { get; }

        public string Sha256 { get; }

        public long Size { get; }

        public string IntegrityCheck { get; }

        public string RoleMappingSha256 { get; }

        public static string ReasonName(BackupReason reason)
        {
            switch (reason)
            {
                case BackupReason.Manual: return "manual";
                case BackupReason.PreUpgrade: return "pre-upgrade";
                case BackupReason.PreDelete: return "pre-delete";
                case BackupReason.PreRestore: return "pre-restore";
                default: throw new ArgumentOutOfRangeException(nameof(reason));
            }
        }

        public static BackupDescriptor Parse(string? json)
        {
            const DeployerErrorCode code = DeployerErrorCode.BackupInvalid;
            JsonFields f = JsonFields.Read(json, code, "backup descriptor");

            string version = f.String("app_version");
            if (!Regex.IsMatch(version, @"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(-rc\.(0|[1-9][0-9]*))?\z"))
            {
                throw new DeployerException(code, "backup descriptor app_version is not a supported version");
            }

            long schema = f.Integer("schema_version");
            if (schema > int.MaxValue)
            {
                throw new DeployerException(code, "backup descriptor schema_version is too large");
            }

            string deploymentId = f.String("deployment_id");
            string createdBy = f.String("created_by");
            if (!Regex.IsMatch(deploymentId, @"\A[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}\z"))
            {
                throw new DeployerException(code, "backup descriptor deployment_id must be a lowercase UUID v4");
            }

            if (createdBy.Length == 0)
            {
                throw new DeployerException(code, "backup descriptor created_by must not be empty");
            }

            if (!DateTime.TryParseExact(
                    f.String("created_utc"),
                    TimeFormat,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out DateTime created))
            {
                throw new DeployerException(code, "backup descriptor created_utc is not a UTC time");
            }

            BackupReason reason = ParseReason(f.String("reason"));
            string sha = f.String("sha256");
            string roleSha = f.String("role_mapping_sha256");
            if (!Regex.IsMatch(sha, @"\A[0-9a-f]{64}\z") || !Regex.IsMatch(roleSha, @"\A[0-9a-f]{64}\z"))
            {
                throw new DeployerException(code, "backup descriptor hashes must be 64 lowercase hex characters");
            }

            return new BackupDescriptor(
                version, (int)schema, deploymentId, created, createdBy, reason, sha, f.Integer("size"), f.String("integrity_check"), roleSha);
        }

        public string ToJson()
        {
            using var stream = new MemoryStream();
            using (var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteString("app_version", AppVersion);
                w.WriteNumber("schema_version", SchemaVersion);
                w.WriteString("deployment_id", DeploymentId);
                w.WriteString("created_utc", CreatedUtc.ToUniversalTime().ToString(TimeFormat, CultureInfo.InvariantCulture));
                w.WriteString("created_by", CreatedBy);
                w.WriteString("reason", ReasonName(Reason));
                w.WriteString("sha256", Sha256);
                w.WriteNumber("size", Size);
                w.WriteString("integrity_check", IntegrityCheck);
                w.WriteString("role_mapping_sha256", RoleMappingSha256);
                w.WriteEndObject();
            }

            return new UTF8Encoding(false).GetString(stream.ToArray());
        }

        private static BackupReason ParseReason(string value)
        {
            foreach (BackupReason r in (BackupReason[])Enum.GetValues(typeof(BackupReason)))
            {
                if (string.Equals(ReasonName(r), value, StringComparison.Ordinal))
                {
                    return r;
                }
            }

            throw new DeployerException(DeployerErrorCode.BackupInvalid, "backup descriptor reason is not known");
        }
    }
}
