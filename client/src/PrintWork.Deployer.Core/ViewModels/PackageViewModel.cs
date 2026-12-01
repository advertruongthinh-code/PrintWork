using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Core.ViewModels
{
    /// <summary>W2: pick the version and package source; shows whether this run is a fresh install or an upgrade.</summary>
    public sealed class PackageViewModel : ObservableObject, IWizardStep
    {
        private readonly IPackageSource _source;
        private ReleaseInfo? _selected;
        private ModeDecision? _mode;
        private bool _showPrereleases;
        private bool _isBusy;
        private string _status = string.Empty;
        private IReadOnlyList<ReleaseInfo> _all = Array.Empty<ReleaseInfo>();

        public PackageViewModel(IPackageSource source)
        {
            _source = source ?? throw new ArgumentNullException(nameof(source));
            RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !_isBusy);
        }

        public IAsyncRelayCommand RefreshCommand { get; }

        /// <summary>Versions on offer, newest first. Release candidates only appear when asked for.</summary>
        public ObservableCollection<ReleaseInfo> Versions { get; } = new ObservableCollection<ReleaseInfo>();

        public bool ShowPrereleases
        {
            get => _showPrereleases;
            set
            {
                if (SetProperty(ref _showPrereleases, value))
                {
                    ApplyFilter();
                }
            }
        }

        public ReleaseInfo? SelectedVersion
        {
            get => _selected;
            set
            {
                if (value is not null && !Versions.Contains(value))
                {
                    return;
                }

                if (EqualityComparer<ReleaseInfo?>.Default.Equals(_selected, value))
                {
                    return;
                }

                // Clear the earlier mode before notifying listeners that may compute the new one synchronously.
                Mode = null;
                SetProperty(ref _selected, value);
                OnPropertyChanged(nameof(IsComplete));
            }
        }

        /// <summary>Set by the caller after it has looked at the NAS; null until then.</summary>
        public ModeDecision? Mode
        {
            get => _mode;
            set
            {
                if (SetProperty(ref _mode, value))
                {
                    OnPropertyChanged(nameof(IsComplete));
                }
            }
        }

        public string Status
        {
            get => _status;
            private set => SetProperty(ref _status, value);
        }

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    RefreshCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public bool IsComplete => _selected is not null && _mode is not null;

        public void Reset()
        {
            SelectedVersion = null;
            Mode = null;
        }

        private async Task RefreshAsync()
        {
            if (_isBusy)
            {
                return;
            }

            IsBusy = true;
            Status = string.Empty;
            try
            {
                _all = await _source.ListVersionsAsync(CancellationToken.None).ConfigureAwait(true);
                ApplyFilter();
                Status = Versions.Count == 0 ? "no versions" : "ok";
            }
            catch (DeployerException ex)
            {
                _all = Array.Empty<ReleaseInfo>();
                ApplyFilter();
                Status = ex.Code.ToString();
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                _all = Array.Empty<ReleaseInfo>();
                ApplyFilter();
                Status = DeployerErrorCode.StepFailed.ToString();
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void ApplyFilter()
        {
            string? keep = _selected?.Version;
            Versions.Clear();
            foreach (ReleaseInfo r in _all.Where(r => _showPrereleases || !r.IsPrerelease).OrderByDescending(r => r.PublishedUtc))
            {
                Versions.Add(r);
            }

            // A selection that is no longer on offer must not stay selected.
            SelectedVersion = keep is null ? null : Versions.FirstOrDefault(r => string.Equals(r.Version, keep, StringComparison.Ordinal));
        }
    }
}
