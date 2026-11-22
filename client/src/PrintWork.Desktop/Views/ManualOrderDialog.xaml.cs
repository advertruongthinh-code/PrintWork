using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using PrintWork.Core.Contracts;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Views
{
    public partial class ManualOrderDialog : Window
    {
        public ManualOrderDialog(
            IEnumerable<PrinterRecord> printers,
            IEnumerable<SimpleCatalogRecord> materials)
        {
            InitializeComponent();
            PrinterCombo.ItemsSource = printers.Where(p => p.Active).ToList();
            MaterialCombo.ItemsSource = materials.Where(m => m.Active).ToList();
            DimUnitCombo.ItemsSource = ServerCodes.DimUnits;
            DimUnitCombo.SelectedItem = "mm";
            ReceivedDateBox.Text = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        public CreateManualOrderRequest? ResultRequest { get; private set; }

        private void OnConfirmClick(object sender, RoutedEventArgs e)
        {
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            string unit = (DimUnitCombo.SelectedItem as string) ?? "mm";

            long? widthMm = null;
            if (!string.IsNullOrWhiteSpace(WidthBox.Text))
            {
                if (!ViewModelHelpers.TryParseDimensionToMm(WidthBox.Text, unit, out long w))
                {
                    ErrorText.Text = loc.Get(LocalizationKeys.MsgInvalidNumber);
                    return;
                }
                widthMm = w;
            }

            long? heightMm = null;
            if (!string.IsNullOrWhiteSpace(HeightBox.Text))
            {
                if (!ViewModelHelpers.TryParseDimensionToMm(HeightBox.Text, unit, out long h))
                {
                    ErrorText.Text = loc.Get(LocalizationKeys.MsgInvalidNumber);
                    return;
                }
                heightMm = h;
            }

            long? qty = null;
            if (!string.IsNullOrWhiteSpace(QtyBox.Text))
            {
                if (!long.TryParse(QtyBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long q) || q <= 0)
                {
                    ErrorText.Text = loc.Get(LocalizationKeys.MsgInvalidNumber);
                    return;
                }
                qty = q;
            }

            ResultRequest = new CreateManualOrderRequest
            {
                CustomerName = string.IsNullOrWhiteSpace(CustomerBox.Text) ? null : CustomerBox.Text.Trim(),
                PerformerUsername = string.IsNullOrWhiteSpace(PerformerUsernameBox.Text) ? null : PerformerUsernameBox.Text.Trim(),
                PerformerDisplayName = string.IsNullOrWhiteSpace(PerformerDisplayBox.Text) ? null : PerformerDisplayBox.Text.Trim(),
                ReceivedDate = string.IsNullOrWhiteSpace(ReceivedDateBox.Text) ? null : ReceivedDateBox.Text.Trim(),
                PrinterId = PrinterCombo.SelectedValue as long?,
                MaterialId = MaterialCombo.SelectedValue as long?,
                WidthMm = widthMm,
                HeightMm = heightMm,
                Quantity = qty,
                DimUnit = unit,
                AreaUnit = "m2",
                Notes = string.IsNullOrWhiteSpace(NotesBox.Text) ? null : NotesBox.Text.Trim(),
                FileRelPath = string.IsNullOrWhiteSpace(ManualPathBox.Text) ? null : ManualPathBox.Text.Trim(),
            };
            DialogResult = true;
        }
    }
}
