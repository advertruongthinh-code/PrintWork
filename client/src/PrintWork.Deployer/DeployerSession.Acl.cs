using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Nas;
using PrintWork.Deployer.Remote.Parsing;
using PrintWork.Deployer.Resources;

namespace PrintWork.Deployer
{
    public sealed partial class DeployerSession
    {
        public Task ConfirmPermissionMatrixAsync() => RunAdminActionAsync(async ct =>
        {
            RequireAclFeature();
            await WithDataLockAsync(async (ssh, layout, lease, token) =>
            {
                string[] cells = PermissionStandard.Default.Cells.Select(cell => LocExtension.Format("AclMatrixRow",
                    LocExtension.Get("PermissionSubject_" + cell.Subject),
                    LocExtension.Get("PermissionFolder_" + cell.Folder),
                    cell.Required != cell.Expected ? LocExtension.Get("AclNoWrite") : RightsLabel(cell.Expected),
                    cell.Inferred ? LocExtension.Get("PermissionInferred") : string.Empty)).ToArray();
                if (!ConfirmAclChange("AclConfirmMatrix", LocExtension.Get("AclMatrixHint"), cells))
                {
                    return;
                }

                await lease.RenewAsync(token);
                await MatrixStore(ssh, layout).ConfirmAsync(PermissionStandard.Default, token);
                Roles.SetMatrixConfirmed(true);
                RolesFeedback = LocExtension.Get("AclMatrixSaved");
            }, ct);
        }, error => RolesFeedback = error);

