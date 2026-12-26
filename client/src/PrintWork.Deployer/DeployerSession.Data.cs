using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Core.ViewModels;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Nas;
using PrintWork.Deployer.Remote.Ssh;
using PrintWork.Deployer.Resources;
using PrintWork.Deployer.Views;

namespace PrintWork.Deployer
{
    public sealed partial class DeployerSession
    {
        private const int DefaultBackupRetention = 14;
        private string _dataFeedback = string.Empty;
        private string _repairCommand = string.Empty;
        private string _lockFeedback = string.Empty;

        public string DataFeedback
        {
            get => _dataFeedback;
            internal set
            {
                // It belongs to the message it was shown with.
                RepairCommand = string.Empty;
                SetProperty(ref _dataFeedback, value);
            }
        }

        /// <summary>The command DataFeedback talks about, on its own so that it can be copied; empty when there is none.</summary>
        public string RepairCommand { get => _repairCommand; internal set => SetProperty(ref _repairCommand, value); }

        public string LockFeedback { get => _lockFeedback; private set => SetProperty(ref _lockFeedback, value); }

        private async Task<IReadOnlyList<BackupEntry>> ListBackupsAsync(CancellationToken ct)
        {
            var ssh = NeedSsh();
            var layout = ConnectedLayout();
            var shell = new NasShell(ssh, layout, _caps);
            var fs = new SshRemoteFileSystem(ssh);
            if (!await shell.ExistsAsync(layout.BackupDir, ct))
            {
                return Array.Empty<BackupEntry>();
            }

            await RequireOrdinaryPathAsync(ssh, layout.BackupDir, "-d", ct);
            IReadOnlyList<RemoteFileInfo> files = await fs.ListAsync(layout.BackupDir, ct);
            var descriptors = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (BackupEntry entry in BackupCatalog.Build(files, descriptors))
            {
                string descriptorPath = layout.BackupFile(entry.DescriptorName);
                if (await shell.ExistsAsync(descriptorPath, ct))
                {
                    await RequireOrdinaryPathAsync(ssh, descriptorPath, "-f", ct);
                    string? content = await shell.ReadTextAsync(descriptorPath, 32 * 1024, ct);
                    if (content is not null)
                    {
                        descriptors.Add(entry.DescriptorName, content);
                    }
                }
            }

            return BackupCatalog.Build(files, descriptors);
        }

        private Task BackUpNowAsync(CancellationToken ct) =>
            WithDataLockAsync(async (ssh, layout, lease, token) =>
            {
                var fs = new SshRemoteFileSystem(ssh);
                EnvSettings env = await ReadInstalledServiceAsync(ssh, layout, token);
                string version = await ReadContainerVersionAsync(ssh, token) ?? _installedVersion ??
                    throw new DeployerException(DeployerErrorCode.VersionInvalid, "no installed version");
                await RequireOrdinaryPathAsync(ssh, layout.DatabaseFile, "-f", token);

                var service = new DbBackupService(ssh, new NasShell(ssh, layout, _caps), fs, layout, new DockerCommands(_caps),
                    env.PrintworkUid, env.PrintworkGid, () => DateTime.UtcNow, _nasUser ?? "deployer", new HostSqliteCommands(_caps));
                string? saved = await service.BackUpAsync(version, env.DeploymentId, "printwork-server:" + version, BackupReason.Manual, token);
                if (saved is null)
                {
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "no database was backed up");
                }

                await WriteDataLogAsync(ssh, layout, "backup-succeeded");
                try
                {
                    IReadOnlyList<BackupEntry> entries = await ListBackupsAsync(token);
                    BackupEntry[] expired = BackupCatalog.PlanRetention(entries, DefaultBackupRetention)
                        .Where(entry => entry.Name != saved).ToArray();
                    if (expired.Length > 0)
                    {
                        BackupEntry fresh = entries.Single(entry => entry.Name == saved && entry.IsVerified);
                        await VerifyBackupFileAsync(ssh, layout, fresh, token);
                        await lease.RenewAsync(token);
                        await RemoveBackupFilesAsync(ssh, layout, expired.SelectMany(entry => new[] { entry.DescriptorName, entry.Name }), token);
                        await WriteDataLogAsync(ssh, layout, "backup-retention-succeeded");
                    }
                }
                catch (Exception ex) when (ex is DeployerException || ex is OperationCanceledException || ex is InvalidOperationException)
                {
                    await WriteDataLogAsync(ssh, layout, "backup-retention-incomplete");
                    DataFeedback = LocExtension.Get("BackupRetentionIncomplete");
                }
            }, ct);

