using System;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.ViewModels
{
    /// <summary>W4: review and run the deploy. The log lines are the planner's cleaned messages; no secret is ever put here.</summary>
    public sealed class ReviewDeployViewModel : ObservableObject, IWizardStep
    {
        private readonly Func<IProgress<string>, CancellationToken, Task<DeployResult>> _run;
        private readonly Func<bool> _isReady;
        private readonly Action<bool> _setBusy;
        private DeployResult? _result;
        private bool _isRunning;
        private bool _lanWarning;
        private CancellationTokenSource? _cts;

        /// <param name="run">Runs the deploy and reports progress lines.</param>
        /// <param name="isReady">True while every earlier screen is complete.</param>
        /// <param name="setBusy">Tells the wizard to lock navigation while a deploy runs.</param>
        public ReviewDeployViewModel(Func<IProgress<string>, CancellationToken, Task<DeployResult>> run, Func<bool> isReady, Action<bool> setBusy)
        {
            _run = run ?? throw new ArgumentNullException(nameof(run));
            _isReady = isReady ?? throw new ArgumentNullException(nameof(isReady));
            _setBusy = setBusy ?? throw new ArgumentNullException(nameof(setBusy));
            DeployCommand = new AsyncRelayCommand(DeployAsync, () => CanDeploy);
            CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => _isRunning);
        }

        public IAsyncRelayCommand DeployCommand { get; }

        public IRelayCommand CancelCommand { get; }

        public ObservableCollection<string> Summary { get; } = new ObservableCollection<string>();

        public ObservableCollection<string> Log { get; } = new ObservableCollection<string>();

        public DeployResult? Result
        {
            get => _result;
            private set
            {
                if (SetProperty(ref _result, value))
                {
                    OnPropertyChanged(nameof(CanDeploy));
                }
            }
        }

        public bool IsRunning
        {
            get => _isRunning;
            private set
            {
                if (SetProperty(ref _isRunning, value))
                {
                    _setBusy(value);
                    DeployCommand.NotifyCanExecuteChanged();
                    CancelCommand.NotifyCanExecuteChanged();
                    OnPropertyChanged(nameof(CanDeploy));
                }
            }
        }

        /// <summary>The admin PC is outside the office LAN: advisory only, shown next to the deploy button.</summary>
        public bool LanWarning
        {
            get => _lanWarning;
            set => SetProperty(ref _lanWarning, value);
        }

        public bool CanDeploy => !_isRunning && _isReady() && (_result is null || !_result.Succeeded);

        public bool IsComplete => false;

        /// <summary>Call when the earlier screens change so the button state follows.</summary>
        public void Refresh()
        {
            OnPropertyChanged(nameof(CanDeploy));
            DeployCommand.NotifyCanExecuteChanged();
        }

        private async Task DeployAsync()
        {
            if (!CanDeploy)
            {
                return;
            }

            Log.Clear();
            Result = null;
            IsRunning = true;
            _cts = new CancellationTokenSource();

            // The planner reports from worker threads; Log is bound to the UI, so lines are posted to the thread that started the deploy.
            var progress = new SyncProgress(line => Log.Add(line), SynchronizationContext.Current);
            try
            {
                Result = await _run(progress, _cts.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                Result = Failed(DeployerErrorCode.Cancelled, DeployPhase.None);
            }
            catch (DeployerException ex)
            {
                Result = Failed(ex.Code, ex.Phase);
            }
            catch (Exception)
            {
                // Library errors can carry host or user text: report the code only.
                Result = Failed(DeployerErrorCode.StepFailed, DeployPhase.None);
            }
            finally
            {
                _cts.Dispose();
                _cts = null;
                IsRunning = false;
            }
        }

        private static DeployResult Failed(DeployerErrorCode code, DeployPhase phase) =>
            new DeployResult(DeployOutcome.Failed, phase, code, code.ToString(), null, null, null, null);

        /// <summary>Writes through the captured synchronization context when there is one, so the UI collection is only touched on the UI thread.</summary>
        private sealed class SyncProgress : IProgress<string>
        {
            private readonly Action<string> _write;
            private readonly SynchronizationContext? _context;

            public SyncProgress(Action<string> write, SynchronizationContext? context)
            {
                _write = write;
                _context = context;
            }

            public void Report(string value)
            {
                if (_context is null)
                {
                    _write(value);
                }
                else
                {
                    _context.Post(_ => _write(value), null);
                }
            }
        }

        public void Reset()
        {
            if (!_isRunning)
            {
                Result = null;
                Log.Clear();
            }
        }
    }
}
