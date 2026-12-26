using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Remote.Nas
{
    /// <summary>
    /// Durable per-run state stored in deploy-state/journal-&lt;runId&gt;.json on the NAS.
    /// Carries identifiers and verification evidence only; never holds credentials, passwords or tokens.
    /// </summary>
    public sealed class DeploymentJournalRecord
    {
        public const int CurrentSchemaVersion = 1;

        private static readonly Regex RunIdPattern = new Regex(@"\A[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
        private static readonly Regex Hex64Pattern = new Regex(@"\A[0-9a-f]{64}\z", RegexOptions.CultureInvariant);

        public DeploymentJournalRecord(
            string runId,
            string mode,
            string? deploymentId,
            string? previousVersion,
            string targetVersion,
            string packageChecksum,
            string intendedPhase,
            string completedPhase,
            bool startRequested,
            int? sourceSchemaVersion,
            int? targetSchemaVersion,
            bool? initiallyRunning,
            string? backupId,
            string? snapshotFolder,
            string? roleMappingRevision,
            string? roleMappingHash,
            int? roleMappingEntries,
            string updatedUtc,
            string? resolvedBy = null,
            string? resolution = null,
            string? failure = null,
            bool roleMappingCreated = false,
            string? backupSha256 = null,
            string? keptDatabase = null)
        {
            RunId = ValidateRunId(runId);
            Mode = mode == "Upgrade" || mode == "Bootstrap"
                ? mode
                : throw new DeployerException(DeployerErrorCode.StepFailed, "invalid deployment journal mode");
            DeploymentId = deploymentId;
            PreviousVersion = previousVersion;
            TargetVersion = string.IsNullOrWhiteSpace(targetVersion)
                ? throw new DeployerException(DeployerErrorCode.StepFailed, "journal target_version is required")
                : targetVersion;
            PackageChecksum = ValidateHex64(packageChecksum, "package_checksum");
            IntendedPhase = ValidateIntendedPhase(intendedPhase);
            CompletedPhase = ValidateCompletedPhase(completedPhase);
            StartRequested = startRequested;
            SourceSchemaVersion = sourceSchemaVersion;
            TargetSchemaVersion = targetSchemaVersion;
            InitiallyRunning = initiallyRunning;
            BackupId = backupId;
            SnapshotFolder = snapshotFolder;
            RoleMappingRevision = roleMappingRevision is null ? null : ValidateHex64(roleMappingRevision, "role_mapping_revision");
            RoleMappingHash = roleMappingHash is null ? null : ValidateHex64(roleMappingHash, "role_mapping_hash");
            RoleMappingEntries = roleMappingEntries;
            UpdatedUtc = string.IsNullOrWhiteSpace(updatedUtc)
                ? throw new DeployerException(DeployerErrorCode.StepFailed, "journal updated_utc is required")
                : updatedUtc;
            ResolvedBy = resolvedBy;
            Resolution = resolution;
            Failure = failure;
            RoleMappingCreated = roleMappingCreated;
            BackupSha256 = backupSha256 is null ? null : ValidateHex64(backupSha256, "backup_sha256");
            KeptDatabase = keptDatabase;

            ValidateConsistency();
        }

        public int SchemaVersion => CurrentSchemaVersion;

        public string RunId { get; }

        public string Mode { get; }

        public string? DeploymentId { get; }

        public string? PreviousVersion { get; }

        public string TargetVersion { get; }

        public string PackageChecksum { get; }

        public string IntendedPhase { get; }

        public string CompletedPhase { get; }

        public bool StartRequested { get; }

        public int? SourceSchemaVersion { get; }

        public int? TargetSchemaVersion { get; }

        public bool? InitiallyRunning { get; }

        public string? BackupId { get; }

        /// <summary>The bytes P3 checked. The backup folder belongs to the account the server runs as, this journal to root.</summary>
        public string? BackupSha256 { get; }

        public string? SnapshotFolder { get; }

        public string? RoleMappingRevision { get; }

        public string? RoleMappingHash { get; }

        public int? RoleMappingEntries { get; }

        public string UpdatedUtc { get; }

        /// <summary>Who closed an unfinished run by hand; null for every other run.</summary>
        public string? ResolvedBy { get; }

        /// <summary>How that person closed it (a fixed code, sometimes with a backup name).</summary>
        public string? Resolution { get; }

        /// <summary>Error code and reason of the step this run stopped at; null when it was cut off without a result.</summary>
        public string? Failure { get; }

        /// <summary>There was no role-mapping.json, so this run brought its own (true from right before it is written).</summary>
        public bool RoleMappingCreated { get; }

        /// <summary>File name of the database a return replaced, which has the later orders; one name for every try. null: no return got that far.</summary>
        public string? KeptDatabase { get; }

        /// <summary>
        /// Only Done, a pre-P6 Aborted or a run that a person Resolved is terminal; NeedsManualRecovery or any mid-phase journal blocks subsequent runs.
        /// </summary>
        public bool IsTerminal =>
            string.Equals(IntendedPhase, "Resolved", StringComparison.Ordinal)
            || (string.Equals(CompletedPhase, "Done", StringComparison.Ordinal)
                && string.Equals(IntendedPhase, "Done", StringComparison.Ordinal))
            || (!StartRequested
                && string.Equals(CompletedPhase, "Aborted", StringComparison.Ordinal)
                && string.Equals(IntendedPhase, "Aborted", StringComparison.Ordinal));

        public DeploymentJournalRecord WithUpdate(
            string intendedPhase,
            string completedPhase,
            bool? startRequested = null,
            string? deploymentId = null,
            int? sourceSchemaVersion = null,
            bool? initiallyRunning = null,
            string? backupId = null,
            string? snapshotFolder = null,
            string? roleMappingRevision = null,
            string? roleMappingHash = null,
            int? roleMappingEntries = null,
            DateTime? utcNow = null,
            string? previousVersion = null,
            string? failure = null,
            bool roleMappingCreated = false,
            string? backupSha256 = null,
            string? keptDatabase = null)
        {
            bool nextStartRequested = StartRequested || (startRequested ?? false);
            return new DeploymentJournalRecord(
                RunId,
                Mode,
                deploymentId ?? DeploymentId,
                previousVersion ?? PreviousVersion,
                TargetVersion,
                PackageChecksum,
                intendedPhase,
                completedPhase,
                nextStartRequested,
                sourceSchemaVersion ?? SourceSchemaVersion,
                TargetSchemaVersion,
                initiallyRunning ?? InitiallyRunning,
                backupId ?? BackupId,
                snapshotFolder ?? SnapshotFolder,
                roleMappingRevision ?? RoleMappingRevision,
                roleMappingHash ?? RoleMappingHash,
                roleMappingEntries ?? RoleMappingEntries,
                Time(utcNow ?? DateTime.UtcNow),
                failure: failure ?? Failure,
                roleMappingCreated: RoleMappingCreated || roleMappingCreated,
                backupSha256: backupSha256 ?? BackupSha256,
                keptDatabase: keptDatabase ?? KeptDatabase);
        }

        /// <summary>The terminal record after a person closed this run. The completed phase and start_requested stay as evidence.</summary>
        public DeploymentJournalRecord Resolve(string actor, string resolution, DateTime utcNow) =>
            new DeploymentJournalRecord(
                RunId, Mode, DeploymentId, PreviousVersion, TargetVersion, PackageChecksum, "Resolved", CompletedPhase, StartRequested,
                SourceSchemaVersion, TargetSchemaVersion, InitiallyRunning, BackupId, SnapshotFolder, RoleMappingRevision, RoleMappingHash,
                RoleMappingEntries, Time(utcNow), actor, resolution, Failure, RoleMappingCreated, BackupSha256, KeptDatabase);

        private static string Time(DateTime utc) =>
            utc.ToUniversalTime().ToString(ConfigGenerator.RoleMappingTimeFormat, CultureInfo.InvariantCulture);

        public string ToJson()
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteNumber("schema_version", SchemaVersion);
                w.WriteString("run_id", RunId);
                w.WriteString("mode", Mode);
                WriteOptionalString(w, "deployment_id", DeploymentId);
                WriteOptionalString(w, "previous_version", PreviousVersion);
                w.WriteString("target_version", TargetVersion);
                w.WriteString("package_checksum", PackageChecksum);
                w.WriteString("intended_phase", IntendedPhase);
                w.WriteString("completed_phase", CompletedPhase);
                w.WriteBoolean("start_requested", StartRequested);
                WriteOptionalInt(w, "source_schema_version", SourceSchemaVersion);
                WriteOptionalInt(w, "target_schema_version", TargetSchemaVersion);
                WriteOptionalBool(w, "initially_running", InitiallyRunning);
                WriteOptionalString(w, "backup_id", BackupId);
                WriteOptionalString(w, "backup_sha256", BackupSha256);
                WriteOptionalString(w, "snapshot_folder", SnapshotFolder);
                WriteOptionalString(w, "role_mapping_revision", RoleMappingRevision);
                WriteOptionalString(w, "role_mapping_hash", RoleMappingHash);
                WriteOptionalInt(w, "role_mapping_entries", RoleMappingEntries);
                w.WriteString("updated_utc", UpdatedUtc);
                WriteOptionalString(w, "resolved_by", ResolvedBy);
                WriteOptionalString(w, "resolution", Resolution);
                WriteOptionalString(w, "failure", Failure);
                w.WriteBoolean("role_mapping_created", RoleMappingCreated);
                WriteOptionalString(w, "kept_database", KeptDatabase);
                w.WriteEndObject();
            }

            return new UTF8Encoding(false).GetString(ms.ToArray()) + "\n";
        }

        public static DeploymentJournalRecord Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "deployment journal is empty");
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(json);
            }
            catch (JsonException)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "deployment journal is not valid JSON");
            }

            using (doc)
            {
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "deployment journal root must be an object");
                }

                if (!root.TryGetProperty("schema_version", out JsonElement sv)
                    || sv.ValueKind != JsonValueKind.Number
                    || !sv.TryGetInt32(out int schema)
                    || schema < CurrentSchemaVersion)
                {
                    throw new DeployerException(DeployerErrorCode.StepFailed, "unsupported deployment journal schema_version");
                }

                if (schema > CurrentSchemaVersion)
                {
                    throw new DeployerException(DeployerErrorCode.DeployStateNewer, "a newer Deployer wrote this deployment journal");
                }

                return new DeploymentJournalRecord(
                    RequiredString(root, "run_id"),
                    RequiredString(root, "mode"),
                    OptionalString(root, "deployment_id"),
                    OptionalString(root, "previous_version"),
                    RequiredString(root, "target_version"),
                    RequiredString(root, "package_checksum"),
                    RequiredString(root, "intended_phase"),
                    RequiredString(root, "completed_phase"),
                    RequiredBool(root, "start_requested"),
                    OptionalInt(root, "source_schema_version"),
                    OptionalInt(root, "target_schema_version"),
                    OptionalBool(root, "initially_running"),
                    OptionalString(root, "backup_id"),
                    OptionalString(root, "snapshot_folder"),
                    OptionalString(root, "role_mapping_revision"),
                    OptionalString(root, "role_mapping_hash"),
                    OptionalInt(root, "role_mapping_entries"),
                    RequiredString(root, "updated_utc"),
                    OptionalString(root, "resolved_by"),
                    OptionalString(root, "resolution"),
                    OptionalString(root, "failure"),
                    OptionalBool(root, "role_mapping_created") == true,
                    OptionalString(root, "backup_sha256"),
                    OptionalString(root, "kept_database"));
            }
        }

        internal static string ValidateRunId(string runId)
        {
            if (runId is null || !RunIdPattern.IsMatch(runId))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "deployment journal run_id must be 32 lowercase hex characters");
            }

            return runId;
        }

        private void ValidateConsistency()
        {
            int intendedRank = PhaseRank(IntendedPhase);
            int completedRank = PhaseRank(CompletedPhase);
            if (IntendedPhase != "NeedsManualRecovery" && completedRank > intendedRank)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "deployment journal completed_phase cannot exceed intended_phase");
            }

            if (StartRequested && IntendedPhase != "NeedsManualRecovery" && intendedRank < PhaseRank("P6"))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "deployment journal has start_requested set before P6");
            }

            if ((IntendedPhase == "Resolved") != (!string.IsNullOrWhiteSpace(ResolvedBy) && !string.IsNullOrWhiteSpace(Resolution)))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "a resolved deployment journal, and only that one, names who resolved the run and how");
            }

            if (StartRequested && string.Equals(CompletedPhase, "Aborted", StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "deployment journal cannot mark Aborted after start_requested");
            }
        }

        private static string ValidateHex64(string value, string field)
        {
            if (value is null || !Hex64Pattern.IsMatch(value))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "deployment journal " + field + " must be 64 lowercase hex characters");
            }

            return value;
        }

        private static string ValidateIntendedPhase(string phase) => phase switch
        {
            "P2" or "P3" or "P4" or "P5" or "P6" or "P7" or "Done" or "Aborted" or "NeedsManualRecovery" or "Resolved" => phase,
            _ => throw new DeployerException(DeployerErrorCode.StepFailed, "invalid deployment journal intended_phase"),
        };

        private static string ValidateCompletedPhase(string phase) => phase switch
        {
            "None" or "P2" or "P3" or "P4" or "P5" or "P6" or "P7" or "Done" or "Aborted" => phase,
            _ => throw new DeployerException(DeployerErrorCode.StepFailed, "invalid deployment journal completed_phase"),
        };

        private static int PhaseRank(string phase) => phase switch
        {
            "None" => 0,
            "P2" => 2,
            "P3" => 3,
            "P4" => 4,
            "P5" => 5,
            "P6" => 6,
            "P7" => 7,
            "Done" => 10,
            "Aborted" => 10,
            "NeedsManualRecovery" => 10,
            "Resolved" => 10,
            _ => -1,
        };

        private static void WriteOptionalString(Utf8JsonWriter w, string name, string? value)
        {
            if (value is null)
            {
                w.WriteNull(name);
            }
            else
            {
                w.WriteString(name, value);
            }
        }

        private static void WriteOptionalInt(Utf8JsonWriter w, string name, int? value)
        {
            if (value.HasValue)
            {
                w.WriteNumber(name, value.Value);
            }
            else
            {
                w.WriteNull(name);
            }
        }

        private static void WriteOptionalBool(Utf8JsonWriter w, string name, bool? value)
        {
            if (value.HasValue)
            {
                w.WriteBoolean(name, value.Value);
            }
            else
            {
                w.WriteNull(name);
            }
        }

        private static string RequiredString(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out JsonElement v) || v.ValueKind != JsonValueKind.String)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "deployment journal is missing " + name);
            }

            return v.GetString() ?? string.Empty;
        }

        private static string? OptionalString(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out JsonElement v) || v.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (v.ValueKind != JsonValueKind.String)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "deployment journal field " + name + " must be a string");
            }

            return v.GetString();
        }

        private static int? OptionalInt(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out JsonElement v) || v.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int n))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "deployment journal field " + name + " must be an integer");
            }

            return n;
        }

        private static bool RequiredBool(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out JsonElement v) || (v.ValueKind != JsonValueKind.True && v.ValueKind != JsonValueKind.False))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "deployment journal field " + name + " must be a boolean");
            }

            return v.GetBoolean();
        }

        private static bool? OptionalBool(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out JsonElement v) || v.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (v.ValueKind != JsonValueKind.True && v.ValueKind != JsonValueKind.False)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "deployment journal field " + name + " must be a boolean");
            }

            return v.GetBoolean();
        }
    }

    /// <summary>
    /// Writes and inspects durable P2-P7 deployment journals on the NAS under deploy-state/, which belongs to root alone.
    /// Never writes credentials.
    /// </summary>
    public sealed class DeploymentJournal
    {
        private const int MaxJournalBytes = 64 * 1024;
        private const string JournalPrefix = "journal-";
        private const string JournalSuffix = ".json";

        private readonly NasShell _shell;
        private readonly NasLayout _layout;

        public DeploymentJournal(NasShell shell, NasLayout layout)
        {
            _shell = shell ?? throw new ArgumentNullException(nameof(shell));
            _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        }

        public string PathFor(string runId) =>
            _layout.DeployStateDir + "/" + JournalPrefix + DeploymentJournalRecord.ValidateRunId(runId) + JournalSuffix;

        /// <summary>Durably writes a phase intent before side effects occur.</summary>
        public Task WriteIntentAsync(DeploymentJournalRecord record, CancellationToken ct) =>
            WriteDurableAsync(record, ct);

        /// <summary>Durably writes a phase completion (or the end of a run) after verifying its outcome.</summary>
        public Task WriteCompletedAsync(DeploymentJournalRecord record, CancellationToken ct) =>
            WriteDurableAsync(record, ct);

        /// <summary>
        /// Scans deploy-state/ under lock for unfinished journals. Any corrupt, unreadable or inconsistent journal stops the caller
        /// immediately rather than guessing success. So does a deploy-state that is missing or not root's on a NAS whose .env was written
        /// by a Deployer that keeps journals: its history is gone. Without that .env line no journal was ever kept here (first upgrade).
        /// A folder that is not root's is never read, because anybody could have put a journal there.
        /// </summary>
        public async Task<IReadOnlyList<DeploymentJournalRecord>> FindIncompleteJournalsAsync(CancellationToken ct)
        {
            if (await _shell.IsStateDirectoryTrustedAsync(ct).ConfigureAwait(false) != true)
            {
                return await _shell.EnvHasValueAsync(_layout.EnvFile, ConfigGenerator.HomeInContainerKey, ct).ConfigureAwait(false)
                    ? throw new DeployerException(DeployerErrorCode.DeployStateLost, "deploy-state is missing or was replaced, so an unfinished run cannot be ruled out")
                    : Array.Empty<DeploymentJournalRecord>();
            }

            IReadOnlyList<string> names = await _shell.ListNamesAsync(_layout.DeployStateDir, ct).ConfigureAwait(false);
            var incomplete = new List<DeploymentJournalRecord>();
            foreach (string name in names)
            {
                if (!IsJournalName(name))
                {
                    continue;
                }

                DeploymentJournalRecord record = await ReadListedAsync(name, ct).ConfigureAwait(false)
                    ?? throw new DeployerException(DeployerErrorCode.DeployStateLost, "a deployment journal is damaged, so an unfinished run cannot be ruled out");
                if (!record.IsTerminal)
                {
                    incomplete.Add(record);
                }
            }

            return incomplete;
        }

        /// <summary>The names of the journals that are damaged; none when deploy-state itself is missing or not root's. Read-only.</summary>
        public async Task<IReadOnlyList<string>> FindDamagedAsync(CancellationToken ct)
        {
            var damaged = new List<string>();
            if (await _shell.IsStateDirectoryTrustedAsync(ct).ConfigureAwait(false) == true)
            {
                foreach (string name in await _shell.ListNamesAsync(_layout.DeployStateDir, ct).ConfigureAwait(false))
                {
                    if (IsJournalName(name) && await ReadListedAsync(name, ct).ConfigureAwait(false) is null)
                    {
                        damaged.Add(name);
                    }
                }
            }

            return damaged;
        }

        /// <summary>
        /// Renames these journals to (name).unreadable-(UTC time), where nothing looks for them any more. Only for an owner who saw the names
        /// and confirmed that no run is open.
        /// </summary>
        public async Task SetAsideDamagedAsync(IReadOnlyList<string> names, DateTime utcNow, CancellationToken ct)
        {
            foreach (string name in names)
            {
                if (await ReadListedAsync(name, ct).ConfigureAwait(false) is null)
                {
                    string path = _layout.DeployStateDir + "/" + name;
                    await _shell.MoveAsync(path, path + ".unreadable-" + utcNow.ToString(BackupCatalog.TimeFormat, CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
                }
            }
        }

        private static bool IsJournalName(string name) =>
            name.StartsWith(JournalPrefix, StringComparison.Ordinal) && name.EndsWith(JournalSuffix, StringComparison.Ordinal);

        // null when the content is no journal of this name. A file that could not be read at all throws, because that says nothing about its
        // content, and so does one of a newer Deployer, because it is not damaged.
        private async Task<DeploymentJournalRecord?> ReadListedAsync(string name, CancellationToken ct)
        {
            string text = await _shell.ReadTextAsync(_layout.DeployStateDir + "/" + name, MaxJournalBytes, ct).ConfigureAwait(false)
                ?? throw new DeployerException(DeployerErrorCode.StepFailed, "deployment journal disappeared during inspection");
            try
            {
                DeploymentJournalRecord parsed = DeploymentJournalRecord.Parse(text);
                return name == JournalPrefix + parsed.RunId + JournalSuffix ? parsed : null;
            }
            catch (DeployerException ex) when (ex.Code != DeployerErrorCode.DeployStateNewer)
            {
                return null;
            }
        }

        private Task WriteDurableAsync(DeploymentJournalRecord record, CancellationToken ct)
        {
            if (record is null)
            {
                throw new ArgumentNullException(nameof(record));
            }

            return _shell.WriteStateFileAsync(PathFor(record.RunId), record.ToJson(), ct);
        }
    }
}
