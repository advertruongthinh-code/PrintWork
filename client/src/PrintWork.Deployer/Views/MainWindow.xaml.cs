using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using PrintWork.Core.Services;
using PrintWork.Deployer.Core.ViewModels;
using PrintWork.Deployer.Resources;
using PrintWork.Deployer.Themes;

namespace PrintWork.Deployer.Views
{
    public partial class MainWindow : Window
    {
        private static readonly string[] Stages = { "ConnectStage", "PackageStage", "RolesStage", "ReviewStage" };
        private readonly DeployerSession _session;
        private readonly UserControl[] _steps;

        public MainWindow(DeployerSession session)
        {
            _session = session;
            InitializeComponent();
            DataContext = session;
            _steps = new UserControl[]
            {
                new WizardConnectView { DataContext = session.Connect },
                new WizardPackageView { DataContext = session },
                new WizardRolesPermissionsView { DataContext = session },
                new WizardReviewDeployView { DataContext = session.Review },
            };
            session.Wizard.PropertyChanged += WizardChanged;
            Closing += ProtectActiveRun;
            Closed += (_, _) => session.Dispose();
            ShowStep(0);
            RefreshThemeAction();
        }

        internal void Preview(int screen)
        {
            if (screen < _steps.Length)
            {
                ShowStep(screen);
            }
            else
            {
                WorkTabs.SelectedIndex = screen - _steps.Length + 1;
            }
        }

        private void WizardChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(MainViewModel.CurrentIndex))
            {
                ShowStep(_session.Wizard.CurrentIndex);
            }
        }

        private void ShowStep(int index)
        {
            StepContent.Content = _steps[index];
            StepLabel.Text = LocExtension.Format("StepOf", index + 1, Stages.Length, LocExtension.Get(Stages[index]));
            NextButton.Visibility = index == Stages.Length - 1 ? Visibility.Collapsed : Visibility.Visible;
            WizardScroll.ScrollToTop();
        }

        private void SwitchTheme(object sender, RoutedEventArgs args)
        {
            DeployerThemeManager.Apply(DeployerThemeManager.IsDark ? ThemeMode.Light : ThemeMode.Dark);
            RefreshThemeAction();
        }

        private void RefreshThemeAction() =>
            ThemeButton.Content = LocExtension.Get(DeployerThemeManager.IsDark ? "LightTheme" : "DarkTheme");

        private void ProtectActiveRun(object? sender, CancelEventArgs args)
        {
            if (_session.HasActiveWork)
            {
                args.Cancel = true;
                MessageBox.Show(this, LocExtension.Get("WaitForWork"), Title, MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
    }
}
