using System;
using System.Collections.Generic;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PrintWork.Deployer.Core.ViewModels
{
    /// <summary>One screen of the wizard (W1 to W4). The next button stays off until the screen says it is complete.</summary>
    public interface IWizardStep : INotifyPropertyChanged
    {
        bool IsComplete { get; }

        /// <summary>Forget results that depended on an earlier screen's choices.</summary>
        void Reset();
    }

    /// <summary>Wizard navigation. Moving is blocked while a deploy is running, so a half-finished deploy cannot be navigated away from.</summary>
    public sealed class MainViewModel : ObservableObject
    {
        private readonly IReadOnlyList<IWizardStep> _steps;
        private int _index;
        private bool _isBusy;
        private bool _resetting;

        public MainViewModel(IReadOnlyList<IWizardStep> steps)
        {
            if (steps is null || steps.Count == 0)
            {
                throw new ArgumentException("at least one step is required", nameof(steps));
            }

            _steps = steps;
            NextCommand = new RelayCommand(Next, () => CanNext);
            BackCommand = new RelayCommand(Back, () => CanBack);
            for (int i = 0; i < steps.Count; i++)
            {
                int index = i;
                steps[i].PropertyChanged += (_, e) =>
                {
                    // An earlier screen that is no longer complete makes everything after it stale.
                    if (!_resetting && e.PropertyName == nameof(IWizardStep.IsComplete) && !_steps[index].IsComplete)
                    {
                        _resetting = true;
                        try
                        {
                            for (int j = index + 1; j < _steps.Count; j++)
                            {
                                _steps[j].Reset();
                            }
                        }
                        finally
                        {
                            _resetting = false;
                        }
                    }

                    RaiseNavigationChanged();
                };
            }
        }

        public IRelayCommand NextCommand { get; }

        public IRelayCommand BackCommand { get; }

        public int CurrentIndex => _index;

        public IWizardStep Current => _steps[_index];

        /// <summary>Navigation lock while a deploy runs; the Review screen drives it through its callback.</summary>
        public bool IsBusy
        {
            get => _isBusy;
            set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    RaiseNavigationChanged();
                }
            }
        }

        public bool CanNext => !_isBusy && _index < _steps.Count - 1 && Current.IsComplete;

        public bool CanBack => !_isBusy && _index > 0;

        private void Next()
        {
            if (CanNext)
            {
                _index++;
                RaiseStepChanged();
            }
        }

        private void Back()
        {
            if (CanBack)
            {
                _index--;
                RaiseStepChanged();
            }
        }

        private void RaiseStepChanged()
        {
            OnPropertyChanged(nameof(CurrentIndex));
            OnPropertyChanged(nameof(Current));
            RaiseNavigationChanged();
        }

        private void RaiseNavigationChanged()
        {
            OnPropertyChanged(nameof(CanNext));
            OnPropertyChanged(nameof(CanBack));
            NextCommand.NotifyCanExecuteChanged();
            BackCommand.NotifyCanExecuteChanged();
        }
    }
}