        public Task ApplyStandardAclAsync(PermissionFolder folder) => RunAdminActionAsync(async ct =>
        {
            RequireAclFeature();
            if (!_rolesStep.PreviewComplete)
            {
                RolesFeedback = LocExtension.Get("AclCheckFirst");
                return;
            }

            await WithDataLockAsync(async (ssh, layout, lease, token) =>
            {
                if (!await MatrixStore(ssh, layout).IsConfirmedAsync(PermissionStandard.Default, token))
                {
                    Roles.SetMatrixConfirmed(false);
                    RolesFeedback = LocExtension.Get("AclMatrixRequired");
                    return;
                }

                var (env, path) = await AclTargetAsync(ssh, layout, folder, token);
                var acl = new AclCommands(_caps);
                var adapter = new SynoAclAdapter(ssh, _caps, layout);
                var ad = new AdCommands(_caps);
                string shareName = path.Substring(path.LastIndexOf('/') + 1);
                string shareRaw = await RunTextAsync(ssh, acl.GetShare(shareName), token);
                SynoShareSnapshot share = SynoShareParser.Parse(shareRaw);
                if (!share.CanCompareSmb || share.Path != path || !string.Equals(share.Name, shareName, StringComparison.OrdinalIgnoreCase))
                {
                    RolesFeedback = LocExtension.Format("PermissionShareUnknown", path);
                    return;
                }

                string baseline = await RunTextAsync(ssh, acl.GetAcl(path), token);
                var mapping = RoleMappingFile.Parse(ConfigGenerator.GenerateRoleMapping(Roles.Entries, DateTime.UtcNow));
                var groups = await ReadDirectoryAsync(ssh, ad.ListGroups(), MappingEntryKind.Group, token);
                var people = await ReadDirectoryAsync(ssh, ad.ListUsers(), MappingEntryKind.User, token);
                var directory = groups.Concat(people).Where(entry => entry.Sid.StartsWith("S-1-5-21-", StringComparison.Ordinal))
                    .GroupBy(entry => PrincipalKey(entry.Kind, entry.Account), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.Select(entry => entry.Sid).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                        StringComparer.OrdinalIgnoreCase);
                var bySid = groups.Concat(people).ToDictionary(entry => entry.Sid, StringComparer.Ordinal);
                var targets = new List<(DirectoryChoice Principal, PermissionSubject Subject)>();
                if (DesignGroup is DirectoryChoice design && design.Sid.Length != 0)
                {
                    if (!bySid.TryGetValue(design.Sid, out DirectoryChoice? current) || current.Kind != MappingEntryKind.Group)
                    {
                        throw Unavailable();
                    }
                    targets.Add((current, PermissionSubject.DesignStaff));
                }
                foreach (RoleMappingEntry entry in mapping.Entries.Where(entry => entry.Role is PrintWorkRole.Manager or PrintWorkRole.Coordinator))
                {
                    if (!bySid.TryGetValue(entry.Sid, out DirectoryChoice? principal) || principal.Kind != entry.Kind)
                    {
                        throw Unavailable();
                    }
                    targets.Add((principal, PermissionSubject.OfficeStaff));
                }

                string? netbios = _directoryNetbios;
                if (targets.Count == 0 || string.IsNullOrEmpty(netbios))
                {
                    throw Unavailable();
                }

                var aclTargets = targets.GroupBy(target => target.Principal.Sid).Select(entries =>
                {
                    DirectoryChoice principal = entries.First().Principal;
                    PermissionSubject[] subjects = entries.Select(target => target.Subject).Distinct().ToArray();
                    var rights = PermissionStandard.Default.RequiredFor(folder, subjects);
                    if (!directory.TryGetValue(PrincipalKey(principal.Kind, principal.Account), out string[]? ids) ||
                        ids.Length != 1 || ids[0] != principal.Sid)
                    {
                        throw Unavailable();
                    }
                    return new SynoAclTarget(principal.Kind == MappingEntryKind.Group ? "group" : "user",
                        netbios + "\\" + principal.Account, rights, removeWriteOnly: rights == PermissionRights.None);
                }).ToArray();

                SynoAclPlan plan = SynoAclPlan.Build(baseline, aclTargets);
                string projected = string.Join("\n", plan.ExpectedEntries.Select((line, index) => "[" + index + "] " + line));
                var bounds = PermissionBounds(share, SynoAclParser.Parse(projected), directory, _directoryRealm, netbios);
                var targetSids = new HashSet<string>(targets.Select(target => target.Principal.Sid), StringComparer.OrdinalIgnoreCase);
                foreach (DirectoryChoice person in people)
                {
                    DirectoryUser user = await ReadTokenGroupsAsync(ssh, ad, person, token);
                    if (!targetSids.Overlaps(user.EffectiveSids))
                    {
                        continue;
                    }
                    var subjects = new List<PermissionSubject>();
                    if (DesignGroup is DirectoryChoice designGroup && user.EffectiveSids.Contains(designGroup.Sid, StringComparer.OrdinalIgnoreCase))
                    {
                        subjects.Add(PermissionSubject.DesignStaff);
                    }
                    if (mapping.Resolve(user.EffectiveSids).Role is PrintWorkRole.Manager or PrintWorkRole.Coordinator)
                    {
                        subjects.Add(PermissionSubject.OfficeStaff);
                    }
                    var sids = new HashSet<string>(user.EffectiveSids, StringComparer.OrdinalIgnoreCase) { "S-1-1-0", "S-1-5-11" };
                    var required = PermissionStandard.Default.RequiredFor(folder, subjects);
                    var allowed = PermissionStandard.Default.ExpectedFor(folder, subjects);
                    if ((required & ~PermissionEvaluator.Effective(sids, bounds.Lower)) != PermissionRights.None ||
                        (PermissionEvaluator.Effective(sids, bounds.Upper) & ~allowed) != PermissionRights.None)
                    {
                        RolesFeedback = LocExtension.Format("AclConflictingRights", user.Account);
                        return;
                    }
                }

                if (plan.Changes.Count == 0)
                {
                    RolesFeedback = LocExtension.Get("AclNoChanges");
                    return;
                }

                IReadOnlyList<SynoAclLine> before = SynoAclParser.Parse(baseline);
                string[] preview = plan.Changes.Select(change => LocExtension.Format("AclPreviewRow",
                    change.Index is int index ? before.Single(line => line.Index == index).Permissions : LocExtension.Get("Permissions_None"),
                    change.Entry)).ToArray();
                if (!ConfirmAclChange("AclApply", LocExtension.Format("AclApplyHint", path), preview))
                {
                    return;
                }

                Guid operation = Guid.NewGuid();
                await lease.RenewAsync(token);
                if (!await MatrixStore(ssh, layout).IsConfirmedAsync(PermissionStandard.Default, token))
                {
                    Roles.SetMatrixConfirmed(false);
                    RolesFeedback = LocExtension.Get("AclMatrixRequired");
                    return;
                }

                _rolesStep.PreviewComplete = false;
                try
                {
                    await adapter.ApplyAsync(path, shareRaw, plan, operation, token);
                }
                catch (Exception ex) when (ex is DeployerException || ex is OperationCanceledException)
                {
                    await RecoverAclAsync(adapter, lease, path, operation);
                    return;
                }
                try
                {
                    var checks = new DeployChecks(ssh, null, _caps, layout, new DeployOperationsOptions { Env = env });
                    CheckReport report = await checks.ProbePermissionsAsync(env.AppVersion, requireComplete: true, token);
                    if (report.IsBlocked || report.Warnings.Count != 0)
                    {
                        throw new DeployerException(DeployerErrorCode.StepFailed, "the server account did not pass the permission probe");
                    }
                    await ProbeBackupAccessAsync(ssh, layout, env, token);
                }
                catch (Exception ex) when (ex is DeployerException || ex is OperationCanceledException)
                {
                    await RecoverAclAsync(adapter, lease, path, operation);
                    return;
                }

                RolesFeedback = LocExtension.Format("AclApplied", path);
                await ListChildAclAsync(ssh, acl, path, token);
            }, ct);
        }, error => RolesFeedback = error);

