using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Core.ViewModels;

namespace PrintWork.Deployer.Views
{
    public partial class WizardRolesPermissionsView : UserControl
    {
        public WizardRolesPermissionsView()
        {
            InitializeComponent();
            DataContextChanged += ChangeSession;
        }

        private void ChangeSession(object sender, DependencyPropertyChangedEventArgs args)
        {
            if (args.OldValue is DeployerSession oldSession)
            {
                oldSession.Roles.PropertyChanged -= ResetSecret;
            }

            if (args.NewValue is DeployerSession session)
            {
                session.Roles.PropertyChanged += ResetSecret;
            }
        }

        private void ResetSecret(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(RolesPermissionsViewModel.CanaryPassword) &&
                sender is RolesPermissionsViewModel roles && roles.CanaryPassword.Length == 0)
            {
                CanaryPasswordInput.Clear();
            }
        }

        private DeployerSession Session => (DeployerSession)DataContext;

        private async void Search(object sender, RoutedEventArgs args) => await Session.SearchDirectoryAsync(SearchInput.Text);

        private void Add(object sender, RoutedEventArgs args)
        {
            if (Results.SelectedItem is DirectoryChoice choice && RoleChoice.SelectedIndex >= 0)
            {
                Session.AddMapping(choice, (PrintWorkRole)RoleChoice.SelectedIndex);
            }
        }

        private void Remove(object sender, RoutedEventArgs args)
        {
            if (Mappings.SelectedItem is MappingRow row)
            {
                Session.Roles.Entries.Remove(row.Entry);
            }
        }

        private void ChangePassword(object sender, RoutedEventArgs args)
        {
            if (DataContext is DeployerSession session)
            {
                session.Roles.CanaryPassword = CanaryPasswordInput.Password;
            }
        }

        private async void Check(object sender, RoutedEventArgs args) => await Session.CheckRolesAsync();

        private async void SeedLegacy(object sender, RoutedEventArgs args) => await Session.SeedLegacyRolesAsync();

        private PermissionFolder SelectedAclFolder => AclFolder.SelectedIndex == 1 ? PermissionFolder.SanXuat : PermissionFolder.XuatFile;

        private async void ConfirmMatrix(object sender, RoutedEventArgs args) => await Session.ConfirmPermissionMatrixAsync();

        private async void ApplyAcl(object sender, RoutedEventArgs args) => await Session.ApplyStandardAclAsync(SelectedAclFolder);

        private async void UndoAcl(object sender, RoutedEventArgs args) => await Session.UndoStandardAclAsync(SelectedAclFolder);
    }
}
