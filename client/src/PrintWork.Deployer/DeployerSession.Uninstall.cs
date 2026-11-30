using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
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
        private readonly DateTime _sessionStartedUtc = DateTime.UtcNow;

        public Task UninstallAsync(bool wipeDatabase) => RunAdminActionAsync(async ct =>
        {
            if (_mode?.Mode != DeployMode.Upgrade || (wipeDatabase && !HighRiskEnabled))
            {
                throw new DeployerException(DeployerErrorCode.DeleteBlocked, "no installed PrintWork target");
            }

            if (MessageBox.Show(_window(), LocExtension.Get("UninstallPause"), LocExtension.Get("Uninstall"),
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            {
                return;
            }

            await WithDataLockAsync(async (ssh, layout, lease, token) =>
            {
                var mode = VersionPolicy.DecideMode(true, true, false);
                var installed = await RequireOwnedStackAsync(ssh, layout, mode, token);
                if (ModeChanged(await ReadModeAsync(ssh, layout, token), mode))
                {
                    throw new DeployerException(DeployerErrorCode.DeleteBlocked, "the install changed; reconnect");
                }

                var docker = new DockerCommands(_caps);
                var shell = new NasShell(ssh, layout, _caps);
                EnvSettings env = await ReadInstalledServiceAsync(ssh, layout, token);
                string version = await ReadContainerVersionAsync(ssh, token) ??
                    throw new DeployerException(DeployerErrorCode.DeleteBlocked, "no installed server container");
                if (version != _installedVersion || version != env.AppVersion || env.DeploymentId != DeploymentId)
                {
                    throw new DeployerException(DeployerErrorCode.DeleteBlocked, "the installed identity changed");
                }

                await RequireOrdinaryPathAsync(ssh, layout.EnvFile, "-f", token);
                await RequireOrdinaryPathAsync(ssh, layout.ComposeFile, "-f", token);
                await RequireOrdinaryPathAsync(ssh, layout.DatabaseFile, "-f", token);
                bool production = await shell.ExistsAsync(layout.ComposeProductionFile, token);
                if (production)
                {
                    await RequireOrdinaryPathAsync(ssh, layout.ComposeProductionFile, "-f", token);
                }

                string image = "printwork-server:" + version;
                var files = new SshRemoteFileSystem(ssh);
                var backups = new DbBackupService(ssh, shell, files, layout, docker, env.PrintworkUid, env.PrintworkGid,
                    () => DateTime.UtcNow, _nasUser ?? "deployer", new HostSqliteCommands(_caps));
                bool restart = await backups.IsServerRunningAsync(token);
                string serverId = installed.TryGetValue(_caps.ContainerName, out string? exactId) ? exactId :
                    throw new DeployerException(DeployerErrorCode.DeleteBlocked, "the server container ID was not verified");
                bool removing = false;
                try
                {
                    if (restart)
                    {
                        await lease.RenewAsync(token);
                        var stop = new RemoteCommand(_caps.DockerPath, new[] { "stop", serverId }, elevate: _caps.ElevateDocker);
                        await RunTextAsync(ssh, stop, token);
                    }

                    string? backupName = await backups.BackUpAsync(version, env.DeploymentId, image, BackupReason.PreDelete, token);
                    if (backupName is null)
                    {
                        throw new DeployerException(DeployerErrorCode.BackupInvalid, "could not create a pre-delete backup");
                    }

                    BackupEntry verified = (await ListBackupsAsync(token)).SingleOrDefault(entry => entry.Name == backupName) ??
                        throw new DeployerException(DeployerErrorCode.BackupInvalid, "pre-delete backup not found");
                    await VerifyBackupFileAsync(ssh, layout, verified, token);
                    DeletePlan plan = wipeDatabase
                        ? DeletePlanner.PlanWipeDatabase(new[] { verified }, _sessionStartedUtc, Connect.NasName)
                        : DeletePlanner.PlanUninstall(new[] { verified }, Connect.NasName);
                    plan.EnsureAllowed();

                    var mount = new[] { new DockerMount(layout.BackupDir, NasLayout.ContainerBackupDir, true) };
                    string count = await RunTextAsync(ssh, docker.Run(image, env.PrintworkUid, env.PrintworkGid, mount,
                        "sqlite3", "file:" + layout.ContainerBackupFile(verified.Name) + "?mode=ro&immutable=1",
                        "SELECT (SELECT count(*) FROM sessions WHERE revoked_at IS NULL AND expires_at > CAST(strftime('%s','now') AS INTEGER)*1000)," +
                        "(SELECT count(*) FROM orders WHERE status = 'pending' AND deleted_at IS NULL);"), token);
                    string[] counts = count.Trim().Split('|');
                    if (counts.Length != 2 || counts.Any(value => !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _)))
                    {
                        throw new DeployerException(DeployerErrorCode.BackupInvalid, "workload counts are unavailable");
                    }

                    var dialog = new DangerConfirmDialog(DangerConfirmViewModel.ForDelete(plan),
                        LocExtension.Format(wipeDatabase ? "WipeDetails" : "UninstallDetails", counts[0], counts[1])) { Owner = _window() };
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromMinutes(2));
                    using CancellationTokenRegistration close = deadline.Token.Register(() =>
                        dialog.Dispatcher.BeginInvoke(new Action(() => { if (dialog.IsVisible) dialog.Close(); })));
                    if (dialog.ShowDialog() != true || deadline.IsCancellationRequested)
                    {
                        return;
                    }

                    token.ThrowIfCancellationRequested();
                    await lease.RenewAsync(token);
                    var reviewing = await RequireOwnedStackAsync(ssh, layout, mode, token);
                    if (reviewing.Count != installed.Count || installed.Any(entry =>
                        !reviewing.TryGetValue(entry.Key, out string? id) || id != entry.Value))
                    {
                        throw new DeployerException(DeployerErrorCode.DeleteBlocked, "the selected stack changed during confirmation");
                    }
                    var snapshots = new SnapshotService(shell, layout, env.PrintworkUid, env.PrintworkGid, () => DateTime.UtcNow);
                    await snapshots.CaptureAsync(verified.Name, token);

                    removing = true;
                    foreach (string name in new[] { "printwork-cloudflared", "printwork-thumbs", "printwork-server" })
                    {
                        if (installed.TryGetValue(name, out string? id))
                        {
                            await RunTextAsync(ssh, docker.RemoveContainer(id), token);
                        }
                    }

                    string stamp = DateTime.UtcNow.ToString(BackupCatalog.TimeFormat, CultureInfo.InvariantCulture);
                    if (await shell.ExistsAsync(layout.ThumbsCacheDir, token))
                    {
                        await RequireOrdinaryPathAsync(ssh, layout.ThumbsCacheDir, "-d", token);
                        await shell.MakeDirectoryAsync(layout.TmpDir, "0700", env.PrintworkUid, env.PrintworkGid, token);
                        await RequireOrdinaryPathAsync(ssh, layout.TmpDir, "-d", token);
                        string cache = layout.TmpFolder(stamp);
                        if (await shell.ExistsAsync(cache, token))
                        {
                            throw new DeployerException(DeployerErrorCode.DeleteBlocked, "a run folder is already in use");
                        }

                        await shell.MoveAsync(layout.ThumbsCacheDir, cache, token);
                        await shell.RemoveRunFolderAsync(cache, token);
                    }

                    await shell.RemoveFileAsync(layout.ComposeProductionFile, token);
                    await shell.RemoveFileAsync(layout.ComposeFile, token);
                    await shell.RemoveFileAsync(layout.EnvFile, token);

                    foreach (string tag in new[] { "printwork-thumbs:" + version, image })
                    {
                        if ((await ssh.RunAsync(docker.ImageExists(tag), token)).Succeeded)
                        {
                            await RunTextAsync(ssh, docker.RemoveImage(tag), token);
                        }
                    }

                    if (wipeDatabase)
                    {
                        await lease.RenewAsync(token);
                        foreach (string path in new[] { layout.DatabaseFile + "-wal", layout.DatabaseFile + "-shm", layout.DatabaseFile })
                        {
                            if (await shell.ExistsAsync(path, token))
                            {
                                await RequireOrdinaryPathAsync(ssh, path, "-f", token);
                                await shell.RemoveFileAsync(path, token);
                            }
                        }
                    }

                    await WriteDataLogAsync(ssh, layout, wipeDatabase ? "database-wipe-succeeded" : "uninstall-succeeded");
                    DataFeedback = LocExtension.Get(wipeDatabase ? "WipeDone" : "UninstallDone");
                    Package.Reset();
                    _mode = null;
                    Advanced.IsUpgrade = false;
                }
                catch (Exception) when (removing)
                {
                    await WriteDataLogAsync(ssh, layout, wipeDatabase ? "database-wipe-partial" : "uninstall-partial");
                    throw new DeployerException(DeployerErrorCode.DeleteBlocked, "removal may be partial; check the pre-delete backup");
                }
                finally
                {
                    if (restart && !removing)
                    {
                        using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                        await lease.RenewAsync(recovery.Token);
                        var start = new RemoteCommand(_caps.DockerPath, new[] { "start", serverId }, elevate: _caps.ElevateDocker);
                        await RunTextAsync(ssh, start, recovery.Token);
                    }
                }
            }, ct);
        }, text => DataFeedback = text);

    }
}
