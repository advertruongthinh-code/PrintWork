using System.Windows;
using System.Windows.Input;
using PrintWork.Core.ViewModels;

namespace PrintWork.Desktop.Views
{
    public partial class LoginWindow : Window
    {
        private readonly LoginViewModel _vm;
        private readonly App _app;

        public LoginWindow(LoginViewModel vm, App app)
        {
            InitializeComponent();
            _vm = vm;
            _app = app;
            DataContext = vm;
        }

        private async void OnLoginClick(object sender, RoutedEventArgs e)
        {
            await _vm.LoginAsync(PasswordInput.Password);
        }

        private async void OnPasswordKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await _vm.LoginAsync(PasswordInput.Password);
            }
        }

        private async void OnProbeRoutesClick(object sender, RoutedEventArgs e)
            => await _vm.DiscoverRoutesAsync();

        private void OnSettingsClick(object sender, RoutedEventArgs e)
        {
            _app.OpenSettingsModal(this);
            _vm.ReloadConnectionConfig();
        }

        private void OnSoftUpdateClick(object sender, RoutedEventArgs e)
        {
            _app.OpenSettingsModal(this);
            _vm.ReloadConnectionConfig();
        }
    }
}