        public Task VerifyBackupAsync(BackupEntry? selected) => RunAdminActionAsync(async ct =>
        {
            DataFeedback = string.Empty;
            if (selected is null)
            {
                DataFeedback = LocExtension.Get("BackupSelect");
                return;
            }

            await WithDataLockAsync(async (ssh, layout, lease, token) =>
            {
                BackupEntry entry = (await ListBackupsAsync(token)).SingleOrDefault(b => b.Name == selected.Name) ??
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the selected backup changed");
                await VerifyBackupFileAsync(ssh, layout, entry, token);
                await WriteDataLogAsync(ssh, layout, "backup-verification-succeeded");
                DataFeedback = LocExtension.Get("BackupVerified");
            }, ct);
        }, text => DataFeedback = text);

        public async Task DeleteBackupsAsync()
        {
            bool refresh = false;
            if (!CanManageBackups)
            {
                return;
            }

            string[] selected = Data.SelectedNames.ToArray();
            DeletePlan displayed = Data.PlanDeleteSelected();
            if (displayed.IsBlocked)
            {
                DataFeedback = LocExtension.Status(nameof(DeployerErrorCode.DeleteBlocked));
                return;
            }

            await RunAdminActionAsync(async ct =>
            {
                var dialog = new DangerConfirmDialog(DangerConfirmViewModel.ForDelete(displayed),
                    LocExtension.Format("DeleteBackupDetails", selected.Length)) { Owner = _window() };
                if (dialog.ShowDialog() != true)
                {
                    return;
                }

                await WithDataLockAsync(async (ssh, layout, lease, token) =>
                {
                    IReadOnlyList<BackupEntry> entries = await ListBackupsAsync(token);
                    DeletePlan fresh = DeletePlanner.PlanBackupDeletion(entries, selected);
                    fresh.EnsureAllowed();
                    if (!fresh.BackupFilesToDelete.SequenceEqual(displayed.BackupFilesToDelete, StringComparer.Ordinal))
                    {
                        throw new DeployerException(DeployerErrorCode.DeleteBlocked, "the confirmed file list changed");
                    }

                    var removing = new HashSet<string>(fresh.BackupFilesToDelete, StringComparer.Ordinal);
                    if (entries.Any(entry => removing.Contains(entry.Name) && entry.IsVerified))
                    {
                        BackupEntry retained = entries.FirstOrDefault(entry => !removing.Contains(entry.Name) && entry.IsVerified) ??
                            throw new DeployerException(DeployerErrorCode.DeleteBlocked, "no verified backup would remain");
                        await VerifyBackupFileAsync(ssh, layout, retained, token);
                    }

                    refresh = true;
                    await lease.RenewAsync(token);
                    try
                    {
                        await RemoveBackupFilesAsync(ssh, layout, fresh.BackupFilesToDelete, token);
                        await WriteDataLogAsync(ssh, layout, "backup-delete-succeeded");
                    }
                    catch (Exception)
                    {
                        await WriteDataLogAsync(ssh, layout, "backup-delete-incomplete");
                        throw;
                    }

                    DataFeedback = LocExtension.Get("DeleteSucceeded");
                }, ct);
            }, text => DataFeedback = text);

            if (refresh)
            {
                await Data.RefreshCommand.ExecuteAsync(null);
            }
        }

        private async Task RemoveBackupFilesAsync(ISshSession ssh, NasLayout layout, IEnumerable<string> names, CancellationToken ct)
        {
            var shell = new NasShell(ssh, layout, _caps);
            var paths = names.OrderByDescending(name => name.EndsWith(".json", StringComparison.Ordinal))
                .Select(layout.BackupFile).ToArray();
            foreach (string path in paths)
            {
                if (await shell.ExistsAsync(path, ct))
                {
                    await RequireOrdinaryPathAsync(ssh, path, "-f", ct);
                }
            }
            foreach (string path in paths)
            {
                await shell.RemoveFileAsync(path, ct);
            }
        }

