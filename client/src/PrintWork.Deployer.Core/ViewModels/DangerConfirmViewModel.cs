using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Core.ViewModels
{
    /// <summary>The confirmation dialog for delete and restore. The rules live in the plan; this only collects what was typed.</summary>
    public sealed class DangerConfirmViewModel : ObservableObject
    {
        private readonly Func<DeleteConfirmationInput, bool> _isConfirmed;
        private bool _dialogConfirmed;
        private string _nasNameTyped = string.Empty;
        private string _phraseTyped = string.Empty;
        private bool _acknowledgedSameNas;
        private bool _confirmed;

        public DangerConfirmViewModel(Func<DeleteConfirmationInput, bool> isConfirmed, DeleteConfirmation required, string nasName, bool isBlocked)
        {
            _isConfirmed = isConfirmed ?? throw new ArgumentNullException(nameof(isConfirmed));
            Required = required;
            NasName = nasName ?? string.Empty;
            IsBlocked = isBlocked;
            ConfirmCommand = new RelayCommand(() => Confirmed = CanConfirm, () => CanConfirm);
        }

        public static DangerConfirmViewModel ForDelete(DeletePlan plan)
        {
            if (plan is null)
            {
                throw new ArgumentNullException(nameof(plan));
            }

            return new DangerConfirmViewModel(plan.IsConfirmed, plan.Required, plan.NasName, plan.IsBlocked);
        }

        public static DangerConfirmViewModel ForRestore(RestorePlan plan)
        {
            if (plan is null)
            {
                throw new ArgumentNullException(nameof(plan));
            }

            // A restore asks for the dialog and the typed NAS name, the same two layers as delete level 2.
            return new DangerConfirmViewModel(plan.IsConfirmed, DeleteConfirmation.Dialog | DeleteConfirmation.TypeNasName, plan.NasName, plan.IsBlocked);
        }

        public IRelayCommand ConfirmCommand { get; }

        public DeleteConfirmation Required { get; }

        public string NasName { get; }

        /// <summary>The plan refuses this action: the dialog can only be closed, never confirmed.</summary>
        public bool IsBlocked { get; }

        public bool ShowNasNameBox => (Required & DeleteConfirmation.TypeNasName) != 0;

        public bool ShowPhraseBox => (Required & DeleteConfirmation.TypePhrase) != 0;

        public bool ShowSameNasCheckbox => (Required & DeleteConfirmation.AcknowledgeSameNas) != 0;

        public string RequiredPhrase => DeletePlanner.WipePhrase;

        public bool DialogConfirmed
        {
            get => _dialogConfirmed;
            set => Edit(ref _dialogConfirmed, value);
        }

        public string NasNameTyped
        {
            get => _nasNameTyped;
            set => Edit(ref _nasNameTyped, value ?? string.Empty);
        }

        public string PhraseTyped
        {
            get => _phraseTyped;
            set => Edit(ref _phraseTyped, value ?? string.Empty);
        }

        public bool AcknowledgedSameNas
        {
            get => _acknowledgedSameNas;
            set => Edit(ref _acknowledgedSameNas, value);
        }

        public bool CanConfirm =>
            !IsBlocked && _isConfirmed(new DeleteConfirmationInput(_dialogConfirmed, _nasNameTyped, _phraseTyped, _acknowledgedSameNas));

        /// <summary>True only after the confirm button was pressed while every required layer was satisfied.</summary>
        public bool Confirmed
        {
            get => _confirmed;
            private set => SetProperty(ref _confirmed, value);
        }

        private void Edit<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
        {
            if (SetProperty(ref field, value, name))
            {
                // Editing after a confirm withdraws it: what was confirmed is no longer what is on screen.
                Confirmed = false;
                OnPropertyChanged(nameof(CanConfirm));
                ConfirmCommand.NotifyCanExecuteChanged();
            }
        }
    }
}
