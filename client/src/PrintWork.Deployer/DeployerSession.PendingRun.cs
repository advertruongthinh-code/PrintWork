using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Nas;
using PrintWork.Deployer.Remote.Ssh;
using PrintWork.Deployer.Resources;

namespace PrintWork.Deployer
{
    /// <summary>A run that ended without a result: the warning that stays until the owner closes it, and the action that closes it.</summary>
    public sealed partial class DeployerSession
    {
        private const int MaxListedDifferences = 10;
        private string _pendingRunWarning = string.Empty;

        /// <summary>Empty when no run is open. Kept on this PC too, so it shows as soon as the Deployer opens, before any connection.</summary>
        public string PendingRunWarning
        {
            get => _pendingRunWarning;
            internal set
            {
                if (SetProperty(ref _pendingRunWarning, value))
                {
                    OnPropertyChanged(nameof(HasPendingRun));
                }
            }
        }

        public bool HasPendingRun => _pendingRunWarning.Length > 0;

        // First line: the NAS it belongs to. The rest: the text that was shown.
        private string PendingRunFile => Path.Combine(_folder, "pending-run.txt");

        private string Actor => (_nasUser ?? "deployer") + "@" + Environment.MachineName;

        public Task ResolveRunAsync() => RunAdminActionAsync(async ct =>
        {
            NasLayout target = Layout();
            if (!MatchesConnectedLayout(target))
            {
                throw new DeployerException(DeployerErrorCode.SettingsInvalid, "reconnect to the installed target");
            }

            // Not ConnectedLayout: a first install that stopped halfway is still in Bootstrap mode and has to be closed too.
            await WithDataLockAsync(async (ssh, layout, lease, token) =>
            {
                DeploymentJournalRecord? run = await FindUnfinishedRunAsync(ssh, layout, token);
                if (run is null)
                {
                    SavePendingRun(Connect.NasName, string.Empty);
                    DataFeedback = LocExtension.Get("ResolveRunNone");
                    return;
                }

                RunRecovery recovery = MakeRecovery(ssh, layout, run);
                RunResolution way = await recovery.InspectAsync(run, token);
                if (way == RunResolution.RestoreNeeded)
                {
                    DataFeedback = LocExtension.Get("ResolveRunRestoreNeeded");
                    return;
                }

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromMinutes(2));
                string[] facts = DescribeRun(run).Concat(await DescribeRightsAsync(ssh, layout, run, token)).ToArray();
                if (!_confirm("ResolveRun", LocExtension.Format("ResolveRun_" + way, run.PreviousVersion ?? string.Empty, run.TargetVersion), facts, deadline.Token))
                {
                    return;
                }

                await lease.RenewAsync(token);
                await recovery.ResolveAsync(run, way, Actor, token);
                await WriteDataLogAsync(ssh, layout, "run-resolved");
                await RefreshPendingRunAsync(ssh, layout, Connect.NasName, token);
                DataFeedback = LocExtension.Get("ResolveRunDone");
            }, ct, target);
        }, text => DataFeedback = text);

        private async Task<DeploymentJournalRecord?> FindUnfinishedRunAsync(ISshSession ssh, NasLayout layout, CancellationToken ct) =>
            (await new DeploymentJournal(new NasShell(ssh, layout, _caps), layout).FindIncompleteJournalsAsync(ct)).FirstOrDefault();

        private RunRecovery MakeRecovery(ISshSession ssh, NasLayout layout, DeploymentJournalRecord run)
        {
            EnvSettings env = Advanced.Settings.Clone();
            string version = run.StartRequested ? run.TargetVersion : run.PreviousVersion ?? run.TargetVersion;
            var probe = new RunProbe(ssh, _probeHttp, OfficeProbeAddress(env), null, null, run.DeploymentId, version);
            return new RunRecovery(ssh, new SshRemoteFileSystem(ssh), probe, _caps, layout,
                new DeployOperationsOptions { Env = env, CreatedBy = _nasUser ?? "deployer" });
        }

