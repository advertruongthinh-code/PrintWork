using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;
using PrintWork.Deployer.Core.ViewModels;
using PrintWork.Deployer.Remote.Commands;
using PrintWork.Deployer.Remote.Parsing;
using PrintWork.Deployer.Resources;

namespace PrintWork.Deployer
{
    public sealed partial class DeployerSession
    {
        private string _rolesFeedback = string.Empty;
        private DirectoryChoice? _designGroup;
        private string? _canaryRole;
        private IReadOnlyList<string> _canarySids = Array.Empty<string>();

        public ObservableCollection<DirectoryChoice> DirectoryMatches { get; } = new ObservableCollection<DirectoryChoice>();
        public ObservableCollection<DirectoryChoice> DesignGroups { get; } = new ObservableCollection<DirectoryChoice>();
        public ObservableCollection<MappingRow> RoleRows { get; } = new ObservableCollection<MappingRow>();
        public ObservableCollection<string> PermissionRows { get; } = new ObservableCollection<string>();

        public string RolesFeedback { get => _rolesFeedback; private set => SetProperty(ref _rolesFeedback, value); }
        public bool HasPermissionWarnings => _rolesStep.HasPermissionWarnings;
        public bool PermissionsAcknowledged
        {
            get => _rolesStep.PermissionsAcknowledged;
            set => _rolesStep.PermissionsAcknowledged = value;
        }

        public DirectoryChoice? DesignGroup
        {
            get => _designGroup;
            set
            {
                if (SetProperty(ref _designGroup, value))
                {
                    _rolesStep.PreviewComplete = false;
                }
            }
        }

        public void AddMapping(DirectoryChoice choice, PrintWorkRole role)
        {
            if (!CanEditOptions)
            {
                return;
            }

            RoleMappingEntry? old = Roles.Entries.SingleOrDefault(entry => entry.Sid == choice.Sid);
            if (old is not null)
            {
                Roles.Entries.Remove(old);
            }

            Roles.Entries.Add(new RoleMappingEntry(choice.Sid, choice.Kind, role, choice.Account));
        }

