using System;
using System.Linq;
using System.Windows;
using PrintWork.Core.Contracts;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Views
{
    public partial class ReasonDialog : Window
    {
        public ReasonDialog(string defaultReasonCode)
        {
            InitializeComponent();
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            var items = ServerCodes.SelectableReasonCodes
                .Select(code => new LocalizedChoice(code, loc.Get(LocalizationKeys.ReasonKey(code))))
                .ToList();
            ReasonCombo.ItemsSource = items;
            ReasonCombo.SelectedValue = items.Any(i => i.Code == defaultReasonCode)
                ? defaultReasonCode
                : ServerCodes.SelectableReasonCodes[0];
        }

        public string SelectedReasonCode => (ReasonCombo.SelectedValue as string) ?? "custom";
        public string? EnteredReasonText => string.IsNullOrWhiteSpace(ReasonTextBox.Text) ? null : ReasonTextBox.Text.Trim();

        private void OnConfirmClick(object sender, RoutedEventArgs e)
        {
            if (string.Equals(SelectedReasonCode, "custom", StringComparison.Ordinal) &&
                string.IsNullOrWhiteSpace(ReasonTextBox.Text))
            {
                ValidationText.Text = DesktopLocalizationProvider.Instance.Get(LocalizationKeys.DialogReasonRequired);
                return;
            }
            DialogResult = true;
        }
    }
}
