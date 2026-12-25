using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;

namespace PrintWork.Deployer.Remote.Nas
{
    /// <summary>
    /// A consistent SQLite backup with a descriptor (design 5b): sqlite3 .backup inside the running container, or in a throwaway container
    /// when the server is stopped; then integrity check, SHA-256 and the descriptor, written last (no valid descriptor means a broken backup).
    /// </summary>
    public sealed class DbBackupService
    {
        private static readonly Regex DeploymentIdPattern = new Regex(@"\A[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}\z", RegexOptions.CultureInvariant);

        private const string EmptySha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
        private const string PendingIntentSql = "PRAGMA query_only = ON; SELECT COUNT(*) FROM role_mapping_change;";

        private readonly ISshSession _ssh;
        private readonly NasShell _shell;
        private readonly IRemoteFileSystem _files;
        private readonly NasLayout _layout;
        private readonly DockerCommands _docker;
        private readonly HostSqliteCommands _host;
        private readonly int _uid;
        private readonly int _gid;
        private readonly Func<DateTime> _utcNow;
        private readonly string _createdBy;

        public DbBackupService(
            ISshSession ssh,
            NasShell shell,
            IRemoteFileSystem files,
            NasLayout layout,
            DockerCommands docker,
            int uid,
            int gid,
            Func<DateTime> utcNow,
            string createdBy,
            HostSqliteCommands? hostSqlite = null)
        {
            _ssh = ssh ?? throw new ArgumentNullException(nameof(ssh));
            _shell = shell ?? throw new ArgumentNullException(nameof(shell));
            _files = files ?? throw new ArgumentNullException(nameof(files));
            _layout = layout ?? throw new ArgumentNullException(nameof(layout));
            _docker = docker ?? throw new ArgumentNullException(nameof(docker));
            _host = hostSqlite ?? new HostSqliteCommands(new RemoteCapabilities());
            _uid = uid;
            _gid = gid;
            _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
            _createdBy = Clean(createdBy);
        }

        /// <summary>
        /// True while the server container is running. A container that does not exist is "not running"; any other failure (for example a refused
        /// sudo) is an error, never an answer, because the wrong answer would pick the wrong backup method.
        /// </summary>
        public async Task<bool> IsServerRunningAsync(CancellationToken ct)
        {
            CommandResult r = await _ssh.RunAsync(_docker.ContainerRunning(), ct).ConfigureAwait(false);
            if (r.Succeeded)
            {
                return string.Equals(r.Stdout.Trim(), "true", StringComparison.Ordinal);
            }

            if (IsMissing(r))
            {
                return false;
            }

            throw new DeployerException(DeployerErrorCode.StepFailed, "docker could not report the state of the server container (exit " + r.ExitCode.ToString(CultureInfo.InvariantCulture) + ")");
        }

        /// <summary>The image tag of the server container, running or not; null when there is no such container. Any other failure is an error.</summary>
        public async Task<string?> ContainerImageAsync(CancellationToken ct)
        {
            CommandResult r = await _ssh.RunAsync(_docker.ContainerImage(), ct).ConfigureAwait(false);
            if (r.Succeeded)
            {
                string image = r.Stdout.Trim();
                return image.Length == 0 ? null : image;
            }

            // A refused sudo or a busy daemon must not be read as "nothing is installed".
            return IsMissing(r)
                ? null
                : throw new DeployerException(DeployerErrorCode.StepFailed, "docker could not report the server image (exit " + r.ExitCode.ToString(CultureInfo.InvariantCulture) + ")");
        }

        private static bool IsMissing(CommandResult r) =>
            r.Stderr.IndexOf("No such object", StringComparison.OrdinalIgnoreCase) >= 0 || r.Stderr.IndexOf("No such container", StringComparison.OrdinalIgnoreCase) >= 0;