        private async Task WriteDataLogAsync(ISshSession ssh, NasLayout layout, string code)
        {
            bool local = MakeLog().Write("INFO", code);
            using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            const string append = """
                set -eu
                dir=$1
                [ -d "$dir" ] && [ "$(readlink -f -- "$dir")" = "$dir" ]
                log=$dir/deploy.log
                [ ! -L "$log" ] && { [ ! -e "$log" ] || [ -f "$log" ]; }
                umask 077
                printf '%s operation=%s\n' "$2" "$3" >> "$log"
                """;
            try
            {
                var args = new[] { "-c", append.Replace("\r\n", "\n"), "sh", layout.DeployStateDir,
                    DateTime.UtcNow.ToString(BackupCatalog.TimeFormat, CultureInfo.InvariantCulture), code };
                await RunTextAsync(ssh, new RemoteCommand("sh", args, elevate: true), audit.Token);
            }
            catch (Exception ex) when (ex is DeployerException || ex is OperationCanceledException)
            {
                local = false;
            }
            if (!local)
            {
                string warning = LocExtension.Get("DataAuditIncomplete");
                LockFeedback = LockFeedback.Length == 0 ? warning : LockFeedback + " " + warning;
            }
        }

        private async Task VerifyBackupFileAsync(ISshSession ssh, NasLayout layout, BackupEntry entry, CancellationToken ct)
        {
            string path = layout.BackupFile(entry.Name);
            BackupDescriptor descriptor = entry.Descriptor ??
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "a backup needs a valid descriptor");
            await RequireOrdinaryPathAsync(ssh, path, "-f", ct);
            var shell = new NasShell(ssh, layout, _caps);
            if (!string.Equals(await shell.Sha256Async(path, ct), descriptor.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "backup hash mismatch");
            }

            const string sql = "PRAGMA integrity_check;";
            const string sqliteUriStart = "file:";
            var sqliteArgs = new[] { sqliteUriStart + path + "?mode=ro&immutable=1", sql };
            CommandResult result = await ssh.RunAsync(new RemoteCommand(_caps.SqlitePath, sqliteArgs, elevate: _caps.ElevateFiles), ct);
            if (result.ExitCode == 127 && _installedVersion is string version)
            {
                var docker = new DockerCommands(_caps);
                EnvSettings env = await ReadInstalledServiceAsync(ssh, layout, ct);
                var mounts = new[] { new DockerMount(layout.BackupDir, NasLayout.ContainerBackupDir, true) };
                result = await ssh.RunAsync(docker.Run("printwork-server:" + version, env.PrintworkUid, env.PrintworkGid,
                    mounts, "sqlite3", sqliteUriStart + layout.ContainerBackupFile(entry.Name) + "?mode=ro&immutable=1", sql), ct);
            }

            if (!result.Succeeded || !string.Equals(result.Stdout.Trim(), "ok", StringComparison.Ordinal))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "SQLite could not verify the backup");
            }
        }

        private async Task WithDataLockAsync(Func<ISshSession, NasLayout, DeployLockHandle, CancellationToken, Task> action, CancellationToken ct,
            NasLayout? target = null)
        {
            var ssh = NeedSsh();
            var layout = target ?? ConnectedLayout();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(20));
            LockFeedback = string.Empty;
            await RequireOrdinaryPathAsync(ssh, layout.Home, "-d", timeout.Token);
            var lockService = await MakeLockAsync(ssh, timeout.Token);
            DeployLockHandle handle = await lockService.AcquireAsync(timeout.Token);
            try
            {
                await action(ssh, layout, handle, timeout.Token);
            }
            finally
            {
                using var release = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                try
                {
                    await handle.ReleaseAsync(release.Token);
                }
                catch (Exception ex) when (ex is DeployerException || ex is OperationCanceledException)
                {
                    string warning = LocExtension.Get("LockReleaseWarning");
                    LockFeedback = LockFeedback.Length == 0 ? warning : LockFeedback + " " + warning;
                }
            }
        }

        private NasLayout ConnectedLayout()
        {
            NasLayout layout = Layout();
            if (_mode?.Mode != DeployMode.Upgrade || !MatchesConnectedLayout(layout))
            {
                throw new DeployerException(DeployerErrorCode.SettingsInvalid, "reconnect to the installed target");
            }

            return layout;
        }

        private async Task RequireOrdinaryPathAsync(ISshSession ssh, string path, string kind, CancellationToken ct)
        {
            const string test = "[ \"$1\" \"$2\" ] && [ ! -L \"$2\" ] && [ \"$(readlink -f -- \"$2\")\" = \"$2\" ]";
            var check = new RemoteCommand("sh", new[] { "-c", test, "sh", kind, path }, elevate: true);
            if (!(await ssh.RunAsync(check, ct)).Succeeded)
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "backup path is not an ordinary path");
            }
        }
    }
}
