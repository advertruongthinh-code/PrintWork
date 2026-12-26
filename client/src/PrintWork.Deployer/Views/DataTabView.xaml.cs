using System.Linq;
using System.Windows;
using System.Windows.Controls;
using PrintWork.Deployer.Core.Services;

namespace PrintWork.Deployer.Views
{
    public partial class DataTabView : UserControl
    {
        public DataTabView() => InitializeComponent();

        private DeployerSession Session => (DeployerSession)DataContext;

        private void SelectBackups(object sender, SelectionChangedEventArgs args)
        {
            if (DataContext is DeployerSession session)
            {
                session.Data.SelectedNames.Clear();
                foreach (BackupEntry entry in Backups.SelectedItems.OfType<BackupEntry>())
                {
                    session.Data.SelectedNames.Add(entry.Name);
                }
            }
        }

        private async void ResolveRun(object sender, RoutedEventArgs args) =>
            await Session.ResolveRunAsync();

        private async void Verify(object sender, RoutedEventArgs args) =>
            await Session.VerifyBackupAsync(Backups.SelectedItem as BackupEntry);

        private async void DeleteSelected(object sender, RoutedEventArgs args) =>
            await Session.DeleteBackupsAsync();

        private async void Uninstall(object sender, RoutedEventArgs args) =>
            await Session.UninstallAsync(wipeDatabase: false);

        private async void Wipe(object sender, RoutedEventArgs args) =>
            await Session.UninstallAsync(wipeDatabase: true);

        private async void Restore(object sender, RoutedEventArgs args) =>
            await Session.RestoreBackupAsync(Backups.SelectedItem as BackupEntry);
    }
}
