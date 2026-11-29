using System;
using System.Globalization;
using System.Text;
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
        private const string EmptySha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

        private readonly ISshSession _ssh;
        private readonly NasShell _shell;
        private readonly IRemoteFileSystem _files;
        private readonly NasLayout _layout;
        private readonly DockerCommands _docker;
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
            string createdBy)
        {
            _ssh = ssh ?? throw new ArgumentNullException(nameof(ssh));
            _shell = shell ?? throw new ArgumentNullException(nameof(shell));
            _files = files ?? throw new ArgumentNullException(nameof(files));
            _layout = layout ?? throw new ArgumentNullException(nameof(layout));
            _docker = docker ?? throw new ArgumentNullException(nameof(docker));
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

            if (r.Stderr.IndexOf("No such object", StringComparison.OrdinalIgnoreCase) >= 0 || r.Stderr.IndexOf("No such container", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            throw new DeployerException(DeployerErrorCode.StepFailed, "docker could not report the state of the server container (exit " + r.ExitCode.ToString(CultureInfo.InvariantCulture) + ")");
        }

        /// <summary>
        /// Backs up the database and returns the backup file name; null when there is no database yet (nothing to back up).
        /// <paramref name="image"/> is the installed server image, used only when the container is stopped.
        /// </summary>
        public async Task<string?> BackUpAsync(string appVersion, string deploymentId, string image, BackupReason reason, CancellationToken ct)
        {
            if (!await _shell.ExistsAsync(_layout.DatabaseFile, ct).ConfigureAwait(false))
            {
                return null;
            }

            bool running = await IsServerRunningAsync(ct).ConfigureAwait(false);
            if (!running && !await ImageExistsAsync(image, ct).ConfigureAwait(false))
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
                    running
                        ? _docker.BackupRunning(NasLayout.ContainerDatabase, partialInContainer)
                        : _docker.BackupStopped(image, _uid, _gid, _layout.DataMounts, NasLayout.ContainerDatabase, partialInContainer),
                    ct).ConfigureAwait(false);
                if (!made.Succeeded)
                {
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the database backup command failed (exit " + made.ExitCode.ToString(CultureInfo.InvariantCulture) + ")");
                }

                string check = (await QueryAsync(running, image, partialInContainer, "PRAGMA integrity_check;", ct).ConfigureAwait(false)).Trim();
                if (!string.Equals(check, "ok", StringComparison.Ordinal))
                {
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the new database backup did not pass the integrity check");
                }

                string copiedSchema = (await QueryAsync(running, image, partialInContainer, "PRAGMA user_version;", ct).ConfigureAwait(false)).Trim();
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

        private async Task<bool> ImageExistsAsync(string image, CancellationToken ct)
        {
            CommandResult r = await _ssh.RunAsync(_docker.ImageExists(image), ct).ConfigureAwait(false);
            return r.Succeeded;
        }

        private async Task<int> SchemaVersionAsync(bool running, string image, CancellationToken ct)
        {
            string text = (await QueryAsync(running, image, NasLayout.ContainerDatabase, "PRAGMA user_version;", ct).ConfigureAwait(false)).Trim();
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int schema))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "the database schema version could not be read");
            }

            return schema;
        }

        private async Task<string> QueryAsync(bool running, string image, string dbInContainer, string sql, CancellationToken ct)
        {
            RemoteCommand cmd = running
                ? _docker.SqliteQueryRunning(dbInContainer, sql)
                : _docker.SqliteQueryStopped(image, _uid, _gid, _layout.DataMounts, dbInContainer, sql);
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
}
