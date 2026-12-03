using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;

namespace PrintWork.Desktop.Views.Tabs
{
    public partial class DeliveryCalendarView : UserControl
    {
        private DeliveryCalendarViewModel? _vm;

        public DeliveryCalendarView()
        {
            InitializeComponent();
            BuildMonthPickerButtons();
        }

        public void BindViewModel(DeliveryCalendarViewModel viewModel)
        {
            _vm = viewModel;
            DataContext = viewModel;
        }

        private void BuildMonthPickerButtons()
        {
            MonthPickerGrid.Children.Clear();
            for (int m = 1; m <= 12; m++)
            {
                int month = m;
                var btn = new Button
                {
                    Content = string.Format(CultureInfo.InvariantCulture, "T{0}", month),
                    Height = 30,
                    Margin = new Thickness(2),
                    Padding = new Thickness(0),
                    BorderThickness = new Thickness(0),
                };
                btn.Click += (_, _) =>
                {
                    if (_vm is not null && int.TryParse(PopupYearText.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int yr))
                    {
                        _vm.SelectMonthYear(yr, month);
                    }
                    MonthPickerToggle.IsChecked = false;
                };
                MonthPickerGrid.Children.Add(btn);
            }
        }

        private void OnTodayClick(object sender, RoutedEventArgs e)
            => _vm?.GoToday();

        private void OnPrevPeriodClick(object sender, RoutedEventArgs e)
            => _vm?.PreviousPeriod();

        private void OnNextPeriodClick(object sender, RoutedEventArgs e)
            => _vm?.NextPeriod();

        private void OnMonthYearPopupOpened(object? sender, EventArgs e)
        {
            if (_vm is not null)
            {
                PopupYearText.Text = _vm.CurrentYear.ToString(CultureInfo.InvariantCulture);
            }
        }

        private void OnPopupPrevYearClick(object sender, RoutedEventArgs e)
        {
            if (int.TryParse(PopupYearText.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int yr))
            {
                PopupYearText.Text = Math.Max(2000, yr - 1).ToString(CultureInfo.InvariantCulture);
            }
        }

        private void OnPopupNextYearClick(object sender, RoutedEventArgs e)
        {
            if (int.TryParse(PopupYearText.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int yr))
            {
                PopupYearText.Text = Math.Min(2100, yr + 1).ToString(CultureInfo.InvariantCulture);
            }
        }

        private void OnDayCellClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && sender is FrameworkElement fe && fe.Tag is DateTime date)
            {
                _vm.SelectDate(date);
            }
        }

        private void OnStatusFilterRowClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && sender is FrameworkElement fe && fe.Tag is DeliveryCalendarFilterBucket bucket)
            {
                _vm.ToggleStatusFilter(bucket.Key, bucket.Label);
            }
        }

        private void OnPrinterFilterRowClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null && sender is FrameworkElement fe && fe.Tag is string printerName)
            {
                _vm.TogglePrinterFilter(printerName);
            }
        }

        private void OnClearStatusFilterClick(object sender, RoutedEventArgs e)
            => _vm?.ClearStatusFilter();

        private void OnClearPrinterFilterClick(object sender, RoutedEventArgs e)
            => _vm?.ClearPrinterFilter();

        private void OnAgendaSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_vm is not null && AgendaListBox.SelectedItem is DeliveryCalendarAgendaItem item)
            {
                _vm.SelectOrder(item.Order);
            }
        }

        private void OnWeekItemSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_vm is not null && sender is ListBox lb && lb.SelectedItem is DeliveryCalendarAgendaItem item)
            {
                _vm.SelectOrder(item.Order);
            }
        }
    }
}
