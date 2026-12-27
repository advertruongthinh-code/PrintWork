using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Nas;
using PrintWork.Deployer.Remote.Ssh;
using PrintWork.Deployer.Resources;

namespace PrintWork.Deployer
{
    public sealed partial class DeployerSession
    {
        private RollbackTarget? _rollback;
        private string _rollbackFeedback = string.Empty;

        /// <summary>The confirmation and the UI thread; a test has neither a window nor an Application.</summary>
        internal Func<bool>? ConfirmRollback { get; set; }
        internal Func<Action, Task> OnUiThread { get; set; } = action => Application.Current.Dispatcher.InvokeAsync(action).Task;

        public bool CanRollback => _rollback is not null && CanEditOptions && Connect.IsConnected;
        public string RollbackFeedback { get => _rollbackFeedback; private set => SetProperty(ref _rollbackFeedback, value); }

        private async Task RecordRollbackTargetAsync(DeployOperations operations, DeployRequest request, DeployResult result,
            ISshSession ssh, NasLayout layout, CancellationToken ct)
        {
            RollbackTarget? target = null;
            string feedback = string.Empty;
            if (request.Mode == DeployMode.Upgrade && operations.LastSnapshot is DeploySnapshot snapshot &&
                (result.Succeeded || result.Outcome == DeployOutcome.KeptNewVersion) &&
                request.InstalledVersion is string previous && request.DeploymentId is string id)
            {
                try
                {
                    string fingerprint = await FingerprintStackAsync(ssh, layout, ct);
                    target = new RollbackTarget(snapshot, previous, request.TargetVersion, id, fingerprint);
                }
                catch (Exception ex) when (ex is DeployerException || ex is OperationCanceledException)
                {
                    feedback = LocExtension.Get("RollbackUnavailable");
                }
            }

            await OnUiThread(() =>
            {
                _rollback = target;
                RollbackFeedback = feedback;
                OnPropertyChanged(nameof(CanRollback));
            });
        }

        public Task RollbackAsync() => RunAdminActionAsync(async ct =>
        {
            RollbackTarget prior = _rollback ?? throw new DeployerException(DeployerErrorCode.StepFailed, "no deployment rollback is available");
            if (!(ConfirmRollback?.Invoke() ?? MessageBox.Show(_window(), LocExtension.Format("RollbackConfirm", prior.Version), LocExtension.Get("Rollback"),
                    MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) == MessageBoxResult.OK))
            {
                return;
            }

            await WithDataLockAsync(async (ssh, layout, lease, token) =>
            {
                var shell = new NasShell(ssh, layout, _caps);
                if (await ReadContainerVersionAsync(ssh, token) != prior.CurrentVersion ||
                    await FingerprintStackAsync(ssh, layout, token) != prior.CurrentFingerprint)
                {
                    throw new DeployerException(DeployerErrorCode.ConfigInvalid, "the deployed stack changed since the snapshot");
                }

                var docker = new DockerCommands(_caps);
                await RunTextAsync(ssh, docker.ImageExists("printwork-server:" + prior.Version), token);
                EnvSettings env = await ReadInstalledServiceAsync(ssh, layout, token);
                if (await FindUnfinishedRunAsync(ssh, layout, token) is not null)
                {
                    throw new DeployerException(DeployerErrorCode.UnfinishedRun, "an unfinished deployment journal exists; resolve it before rolling back");
                }

                var backups = new DbBackupService(ssh, shell, new SshRemoteFileSystem(ssh), layout, docker,
                    env.PrintworkUid, env.PrintworkGid, () => DateTime.UtcNow, _nasUser ?? "deployer", new HostSqliteCommands(_caps));
                int currentSchema = await backups.ReadSchemaVersionAsync("printwork-server:" + prior.CurrentVersion, token);
                if (prior.Snapshot.SourceSchemaVersion is int priorSchema && currentSchema > priorSchema)
                {
                    throw new DeployerException(DeployerErrorCode.RestoreBlocked, "database schema has advanced beyond the previous version; use confirmed database restore instead");
                }

                var snapshots = new SnapshotService(shell, layout, env.PrintworkUid, env.PrintworkGid, () => DateTime.UtcNow);
                DeploySnapshot recovery = await snapshots.CaptureAsync(null, token);
                try
                {
                    await lease.RenewAsync(token);
                    await ApplySnapshotAsync(ssh, shell, docker, layout, snapshots, prior.Snapshot, token);
                    await VerifyRollbackAsync(ssh, layout, prior.DeploymentId, prior.Version, token);
                    _installedVersion = prior.Version;
                    _rollback = null;
                    _mode = null;
                    Advanced.IsUpgrade = false;
                    Package.Reset();
                    await WriteDataLogAsync(ssh, layout, "rollback-succeeded");
                    RollbackFeedback = LocExtension.Format("RollbackDone", prior.Version);
                }
                catch (Exception)
                {
                    using var restore = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                    try
                    {
                        await lease.RenewAsync(restore.Token);
                        await ApplySnapshotAsync(ssh, shell, docker, layout, snapshots, recovery, restore.Token);
                        await VerifyRollbackAsync(ssh, layout, prior.DeploymentId, prior.CurrentVersion, restore.Token);
                        await WriteDataLogAsync(ssh, layout, "rollback-recovered");
                    }
                    catch (Exception)
                    {
                        _rollback = null;
                        await WriteDataLogAsync(ssh, layout, "rollback-recovery-failed");
                        throw new DeployerException(DeployerErrorCode.StepFailed, "manual rollback recovery needs attention");
                    }

                    throw;
                }
            }, ct);
        }, text => RollbackFeedback = text);