        public Task UndoStandardAclAsync(PermissionFolder folder) => RunAdminActionAsync(async ct =>
        {
            RequireAclFeature();
            await WithDataLockAsync(async (ssh, layout, lease, token) =>
            {
                var (_, path) = await AclTargetAsync(ssh, layout, folder, token);
                var adapter = new SynoAclAdapter(ssh, _caps, layout);
                Guid? operation = await adapter.FindUndoAsync(path, token);
                if (operation is null)
                {
                    RolesFeedback = LocExtension.Get("AclNoMatchingUndo");
                    return;
                }
                if (!ConfirmAclChange("AclUndo", LocExtension.Format("AclUndoHint", path), new[] { operation.Value.ToString("N") }))
                {
                    return;
                }

                await lease.RenewAsync(token);
                await adapter.UndoAsync(path, operation.Value, token);
                _rolesStep.PreviewComplete = false;
                RolesFeedback = LocExtension.Format("AclRestored", path);
            }, ct);
        }, error => RolesFeedback = error);

        private void RequireAclFeature()
        {
            if (!HighRiskEnabled || _mode?.Mode != DeployMode.Upgrade)
            {
                throw Unavailable();
            }
        }

        private async Task RecoverAclAsync(SynoAclAdapter adapter, DeployLockHandle lease, string path, Guid operation)
        {
            using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try
            {
                await lease.RenewAsync(recovery.Token);
                await adapter.UndoAsync(path, operation, recovery.Token);
                RolesFeedback = LocExtension.Get("AclProbeRolledBack");
            }
            catch (Exception ex) when (ex is DeployerException || ex is OperationCanceledException)
            {
                RolesFeedback = LocExtension.Format("AclWriteNotVerified", operation.ToString("N"));
            }
        }

        private async Task<(EnvSettings Env, string Path)> AclTargetAsync(ISshSession ssh, NasLayout layout,
            PermissionFolder folder, CancellationToken ct)
        {
            var installed = await ReadTargetEnvAsync(ssh, layout, ct);
            EnvSettings env = InstalledService(installed);
            if (env.DeploymentId != DeploymentId || env.AppVersion != _installedVersion ||
                !installed.TryGetValue("XUATFILE_HOST_DIR", out string? xuatFile) ||
                !installed.TryGetValue("SANXUAT_HOST_DIR", out string? sanXuat) || xuatFile == sanXuat ||
                Advanced.Settings.XuatFileHostDir != xuatFile || Advanced.Settings.SanXuatHostDir != sanXuat)
            {
                throw Unavailable();
            }

            env.NasVolumeRoot = layout.VolumeRoot;
            env.XuatFileHostDir = xuatFile;
            env.SanXuatHostDir = sanXuat;
            var stack = await RequireOwnedStackAsync(ssh, layout, VersionPolicy.DecideMode(true, true, false), ct);
            if (!stack.ContainsKey(_caps.ContainerName) || await ReadContainerVersionAsync(ssh, ct) != env.AppVersion)
            {
                throw Unavailable();
            }
            return (env, folder switch { PermissionFolder.XuatFile => xuatFile, PermissionFolder.SanXuat => sanXuat, _ => throw Unavailable() });
        }

        private PermissionMatrixStore MatrixStore(ISshSession ssh, NasLayout layout)
        {
            const string name = "permission-matrix-confirmed.json";
            string path = layout.DeployStateDir + "/" + name;
            var shell = new NasShell(ssh, layout, _caps);
            return new PermissionMatrixStore(
                async ct =>
                {
                    if (!await shell.ExistsAsync(path, ct))
                    {
                        return null;
                    }
                    await RequireOrdinaryPathAsync(ssh, path, "-f", ct);
                    return await shell.ReadTextAsync(path, 4096, ct);
                },
                async (data, ct) =>
                {
                    await RequireOrdinaryPathAsync(ssh, layout.DeployStateDir, "-d", ct);
                    const string write = """
                        set -eu
                        umask 077
                        t=$(mktemp "$1/.permission-matrix.XXXXXXXX")
                        trap 'rm -f -- "$t"' EXIT
                        cat > "$t"
                        mv -fT -- "$t" "$1/$2"
                        """;
                    await RunTextAsync(ssh, new RemoteCommand("sh",
                        new[] { "-c", write.Replace("\r\n", "\n"), "sh", layout.DeployStateDir, name },
                        Encoding.UTF8.GetString(data), elevate: true), ct);
                }, () => DateTime.UtcNow);
        }