        /// <summary>
        /// Backs up the database and returns the backup file name; null when there is no database yet (nothing to back up).
        /// <paramref name="image"/> is the installed server image, used only when the container is stopped; null means no image is left, and
        /// sqlite3 on the NAS host runs instead.
        /// </summary>
        public async Task<string?> BackUpAsync(string appVersion, string deploymentId, string? image, BackupReason reason, CancellationToken ct)
        {
            if (!await _shell.ExistsAsync(_layout.DatabaseFile, ct).ConfigureAwait(false))
            {
                return null;
            }

            bool running = image is not null && await IsServerRunningAsync(ct).ConfigureAwait(false);
            if (image is not null && !running && !await ImageExistsAsync(image, ct).ConfigureAwait(false))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "the server is stopped and its image is not on the NAS, so the database cannot be backed up");
            }

            int schema = await SchemaVersionAsync(running, image, ct).ConfigureAwait(false);
            DateTime now = _utcNow().ToUniversalTime();
            string name = BackupCatalog.BuildName(appVersion, schema, now);
            string finalPath = _layout.BackupFile(name);
            if (await _shell.ExistsAsync(finalPath, ct).ConfigureAwait(false))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "a backup with this name already exists; wait a second and try again");
            }

            // The backup is made under a temporary name (which the backup list ignores) and only renamed once it has been checked, so a failed
            // or repeated attempt can never replace or delete a good backup.
            string partialName = name + ".partial";
            string partialPath = _layout.BackupFile(partialName);
            string partialInContainer = _layout.ContainerBackupFile(partialName);
            bool moved = false;
            bool complete = false;
            try
            {
                if (await _shell.ExistsAsync(partialPath, ct).ConfigureAwait(false))
                {
                    await _shell.RemoveFileAsync(partialPath, ct).ConfigureAwait(false);
                }

                CommandResult made = await _ssh.RunAsync(
                    image is null
                        ? _host.Backup(_layout.DatabaseFile, partialPath)
                        : running
                            ? _docker.BackupRunning(NasLayout.ContainerDatabase, partialInContainer)
                            : _docker.BackupStopped(image, _uid, _gid, _layout.DataMounts, NasLayout.ContainerDatabase, partialInContainer),
                    ct).ConfigureAwait(false);
                if (!made.Succeeded)
                {
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the database backup command failed (exit " + made.ExitCode.ToString(CultureInfo.InvariantCulture) + ")");
                }

                string check = (await QueryBackupAsync(running, image, partialName, "PRAGMA integrity_check;", ct).ConfigureAwait(false)).Trim();
                if (!string.Equals(check, "ok", StringComparison.Ordinal))
                {
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the new database backup did not pass the integrity check");
                }

                string copiedSchema = (await QueryBackupAsync(running, image, partialName, "PRAGMA user_version;", ct).ConfigureAwait(false)).Trim();
                if (!string.Equals(copiedSchema, schema.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
                {
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the new database backup has another schema version than the database");
                }

                await _shell.SecureAsync(partialPath, "0640", _uid, _gid, ct).ConfigureAwait(false);
                string sha = await _shell.Sha256Async(partialPath, ct).ConfigureAwait(false);
                long size = await _shell.SizeAsync(partialPath, ct).ConfigureAwait(false);
                string roleSha = await _shell.ExistsAsync(_layout.RoleMappingFile, ct).ConfigureAwait(false)
                    ? await _shell.Sha256Async(_layout.RoleMappingFile, ct).ConfigureAwait(false)
                    : EmptySha256;

                await _shell.MoveAsync(partialPath, finalPath, ct).ConfigureAwait(false);
                moved = true;

                var descriptor = new BackupDescriptor(appVersion, schema, deploymentId, now, _createdBy, reason, sha, size, "ok", roleSha);
                await _files.WriteAtomicAsync(
                    _layout.BackupDir + "/" + BackupCatalog.DescriptorNameFor(name),
                    new UTF8Encoding(false).GetBytes(descriptor.ToJson() + "\n"),
                    "0640",
                    _uid,
                    _gid,
                    ct).ConfigureAwait(false);
                complete = true;
                return name;
            }
            finally
            {
                if (!complete)
                {
                    await RemoveQuietlyAsync(moved ? finalPath : partialPath).ConfigureAwait(false);
                }
            }
        }

        /// <summary>Reads DEPLOYMENT_ID from the database (the source of truth, design DC-3). Anything but a lowercase UUID v4 is an error.</summary>
        public async Task<string> ReadDeploymentIdAsync(string? image, CancellationToken ct)
        {
            bool running = image is not null && await IsServerRunningAsync(ct).ConfigureAwait(false);
            if (image is not null && !running && !await ImageExistsAsync(image, ct).ConfigureAwait(false))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "the server is stopped and its image is not on the NAS, so the database cannot be read");
            }

            string text = (await QueryAsync(running, image, "SELECT deployment_id FROM deployment_identity WHERE id = 1;", ct).ConfigureAwait(false)).Trim();
            if (!DeploymentIdPattern.IsMatch(text))
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the database holds no valid DEPLOYMENT_ID");
            }

            return text;
        }

        /// <summary>Reads PRAGMA user_version from the live database.</summary>
        public async Task<int> ReadSchemaVersionAsync(string? image, CancellationToken ct)
        {
            bool running = image is not null && await IsServerRunningAsync(ct).ConfigureAwait(false);
            if (image is not null && !running && !await ImageExistsAsync(image, ct).ConfigureAwait(false))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "the server is stopped and its image is not on the NAS, so the database cannot be read");
            }

            return await SchemaVersionAsync(running, image, ct).ConfigureAwait(false);
        }

        /// <summary>
        /// Checks whether an unfinished role_mapping_change intent exists in the database (schema &gt;= 8).
        /// For schema &lt; 8, the version is verified first before concluding no intent table exists.
        /// </summary>
        public async Task<bool> HasPendingRoleMappingIntentAsync(string? image, int schemaVersion, CancellationToken ct)
        {
            if (schemaVersion < RestorePlanner.AdSidsSchemaVersion)
            {
                return false;
            }

            bool running = image is not null && await IsServerRunningAsync(ct).ConfigureAwait(false);
            if (image is not null && !running && !await ImageExistsAsync(image, ct).ConfigureAwait(false))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "the server is stopped and its image is not on the NAS, so the database cannot be read");
            }

            return HasRows(await QueryAsync(running, image, PendingIntentSql, ct).ConfigureAwait(false));
        }

        /// <summary>
        /// The same check on a finished backup, read-only. Restoring such a backup would make the server finish or undo a role mapping
        /// change of the past against the mapping of today.
        /// </summary>
        public async Task<bool> BackupHasPendingRoleMappingIntentAsync(string image, string backupName, int schemaVersion, CancellationToken ct) =>
            schemaVersion >= RestorePlanner.AdSidsSchemaVersion
            && HasRows(await QueryBackupAsync(false, image, backupName, PendingIntentSql, ct).ConfigureAwait(false));

        /// <summary>
        /// Checks a finished backup without changing it: bytes and schema against its descriptor, soundness and DEPLOYMENT_ID in the file
        /// itself. Returns the SHA-256 that a copy of it must have.
        /// </summary>
        public async Task<string> VerifyBackupAsync(string image, string backupName, string deploymentId, int schemaVersion, CancellationToken ct)
        {
            string? json = await _shell.ReadTextAsync(_layout.BackupDir + "/" + BackupCatalog.DescriptorNameFor(backupName), 32 * 1024, ct).ConfigureAwait(false);
            BackupDescriptor descriptor = BackupDescriptor.Parse(json);
            async Task<string> Query(string sql) => (await QueryBackupAsync(false, image, backupName, sql, ct).ConfigureAwait(false)).Trim();
            if (descriptor.SchemaVersion != schemaVersion
                || !string.Equals(await _shell.Sha256Async(_layout.BackupFile(backupName), ct).ConfigureAwait(false), descriptor.Sha256, StringComparison.OrdinalIgnoreCase)
                || await Query("PRAGMA integrity_check;").ConfigureAwait(false) != "ok"
                || await Query("SELECT deployment_id FROM deployment_identity WHERE id = 1;").ConfigureAwait(false) != deploymentId)
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "the backup is damaged or belongs to another deployment");
            }

            return descriptor.Sha256;
        }

        /// <summary>
        /// Copies a backup next to the database as <paramref name="stage"/> and makes it ready to replace it: sessions of the past must not
        /// come back to life. The database itself is not touched.
        /// </summary>
        public async Task StageBackupAsync(string image, string backupName, string sha256, string stage, string deploymentId, int schemaVersion, CancellationToken ct)
        {
            if (!await _shell.CopyAsync(_layout.BackupFile(backupName), stage, "0600", _uid, _gid, ct).ConfigureAwait(false)
                || !string.Equals(await _shell.Sha256Async(stage, ct).ConfigureAwait(false), sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "staged backup hash mismatch");
            }

            string path = "/data" + stage.Substring(_layout.DataDir.Length);
            var mounts = new[] { new DockerMount(_layout.DataDir, "/data", false) };
            async Task<string> Query(string sql) =>
                (await QueryAsync(_docker.Run(image, _uid, _gid, mounts, "sqlite3", "-bail", path, sql), ct).ConfigureAwait(false)).Trim();

            if (await Query("SELECT deployment_id FROM deployment_identity WHERE id = 1;").ConfigureAwait(false) != deploymentId
                || await Query("PRAGMA user_version;").ConfigureAwait(false) != schemaVersion.ToString(CultureInfo.InvariantCulture))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "backup SQLite identity or schema mismatch");
            }

            long now = new DateTimeOffset(_utcNow().ToUniversalTime()).ToUnixTimeMilliseconds();
            await Query("PRAGMA journal_mode=DELETE; " + RestorePlanner.BuildRevokeAllSessionsSql(now, schemaVersion)).ConfigureAwait(false);
            if (await Query("PRAGMA integrity_check;").ConfigureAwait(false) != "ok")
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "restored database did not pass integrity_check");
            }
        }

        private static bool HasRows(string counted)
        {
            if (!int.TryParse(counted.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int count))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "could not read role_mapping_change recovery state from database");
            }

            return count > 0;
        }

        /// <summary>
        /// P3 stopped-server backup: requires the server to be stopped, verifies no pending role_mapping_change intent on schema &gt;= 8,
        /// backs up via the stopped-server path, reads deployment_id and PRAGMA user_version directly from the backup file in read-only mode,
        /// compares them with the stopped database and expected deployment_id, and writes the descriptor last from the verified backup values.
        /// </summary>
        public async Task<DbBackupVerified?> BackUpStoppedVerifiedAsync(
            string appVersion,
            string? expectedDeploymentId,
            string? image,
            BackupReason reason,
            CancellationToken ct)
        {
            if (!await _shell.ExistsAsync(_layout.DatabaseFile, ct).ConfigureAwait(false))
            {
                return null;
            }

            if (image is not null)
            {
                if (await IsServerRunningAsync(ct).ConfigureAwait(false))
                {
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the server must be stopped before taking a verified P3 backup");
                }

                if (!await ImageExistsAsync(image, ct).ConfigureAwait(false))
                {
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the server is stopped and its image is not on the NAS, so the database cannot be backed up");
                }
            }

            int liveSchema = await SchemaVersionAsync(running: false, image, ct).ConfigureAwait(false);
            string liveId = (await QueryAsync(false, image, "SELECT deployment_id FROM deployment_identity WHERE id = 1;", ct).ConfigureAwait(false)).Trim();
            if (!DeploymentIdPattern.IsMatch(liveId))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "the stopped database holds no valid DEPLOYMENT_ID");
            }

            if (!string.IsNullOrWhiteSpace(expectedDeploymentId) && !string.Equals(liveId, expectedDeploymentId, StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "the stopped database DEPLOYMENT_ID does not match the expected deployment");
            }

            if (await HasPendingRoleMappingIntentAsync(image, liveSchema, ct).ConfigureAwait(false))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "unfinished role_mapping_change intent exists in database; let a compatible server recover before upgrading");
            }

            DateTime now = _utcNow().ToUniversalTime();
            string name = BackupCatalog.BuildName(appVersion, liveSchema, now);
            string finalPath = _layout.BackupFile(name);
            if (await _shell.ExistsAsync(finalPath, ct).ConfigureAwait(false))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "a backup with this name already exists; wait a second and try again");
            }

            string partialName = name + ".partial";
            string partialPath = _layout.BackupFile(partialName);
            string partialInContainer = _layout.ContainerBackupFile(partialName);
            bool moved = false;
            bool complete = false;
            try
            {
                if (await _shell.ExistsAsync(partialPath, ct).ConfigureAwait(false))
                {
                    await _shell.RemoveFileAsync(partialPath, ct).ConfigureAwait(false);
                }

                CommandResult made = await _ssh.RunAsync(
                    image is null
                        ? _host.Backup(_layout.DatabaseFile, partialPath)
                        : _docker.BackupStopped(image, _uid, _gid, _layout.DataMounts, NasLayout.ContainerDatabase, partialInContainer),
                    ct).ConfigureAwait(false);
                if (!made.Succeeded)
                {
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the database backup command failed (exit " + made.ExitCode.ToString(CultureInfo.InvariantCulture) + ")");
                }

                string check = (await QueryBackupAsync(false, image, partialName, "PRAGMA integrity_check;", ct).ConfigureAwait(false)).Trim();
                if (!string.Equals(check, "ok", StringComparison.Ordinal))
                {
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the new database backup did not pass the integrity check");
                }

                // Read schema and deployment_id directly from the backup file itself; never trust the request's ID blindly.
                string copiedSchemaText = (await QueryBackupAsync(false, image, partialName, "PRAGMA user_version;", ct).ConfigureAwait(false)).Trim();
                if (!int.TryParse(copiedSchemaText, NumberStyles.None, CultureInfo.InvariantCulture, out int copiedSchema) || copiedSchema != liveSchema)
                {
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the new database backup has another schema version than the database");
                }

                string copiedId = (await QueryBackupAsync(false, image, partialName, "SELECT deployment_id FROM deployment_identity WHERE id = 1;", ct).ConfigureAwait(false)).Trim();
                if (!DeploymentIdPattern.IsMatch(copiedId) || !string.Equals(copiedId, liveId, StringComparison.Ordinal))
                {
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the new database backup deployment_id does not match the stopped database");
                }

                await _shell.SecureAsync(partialPath, "0640", _uid, _gid, ct).ConfigureAwait(false);
                string sha = await _shell.Sha256Async(partialPath, ct).ConfigureAwait(false);
                long size = await _shell.SizeAsync(partialPath, ct).ConfigureAwait(false);
                string roleSha = await _shell.ExistsAsync(_layout.RoleMappingFile, ct).ConfigureAwait(false)
                    ? await _shell.Sha256Async(_layout.RoleMappingFile, ct).ConfigureAwait(false)
                    : EmptySha256;

                await _shell.MoveAsync(partialPath, finalPath, ct).ConfigureAwait(false);
                moved = true;

                var descriptor = new BackupDescriptor(appVersion, copiedSchema, copiedId, now, _createdBy, reason, sha, size, "ok", roleSha);
                await _files.WriteAtomicAsync(
                    _layout.BackupDir + "/" + BackupCatalog.DescriptorNameFor(name),
                    new UTF8Encoding(false).GetBytes(descriptor.ToJson() + "\n"),
                    "0640",
                    _uid,
                    _gid,
                    ct).ConfigureAwait(false);
                complete = true;
                return new DbBackupVerified(name, copiedId, copiedSchema, sha, roleSha);
            }
            finally
            {
                if (!complete)
                {
                    await RemoveQuietlyAsync(moved ? finalPath : partialPath).ConfigureAwait(false);
                }
            }
        }

        private async Task<bool> ImageExistsAsync(string image, CancellationToken ct)
        {
            CommandResult r = await _ssh.RunAsync(_docker.ImageExists(image), ct).ConfigureAwait(false);
            return r.Succeeded;
        }

        private async Task<int> SchemaVersionAsync(bool running, string? image, CancellationToken ct)
        {
            string text = (await QueryAsync(running, image, "PRAGMA user_version;", ct).ConfigureAwait(false)).Trim();
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int schema))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "the database schema version could not be read");
            }

            return schema;
        }

        private Task<string> QueryAsync(bool running, string? image, string sql, CancellationToken ct) =>
            QueryAsync(
                image is null
                    ? _host.Query(_layout.DatabaseFile, sql)
                    : running
                        ? _docker.SqliteQueryRunning(NasLayout.ContainerDatabase, sql)
                        : _docker.SqliteQueryStopped(image, _uid, _gid, _layout.DataMounts, NasLayout.ContainerDatabase, sql),
                ct);

        // A finished copy is only ever opened read-only, so the check cannot change the bytes that are hashed right after it.
        private Task<string> QueryBackupAsync(bool running, string? image, string backupName, string sql, CancellationToken ct) =>
            QueryAsync(
                image is null
                    ? _host.BackupQuery(_layout.BackupFile(backupName), sql)
                    : running
                        ? _docker.BackupQueryRunning(_layout.ContainerBackupFile(backupName), sql)
                        : _docker.BackupQueryStopped(image, _uid, _gid, _layout.BackupDir, _layout.ContainerBackupFile(backupName), sql),
                ct);

        private async Task<string> QueryAsync(RemoteCommand cmd, CancellationToken ct)
        {
            CommandResult r = await _ssh.RunAsync(cmd, ct).ConfigureAwait(false);
            if (!r.Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "the database could not be queried (exit " + r.ExitCode.ToString(CultureInfo.InvariantCulture) + ")");
            }

            return r.Stdout;
        }

        // A half-made backup file is removed on its own short timeout, so a cancelled run does not leave one behind.
        private async Task RemoveQuietlyAsync(string path)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await _shell.RemoveFileAsync(path, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is DeployerException || ex is OperationCanceledException)
            {
                // Nothing more can be done; the file has no descriptor, so it is listed as a broken backup.
            }
        }

        private static string Clean(string value)
        {
            var sb = new StringBuilder();
            foreach (char c in value ?? string.Empty)
            {
                sb.Append(c < ' ' || c == '"' || c == '\\' || c > '~' ? '_' : c);
            }

            string text = sb.ToString().Trim();
            return text.Length == 0 ? "deployer" : (text.Length > 64 ? text.Substring(0, 64) : text);
        }
    }

    /// <summary>Verified facts read directly from the backed-up SQLite file during P3.</summary>
    public sealed class DbBackupVerified
    {
        public DbBackupVerified(string fileName, string deploymentId, int schemaVersion, string sha256, string roleMappingSha256)
        {
            FileName = fileName;
            DeploymentId = deploymentId;
            SchemaVersion = schemaVersion;
            Sha256 = sha256;
            RoleMappingSha256 = roleMappingSha256;
        }

        public string FileName { get; }

        public string DeploymentId { get; }

        public int SchemaVersion { get; }

        public string Sha256 { get; }

        public string RoleMappingSha256 { get; }
    }
}
