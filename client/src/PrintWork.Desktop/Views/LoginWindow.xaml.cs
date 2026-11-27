using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Themes;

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
            ServerRouteCombo.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler(OnServerRouteTextChanged));
            DataContext = vm;

            bool autoSupported = ThemePolicy.IsAutoThemeSupported(Environment.OSVersion.Version);
            ThemeAutoBtn.Visibility = autoSupported ? Visibility.Visible : Visibility.Collapsed;
            ThemeAutoBtn.IsEnabled = autoSupported;
            SyncThemePills(ThemeManager.CurrentRequestedMode);
            ThemeManager.ThemeChanged += OnThemeChanged;
            Closed += OnWindowClosed;
        }

        private void SyncThemePills(ThemeMode requestedMode)
        {
            bool autoSupported = ThemeAutoBtn.IsEnabled;
            ThemeMode effectiveMode = ThemePolicy.NormalizeThemeMode(requestedMode, Environment.OSVersion.Version);
            ThemeLightBtn.IsChecked = effectiveMode == ThemeMode.Light;
            ThemeDarkBtn.IsChecked = effectiveMode == ThemeMode.Dark;
            ThemeAutoBtn.IsChecked = effectiveMode == ThemeMode.Auto && autoSupported;
        }

        private void OnThemeChanged(object? sender, EventArgs e)
        {
            if (!Dispatcher.CheckAccess())
            {
                _ = Dispatcher.BeginInvoke(new Action(() => SyncThemePills(ThemeManager.CurrentRequestedMode)));
                return;
            }
            SyncThemePills(ThemeManager.CurrentRequestedMode);
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
            Closed -= OnWindowClosed;
        }

        private void OnThemePillClick(object sender, RoutedEventArgs e)
        {
            ThemeMode mode = ThemeDarkBtn.IsChecked == true
                ? ThemeMode.Dark
                : (ThemeAutoBtn.IsChecked == true ? ThemeMode.Auto : ThemeMode.Light);
            _app.SetThemeMode(mode);
        }

        private async void OnLoginClick(object sender, RoutedEventArgs e)
        {
            await SubmitLoginAsync();
        }

        private async void OnPasswordKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await SubmitLoginAsync();
            }
        }

        private void OnServerRouteTextChanged(object sender, TextChangedEventArgs e)
        {
            if (e.OriginalSource is TextBox editor)
            {
                _vm.UpdateServerInput(editor.Text);
            }
        }

        private async Task SubmitLoginAsync()
        {
            if (_vm.TrySelectConfiguredServer(ServerRouteCombo.Text))
            {
                await _vm.LoginAsync(PasswordInput.Password, confirm: message =>
                    MessageBox.Show(this, message, DesktopLocalizationProvider.Instance.Get(LocalizationKeys.LoginVerifyServerTitle),
                        MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes);
            }
        }

        private async void OnProbeRoutesClick(object sender, RoutedEventArgs e) => await ProbeRoutesAsync();

        private async Task ProbeRoutesAsync()
        {
            if (_vm.TrySelectConfiguredServer(ServerRouteCombo.Text))
            {
                await _vm.DiscoverRoutesAsync();
            }
        }

        private async void OnSettingsClick(object sender, RoutedEventArgs e)
        {
            if (_app.OpenSettingsModal(this))
            {
                _vm.ReloadConnectionConfig();
                await _vm.DiscoverRoutesAsync();
            }
        }

        private void OnSoftUpdateClick(object sender, RoutedEventArgs e) => OnSettingsClick(sender, e);

        private void OnHelpClick(object sender, RoutedEventArgs e)
            => _app.OpenHelpWindow(this, "login", null);

        private async void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && ServerRouteCombo.IsKeyboardFocusWithin && !ServerRouteCombo.IsDropDownOpen)
            {
                e.Handled = true;
                await ProbeRoutesAsync();
                return;
            }
            if (e.Key == Key.F1)
            {
                e.Handled = true;
                _app.OpenHelpWindow(this, "login", null);
            }
        }
    }
}
