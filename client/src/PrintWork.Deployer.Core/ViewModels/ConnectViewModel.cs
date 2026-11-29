using System;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintWork.Deployer.Core.Contracts;

namespace PrintWork.Deployer.Core.ViewModels
{
    /// <summary>What W1 hands to the connection step. The password lives in memory only and is never printed.</summary>
    public sealed class ConnectionInput
    {
        public ConnectionInput(string host, int port, string username, string password)
        {
            Host = host;
            Port = port;
            Username = username;
            Password = password;
        }

        public string Host { get; }

        public int Port { get; }

        public string Username { get; }

        public string Password { get; }

        public override string ToString() => Username + "@" + Host + ":" + Port + " (password redacted)";
    }

    /// <summary>W1: connect to the NAS. The connect step returns the NAS display name, which the danger dialogs ask to be typed.</summary>
    public sealed class ConnectViewModel : ObservableObject, IWizardStep
    {
        private static readonly Regex HostPattern = new Regex(@"\A[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?\z", RegexOptions.CultureInvariant);

        private readonly Func<ConnectionInput, CancellationToken, Task<string>> _connect;
        private string _host = string.Empty;
        private int _port = 22;
        private string _username = string.Empty;
        private string _password = string.Empty;
        private string _nasName = string.Empty;
        private string _status = string.Empty;
        private bool _isConnected;
        private bool _isBusy;
        private CancellationTokenSource? _cts;
        private int _generation;

        public ConnectViewModel(Func<ConnectionInput, CancellationToken, Task<string>> connect)
        {
            _connect = connect ?? throw new ArgumentNullException(nameof(connect));
            ConnectCommand = new AsyncRelayCommand(ConnectAsync, () => CanConnect);
            CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => _isBusy);
        }

        public IAsyncRelayCommand ConnectCommand { get; }

        public IRelayCommand CancelCommand { get; }

        public string Host
        {
            get => _host;
            set => Edit(ref _host, value?.Trim() ?? string.Empty);
        }

        public int Port
        {
            get => _port;
            set => Edit(ref _port, value);
        }

        public string Username
        {
            get => _username;
            set => Edit(ref _username, value?.Trim() ?? string.Empty);
        }

        public string Password
        {
            get => _password;
            set => Edit(ref _password, value ?? string.Empty);
        }

        public string NasName
        {
            get => _nasName;
            private set => SetProperty(ref _nasName, value);
        }

        public string Status
        {
            get => _status;
            private set => SetProperty(ref _status, value);
        }

        public bool IsConnected
        {
            get => _isConnected;
            private set
            {
                if (SetProperty(ref _isConnected, value))
                {
                    OnPropertyChanged(nameof(IsComplete));
                }
            }
        }

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (SetProperty(ref _isBusy, value))
                {
                    ConnectCommand.NotifyCanExecuteChanged();
                    CancelCommand.NotifyCanExecuteChanged();
                }
            }
        }

        public bool IsComplete => _isConnected;

        public bool CanConnect =>
            !_isBusy && HostPattern.IsMatch(_host) && _port >= 1 && _port <= 65535 && _username.Length > 0 && _password.Length > 0;

        /// <summary>Changing any field means the earlier connection no longer describes what is on screen.</summary>
        private void Edit<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (SetProperty(ref field, value, propertyName))
            {
                // A connect still in flight was for the old values: stop it and ignore whatever it returns.
                _generation++;
                _cts?.Cancel();
                IsConnected = false;
                NasName = string.Empty;
                ConnectCommand.NotifyCanExecuteChanged();
            }
        }

        /// <summary>Called when an earlier choice changed; W1 is the first screen, so there is nothing to withdraw.</summary>
        public void Reset()
        {
        }

        private async Task ConnectAsync()
        {
            if (!CanConnect)
            {
                return;
            }

            IsBusy = true;
            Status = string.Empty;
            int generation = _generation;
            var cts = new CancellationTokenSource();
            _cts = cts;
            try
            {
                string name = await _connect(new ConnectionInput(_host, _port, _username, _password), cts.Token).ConfigureAwait(true);
                if (generation != _generation || cts.IsCancellationRequested)
                {
                    // The fields changed or the user cancelled while connecting: this result belongs to something else.
                    Status = DeployerErrorCode.Cancelled.ToString();
                    return;
                }

                NasName = name;
                IsConnected = true;
                Status = "connected";

                // The session is open: the password is not needed on screen any more.
                _password = string.Empty;
                OnPropertyChanged(nameof(Password));
                ConnectCommand.NotifyCanExecuteChanged();
            }
            catch (DeployerException ex)
            {
                IsConnected = false;
                Status = ex.Code.ToString();
            }
            catch (OperationCanceledException)
            {
                IsConnected = false;
                Status = DeployerErrorCode.Cancelled.ToString();
            }
            catch (Exception)
            {
                // Network and SSH library errors can carry host or user text: show the code only.
                IsConnected = false;
                Status = DeployerErrorCode.StepFailed.ToString();
            }
            finally
            {
                cts.Dispose();
                if (ReferenceEquals(_cts, cts))
                {
                    _cts = null;
                }

                IsBusy = false;
            }
        }
    }
}