        private async Task ProbeBackupAccessAsync(ISshSession ssh, NasLayout layout, EnvSettings env, CancellationToken ct)
        {
            const string script = """
                set -eu
                umask 077
                p=$(mktemp /backup/.pw-probe-XXXXXXXX)
                trap 'rm -f -- "$p"' EXIT
                printf '%s\n' acl-probe > "$p"
                [ "$(cat "$p")" = acl-probe ]
                rm -f -- "$p"
                """;
            var docker = new DockerCommands(_caps);
            await RunTextAsync(ssh, docker.Run("printwork-server:" + env.AppVersion, env.PrintworkUid, env.PrintworkGid,
                new[] { new DockerMount(layout.BackupDir, "/backup", false) },
                "sh", "-c", script.Replace("\r\n", "\n")), ct);
        }

        private async Task ListChildAclAsync(ISshSession ssh, AclCommands acl, string path, CancellationToken ct)
        {
            try
            {
                const string list = "find \"$1\" -mindepth 1 -maxdepth 1 -type d -print0 | head -c 65536";
                string text = await RunTextAsync(ssh, new RemoteCommand("sh", new[] { "-c", list, "sh", path }, elevate: true), ct);
                string[] children = text.Split(new[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
                if (children.Length > 100 || text.Length >= 65536)
                {
                    PermissionRows.Add(LocExtension.Get("AclChildLimit"));
                }
                foreach (string child in children.Take(100))
                {
                    try
                    {
                        string raw = await RunTextAsync(ssh, acl.GetAcl(child), ct);
                        if (SynoAclParser.Parse(raw).Any(entry => !entry.IsInherited))
                        {
                            PermissionRows.Add(LocExtension.Format("AclChildReview", child));
                        }
                    }
                    catch (DeployerException)
                    {
                        PermissionRows.Add(LocExtension.Format("PermissionComparisonUnavailable", child));
                    }
                }
            }
            catch (DeployerException)
            {
                PermissionRows.Add(LocExtension.Get("AclChildLimit"));
            }
        }

        private bool ConfirmAclChange(string title, string summary, IReadOnlyList<string> entries) =>
            _confirm(title, summary, entries, CancellationToken.None);

        // The window closes unanswered when the deadline ends, so it cannot outlast the deploy lock that is held behind it.
        private bool ConfirmChange(string title, string summary, IReadOnlyList<string> entries, CancellationToken deadline)
        {
            Window window = MakeAclConfirmWindow(title, summary, entries);
            window.Owner = _window();
            using CancellationTokenRegistration close = deadline.Register(() =>
                window.Dispatcher.BeginInvoke(new Action(() => { if (window.IsVisible) window.Close(); })));
            return window.ShowDialog() == true && !deadline.IsCancellationRequested;
        }

        internal static Window MakeAclConfirmWindow(string title, string summary, IReadOnlyList<string> entries)
        {
            var window = new Window
            {
                Title = LocExtension.Get(title),
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                SizeToContent = SizeToContent.Height,
                Width = 590,
                MaxHeight = 520,
                ShowInTaskbar = false,
            };
            window.SetResourceReference(Window.BackgroundProperty, "PaperBgBrush");
            var panel = new DockPanel { Margin = new Thickness(20) };
            var heading = new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
            DockPanel.SetDock(heading, Dock.Top);
            panel.Children.Add(heading);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            var cancel = new Button { IsCancel = true, Content = LocExtension.Get("Cancel") };
            var confirm = new Button { Content = LocExtension.Get("Confirm") };
            confirm.Click += (_, _) => window.DialogResult = true;
            actions.Children.Add(cancel);
            actions.Children.Add(confirm);
            DockPanel.SetDock(actions, Dock.Bottom);
            panel.Children.Add(actions);
            var details = new TextBox
            {
                Text = string.Join(Environment.NewLine, entries), TextWrapping = TextWrapping.Wrap, IsReadOnly = true,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 300,
            };
            System.Windows.Automation.AutomationProperties.SetName(details, LocExtension.Get(title));
            if (entries.Count > 0)
            {
                panel.Children.Add(details);
            }

            window.Content = panel;
            window.Loaded += (_, _) => cancel.Focus();
            return window;
        }
    }
}
