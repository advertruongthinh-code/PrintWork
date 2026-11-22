using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using PrintWork.Core.Contracts;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Views
{
    public partial class ChangePrinterDialog : Window
    {
        private readonly bool _requireReason;

        public ChangePrinterDialog(IEnumerable<PrinterRecord> printers, long? currentPrinterId, bool requireReason)
        {
            InitializeComponent();
            _requireReason = requireReason;
            ReasonSection.Visibility = requireReason ? Visibility.Visible : Visibility.Collapsed;

            List<PrinterRecord> choices = printers.Where(p => p.Active && p.Id != currentPrinterId).ToList();
            PrinterCombo.ItemsSource = choices;
            if (choices.Count > 0)
            {
                PrinterCombo.SelectedIndex = 0;
            }

            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            var reasons = ServerCodes.SelectableReasonCodes
                .Select(c => new LocalizedChoice(c, loc.Get(LocalizationKeys.ReasonKey(c))))
                .ToList();
            ReasonCombo.ItemsSource = reasons;
            ReasonCombo.SelectedValue = "printer_maintenance_switch";
        }

        public long SelectedPrinterId => (PrinterCombo.SelectedValue as long?) ?? 0;
        public string? SelectedReasonCode => _requireReason ? (ReasonCombo.SelectedValue as string) : "manager_override";
        public string? EnteredReasonText => string.IsNullOrWhiteSpace(ReasonTextBox.Text) ? null : ReasonTextBox.Text.Trim();

        private void OnConfirmClick(object sender, RoutedEventArgs e)
        {
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            if (SelectedPrinterId <= 0)
            {
                ErrorText.Text = loc.Get(LocalizationKeys.DialogSelectPrinter);
                return;
            }
            if (_requireReason &&
                string.Equals(SelectedReasonCode, "custom", StringComparison.Ordinal) &&
                string.IsNullOrWhiteSpace(ReasonTextBox.Text))
            {
                ErrorText.Text = loc.Get(LocalizationKeys.DialogReasonRequired);
                return;
            }
            DialogResult = true;
        }
    }
}
