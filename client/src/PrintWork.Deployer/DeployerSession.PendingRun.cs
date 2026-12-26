using System;
using System.Collections.Generic;
using System.Globalization;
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

        private string Actor => (_nasUser ?? "deployer") + "@" + Environment.MachineName + " (" + Environment.UserName + ")";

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
                // The owner has two minutes for each question, counted from the moment it is shown. null: nobody answered in time.
                bool? Ask(string text, IReadOnlyList<string> facts)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromMinutes(2));
                    bool confirmed = _confirm("ResolveRun", text, facts, deadline.Token);
                    return deadline.IsCancellationRequested ? null : confirmed;
                }

                DeploymentJournalRecord? run;
                try
                {
                    run = await FindUnfinishedRunAsync(ssh, layout, token);
                }
                catch (DeployerException ex) when (ex.Code == DeployerErrorCode.DeployStateLost)
                {
                    var shell = new NasShell(ssh, layout, _caps);
                    var journal = new DeploymentJournal(shell, layout);
                    IReadOnlyList<string> damaged = await journal.FindDamagedAsync(token);
                    string[] files = damaged.Count == 0 ? new[] { layout.DeployStateDir } : damaged.Select(n => layout.DeployStateDir + "/" + n).ToArray();
                    if (Ask(LocExtension.Get("ResolveRun_StateLost"), files) == true)
                    {
                        await lease.RenewAsync(token);
                        await shell.MakeStateDirectoryAsync(token);
                        await journal.SetAsideDamagedAsync(damaged, DateTime.UtcNow, token);
                        await WriteDataLogAsync(ssh, layout, "deploy-state-recreated files=" + string.Join(",", files));
                        await FinishResolveAsync(ssh, layout, LocExtension.Get("StateRecreated"), token);
                    }

                    return;
                }

                if (run is null)
                {
                    SavePendingRun(Connect.NasName, string.Empty);
                    DataFeedback = LocExtension.Get("ResolveRunNone");
                    return;
                }

                // As it is on the NAS now, under the lock: the containers are ours, and files go back to the account that is installed.
                await RequireOwnedStackAsync(ssh, layout, await ReadModeAsync(ssh, layout, token), token);
                EnvSettings owner = await ReadInstalledOwnerAsync(ssh, layout, token);
                RunRecovery recovery = MakeRecovery(ssh, layout, run, owner);
                RunInspection seen = await recovery.InspectAsync(run, Roles.Canary, token);
                string command = seen.RightsFileInvalid ? MakeRepairCommand(layout, run, owner) : string.Empty;
                string repair = LocExtension.Get(command.Length > 0 ? "RightsFileRepair" : "RightsFileRepairNoCopy");
                if (seen.RightsFileInvalid && (seen.RightsNotLoaded || seen.Way is RunResolution.ResumePrevious or RunResolution.ReturnToPrevious))
                {
                    DataFeedback = LocExtension.Get(seen.RightsNotLoaded ? "RightsFileInvalidRunning" : "RightsFileInvalid") + " " + repair;
                    RepairCommand = command;
                    return;
                }

                if (seen.RightsNotLoaded)
                {
                    DataFeedback = LocExtension.Status(nameof(DeployerErrorCode.RightsNotLoaded));
                    return;
                }

                bool? Choose(string way) => Ask(LocExtension.Format("ResolveRun_" + way, run.PreviousVersion ?? string.Empty, run.TargetVersion), DescribeRun(run, seen, (repair + "\n" + command).TrimEnd()).ToArray());
                bool? answer = Choose(seen.Way.ToString());
                if (answer == false && seen.Alternative is RunResolution other)
                {
                    seen.Way = other;
                    answer = Choose("ReturnInstead");
                }

                if (answer != true)
                {
                    return;
                }

                await lease.RenewAsync(token);
                try
                {
                    await recovery.ResolveAsync(run, seen, Actor, lease.RenewAsync, token);
                }
                catch (DeployerException)
                {
                    // The run is still open, but no longer as the banner says: the old server may run again, with rights nobody has seen yet.
                    await RefreshPendingRunAsync(ssh, layout, Connect.NasName, token);
                    throw;
                }

                await WriteDataLogAsync(ssh, layout, "run-resolved" + (seen.RightsNotReported ? " rights-in-use=not-reported" : string.Empty));
                string done = seen.Way == RunResolution.KeepNewVersion || seen.Way == RunResolution.RetryInstall
                    ? LocExtension.Format("ResolveRunDone_" + seen.Way, run.TargetVersion) : LocExtension.Get("ResolveRunDone");

                // Again, because an old version that was down could not be asked before the question was shown.
                await FinishResolveAsync(ssh, layout, done + (seen.RightsNotReported ? " " + LocExtension.Get("RightsNotReported") : string.Empty), token);
            }, ct, target);
        }, text => DataFeedback = text);

        // What this session read from the NAS may be out of date now, so the next step is a new connection.
        private async Task FinishResolveAsync(ISshSession ssh, NasLayout layout, string done, CancellationToken ct)
        {
            _rollback = null;
            _mode = null;
            Package.Reset();
            await RefreshPendingRunAsync(ssh, layout, Connect.NasName, ct);
            DataFeedback = done;
        }

        private async Task<DeploymentJournalRecord?> FindUnfinishedRunAsync(ISshSession ssh, NasLayout layout, CancellationToken ct) =>
            (await new DeploymentJournal(new NasShell(ssh, layout, _caps), layout).FindIncompleteJournalsAsync(ct)).FirstOrDefault();

        private RunRecovery MakeRecovery(ISshSession ssh, NasLayout layout, DeploymentJournalRecord run, EnvSettings env) =>
            new RunRecovery(ssh, new SshRemoteFileSystem(ssh), MakeProbe(ssh, run, env), _caps, layout,
                new DeployOperationsOptions { Env = env, CreatedBy = _nasUser ?? "deployer", Delay = PollDelay });

        // The fields of the Advanced tab can be edited without being installed. They only count while nothing is installed yet.
        private async Task<EnvSettings> ReadInstalledOwnerAsync(ISshSession ssh, NasLayout layout, CancellationToken ct)
        {
            Dictionary<string, string> installed = await ReadTargetEnvAsync(ssh, layout, ct);
            EnvSettings env = Advanced.Settings.Clone();
            env.PrintworkUid = ParseId(installed.TryGetValue("PRINTWORK_UID", out string? uid) ? uid : null, env.PrintworkUid);
            env.PrintworkGid = ParseId(installed.TryGetValue("PRINTWORK_GID", out string? gid) ? gid : null, env.PrintworkGid);
            env.PublicListenAddr = installed.TryGetValue("PUBLIC_LISTEN_ADDR", out string? listen) ? listen : env.PublicListenAddr;
            return env;
        }

        private RunProbe MakeProbe(ISshSession ssh, DeploymentJournalRecord run, EnvSettings env) =>
            new RunProbe(ssh, _probeHttp, OfficeProbeAddress(env), null, null, run.DeploymentId,
                run.StartRequested ? run.TargetVersion : run.PreviousVersion ?? run.TargetVersion);

        // null: nobody can work with it.
        private async Task<HealthSnapshot?> ReadServingAsync(ISshSession ssh, DeploymentJournalRecord run, CancellationToken ct)
        {
            try
            {
                HealthSnapshot health = await MakeProbe(ssh, run, Advanced.Settings).GetHealthAsync(NetworkZone.OfficeLan, ct);
                return health.DbOk ? health : null;
            }
            catch (DeployerException)
            {
                return null;
            }
        }

        // Gets a missing or broken role-mapping.json back; empty when the run saved no copy. The copy of P3 is root's, so File Station cannot reach it.
        private static string MakeRepairCommand(NasLayout layout, DeploymentJournalRecord run, EnvSettings owner) =>
            run.Mode == "Upgrade" && run.SnapshotFolder is string stamp
                ? "sudo install -T -m 0640 -o " + owner.PrintworkUid.ToString(CultureInfo.InvariantCulture)
                    + " -g " + owner.PrintworkGid.ToString(CultureInfo.InvariantCulture) + " " + layout.StateFolder(stamp) + "/role-mapping.json " + layout.RoleMappingFile
                : string.Empty;

        /// <summary>The lines under the question: what the owner decides on first, what only support needs last.</summary>
        internal static IEnumerable<string> DescribeRun(DeploymentJournalRecord run, RunInspection seen, string repair)
        {
            if (run.KeptDatabase is string kept)
            {
                yield return LocExtension.Format("RunKeptDatabase", kept);
            }

            if (seen.Way == RunResolution.ReturnToPrevious &&
                DateTime.TryParseExact(run.SnapshotFolder, BackupCatalog.TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTime taken))
            {
                yield return LocExtension.Format("RunBackupTime", taken);
            }

            if (seen.LoginCode is string refused)
            {
                yield return LocExtension.Format("LoginRefused", refused);
            }
            else if (seen.Way == RunResolution.KeepNewVersion && !seen.LoginProven)
            {
                yield return LocExtension.Get("LoginNotRepeated");
            }

            if (seen.Way == RunResolution.KeepNewVersion && seen.Alternative is not null)
            {
                yield return LocExtension.Get("ReturnHint");
            }

            if (seen.ConfigurationLost)
            {
                yield return LocExtension.Get("ConfigurationLost");
            }

            if (seen.Way != RunResolution.NothingInstalled)
            {
                if (seen.Rights is null)
                {
                    yield return seen.RightsFileInvalid ? LocExtension.Get("RightsFileInvalid") + " " + repair : LocExtension.Get("RightsNotCompared");
                }
                else
                {
                    yield return LocExtension.Get(seen.Rights.Count == 0 ? "RightsSame" : "RightsHeading");
                    foreach (RoleMappingDifference d in seen.Rights)
                    {
                        yield return DescribeRight(d);
                    }
                }

                if (seen.RightsNotReported)
                {
                    yield return LocExtension.Get("RightsNotReported");
                }

                yield return string.Empty;
            }

            string none = LocExtension.Get("RunNoBackup");
            yield return LocExtension.Get("RunTechnical");
            yield return LocExtension.Format("RunId", run.RunId);
            yield return LocExtension.Format("RunPhase", run.CompletedPhase == "None" ? "P2" : run.CompletedPhase);
            yield return LocExtension.Format("RunBackup", run.BackupId ?? none);
            yield return LocExtension.Format("RunRevision", seen.RoleMappingRevision ?? none);
            if (run.Failure is string failure)
            {
                yield return LocExtension.Format("RunFailure", failure);
            }
        }

        private static string DescribeRight(RoleMappingDifference d) => LocExtension.Format("RightsDifference",
            new string(d.Name.Where(c => !char.IsControl(c)).ToArray()), RoleLabel(d.Before), RoleLabel(d.Now));

        private static string RoleLabel(PrintWorkRole? role) => LocExtension.Get(role?.ToString() ?? "NoRole");

        /// <summary>Reads the open run from the NAS, which knows better than this PC, and keeps or clears the warning.</summary>
        private async Task RefreshPendingRunAsync(ISshSession ssh, NasLayout layout, string nas, CancellationToken ct)
        {
            DeploymentJournalRecord? run;
            try
            {
                run = await FindUnfinishedRunAsync(ssh, layout, ct);
            }
            catch (DeployerException ex) when (ex.Code is DeployerErrorCode.DeployStateLost or DeployerErrorCode.DeployStateNewer)
            {
                SavePendingRun(nas, LocExtension.Status(ex.Code.ToString()));
                return;
            }
            catch (DeployerException)
            {
                // What cannot be read proves nothing: an earlier warning stays, and without one the owner learns that nothing is known.
                if (!HasPendingRun)
                {
                    SavePendingRun(nas, LocExtension.Format("PendingRunUnread", nas));
                }

                return;
            }

            if (run is null)
            {
                SavePendingRun(nas, string.Empty);
                return;
            }

            HealthSnapshot? serving = await ReadServingAsync(ssh, run, ct);
            string text = LocExtension.Format(serving is null ? "PendingRunDown" : "PendingRun", run.TargetVersion, nas);
            try
            {
                text += await DescribeRightsStateAsync(MakeRecovery(ssh, layout, run, Advanced.Settings), run, serving, ct);
            }
            catch (DeployerException)
            {
                // The open run is the message. That its rights could not be read must not keep anybody from connecting.
                text += " " + LocExtension.Get("RightsNotCompared");
            }

            if (serving is { RoleMappingLoaded: null })
            {
                text += " " + LocExtension.Get("RightsNotReported");
            }

            SavePendingRun(nas, text);
        }

        // What the owner has to know about rights now, with a leading blank; empty when there is nothing.
        private static async Task<string> DescribeRightsStateAsync(RunRecovery recovery, DeploymentJournalRecord run, HealthSnapshot? serving, CancellationToken ct)
        {
            string? inFile = (await recovery.ReadRoleMappingAsync(ct)).Rights;
            if (serving is null)
            {
                return run.PreviousVersion is not null && inFile is null ? " " + LocExtension.Get("RightsFileInvalid") : string.Empty;
            }

            if (inFile is null || serving.HasOtherRights(inFile))
            {
                return " " + LocExtension.Get(inFile is null ? "RightsFileInvalidRunning" : "PendingRunRightsNotLoaded");
            }

            if (!run.StartRequested && (run.RoleMappingHash is null || run.RoleMappingHash == inFile))
            {
                return string.Empty;
            }

            IReadOnlyList<RoleMappingDifference>? rights = await recovery.CompareRightsAsync(run, ct);
            if (rights is null)
            {
                return " " + LocExtension.Get("RightsNotCompared");
            }

            string more = rights.Count > MaxListedDifferences ? LocExtension.Format("RightsMore", rights.Count - MaxListedDifferences) : string.Empty;
            return rights.Count == 0 ? string.Empty
                : " " + LocExtension.Format("PendingRunRights", string.Join("; ", rights.Take(MaxListedDifferences).Select(DescribeRight)) + more);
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
