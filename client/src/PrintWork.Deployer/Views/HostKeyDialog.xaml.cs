using System.Windows;
using PrintWork.Deployer.Core.ViewModels;

namespace PrintWork.Deployer.Views
{
    public partial class HostKeyDialog : Window
    {
        public HostKeyDialog(HostKeyViewModel model)
        {
            InitializeComponent();
            DataContext = model;
        }

        private void Trust(object sender, RoutedEventArgs args)
        {
            if (DataContext is HostKeyViewModel model && model.TrustCommand.CanExecute(null))
            {
                model.TrustCommand.Execute(null);
                DialogResult = model.Decision == HostKeyDecision.Trusted;
            }
        }
    }
}
