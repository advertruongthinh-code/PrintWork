using System.Windows;
using System.Windows.Forms;

namespace PrintWork.Deployer.Views
{
    public partial class WizardPackageView : System.Windows.Controls.UserControl
    {
        public WizardPackageView() => InitializeComponent();

        private void Browse(object sender, RoutedEventArgs args)
        {
            if (DataContext is DeployerSession session)
            {
                using var dialog = new FolderBrowserDialog { ShowNewFolderButton = false, SelectedPath = session.PackageFolder };
                if (dialog.ShowDialog() == DialogResult.OK)
                {
                    session.PackageFolder = dialog.SelectedPath;
                }
            }
        }
    }
}
