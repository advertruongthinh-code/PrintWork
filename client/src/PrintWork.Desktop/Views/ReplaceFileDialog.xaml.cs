using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using PrintWork.Core.Contracts;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Views
{
    public partial class ReplaceFileDialog : Window
    {
        private readonly bool _requireReason;

        public ReplaceFileDialog(IEnumerable<DropzoneRowItem> dropzoneFiles, bool requireReason, string? preselectedRelPath = null)
        {
            InitializeComponent();
            _requireReason = requireReason;
            ReasonSection.Visibility = requireReason ? Visibility.Visible : Visibility.Collapsed;

            List<DropzoneRowItem> ready = dropzoneFiles.Where(f => f.IsSelectableForDraft).ToList();
            FileCombo.ItemsSource = ready;
            if (!string.IsNullOrWhiteSpace(preselectedRelPath))
            {
                int idx = ready.FindIndex(r => string.Equals(r.RelPath, preselectedRelPath, StringComparison.OrdinalIgnoreCase));
                FileCombo.SelectedIndex = idx >= 0 ? idx : (ready.Count > 0 ? 0 : -1);
            }
            else if (ready.Count > 0)
            {
                FileCombo.SelectedIndex = 0;
            }

            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            var reasons = ServerCodes.SelectableReasonCodes
                .Select(c => new LocalizedChoice(c, loc.Get(LocalizationKeys.ReasonKey(c))))
                .ToList();
            ReasonCombo.ItemsSource = reasons;
            ReasonCombo.SelectedValue = "customer_file_updated";
        }

        public string SelectedDropzoneRelPath => (FileCombo.SelectedValue as string) ?? string.Empty;
        public string? SelectedReasonCode => _requireReason ? (ReasonCombo.SelectedValue as string) : "manager_override";
        public string? EnteredReasonText => string.IsNullOrWhiteSpace(ReasonTextBox.Text) ? null : ReasonTextBox.Text.Trim();

        private void OnConfirmClick(object sender, RoutedEventArgs e)
        {
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            if (string.IsNullOrWhiteSpace(SelectedDropzoneRelPath))
            {
                ErrorText.Text = loc.Get(LocalizationKeys.DialogSelectReadyFile);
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