        private async Task<string> FingerprintStackAsync(ISshSession ssh, NasLayout layout, CancellationToken ct)
        {
            var mode = VersionPolicy.DecideMode(true, true, false);
            var containers = await RequireOwnedStackAsync(ssh, layout, mode, ct);
            var fields = new List<string>(containers.OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => entry.Key + "=" + entry.Value));
            var shell = new NasShell(ssh, layout, _caps);
            foreach (string file in new[] { layout.EnvFile, layout.ComposeFile, layout.ComposeProductionFile,
                layout.RoleMappingFile, layout.ReleaseManifestFile })
            {
                if (!await shell.ExistsAsync(file, ct))
                {
                    fields.Add("missing");
                    continue;
                }

                await RequireOrdinaryPathAsync(ssh, file, "-f", ct);
                fields.Add(await shell.Sha256Async(file, ct));
            }

            return string.Join("|", fields);
        }

        private static async Task ApplySnapshotAsync(ISshSession ssh, NasShell shell, DockerCommands docker,
            NasLayout layout, SnapshotService snapshots, DeploySnapshot snapshot, CancellationToken ct)
        {
            await snapshots.RestoreConfigAsync(snapshot, roleMappingWrittenThisRun: false, ct);
            await snapshots.RestoreReleaseManifestAsync(snapshot, ct);
            await StartCurrentComposeAsync(ssh, shell, docker, layout, ct);
        }

        private static async Task StartCurrentComposeAsync(ISshSession ssh, NasShell shell, DockerCommands docker,
            NasLayout layout, CancellationToken ct)
        {
            bool overlay = await shell.ExistsAsync(layout.ComposeProductionFile, ct);
            bool tunnel = await shell.EnvHasValueAsync(layout.EnvFile, "CLOUDFLARE_TUNNEL_TOKEN", ct);
            var compose = overlay ? layout.ComposeFiles : new[] { layout.ComposeFile };
            await RunTextAsync(ssh, docker.ComposeConfigQuiet(compose, layout.EnvFile, tunnel ? NasLayout.ComposeProfile : null), ct);
            await RunTextAsync(ssh, docker.ComposeUp(compose, layout.EnvFile, tunnel ? NasLayout.ComposeProfile : null), ct);
        }

        private async Task VerifyRollbackAsync(ISshSession ssh, NasLayout layout, string deploymentId, string version, CancellationToken ct)
        {
            var fields = await ReadInstalledServiceAsync(ssh, layout, ct);
            Uri loopback = OfficeProbeAddress(fields);
            var probe = new RunProbe(ssh, _probeHttp, loopback, null, null, deploymentId, version);
            for (int attempt = 0; attempt < 15; attempt++)
            {
                try
                {
                    HealthSnapshot health = await probe.GetHealthAsync(NetworkZone.OfficeLan, ct);
                    if (health.DbOk && health.ManifestOk && health.DeploymentId == deploymentId && health.Version == version)
                    {
                        return;
                    }
                }
                catch (DeployerException)
                {
                    // The container may still be starting.
                }

                await PollDelay(TimeSpan.FromSeconds(2), ct);
            }

            throw new DeployerException(DeployerErrorCode.HealthCheckFailed, "the restored server did not pass health");
        }

        private static Uri OfficeProbeAddress(EnvSettings env)
        {
            if (!Uri.TryCreate("http://" + env.PublicListenAddr + "/", UriKind.Absolute, out Uri? loopback) ||
                loopback.Host != "127.0.0.1" || loopback.AbsolutePath != "/" || loopback.UserInfo.Length != 0 ||
                loopback.Query.Length != 0 || loopback.Fragment.Length != 0)
            {
                throw new DeployerException(DeployerErrorCode.ConfigInvalid, "the installed office listener isn't loopback");
            }

            return loopback;
        }

        private sealed class RollbackTarget
        {
            public RollbackTarget(DeploySnapshot snapshot, string version, string currentVersion, string deploymentId, string fingerprint)
            {
                Snapshot = snapshot;
                Version = version;
                CurrentVersion = currentVersion;
                DeploymentId = deploymentId;
                CurrentFingerprint = fingerprint;
            }

            public DeploySnapshot Snapshot { get; }
            public string Version { get; }
            public string CurrentVersion { get; }
            public string DeploymentId { get; }
            public string CurrentFingerprint { get; }
        }
    }
}
