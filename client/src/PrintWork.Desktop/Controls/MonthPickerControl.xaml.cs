using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace PrintWork.Desktop.Controls
{
    public partial class MonthPickerControl : UserControl
    {
        private static readonly Regex YearMonthRegex = new(
            @"^([0-9]{4})-(0[1-9]|1[0-2])$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        public static readonly DependencyProperty SelectedYearMonthProperty = DependencyProperty.Register(
            nameof(SelectedYearMonth),
            typeof(string),
            typeof(MonthPickerControl),
            new FrameworkPropertyMetadata(
                DateTime.Now.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
                OnSelectedYearMonthChanged));

        public static readonly DependencyProperty IsPopupOpenProperty = DependencyProperty.Register(
            nameof(IsPopupOpen),
            typeof(bool),
            typeof(MonthPickerControl),
            new PropertyMetadata(false, OnPopupOpenChanged));

        private int _displayYear = DateTime.Now.Year;
        private int _selectedYear = DateTime.Now.Year;
        private int _selectedMonth = DateTime.Now.Month;
        private readonly Button[] _monthButtons = new Button[12];

        public MonthPickerControl()
        {
            InitializeComponent();
            BuildMonthButtons();
            SyncFromProperty(SelectedYearMonth);
        }

        public event EventHandler<string>? MonthChanged;

        public string SelectedYearMonth
        {
            get => (string)(GetValue(SelectedYearMonthProperty) ?? string.Empty);
            set => SetValue(SelectedYearMonthProperty, value);
        }

        public bool IsPopupOpen
        {
            get => (bool)GetValue(IsPopupOpenProperty);
            set => SetValue(IsPopupOpenProperty, value);
        }

        private static void OnSelectedYearMonthChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is MonthPickerControl ctrl)
            {
                ctrl.SyncFromProperty(e.NewValue as string);
            }
        }

        private static void OnPopupOpenChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is MonthPickerControl ctrl && e.NewValue is true)
            {
                ctrl._displayYear = ctrl._selectedYear;
                ctrl.RefreshPopupVisuals();
            }
        }

        private void BuildMonthButtons()
        {
            MonthsGrid.Children.Clear();
            for (int m = 1; m <= 12; m++)
            {
                int monthNumber = m;
                var btn = new Button
                {
                    Content = $"T{monthNumber}",
                    Margin = new Thickness(2),
                    MinHeight = 30,
                    Padding = new Thickness(4, 2, 4, 2),
                    Tag = monthNumber,
                };
                btn.Click += (_, _) => SelectMonth(_displayYear, monthNumber, closePopup: true);
                _monthButtons[m - 1] = btn;
                MonthsGrid.Children.Add(btn);
            }
        }

        private void SyncFromProperty(string? value)
        {
            Match m = YearMonthRegex.Match((value ?? string.Empty).Trim());
            if (m.Success &&
                int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int y) &&
                int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mo))
            {
                _selectedYear = y;
                _selectedMonth = mo;
                _displayYear = y;
            }
            RefreshPopupVisuals();
        }

        private void RefreshPopupVisuals()
        {
            YearText.Text = _displayYear.ToString("0000", CultureInfo.InvariantCulture);
            for (int m = 1; m <= 12; m++)
            {
                Button btn = _monthButtons[m - 1];
                bool isSelected = _displayYear == _selectedYear && m == _selectedMonth;
                if (isSelected)
                {
                    btn.Style = TryFindResource("PrimaryButton") as Style;
                }
                else
                {
                    btn.Style = TryFindResource("GhostButton") as Style;
                    btn.ClearValue(ForegroundProperty);
                }
            }
        }

        private void SelectMonth(int year, int month, bool closePopup)
        {
            int clampedYear = Math.Max(2000, Math.Min(2100, year));
            int clampedMonth = Math.Max(1, Math.Min(12, month));
            string formatted = $"{clampedYear:0000}-{clampedMonth:00}";
            _selectedYear = clampedYear;
            _selectedMonth = clampedMonth;
            _displayYear = clampedYear;
            SetCurrentValue(SelectedYearMonthProperty, formatted);
            RefreshPopupVisuals();
            if (closePopup)
            {
                IsPopupOpen = false;
            }
            MonthChanged?.Invoke(this, formatted);
        }

        private void OnPrevYearClick(object sender, RoutedEventArgs e)
        {
            SelectMonth(_displayYear - 1, _selectedMonth, closePopup: false);
        }

        private void OnNextYearClick(object sender, RoutedEventArgs e)
        {
            SelectMonth(_displayYear + 1, _selectedMonth, closePopup: false);
        }

        private void OnControlPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && IsPopupOpen)
            {
                e.Handled = true;
                IsPopupOpen = false;
                TriggerButton.Focus();
            }
        }
    }
}