        public Task SearchDirectoryAsync(string search) => RunAdminActionAsync(async ct =>
        {
            string name = search.Trim();
            var ad = new AdCommands(_caps);
            var ssh = NeedSsh();
            DirectoryMatches.Clear();
            foreach (DirectoryChoice item in (await ReadDirectoryAsync(ssh, ad.ListGroups(), MappingEntryKind.Group, ct))
                .Concat(await ReadDirectoryAsync(ssh, ad.ListUsers(), MappingEntryKind.User, ct))
                .Where(v => v.Account.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderBy(v => v.Account, StringComparer.OrdinalIgnoreCase).Take(150))
            {
                DirectoryMatches.Add(item);
            }

            RolesFeedback = DirectoryMatches.Count == 0 ? LocExtension.Get("DirectoryEmpty") : string.Empty;
        }, text => RolesFeedback = text);

        public Task CheckRolesAsync() => RunAdminActionAsync(async ct =>
        {
            _rolesStep.PreviewComplete = false;
            SetPermissionWarnings(false);
            _canaryRole = null;
            RolesFeedback = string.Empty;
            PermissionRows.Clear();

            var ad = new AdCommands(_caps);
            var ssh = NeedSsh();
            var groups = await ReadDirectoryAsync(ssh, ad.ListGroups(), MappingEntryKind.Group, ct);
            var people = await ReadDirectoryAsync(ssh, ad.ListUsers(), MappingEntryKind.User, ct);
            var sids = groups.Concat(people).ToDictionary(subject => subject.Sid, subject => subject.Account, StringComparer.Ordinal);
            var users = new List<DirectoryUser>();
            DirectoryUser? canaryUser = null;
            string canaryAccount = Roles.CanaryUsername;
            foreach (DirectoryChoice user in people)
            {
                ct.ThrowIfCancellationRequested();
                var effective = await ReadTokenGroupsAsync(ssh, ad, user, ct);
                users.Add(effective);
                if (string.Equals(user.Account, canaryAccount, StringComparison.OrdinalIgnoreCase))
                {
                    canaryUser = effective;
                }
            }

            Roles.AnalyzeRoles(users, sids);
            RoleMappingReport report = Roles.RoleReport ?? throw new DeployerException(DeployerErrorCode.RoleMappingInvalid, "no mapping report");
            foreach (RoleMappingIssue issue in report.Issues)
            {
                PermissionRows.Add(LocExtension.Format("RoleFinding", issue.Subject, LocExtension.Get("Mapping_" + issue.Code)));
            }

            if (report.HasErrors)
            {
                RolesFeedback = LocExtension.Status(nameof(DeployerErrorCode.RoleMappingInvalid));
                return;
            }

            var mapping = RoleMappingFile.Parse(ConfigGenerator.GenerateRoleMapping(Roles.Entries, DateTime.UtcNow));
            if (canaryUser is null || mapping.Resolve(canaryUser.EffectiveSids).Role != PrintWorkRole.Manager)
            {
                RolesFeedback = LocExtension.Get("CanaryRoleInvalid");
                return;
            }

            SetPermissionWarnings(await AppendPermissionPreviewAsync(ssh, groups.Concat(people).ToArray(), users, mapping, ct));
            _canaryRole = RoleMappingFile.RoleName(PrintWorkRole.Manager);
            _canarySids = canaryUser.EffectiveSids.ToArray();
            RolesFeedback = LocExtension.Get("RolesValid");
            _rolesStep.PreviewComplete = true;
        }, text => RolesFeedback = text);

        internal void SetPermissionWarnings(bool value)
        {
            _rolesStep.PermissionsAcknowledged = false;
            _rolesStep.HasPermissionWarnings = value;
        }

        public Task SeedLegacyRolesAsync() => RunAdminActionAsync(async ct =>
        {
            var ad = new AdCommands(_caps);
            IReadOnlyList<DirectoryChoice> users = await ReadDirectoryAsync(NeedSsh(), ad.ListUsers(), MappingEntryKind.User, ct);
            var legacy = new[]
            {
                (Ou: "Administration Dept.", Role: PrintWorkRole.Manager),
                (Ou: "Office Dept.", Role: PrintWorkRole.Coordinator),
                (Ou: "Production Dept.", Role: PrintWorkRole.Operator),
            };
            int added = 0;
            foreach (DirectoryChoice user in users)
            {
                IReadOnlyList<string> units = DirectoryDnParts(user.Dn);
                var matched = legacy.Where(role => units.Any(unit => string.Equals("OU=" + role.Ou,
                    unit.Trim(), StringComparison.OrdinalIgnoreCase))).ToArray();
                if (matched.Length == 1 && !Roles.Entries.Any(entry => entry.Sid == user.Sid))
                {
                    Roles.Entries.Add(new RoleMappingEntry(user.Sid, user.Kind, matched[0].Role, user.Account));
                    added++;
                }
            }

            RolesFeedback = LocExtension.Format("SeedLegacyResult", added);
        }, text => RolesFeedback = text);

        private static IReadOnlyList<string> DirectoryDnParts(string dn)
        {
            var parts = new List<string>();
            int from = 0;
            for (int i = 0; i < dn.Length; i++)
            {
                if (dn[i] == '\\')
                {
                    i++;
                }
                else if (dn[i] == ',')
                {
                    parts.Add(dn.Substring(from, i - from).Trim());
                    from = i + 1;
                }
            }

            parts.Add(dn.Substring(from).Trim());
            return parts;
        }

        private void UpdateGroups(IReadOnlyList<DirectoryChoice> groups)
        {
            DesignGroups.Clear();
            DesignGroups.Add(new DirectoryChoice(LocExtension.Get("NoDesignGroup"), string.Empty, string.Empty, MappingEntryKind.Group));
            foreach (DirectoryChoice group in groups.OrderBy(group => group.Account, StringComparer.OrdinalIgnoreCase))
            {
                DesignGroups.Add(group);
            }

            DesignGroup = DesignGroups[0];
        }

        private static async Task<IReadOnlyList<DirectoryChoice>> ReadDirectoryAsync(
            ISshSession ssh, RemoteCommand command, MappingEntryKind kind, CancellationToken ct)
        {
            string text = await RunTextAsync(ssh, command, ct);
            return LdifParser.Parse(text).Select(entry =>
            {
                string? name = entry.First("sAMAccountName");
                string? sid = entry.Sids("objectSid").SingleOrDefault();
                return string.IsNullOrEmpty(name) || sid is null ||
                    (kind == MappingEntryKind.User && name!.EndsWith("$", StringComparison.Ordinal))
                    ? null : new DirectoryChoice(name!, sid, entry.Dn, kind);
            }).OfType<DirectoryChoice>().ToArray();
        }

        private static async Task<DirectoryUser> ReadTokenGroupsAsync(
            ISshSession ssh, AdCommands ad, DirectoryChoice user, CancellationToken ct)
        {
            string text = await RunTextAsync(ssh, ad.TokenGroups(user.Dn), ct);
            LdifEntry? entry = LdifParser.Parse(text).SingleOrDefault();
            if (entry is null || !entry.Sids("objectSid").Contains(user.Sid))
            {
                throw new DeployerException(DeployerErrorCode.RoleMappingInvalid, "directory account changed during validation");
            }

            IReadOnlyList<string> groups = entry.Sids("tokenGroups");
            if (groups.Count == 0)
            {
                throw new DeployerException(DeployerErrorCode.RoleMappingInvalid, "the user's effective groups could not be obtained");
            }

            return new DirectoryUser(user.Account, groups.Append(user.Sid).ToArray());
        }

        private void RefreshMappings()
        {
            _rolesStep.PreviewComplete = false;
            RoleRows.Clear();
            foreach (RoleMappingEntry entry in Roles.Entries)
            {
                RoleRows.Add(new MappingRow(entry));
            }
        }

        private void RolesChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(RolesPermissionsViewModel.CanaryUsername))
            {
                _rolesStep.PreviewComplete = false;
            }

