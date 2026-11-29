using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Core.ViewModels
{
    /// <summary>
    /// W3: AD role mapping, the canary account and the folder permission diagnosis. Applying the standard permissions
    /// stays locked until the owner confirmed the matrix and the high-risk features are switched on.
    /// </summary>
    public sealed class RolesPermissionsViewModel : ObservableObject, IWizardStep
    {
        private readonly RoleMappingValidator _validator = new RoleMappingValidator();
        private readonly bool _highRiskEnabled;
        private RoleMappingReport? _roleReport;
        private PermissionReport? _permissionReport;
        private string _canaryUsername = string.Empty;
        private string _canaryPassword = string.Empty;
        private bool _matrixConfirmed;

        public RolesPermissionsViewModel(bool highRiskFeaturesEnabled)
        {
            _highRiskEnabled = highRiskFeaturesEnabled;
            Entries.CollectionChanged += (_, __) => InvalidateRoles();
        }

        public ObservableCollection<RoleMappingEntry> Entries { get; } = new ObservableCollection<RoleMappingEntry>();

        public RoleMappingReport? RoleReport
        {
            get => _roleReport;
            private set
            {
                if (SetProperty(ref _roleReport, value))
                {
                    OnPropertyChanged(nameof(IsComplete));
                }
            }
        }

        public PermissionReport? PermissionReport
        {
            get => _permissionReport;
            private set
            {
                if (SetProperty(ref _permissionReport, value))
                {
                    OnPropertyChanged(nameof(IsComplete));
                }
            }
        }

        public string CanaryUsername
        {
            get => _canaryUsername;
            set
            {
                if (SetProperty(ref _canaryUsername, value?.Trim() ?? string.Empty))
                {
                    OnPropertyChanged(nameof(Canary));
                    OnPropertyChanged(nameof(IsComplete));
                }
            }
        }

        public string CanaryPassword
        {
            get => _canaryPassword;
            set
            {
                if (SetProperty(ref _canaryPassword, value ?? string.Empty))
                {
                    OnPropertyChanged(nameof(Canary));
                    OnPropertyChanged(nameof(IsComplete));
                }
            }
        }

        /// <summary>The account for the login canary, or null while either field is empty.</summary>
        public CanaryAccount? Canary =>
            _canaryUsername.Length > 0 && _canaryPassword.Length > 0 ? new CanaryAccount(_canaryUsername, _canaryPassword) : null;

        /// <summary>Read-only for bindings: the value comes from PermissionMatrixStore (which checks the matrix hash) through SetMatrixConfirmed.</summary>
        public bool IsMatrixConfirmed => _matrixConfirmed;

        public void SetMatrixConfirmed(bool confirmed)
        {
            if (SetProperty(ref _matrixConfirmed, confirmed, nameof(IsMatrixConfirmed)))
            {
                OnPropertyChanged(nameof(CanApplyStandardPermissions));
            }
        }

        /// <summary>Forget the checks: they were made for another NAS or version.</summary>
        public void Reset()
        {
            RoleReport = null;
            PermissionReport = null;
            SetMatrixConfirmed(false);
        }

        public bool CanApplyStandardPermissions => _highRiskEnabled && _matrixConfirmed;

        /// <summary>Complete once the mapping has no errors against the directory, the canary is set and no real probe failed.</summary>
        public bool IsComplete =>
            _roleReport is not null && !_roleReport.HasErrors
            && Canary is not null
            && _permissionReport is not null && !_permissionReport.HasErrors
            && _permissionReport.UntestedFolders.Count == 0;

        public void AnalyzeRoles(IEnumerable<DirectoryUser> users, IReadOnlyDictionary<string, string>? knownSids)
        {
            // A check that cannot run must not leave the previous answer standing.
            RoleReport = null;
            string json = ConfigGenerator.GenerateRoleMapping(Entries, DateTime.UtcNow);
            RoleMappingFile mapping = RoleMappingFile.Parse(json);
            RoleReport = _validator.Analyze(mapping, users, knownSids);
        }

        public void SetPermissionReport(PermissionReport report) => PermissionReport = report ?? throw new ArgumentNullException(nameof(report));

        /// <summary>An edited mapping was not checked yet: the earlier report no longer applies.</summary>
        private void InvalidateRoles() => RoleReport = null;
    }
}
