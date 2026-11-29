using System;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PrintWork.Deployer.Core.ViewModels
{
    public enum HostKeyDecision
    {
        Pending,
        Trusted,
        Rejected,
    }

    /// <summary>
    /// The first-connection host key dialog (trust on first use). A key that differs from the one on record can only be
    /// rejected here: the old entry has to be removed on purpose, never accepted by a click.
    /// </summary>
    public sealed class HostKeyViewModel : ObservableObject
    {
        private HostKeyDecision _decision;

        public HostKeyViewModel(string host, string fingerprint, string? recordedFingerprint)
        {
            if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(fingerprint))
            {
                throw new ArgumentException("host and fingerprint are required");
            }

            Host = host;
            Fingerprint = fingerprint;
            RecordedFingerprint = recordedFingerprint;
            // RelayCommand.Execute does not re-check CanExecute, so each action guards itself: a changed key must never be trusted.
            TrustCommand = new RelayCommand(Trust, () => CanTrust);
            RejectCommand = new RelayCommand(Reject, () => _decision == HostKeyDecision.Pending);
        }

        public IRelayCommand TrustCommand { get; }

        public IRelayCommand RejectCommand { get; }

        public string Host { get; }

        public string Fingerprint { get; }

        public string? RecordedFingerprint { get; }

        /// <summary>A key is on record and this one is different (factory reset, reinstall, or a stranger in the middle).</summary>
        public bool IsChanged =>
            RecordedFingerprint is not null && !string.Equals(RecordedFingerprint, Fingerprint, StringComparison.Ordinal);

        public bool CanTrust => !IsChanged && _decision == HostKeyDecision.Pending;

        private void Trust()
        {
            if (CanTrust)
            {
                Decision = HostKeyDecision.Trusted;
            }
        }

        private void Reject()
        {
            if (_decision == HostKeyDecision.Pending)
            {
                Decision = HostKeyDecision.Rejected;
            }
        }

        public HostKeyDecision Decision
        {
            get => _decision;
            private set
            {
                if (SetProperty(ref _decision, value))
                {
                    TrustCommand.NotifyCanExecuteChanged();
                    RejectCommand.NotifyCanExecuteChanged();
                }
            }
        }
    }
}
