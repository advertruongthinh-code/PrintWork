using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;

namespace PrintWork.Core.ViewModels
{
    public sealed class DeliveryCalendarViewModel : ObservableObject
    {
        private IReadOnlyList<OrderRowItem> _sourceOrders = Array.Empty<OrderRowItem>();
        private readonly ILocalizationProvider? _workshopLocalization;
        private readonly Func<IReadOnlyList<string>>? _getActivePrinters;
        private DateTime? _nowUtcOverride;
        private int _currentYear;
        private int _currentMonth;
        private DateTime _selectedDate;
        private bool _isWeekMode;
        private string? _selectedStatusFilter;
        private string? _selectedStatusLabel;
        private string? _selectedPrinterFilter;
        private string _searchQuery = string.Empty;
        private string _displayAreaUnit = "m2";
        private OrderRowItem? _selectedOrder;

        private IReadOnlyList<DeliveryCalendarDayCell> _monthCells = Array.Empty<DeliveryCalendarDayCell>();
        private DeliveryCalendarDaySummary _daySummary = new(0, 0, 0, "0 m\u00B2", 0.0, Array.Empty<DeliveryCalendarFilterBucket>(), Array.Empty<DeliveryCalendarFilterBucket>());
        private IReadOnlyList<DeliveryCalendarAgendaItem> _agendaItems = Array.Empty<DeliveryCalendarAgendaItem>();
        private IReadOnlyList<DeliveryCalendarWeekColumn> _weekColumns = Array.Empty<DeliveryCalendarWeekColumn>();

        public DeliveryCalendarViewModel(DateTime? initialTodayVn = null, ILocalizationProvider? workshopLocalization = null,
            Func<IReadOnlyList<string>>? getActivePrinters = null)
        {
            _workshopLocalization = workshopLocalization;
            _getActivePrinters = getActivePrinters;
            DateTime today = (initialTodayVn ?? DeliveryCalendarProjector.GetVnToday()).Date;
            _currentYear = today.Year;
            _currentMonth = today.Month;
            _selectedDate = today;
            RefreshProjections();
        }

        public event EventHandler<OrderRowItem>? OrderSelected;

        public int CurrentYear
        {
            get => _currentYear;
            private set
            {
                if (SetProperty(ref _currentYear, value))
                {
                    OnPropertyChanged(nameof(MonthYearLabel));
                }
            }
        }

        public int CurrentMonth
        {
            get => _currentMonth;
            private set
            {
                if (SetProperty(ref _currentMonth, value))
                {
                    OnPropertyChanged(nameof(MonthYearLabel));
                }
            }
        }

        public string MonthYearLabel => string.Format(CultureInfo.InvariantCulture, "Th\u00E1ng {0:00}/{1:0000}", CurrentMonth, CurrentYear);

        public DateTime SelectedDate
        {
            get => _selectedDate;
            private set
            {
                if (SetProperty(ref _selectedDate, value.Date))
                {
                    OnPropertyChanged(nameof(SelectedDateHeader));
                }
            }
        }

        public string SelectedDateHeader => DeliveryCalendarProjector.FormatVietnameseDayHeader(SelectedDate);

        public bool IsWeekMode
        {
            get => _isWeekMode;
            set
            {
                if (SetProperty(ref _isWeekMode, value))
                {
                    OnPropertyChanged(nameof(IsMonthMode));
                }
            }
        }

        public bool IsMonthMode
        {
            get => !_isWeekMode;
            set => IsWeekMode = !value;
        }

        public string? SelectedStatusFilter
        {
            get => _selectedStatusFilter;
            private set
            {
                if (SetProperty(ref _selectedStatusFilter, value))
                {
                    OnPropertyChanged(nameof(HasStatusFilter));
                }
            }
        }

        public string? SelectedStatusLabel
        {
            get => _selectedStatusLabel;
            private set => SetProperty(ref _selectedStatusLabel, value);
        }

        public bool HasStatusFilter => !string.IsNullOrWhiteSpace(SelectedStatusFilter);

        public string? SelectedPrinterFilter
        {
            get => _selectedPrinterFilter;
            private set
            {
                if (SetProperty(ref _selectedPrinterFilter, value))
                {
                    OnPropertyChanged(nameof(HasPrinterFilter));
                }
            }
        }

        public bool HasPrinterFilter => !string.IsNullOrWhiteSpace(SelectedPrinterFilter);

        public string SearchQuery
        {
            get => _searchQuery;
            set
            {
                string next = value ?? string.Empty;
                if (SetProperty(ref _searchQuery, next))
                {
                    RefreshAgendaAndWeek();
                }
            }
        }

        public string DisplayAreaUnit
        {
            get => _displayAreaUnit;
            set
            {
                string next = string.IsNullOrWhiteSpace(value) ? "m2" : value;
                if (SetProperty(ref _displayAreaUnit, next))
                {
                    OnPropertyChanged(nameof(PrinterSummaryTitle));
                    RefreshProjections();
                }
            }
        }

        public OrderRowItem? SelectedOrder
        {
            get => _selectedOrder;
            private set => SetProperty(ref _selectedOrder, value);
        }

        public string? PrinterSummaryTitle => _workshopLocalization?.Format(
            LocalizationKeys.CalendarByPrinterRemaining, DisplayAreaUnit == "cm2" ? "cm\u00B2" : "m\u00B2");

        public IReadOnlyList<DeliveryCalendarDayCell> MonthCells
        {
            get => _monthCells;
            private set => SetProperty(ref _monthCells, value);
        }

        public DeliveryCalendarDaySummary DaySummary
        {
            get => _daySummary;
            private set => SetProperty(ref _daySummary, value);
        }

