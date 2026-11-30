using System.Windows;
using System.Windows.Controls;

namespace PrintWork.Deployer.Views
{
    public partial class WizardReviewDeployView : UserControl
    {
        public WizardReviewDeployView() => InitializeComponent();

        private async void Rollback(object sender, RoutedEventArgs args)
        {
            if (Window.GetWindow(this)?.DataContext is DeployerSession session)
            {
                await session.RollbackAsync();
            }
        }
    }
}
