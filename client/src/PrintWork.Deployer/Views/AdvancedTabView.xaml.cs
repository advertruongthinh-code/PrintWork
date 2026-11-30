using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;

namespace PrintWork.Deployer.Views
{
    public partial class AdvancedTabView : UserControl
    {
        public AdvancedTabView()
        {
            InitializeComponent();
            DataContextChanged += ChangeSession;
        }

        private void ChangeSession(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (args.OldValue is DeployerSession oldSession)
            {
                oldSession.PropertyChanged -= ResetSecrets;
            }

            if (args.NewValue is DeployerSession session)
            {
                session.PropertyChanged += ResetSecrets;
            }
        }

        private void ResetSecrets(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(DeployerSession.Advanced))
            {
                TunnelTokenInput.Clear();
                SmbPasswordInput.Clear();
                WorkshopPasswordInput.Clear();
            }
        }

        private void ChangeToken(object sender, RoutedEventArgs args)
        {
            if (DataContext is DeployerSession session)
            {
                session.Advanced.Settings.CloudflareTunnelToken = TunnelTokenInput.Password;
            }
        }

        private void CheckSettings(object sender, RoutedEventArgs args)
        {
            if (DataContext is DeployerSession session)
            {
                session.ValidateAdvanced();
            }
        }

        private void ChangeServicePasswords(object sender, RoutedEventArgs args)
        {
            if (DataContext is DeployerSession session)
            {
                session.SmbPassword = SmbPasswordInput.Password;
                session.WorkshopPassword = WorkshopPasswordInput.Password;
            }
        }
    }
}
