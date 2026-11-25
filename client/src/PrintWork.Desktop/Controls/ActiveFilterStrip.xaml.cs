using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using PrintWork.Core.Contracts;
using PrintWork.Core.Filtering;
using PrintWork.Desktop.Resources;

namespace PrintWork.Desktop.Controls
{
    public partial class ActiveFilterStrip : UserControl
    {
        public ActiveFilterStrip()
        {
            InitializeComponent();
        }

        public event EventHandler<FilterChipSummary>? ChipRemoveRequested;
        public event EventHandler? ClearAllRequested;
        public event EventHandler? LoadMoreRequested;
        public event EventHandler? RevealAlertsRequested;
        public event EventHandler? RevealCreatedOrderRequested;

        public void UpdateState(
            IReadOnlyList<FilterChipSummary> chips,
            int visibleRows,
            int totalRows,
            bool hasMoreOrders,
            bool hasActiveFilters,
            int hiddenAlertCount,
            string? hiddenCreatedOrderCode)
        {
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            ChipsControl.ItemsSource = chips;
            RowScopeText.Text = loc.Format(LocalizationKeys.FilterShowingRowsFormat, visibleRows, totalRows);
            LoadMoreBtn.Visibility = hasMoreOrders ? Visibility.Visible : Visibility.Collapsed;

            bool showFilterBar = hasActiveFilters || hasMoreOrders || (chips is not null && chips.Count > 0);
            FilterBarBorder.Visibility = showFilterBar ? Visibility.Visible : Visibility.Collapsed;

            if (hiddenAlertCount > 0)
            {
                HiddenAlertText.Text = loc.Format(LocalizationKeys.HiddenAlertBannerFormat, hiddenAlertCount);
                HiddenAlertBanner.Visibility = Visibility.Visible;
            }
            else
            {
                HiddenAlertBanner.Visibility = Visibility.Collapsed;
            }

            if (!string.IsNullOrWhiteSpace(hiddenCreatedOrderCode))
            {
                HiddenCreatedText.Text = loc.Format(LocalizationKeys.NewRecordHiddenCreatedBanner, hiddenCreatedOrderCode!);
                HiddenCreatedBanner.Visibility = Visibility.Visible;
            }
            else
            {
                HiddenCreatedBanner.Visibility = Visibility.Collapsed;
            }

            bool anyVisible = showFilterBar || hiddenAlertCount > 0 || !string.IsNullOrWhiteSpace(hiddenCreatedOrderCode);
            Visibility = anyVisible ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnRemoveChipClick(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement { Tag: FilterChipSummary chip })
            {
                ChipRemoveRequested?.Invoke(this, chip);
            }
        }

        private void OnClearAllClick(object sender, RoutedEventArgs e)
            => ClearAllRequested?.Invoke(this, EventArgs.Empty);

        private void OnLoadMoreClick(object sender, RoutedEventArgs e)
            => LoadMoreRequested?.Invoke(this, EventArgs.Empty);

        private void OnRevealAlertsClick(object sender, RoutedEventArgs e)
            => RevealAlertsRequested?.Invoke(this, EventArgs.Empty);

        private void OnRevealCreatedClick(object sender, RoutedEventArgs e)
            => RevealCreatedOrderRequested?.Invoke(this, EventArgs.Empty);
    }
}
