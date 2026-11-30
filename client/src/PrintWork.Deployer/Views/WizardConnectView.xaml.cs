using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using PrintWork.Deployer.Core.ViewModels;

namespace PrintWork.Deployer.Views
{
    public partial class WizardConnectView : UserControl
    {
        public WizardConnectView()
        {
            InitializeComponent();
            DataContextChanged += ChangeModel;
        }

        private void ChangeModel(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (args.OldValue is ConnectViewModel oldModel)
            {
                oldModel.PropertyChanged -= ClearPassword;
            }

            if (args.NewValue is ConnectViewModel model)
            {
                model.PropertyChanged += ClearPassword;
            }

            NasPassword.Clear();
        }

        private void PasswordChanged(object sender, RoutedEventArgs args)
        {
            if (DataContext is ConnectViewModel model)
            {
                model.Password = NasPassword.Password;
            }
        }

        private void ClearPassword(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(ConnectViewModel.Password) &&
                sender is ConnectViewModel model && model.Password.Length == 0)
            {
                NasPassword.Clear();
            }
        }

        private void ForgetHostKey(object sender, RoutedEventArgs args)
        {
            if (Window.GetWindow(this)?.DataContext is DeployerSession session)
            {
                session.ForgetHostKey();
            }
        }
    }
}
