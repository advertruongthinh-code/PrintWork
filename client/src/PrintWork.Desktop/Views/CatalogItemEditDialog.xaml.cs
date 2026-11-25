using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using PrintWork.Core.Contracts;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Views
{
    public sealed class CatalogEditModel
    {
        public string CatalogKind { get; set; } = string.Empty;
        public long Id { get; set; }
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public uint MaxWidthMm { get; set; }
        public bool IsPrinter { get; set; }
    }

    public partial class CatalogItemEditDialog : Window
    {
        private readonly CatalogEditModel _model;
        private readonly Func<CatalogEditModel, Task<string?>> _onSaveAsync;
        private bool _isSaving;

        public CatalogItemEditDialog(CatalogEditModel item, Func<CatalogEditModel, Task<string?>> onSaveAsync)
        {
            InitializeComponent();
            _model = item ?? throw new ArgumentNullException(nameof(item));
            _onSaveAsync = onSaveAsync ?? throw new ArgumentNullException(nameof(onSaveAsync));

            CodePanel.Visibility = item.IsPrinter ? Visibility.Visible : Visibility.Collapsed;
            MaxWidthPanel.Visibility = item.IsPrinter ? Visibility.Visible : Visibility.Collapsed;
            NameLabel.Text = DesktopLocalizationProvider.Instance.Get(
                item.IsPrinter ? LocalizationKeys.AdminPrinterName : LocalizationKeys.AdminItemName);
            CodeBox.Text = item.Code;
            NameBox.Text = item.Name;
            MaxWidthBox.Text = item.IsPrinter ? item.MaxWidthMm.ToString(CultureInfo.InvariantCulture) : string.Empty;

            Loaded += (_, _) =>
            {
                NameBox.Focus();
                NameBox.SelectAll();
            };
        }

        private async void OnSaveClick(object sender, RoutedEventArgs e)
        {
            if (_isSaving)
            {
                return;
            }

            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            ErrorText.Text = string.Empty;
            ErrorText.Visibility = Visibility.Collapsed;

            string trimmedName = NameBox.Text.Trim();
            if (trimmedName.Length == 0)
            {
                ShowError(loc.Get(LocalizationKeys.NewRecordNameRequired));
                NameBox.Focus();
                return;
            }

            uint parsedMaxWidth = _model.MaxWidthMm;
            if (_model.IsPrinter)
            {
                if (!uint.TryParse(MaxWidthBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedMaxWidth) ||
                    parsedMaxWidth < 1 ||
                    parsedMaxWidth > 100_000)
                {
                    ShowError(loc.Get(LocalizationKeys.NewRecordMaxWidthInvalid));
                    MaxWidthBox.Focus();
                    return;
                }
            }

            _model.Name = trimmedName;
            _model.MaxWidthMm = parsedMaxWidth;

            _isSaving = true;
            SaveButton.IsEnabled = false;
            try
            {
                string? err = await _onSaveAsync(_model);
                if (!string.IsNullOrWhiteSpace(err))
                {
                    ShowError(err!);
                    return;
                }

                DialogResult = true;
                Close();
            }
            catch (Exception ex)
            {
                ShowError(ex.Message);
            }
            finally
            {
                _isSaving = false;
                SaveButton.IsEnabled = true;
            }
        }

        private void OnCancelClick(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                if (_isSaving)
                {
                    return;
                }
                DialogResult = false;
                Close();
            }
        }

        private void ShowError(string message)
        {
            ErrorText.Text = message;
            ErrorText.Visibility = Visibility.Visible;
        }
    }
}