        private static IEnumerable<string> DescribeRun(DeploymentJournalRecord run)
        {
            yield return LocExtension.Format("RunId", run.RunId);
            yield return LocExtension.Format("RunPhase", run.CompletedPhase == "None" ? "P2" : run.CompletedPhase);
            yield return LocExtension.Format("RunBackup", run.BackupId ?? LocExtension.Get("RunNoBackup"));
            yield return LocExtension.Format("RunRevision", run.RoleMappingRevision ?? LocExtension.Get("RunNoBackup"));
        }

        private async Task<IReadOnlyList<string>> DescribeRightsAsync(ISshSession ssh, NasLayout layout, DeploymentJournalRecord run, CancellationToken ct)
        {
            if (!run.StartRequested || run.SnapshotFolder is null)
            {
                return Array.Empty<string>();
            }

            try
            {
                var snapshots = new SnapshotService(new NasShell(ssh, layout, _caps), layout, Advanced.Settings.PrintworkUid,
                    Advanced.Settings.PrintworkGid, () => DateTime.UtcNow);
                return (await snapshots.CompareRightsAsync(run.SnapshotFolder, ct)).Select(d =>
                    LocExtension.Format("RightsDifference", new string(d.Name.Where(c => !char.IsControl(c)).ToArray()), RoleLabel(d.Before), RoleLabel(d.Now))).ToArray();
            }
            catch (DeployerException)
            {
                return new[] { LocExtension.Get("RightsNotCompared") };
            }
        }

        private static string RoleLabel(PrintWorkRole? role) => LocExtension.Get(role?.ToString() ?? "NoRole");

        /// <summary>Reads the open run from the NAS, which knows better than this PC, and keeps or clears the warning.</summary>
        private async Task RefreshPendingRunAsync(ISshSession ssh, NasLayout layout, string nas, CancellationToken ct)
        {
            DeploymentJournalRecord? run;
            try
            {
                run = await FindUnfinishedRunAsync(ssh, layout, ct);
            }
            catch (DeployerException)
            {
                // What cannot be read proves nothing: an earlier warning stays.
                return;
            }

            if (run is null)
            {
                SavePendingRun(nas, string.Empty);
                return;
            }

            string text = LocExtension.Format("PendingRun", run.TargetVersion, nas);
            IReadOnlyList<string> rights = await DescribeRightsAsync(ssh, layout, run, ct);
            if (rights.Count > 0)
            {
                string more = rights.Count > MaxListedDifferences ? LocExtension.Format("RightsMore", rights.Count - MaxListedDifferences) : string.Empty;
                text += " " + LocExtension.Format("PendingRunRights", string.Join("; ", rights.Take(MaxListedDifferences)) + more);
            }

            SavePendingRun(nas, text);
        }

        private void LoadPendingRun()
        {
            try
            {
                if (File.Exists(PendingRunFile))
                {
                    string saved = File.ReadAllText(PendingRunFile);
                    PendingRunWarning = saved.Substring(saved.IndexOf('\n') + 1).Trim();
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // The NAS still has the open run, so the warning comes back with the next connection.
            }
        }

        // shortcut: one remembered NAS, enough while one Deployer PC serves one DS923+; key the file by NAS when there are more.
        private void SavePendingRun(string nas, string text)
        {
            try
            {
                if (text.Length > 0)
                {
                    AtomicFile.WriteAllText(PendingRunFile, nas + "\n" + text + "\n");
                }
                else if (File.Exists(PendingRunFile))
                {
                    if (!File.ReadAllText(PendingRunFile).StartsWith(nas + "\n", StringComparison.Ordinal))
                    {
                        return;
                    }

                    File.Delete(PendingRunFile);
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // The warning on screen is still right; only the copy for the next start is missing.
            }

            PendingRunWarning = text;
        }
    }
}
