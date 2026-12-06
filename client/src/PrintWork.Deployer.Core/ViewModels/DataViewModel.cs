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
    /// <summary>The Data tab: backups on the NAS, and the plans for deleting or restoring them. Plans are pure; running them is the caller's job.</summary>
    public sealed class DataViewModel : ObservableObject
    {
        private readonly Func<CancellationToken, Task<IReadOnlyList<BackupEntry>>> _list;
        private readonly Func<CancellationToken, Task> _backUpNow;
        private readonly Func<string> _nasName;
        private int _maxSchemaVersion;
        private readonly DateTime _sessionStartUtc;

        public void UpdateMaxSchemaVersion(int maxSchemaVersion)
        {
            if (maxSchemaVersion >= 0)
            {
                _maxSchemaVersion = maxSchemaVersion;
            }
        }
        private string _status = string.Empty;
        private bool _isBusy;
        private bool _listed;

        public DataViewModel(
            Func<CancellationToken, Task<IReadOnlyList<BackupEntry>>> list,
            Func<CancellationToken, Task> backUpNow,
            Func<string> nasName,
            int maxSchemaVersion,
            DateTime sessionStartUtc)
        {
            _list = list ?? throw new ArgumentNullException(nameof(list));
            _backUpNow = backUpNow ?? throw new ArgumentNullException(nameof(backUpNow));
            _nasName = nasName ?? throw new ArgumentNullException(nameof(nasName));
            _maxSchemaVersion = maxSchemaVersion;
            _sessionStartUtc = sessionStartUtc;
            RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !_isBusy);
            BackUpNowCommand = new AsyncRelayCommand(BackUpNowAsync, () => !_isBusy);
        }

        public IAsyncRelayCommand RefreshCommand { get; }

        public IAsyncRelayCommand BackUpNowCommand { get; }

        public ObservableCollection<BackupEntry> Backups { get; } = new ObservableCollection<BackupEntry>();

        /// <summary>Names ticked in the list.</summary>
        public ObservableCollection<string> SelectedNames { get; } = new ObservableCollection<string>();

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
                    BackUpNowCommand.NotifyCanExecuteChanged();
                }
            }
        }

        /// <summary>True when Backups is the NAS list as of the last successful refresh.</summary>
        public bool IsListCurrent => _listed && !_isBusy;

        public DeletePlan PlanDeleteSelected() => DeletePlanner.PlanBackupDeletion(CurrentList(), SelectedNames.ToList());

        public DeletePlan PlanUninstall() => DeletePlanner.PlanUninstall(CurrentList(), _nasName());

        public DeletePlan PlanWipeDatabase() => DeletePlanner.PlanWipeDatabase(CurrentList(), _sessionStartUtc, _nasName());

        public RestorePlan PlanRestore(BackupEntry entry) => RestorePlanner.Plan(entry, _maxSchemaVersion, _nasName());

        // The blocking rules depend on which backups exist, so a plan from an old or half-loaded list could unlock a delete wrongly.
        private List<BackupEntry> CurrentList()
        {
            if (!IsListCurrent)
            {
                throw new DeployerException(DeployerErrorCode.StepFailed, "the backup list is not current; refresh first");
            }

            return Backups.ToList();
        }

        private Task RefreshAsync() => RunAsync(LoadAsync);

        private Task BackUpNowAsync() => RunAsync(async ct =>
        {
            await _backUpNow(ct).ConfigureAwait(true);
            await LoadAsync(ct).ConfigureAwait(true);
        });

        private async Task LoadAsync(CancellationToken ct)
        {
            IReadOnlyList<BackupEntry> entries = await _list(ct).ConfigureAwait(true);
            Backups.Clear();
            foreach (BackupEntry e in entries.OrderByDescending(e => e.CreatedUtc))
            {
                Backups.Add(e);
            }

            // A ticked backup that is gone from the NAS must not stay ticked.
            foreach (string gone in SelectedNames.Where(n => Backups.All(b => !string.Equals(b.Name, n, StringComparison.Ordinal))).ToList())
            {
                SelectedNames.Remove(gone);
            }

            _listed = true;
        }

        private async Task RunAsync(Func<CancellationToken, Task> work)
        {
            if (_isBusy)
            {
                return;
            }

            IsBusy = true;
            Status = string.Empty;
            _listed = false;
            try
            {
                await work(CancellationToken.None).ConfigureAwait(true);
                Status = "ok";
            }
            catch (DeployerException ex)
            {
                Backups.Clear();
                Status = ex.Code.ToString();
            }
            catch (Exception)
            {
                Backups.Clear();
                Status = DeployerErrorCode.StepFailed.ToString();
            }
            finally
            {
                IsBusy = false;
                OnPropertyChanged(nameof(IsListCurrent));
            }
        }
    }
}
