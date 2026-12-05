using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Core.Services;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Controls
{
    public partial class TwelveHourDateTimePicker : UserControl
    {
        private static readonly string[] Hours = Enumerable.Range(1, 12)
            .Select(hour => hour.ToString("00", CultureInfo.InvariantCulture)).ToArray();

        private static readonly string[] Minutes = Enumerable.Range(0, 60)
            .Select(minute => minute.ToString("00", CultureInfo.InvariantCulture)).ToArray();

        private static readonly long MinEpoch = DateTimeOffset.MinValue.ToUnixTimeSeconds();
        private static readonly long MaxEpoch = new DateTimeOffset(DateTime.MaxValue, FilterValueHelper.VietnamOffset)
            .ToUnixTimeSeconds();

        public static readonly DependencyProperty SelectedEpochSecondsProperty = DependencyProperty.Register(
            nameof(SelectedEpochSeconds),
            typeof(long?),
            typeof(TwelveHourDateTimePicker),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnEpochChanged));

        public static readonly DependencyProperty IsCompletionTimeProperty = DependencyProperty.Register(
            nameof(IsCompletionTime),
            typeof(bool),
            typeof(TwelveHourDateTimePicker),
            new PropertyMetadata(false, OnEpochChanged));

        private bool _syncing;

        public TwelveHourDateTimePicker()
        {
            InitializeComponent();
            HourInput.ItemsSource = Hours;
            MinuteInput.ItemsSource = Minutes;
            SyncInputs();

            DateInput.SelectedDateChanged += OnInputChanged;
            HourInput.SelectionChanged += OnInputChanged;
            MinuteInput.SelectionChanged += OnInputChanged;
            PeriodInput.SelectionChanged += OnInputChanged;
        }

        public long? SelectedEpochSeconds
        {
            get => (long?)GetValue(SelectedEpochSecondsProperty);
            set => SetValue(SelectedEpochSecondsProperty, value);
        }

        public bool IsCompletionTime
        {
            get => (bool)GetValue(IsCompletionTimeProperty);
            set => SetValue(IsCompletionTimeProperty, value);
        }

        private static void OnEpochChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
            => ((TwelveHourDateTimePicker)sender).SyncInputs();

        private void SyncInputs()
        {
            DateTimeOffset? local = SelectedEpochSeconds is long epoch && epoch >= MinEpoch && epoch <= MaxEpoch
                ? DateTimeOffset.FromUnixTimeSeconds(epoch).ToOffset(FilterValueHelper.VietnamOffset)
                : (DateTimeOffset?)null;
            int hour = local?.Hour ?? 12;

            _syncing = true;
            try
            {
                DateInput.SelectedDate = local?.Date;
                DateInput.DisplayDate = local?.Date ?? DateTimeOffset.UtcNow.ToOffset(FilterValueHelper.VietnamOffset).Date;
                HourInput.SelectedIndex = (hour + 11) % 12;
                MinuteInput.SelectedIndex = local?.Minute ?? 0;
                PeriodInput.SelectedIndex = hour / 12;
                HourInput.IsEnabled = local.HasValue;
                MinuteInput.IsEnabled = local.HasValue;
                PeriodInput.IsEnabled = local.HasValue;
                ClearButton.Visibility = IsCompletionTime ? Visibility.Collapsed : Visibility.Visible;
                ClearButton.IsEnabled = SelectedEpochSeconds.HasValue;
                ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                AutomationProperties.SetName(DeliveryEditorButton,
                    loc.Get(IsCompletionTime ? LocalizationKeys.ColDoneAt : LocalizationKeys.ColExpectedDelivery));
                DeliveryDisplay.Text = local.HasValue
                    ? ClientXlsxExporter.FormatExpectedDelivery12h(SelectedEpochSeconds)
                    : (IsCompletionTime ? "-" : loc.Get(LocalizationKeys.DeliveryPickerUnscheduled));
            }
            finally
            {
                _syncing = false;
            }
        }

        private void OnInputChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncing)
            {
                return;
            }

            if (DateInput.SelectedDate is not DateTime date)
            {
                if (sender == DateInput)
                {
                    SetCurrentValue(SelectedEpochSecondsProperty, null);
                }

                return;
            }

            int hour = (HourInput.SelectedIndex + 1) % 12 + PeriodInput.SelectedIndex * 12;
            DateTime local = DateTime.SpecifyKind(date.Date, DateTimeKind.Unspecified)
                .AddHours(hour).AddMinutes(MinuteInput.SelectedIndex);
            if (local.Ticks < FilterValueHelper.VietnamOffset.Ticks)
            {
                SyncInputs();
                return;
            }

            long epoch = new DateTimeOffset(local, FilterValueHelper.VietnamOffset).ToUnixTimeSeconds();
            SetCurrentValue(SelectedEpochSecondsProperty, epoch);
        }

        private void OnClearClick(object sender, RoutedEventArgs e)
        {
            DateInput.Focus();
            SetCurrentValue(SelectedEpochSecondsProperty, null);
        }

        private void OnEditorClick(object sender, RoutedEventArgs e)
        {
            DeliveryEditor.IsOpen = true;
        }

        private void OnEditorOpened(object? sender, EventArgs e)
        {
            DateInput.Focus();
        }

        private void OnEditorPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Escape || DateInput.IsDropDownOpen ||
                HourInput.IsDropDownOpen || MinuteInput.IsDropDownOpen || PeriodInput.IsDropDownOpen)
            {
                return;
            }

            DeliveryEditor.IsOpen = false;
            DeliveryEditorButton.Focus();
            e.Handled = true;
        }

        private void CloseEditorWhenUnavailable(object sender, DependencyPropertyChangedEventArgs e)
        {
            if ((!IsEnabled || !IsVisible) && DeliveryEditor is not null)
            {
                DeliveryEditor.IsOpen = false;
            }
        }
    }
}
