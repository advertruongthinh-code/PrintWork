using System.Windows;
using PrintWork.Deployer.Core.ViewModels;

namespace PrintWork.Deployer.Views
{
    public partial class DangerConfirmDialog : Window
    {
        public DangerConfirmDialog(DangerConfirmViewModel model, string detail)
        {
            InitializeComponent();
            DataContext = model;
            Detail.Text = detail;
        }

        private void Confirm(object sender, RoutedEventArgs args)
        {
            if (DataContext is DangerConfirmViewModel model && model.ConfirmCommand.CanExecute(null))
            {
                model.ConfirmCommand.Execute(null);
                DialogResult = model.Confirmed;
            }
        }
    }
}
