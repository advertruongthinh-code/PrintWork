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
        private Func<OrderRowItem, bool>? _canSelectOrder;
        private Action? _onSelectionBlocked;
        private ListBox? _selectedOrderList;
        private bool _restoringSelection;

        public DeliveryCalendarView()
        {
            InitializeComponent();
            CalendarWeekBoard.MinWidth = CalendarWeekBoard.AlternationCount * (double)FindResource("OrderBoardColumnMinWidth");
            BuildMonthPickerButtons();
        }

        public void BindViewModel(
            DeliveryCalendarViewModel viewModel,
            Func<OrderRowItem, bool>? canSelectOrder = null,
            Action? onSelectionBlocked = null)
        {
            _vm = viewModel;
            _canSelectOrder = canSelectOrder;
            _onSelectionBlocked = onSelectionBlocked;
            DataContext = viewModel;
        }

        internal void MoveToolbarTo(Panel host)
        {
            if (CalendarSubbar.Parent is DockPanel original)
            {
                CalendarSubbar.DataContext = DataContext;
                NameScope.SetNameScope(CalendarSubbar, NameScope.GetNameScope(this));
                original.Children.Remove(CalendarSubbar);
                host.Children.Add(CalendarSubbar);
            }
        }

        internal void FocusAgendaSearch() => AgendaSearch.Focus();

        internal void ClearOrderSelection()
        {
            _selectedOrderList?.UnselectAll();
            _selectedOrderList = null;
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

        private void OnCalendarModeClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null)
            {
                _vm.IsWeekMode = ReferenceEquals(sender, CalendarWeekMode);
            }
        }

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

        private void OnCalendarSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_restoringSelection || _vm is null ||
                sender is not ListBox { IsVisible: true, SelectedItem: DeliveryCalendarAgendaItem item } list)
            {
                return;
            }

            if (_canSelectOrder?.Invoke(item.Order) == false)
            {
                _restoringSelection = true;
                try
                {
                    list.SelectedItem = e.RemovedItems.Count > 0 ? e.RemovedItems[0] : null;
                }
                finally
                {
                    _restoringSelection = false;
                }
                _onSelectionBlocked?.Invoke();
                return;
            }

            if (!ReferenceEquals(_selectedOrderList, list))
            {
                ClearOrderSelection();
                _selectedOrderList = list;
            }
            _vm.SelectOrder(item.Order);
        }
    }
}