        public IReadOnlyList<DeliveryCalendarAgendaItem> AgendaItems
        {
            get => _agendaItems;
            private set
            {
                if (SetProperty(ref _agendaItems, value))
                {
                    OnPropertyChanged(nameof(IsAgendaEmpty));
                }
            }
        }

        public bool IsAgendaEmpty => AgendaItems.Count == 0;

        public IReadOnlyList<DeliveryCalendarWeekColumn> WeekColumns
        {
            get => _weekColumns;
            private set => SetProperty(ref _weekColumns, value);
        }

        public void UpdateOrders(IEnumerable<OrderRowItem> orders, DateTime? nowUtc = null)
        {
            _sourceOrders = orders?.ToList() ?? new List<OrderRowItem>();
            _nowUtcOverride = nowUtc;
            RefreshProjections();
        }

        public void GoToday()
        {
            DateTime today = DeliveryCalendarProjector.GetVnToday(_nowUtcOverride);
            CurrentYear = today.Year;
            CurrentMonth = today.Month;
            SelectedDate = today;
            RefreshProjections();
        }

        public void PreviousPeriod()
        {
            if (IsWeekMode)
            {
                DateTime target = SelectedDate.AddDays(-7);
                CurrentYear = target.Year;
                CurrentMonth = target.Month;
                SelectedDate = target;
            }
            else
            {
                DateTime prev = new DateTime(CurrentYear, CurrentMonth, 1).AddMonths(-1);
                CurrentYear = prev.Year;
                CurrentMonth = prev.Month;
                int day = Math.Min(SelectedDate.Day, DateTime.DaysInMonth(prev.Year, prev.Month));
                SelectedDate = new DateTime(prev.Year, prev.Month, day);
            }
            RefreshProjections();
        }

        public void NextPeriod()
        {
            if (IsWeekMode)
            {
                DateTime target = SelectedDate.AddDays(7);
                CurrentYear = target.Year;
                CurrentMonth = target.Month;
                SelectedDate = target;
            }
            else
            {
                DateTime next = new DateTime(CurrentYear, CurrentMonth, 1).AddMonths(1);
                CurrentYear = next.Year;
                CurrentMonth = next.Month;
                int day = Math.Min(SelectedDate.Day, DateTime.DaysInMonth(next.Year, next.Month));
                SelectedDate = new DateTime(next.Year, next.Month, day);
            }
            RefreshProjections();
        }

        public void SelectMonthYear(int year, int month)
        {
            int clampedMonth = Math.Max(1, Math.Min(12, month));
            int clampedYear = Math.Max(2000, Math.Min(2100, year));
            CurrentYear = clampedYear;
            CurrentMonth = clampedMonth;
            int day = Math.Min(SelectedDate.Day, DateTime.DaysInMonth(clampedYear, clampedMonth));
            SelectedDate = new DateTime(clampedYear, clampedMonth, day);
            RefreshProjections();
        }

        public void SelectDate(DateTime date)
        {
            SelectedDate = date.Date;
            CurrentYear = date.Year;
            CurrentMonth = date.Month;
            RefreshProjections();
        }

        public void ToggleStatusFilter(string statusTone, string? statusLabel = null)
        {
            if (string.Equals(SelectedStatusFilter, statusTone, StringComparison.Ordinal))
            {
                SelectedStatusFilter = null;
                SelectedStatusLabel = null;
            }
            else
            {
                SelectedStatusFilter = statusTone;
                SelectedStatusLabel = string.IsNullOrWhiteSpace(statusLabel) ? statusTone : statusLabel;
            }
            RefreshProjections();
        }

        public void ClearStatusFilter()
        {
            if (HasStatusFilter)
            {
                SelectedStatusFilter = null;
                SelectedStatusLabel = null;
                RefreshProjections();
            }
        }

        public void TogglePrinterFilter(string printerName)
        {
            if (string.Equals(SelectedPrinterFilter, printerName, StringComparison.Ordinal))
            {
                SelectedPrinterFilter = null;
            }
            else
            {
                SelectedPrinterFilter = printerName;
            }
            RefreshProjections();
        }

        public void ClearPrinterFilter()
        {
            if (HasPrinterFilter)
            {
                SelectedPrinterFilter = null;
                RefreshProjections();
            }
        }

        public void SelectOrder(OrderRowItem? order)
        {
            if (order is null)
            {
                return;
            }
            SelectedOrder = order;
            OrderSelected?.Invoke(this, order);
        }

        private void RefreshProjections()
        {
            MonthCells = DeliveryCalendarProjector.BuildMonthGrid(
                CurrentYear,
                CurrentMonth,
                SelectedDate,
                _sourceOrders,
                _nowUtcOverride);

            DaySummary = DeliveryCalendarProjector.BuildDaySummary(
                SelectedDate,
                _sourceOrders,
                SelectedStatusFilter,
                SelectedPrinterFilter,
                DisplayAreaUnit,
                _workshopLocalization,
                _getActivePrinters?.Invoke());

            RefreshAgendaAndWeek();
        }

        private void RefreshAgendaAndWeek()
        {
            AgendaItems = DeliveryCalendarProjector.BuildDayAgenda(
                SelectedDate,
                _sourceOrders,
                SelectedStatusFilter,
                SelectedPrinterFilter,
                SearchQuery,
                DisplayAreaUnit,
                _nowUtcOverride);

            WeekColumns = DeliveryCalendarProjector.BuildWeekColumns(
                SelectedDate,
                _sourceOrders,
                SelectedStatusFilter,
                SelectedPrinterFilter,
                SearchQuery,
                DisplayAreaUnit,
                _nowUtcOverride);
        }
    }
}
