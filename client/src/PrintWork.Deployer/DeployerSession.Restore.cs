using System;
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
        public Task RestoreBackupAsync(BackupEntry? selected) => RunAdminActionAsync(async ct =>
        {
            if (!HighRiskEnabled || selected is null)
            {
                throw new DeployerException(DeployerErrorCode.RestoreBlocked, "restore needs an approved, selected backup");
            }

            if (!_rolesStep.IsComplete || Roles.Canary is not CanaryAccount canary || _canaryRole is not string expectedRole)
            {
                DataFeedback = LocExtension.Get("RestoreCanaryRequired");
                return;
            }

            await WithDataLockAsync(async (ssh, layout, lease, token) =>
            {
                var mode = VersionPolicy.DecideMode(true, true, false);
                var stack = await RequireOwnedStackAsync(ssh, layout, mode, token);
                if (!stack.TryGetValue(_caps.ContainerName, out string? serverId))
                {
                    throw new DeployerException(DeployerErrorCode.RestoreBlocked, "the installed container is unavailable");
                }

                string version = await ReadContainerVersionAsync(ssh, token) ??
                    throw new DeployerException(DeployerErrorCode.RestoreBlocked, "the installed version is unavailable");
                if (version != _installedVersion)
                {
                    throw new DeployerException(DeployerErrorCode.RestoreBlocked, "the installed version changed");
                }

                var installed = await ReadTargetEnvAsync(ssh, layout, token);
                EnvSettings env = InstalledService(installed);
                if (env.DeploymentId != DeploymentId || env.AppVersion != version)
                {
                    throw new DeployerException(DeployerErrorCode.RestoreBlocked, "the installed identity changed");
                }
                Uri officeListener = OfficeProbeAddress(env);

                var shell = new NasShell(ssh, layout, _caps);
                var journal = new DeploymentJournal(ssh, shell, layout, _caps, env.PrintworkUid, env.PrintworkGid);
                if ((await journal.FindIncompleteJournalsAsync(token)).Count > 0)
                {
                    throw new DeployerException(DeployerErrorCode.RestoreBlocked, "an unfinished deployment journal exists; resolve it before restoring");
                }

                string? roleJson = await shell.ReadTextAsync(layout.RoleMappingFile, 1024 * 1024, token);
                if (roleJson is null || RoleMappingFile.Parse(roleJson).CanonicalHash() !=
                    RoleMappingFile.Parse(ConfigGenerator.GenerateRoleMapping(Roles.Entries, DateTime.UtcNow)).CanonicalHash())
                {
                    throw new DeployerException(DeployerErrorCode.RestoreBlocked, "the active role mapping differs from the validated mapping");
                }

                ManifestVerification manifest = _verifier.Verify(await ActiveSource.GetManifestJsonAsync(version, token), _store.LoadSeen());
                if (manifest.Manifest.Version != version ||
                    manifest.Manifest.FindPackage("printwork-server-" + version + ".tar.gz")?.MaxSchemaVersion is not int maxSchema)
                {
                    throw new DeployerException(DeployerErrorCode.RestoreBlocked, "no signed schema limit for the installed image");
                }
                Data.UpdateMaxSchemaVersion(maxSchema);

                BackupEntry entry = (await ListBackupsAsync(token)).SingleOrDefault(item => item.Name == selected.Name) ??
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the selected backup changed");
                if (entry.Descriptor is null || selected.Descriptor is null || entry.Descriptor.Sha256 != selected.Descriptor.Sha256 ||
                    entry.Descriptor.DeploymentId != selected.Descriptor.DeploymentId || entry.Descriptor.SchemaVersion != selected.Descriptor.SchemaVersion)
                {
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the selected backup descriptor changed");
                }
                RestorePlan plan = RestorePlanner.Plan(entry, maxSchema, Connect.NasName);
                plan.EnsureAllowed();
                await VerifyBackupFileAsync(ssh, layout, entry, token);
                string restoredId = plan.DeploymentId ??
                    throw new DeployerException(DeployerErrorCode.BackupInvalid, "the backup has no deployment identity");
                var dialog = new DangerConfirmDialog(DangerConfirmViewModel.ForRestore(plan),
                    LocExtension.Get("RestoreDetails")) { Owner = _window() };
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromMinutes(2));
                using CancellationTokenRegistration close = deadline.Token.Register(() =>
                    dialog.Dispatcher.BeginInvoke(new Action(() => { if (dialog.IsVisible) dialog.Close(); })));
                if (dialog.ShowDialog() != true || deadline.IsCancellationRequested)
                {
                    return;
                }

                await lease.RenewAsync(token);
                var docker = new DockerCommands(_caps);
                string image = "printwork-server:" + version;
                var fs = new SshRemoteFileSystem(ssh);
                var backups = new DbBackupService(ssh, shell, fs, layout, docker, env.PrintworkUid, env.PrintworkGid,
                    () => DateTime.UtcNow, _nasUser ?? "deployer", new HostSqliteCommands(_caps));
                var snapshots = new SnapshotService(shell, layout, env.PrintworkUid, env.PrintworkGid, () => DateTime.UtcNow);
                DeploySnapshot configuration = await snapshots.CaptureAsync(null, token);
                bool initiallyRunning = await backups.IsServerRunningAsync(token);
                string nonce = Guid.NewGuid().ToString("N");
                string stage = layout.DataDir + "/.restore-" + nonce + ".sqlite";
                string oldCopy = layout.DataDir + "/.before-restore-" + nonce + ".sqlite";
                bool changed = false;
                bool keepRecoveryCopy = false;
                try
                {
                    await RequireOrdinaryPathAsync(ssh, layout.DataDir, "-d", token);
                    await RequireOrdinaryPathAsync(ssh, layout.DatabaseFile, "-f", token);
                    if (!await shell.CopyAsync(layout.BackupFile(entry.Name), stage, "0600", env.PrintworkUid, env.PrintworkGid, token) ||
                        !string.Equals(await shell.Sha256Async(stage, token), entry.Descriptor!.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new DeployerException(DeployerErrorCode.BackupInvalid, "staged backup hash mismatch");
                    }

                    await PrepareRestoredDatabaseAsync(ssh, docker, layout, env, image, nonce, entry.Descriptor.SchemaVersion, restoredId, token);
                    if (initiallyRunning)
                    {
                        await RunTextAsync(ssh, new RemoteCommand(_caps.DockerPath, new[] { "stop", serverId }, elevate: _caps.ElevateDocker), token);
                    }

                    string? saved = await backups.BackUpAsync(version, env.DeploymentId, image, BackupReason.PreRestore, token);
                    BackupEntry safety = (await ListBackupsAsync(token)).SingleOrDefault(item => item.Name == saved) ??
                        throw new DeployerException(DeployerErrorCode.BackupInvalid, "could not create a pre-restore backup");
                    await VerifyBackupFileAsync(ssh, layout, safety, token);
                    if (!await shell.CopyAsync(layout.BackupFile(safety.Name), oldCopy, "0600", env.PrintworkUid, env.PrintworkGid, token) ||
                        !string.Equals(await shell.Sha256Async(oldCopy, token), safety.Descriptor!.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new DeployerException(DeployerErrorCode.BackupInvalid, "could not stage recovery copy");
                    }

                    await lease.RenewAsync(token);
                    changed = true;
                    await RemoveDatabaseSidecarsAsync(ssh, shell, layout.DatabaseFile, token);
                    await shell.ReplaceDatabaseFromStageAsync(stage, token);
                    await WriteDeploymentIdAsync(ssh, layout, restoredId, env, token);
                    await StartCurrentComposeAsync(ssh, shell, docker, layout, token);
                    await VerifyRollbackAsync(ssh, layout, restoredId, version, token);
                    var probe = new RunProbe(ssh, _probeHttp, officeListener, null, null, restoredId, version);
                    CanaryResult login = await probe.LoginCanaryAsync(canary, token);
                    if (!login.LoggedIn || login.Role != expectedRole)
                    {
                        throw new DeployerException(DeployerErrorCode.CanaryFailed, "the restored instance failed the login check");
                    }

                    Advanced.Settings.DeploymentId = restoredId;
                    _rollback = null;
                    _mode = null;
                    Package.Reset();
                    OnPropertyChanged(nameof(DeploymentId));
                    await WriteDataLogAsync(ssh, layout, "restore-succeeded");
                    DataFeedback = LocExtension.Get("RestoreDone");
                }
                catch (Exception)
                {
                    using var recovery = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                    try
                    {
                        await lease.RenewAsync(recovery.Token);
                        if (changed)
                        {
                            var installedStack = await RequireOwnedStackAsync(ssh, layout, mode, recovery.Token);
                            if (installedStack.TryGetValue(_caps.ContainerName, out string? recovering))
                            {
                                await RunTextAsync(ssh, new RemoteCommand(_caps.DockerPath, new[] { "stop", recovering },
                                    elevate: _caps.ElevateDocker), recovery.Token);
                            }

                            await RemoveDatabaseSidecarsAsync(ssh, shell, layout.DatabaseFile, recovery.Token);
                            await shell.ReplaceDatabaseFromStageAsync(oldCopy, recovery.Token);
                            await ApplySnapshotAsync(ssh, shell, docker, layout, snapshots, configuration, recovery.Token);
                            await VerifyRollbackAsync(ssh, layout, installed["DEPLOYMENT_ID"], version, recovery.Token);
                        }
                        else if (initiallyRunning)
                        {
                            await RunTextAsync(ssh, new RemoteCommand(_caps.DockerPath, new[] { "start", serverId },
                                elevate: _caps.ElevateDocker), recovery.Token);
                        }
                    }
                    catch (Exception)
                    {
                        keepRecoveryCopy = true;
                        await WriteDataLogAsync(ssh, layout, "restore-recovery-failed");
                        throw new DeployerException(DeployerErrorCode.RestoreBlocked, "restore recovery needs attention");
                    }

                    throw;
                }
                finally
                {
                    if (!keepRecoveryCopy)
                    {
                        using var clean = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        try
                        {
                            await lease.RenewAsync(clean.Token);
                            await RemoveDatabaseSidecarsAsync(ssh, shell, stage, clean.Token);
                            await shell.RemoveFileAsync(stage, clean.Token);
                            await shell.RemoveFileAsync(oldCopy, clean.Token);
                        }
                        catch (Exception ex) when (ex is DeployerException || ex is OperationCanceledException)
                        {
                            await WriteDataLogAsync(ssh, layout, "restore-temp-retained");
                            LockFeedback = LocExtension.Get("RestoreCleanupWarning");
                        }
                    }
                }
            }, ct);
        }, text => DataFeedback = text);

        private static async Task PrepareRestoredDatabaseAsync(ISshSession ssh, DockerCommands docker, NasLayout layout,
            EnvSettings env, string image, string nonce, int schema, string deploymentId, CancellationToken ct)
        {
            var mounts = new[] { new DockerMount(layout.DataDir, "/data", false) };
            string path = "/data/.restore-" + nonce + ".sqlite";
            async Task<string> Query(string sql) => (await RunTextAsync(ssh,
                docker.Run(image, env.PrintworkUid, env.PrintworkGid, mounts, "sqlite3", "-bail", path, sql), ct)).Trim();

            string actual = await Query("SELECT deployment_id FROM deployment_identity WHERE id = 1;");
            if (actual != deploymentId || await Query("PRAGMA user_version;") != schema.ToString(CultureInfo.InvariantCulture))
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "backup SQLite identity or schema mismatch");
            }

            await Query("PRAGMA journal_mode=DELETE; " + RestorePlanner.BuildRevokeAllSessionsSql(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), schema));
            if (await Query("PRAGMA integrity_check;") != "ok")
            {
                throw new DeployerException(DeployerErrorCode.BackupInvalid, "restored database did not pass integrity_check");
            }
        }

        private async Task RemoveDatabaseSidecarsAsync(ISshSession ssh, NasShell shell, string database, CancellationToken ct)
        {
            foreach (string ending in new[] { "-wal", "-shm" })
            {
                string file = database + ending;
                if (await shell.ExistsAsync(file, ct))
                {
                    await RequireOrdinaryPathAsync(ssh, file, "-f", ct);
                    await shell.RemoveFileAsync(file, ct);
                }
            }
        }

        private async Task WriteDeploymentIdAsync(ISshSession ssh, NasLayout layout, string deploymentId, EnvSettings env, CancellationToken ct)
        {
            await RequireOrdinaryPathAsync(ssh, layout.EnvFile, "-f", ct);
            const string script = "set -eu; umask 077; t=$(mktemp \"$1.pw-id.XXXXXXXX\"); trap 'rm -f -- \"$t\"' EXIT; " +
                "awk -v id=\"$2\" '/^DEPLOYMENT_ID=/{n++; print \"DEPLOYMENT_ID=\" id; next} {print} END{if(n!=1) exit 1}' \"$1\" >\"$t\"; " +
                "chown \"$3:$4\" \"$t\"; mv -f -- \"$t\" \"$1\"";
            var args = new[] { "-c", script, "sh", layout.EnvFile, deploymentId,
                env.PrintworkUid.ToString(CultureInfo.InvariantCulture), env.PrintworkGid.ToString(CultureInfo.InvariantCulture) };
            await RunTextAsync(ssh, new RemoteCommand("sh", args, elevate: true), ct);
        }
    }
}
