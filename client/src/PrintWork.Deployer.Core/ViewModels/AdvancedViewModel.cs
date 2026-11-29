using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Core.ViewModels
{
    /// <summary>
    /// The Advanced tab: the .env values and the office LAN ranges. Validation runs the real generator, so what the tab
    /// accepts is exactly what can be written.
    /// </summary>
    public sealed class AdvancedViewModel : ObservableObject
    {
        private string _error = string.Empty;
        private string _cidrError = string.Empty;
        private string _officeLanCidrs = string.Empty;
        private bool _keepOldMinSupportedVersion;
        private bool _isUpgrade;

        public AdvancedViewModel(EnvSettings settings, IEnumerable<string> officeLanCidrs)
        {
            Settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _officeLanCidrs = string.Join("\n", officeLanCidrs ?? Array.Empty<string>());
            Validate();
        }

        public EnvSettings Settings { get; }

        /// <summary>One CIDR per line, for example 192.168.1.0/24.</summary>
        public string OfficeLanCidrsText
        {
            get => _officeLanCidrs;
            set
            {
                if (SetProperty(ref _officeLanCidrs, value ?? string.Empty))
                {
                    Validate();
                }
            }
        }

        public IReadOnlyList<string> OfficeLanCidrs =>
            _officeLanCidrs.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();

        /// <summary>Only offered for an upgrade; ignored (and forced off) for a fresh install.</summary>
        public bool KeepOldMinSupportedVersion
        {
            get => _keepOldMinSupportedVersion && _isUpgrade;
            set => SetProperty(ref _keepOldMinSupportedVersion, value);
        }

        public bool IsUpgrade
        {
            get => _isUpgrade;
            set
            {
                if (SetProperty(ref _isUpgrade, value))
                {
                    OnPropertyChanged(nameof(KeepOldMinSupportedVersion));
                }
            }
        }

        /// <summary>The first problem found in the values, or empty. A blank AppVersion is fine until W2 fills it in.</summary>
        public string Error
        {
            get => _error;
            private set
            {
                if (SetProperty(ref _error, value))
                {
                    OnPropertyChanged(nameof(IsValid));
                }
            }
        }

        public string CidrError
        {
            get => _cidrError;
            private set
            {
                if (SetProperty(ref _cidrError, value))
                {
                    OnPropertyChanged(nameof(IsValid));
                }
            }
        }

        public bool IsValid => _error.Length == 0 && _cidrError.Length == 0;

        /// <summary>Call after editing Settings (a plain object, so it cannot tell us itself).</summary>
        public void Validate()
        {
            try
            {
                ConfigGenerator.GenerateEnv(Settings);
                Error = string.Empty;
            }
            catch (DeployerException ex)
            {
                Error = ex.Message;
            }

            string? bad = OfficeLanCidrs.FirstOrDefault(c => !LanGuard.TryParseCidr(c, out _, out _));
            CidrError = bad is null ? string.Empty : "invalid range: " + bad;
        }
    }
}