            Review.Refresh();
        }

        private async Task RunAdminActionAsync(Func<CancellationToken, Task> run, Action<string> showError)
        {
            if (!CanEditOptions)
            {
                return;
            }

            _working = true;
            Wizard.IsBusy = true;
            RefreshAvailability();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(20));
                await run(timeout.Token);
            }
            catch (DeployerException ex)
            {
                showError(LocExtension.Status(ex.Code.ToString()));
            }
            catch (OperationCanceledException)
            {
                showError(LocExtension.Status(nameof(DeployerErrorCode.Cancelled)));
            }
            catch (Exception)
            {
                showError(LocExtension.Status(nameof(DeployerErrorCode.StepFailed)));
            }
            finally
            {
                _working = false;
                Wizard.IsBusy = false;
                Review.Refresh();
                RefreshAvailability();
            }
        }

        private sealed class RolesStep : ObservableObject, IWizardStep
        {
            private readonly RolesPermissionsViewModel _roles;
            private bool _previewComplete;
            private bool _hasPermissionWarnings;
            private bool _permissionsAcknowledged;

            public RolesStep(RolesPermissionsViewModel roles)
            {
                _roles = roles;
                roles.PropertyChanged += (_, _) => OnPropertyChanged(nameof(IsComplete));
            }

            public bool HasPermissionWarnings
            {
                get => _hasPermissionWarnings;
                set
                {
                    if (SetProperty(ref _hasPermissionWarnings, value))
                    {
                        OnPropertyChanged(nameof(IsComplete));
                    }
                }
            }

            public bool PermissionsAcknowledged
            {
                get => _permissionsAcknowledged;
                set
                {
                    if (SetProperty(ref _permissionsAcknowledged, value))
                    {
                        OnPropertyChanged(nameof(IsComplete));
                    }
                }
            }

            public bool PreviewComplete
            {
                get => _previewComplete;
                set
                {
                    if (SetProperty(ref _previewComplete, value))
                    {
                        OnPropertyChanged(nameof(IsComplete));
                    }
                }
            }

            // Real file operations can only run after the selected image is loaded in P4.
            public bool IsComplete => PreviewComplete && (!HasPermissionWarnings || PermissionsAcknowledged) &&
                _roles.RoleReport?.HasErrors == false && _roles.Canary is not null;

            public void Reset()
            {
                PreviewComplete = false;
                HasPermissionWarnings = false;
                PermissionsAcknowledged = false;
                _roles.Reset();
            }
        }
    }
}
