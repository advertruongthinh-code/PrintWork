using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Services;

namespace PrintWork.Desktop.Controls
{
    public partial class WorkshopNotionCardGrid : UserControl
    {
        private sealed class CardThumbBindingState
        {
            public long? OrderId;
            public string? ThumbKey;
            public CancellationTokenSource? LoadCts;
        }

        private readonly CardRowProjectionAdapter _adapter = new();
        private readonly ConditionalWeakTable<Image, CardThumbBindingState> _thumbStates = new();
        private readonly HashSet<Image> _activeImages = new();
        private IReadOnlyList<OrderRowItem> _currentItems = Array.Empty<OrderRowItem>();
        private ThumbnailFetchScheduler? _scheduler;
        private WpfThumbnailImageCache? _imageCache;
        private int _columnsPerRow = 2;
        private ScrollViewer? _scrollViewer;

        public WorkshopNotionCardGrid()
        {
            InitializeComponent();
        }

        public event EventHandler<OrderRowItem>? OrderSelected;
        public event EventHandler<OrderRowItem>? OpenFileRequested;
        public event EventHandler<OrderRowItem>? CompleteRequested;
        public event EventHandler<OrderRowItem>? CardStageToggled;

        public int ColumnsPerRow => _columnsPerRow;
        public int ProjectedRowCount => _adapter.Rows.Count;
        public bool HasAttachedItems => RowsListBox.ItemsSource is not null;

        public void ConfigureThumbnails(ThumbnailFetchScheduler scheduler, WpfThumbnailImageCache imageCache)
        {
            _scheduler = scheduler;
            _imageCache = imageCache;
        }

        public void SetItems(IReadOnlyList<OrderRowItem> orderedItems, long? anchorOrderId = null)
        {
            _currentItems = orderedItems ?? Array.Empty<OrderRowItem>();
            double width = ActualWidth > 0.0 ? ActualWidth : (RowsListBox.ActualWidth > 0.0 ? RowsListBox.ActualWidth : 900.0);
            _columnsPerRow = CardRowProjectionAdapter.ComputeColumnsPerRow(width);
            int anchorRow = _adapter.Project(_currentItems, _columnsPerRow, anchorOrderId);
            if (!ReferenceEquals(RowsListBox.ItemsSource, _adapter.Rows))
            {
                RowsListBox.ItemsSource = _adapter.Rows;
            }
            if (anchorRow >= 0 && anchorRow < _adapter.Rows.Count)
            {
                RowsListBox.ScrollIntoView(_adapter.Rows[anchorRow]);
            }
        }

        public void Detach()
        {
            CancelAllThumbnailLoads();
            _currentItems = Array.Empty<OrderRowItem>();
            RowsListBox.ItemsSource = null;
            _adapter.Rows.Clear();
        }

        public long? GetFirstVisibleOrderId()
        {
            if (_adapter.Rows.Count == 0)
            {
                return null;
            }
            _scrollViewer ??= FindVisualChild<ScrollViewer>(RowsListBox);
            int idx = _scrollViewer is not null
                ? Math.Max(0, Math.Min(_adapter.Rows.Count - 1, (int)Math.Floor(_scrollViewer.VerticalOffset)))
                : 0;
            IReadOnlyList<OrderRowItem> bucket = _adapter.Rows[idx].Items;
            return bucket.Count > 0 ? bucket[0].Id : null;
        }

        public void ScrollToOrderId(long? orderId)
        {
            if (!orderId.HasValue || _adapter.Rows.Count == 0)
            {
                return;
            }
            foreach (CardRowBucket row in _adapter.Rows)
            {
                foreach (OrderRowItem item in row.Items)
                {
                    if (item.Id == orderId.Value)
                    {
                        RowsListBox.ScrollIntoView(row);
                        return;
                    }
                }
            }
        }

        public void CancelAllThumbnailLoads()
        {
            foreach (Image img in _activeImages)
            {
                if (_thumbStates.TryGetValue(img, out CardThumbBindingState? state))
                {
                    CancelStateLoad(state);
                }
                img.Source = null;
            }
            _activeImages.Clear();
        }

        private void OnListSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (RowsListBox.ItemsSource is null || _currentItems.Count == 0)
            {
                return;
            }
            int nextCols = CardRowProjectionAdapter.ComputeColumnsPerRow(e.NewSize.Width);
            if (nextCols == _columnsPerRow)
            {
                return;
            }
            long? anchor = GetFirstVisibleOrderId();
            _columnsPerRow = nextCols;
            int anchorRow = _adapter.Project(_currentItems, _columnsPerRow, anchor);
            if (anchorRow >= 0 && anchorRow < _adapter.Rows.Count)
            {
                RowsListBox.ScrollIntoView(_adapter.Rows[anchorRow]);
            }
        }

        private void OnListScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            _scrollViewer ??= e.OriginalSource as ScrollViewer;
        }

        private void OnCardDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (sender is Border border && border.DataContext is OrderRowItem row)
            {
                Image? img = FindVisualChild<Image>(border);
                if (img is not null)
                {
                    BindThumbnail(img, row);
                }
            }
        }

        private void OnCardThumbImageLoaded(object sender, RoutedEventArgs e)
        {
            if (sender is Image img)
            {
                _activeImages.Add(img);
                BindThumbnail(img, img.DataContext as OrderRowItem);
            }
        }

        private void OnCardThumbImageUnloaded(object sender, RoutedEventArgs e)
        {
            if (sender is Image img)
            {
                _activeImages.Remove(img);
                if (_thumbStates.TryGetValue(img, out CardThumbBindingState? state))
                {
                    CancelStateLoad(state);
                    state.OrderId = null;
                    state.ThumbKey = null;
                }
                img.Source = null;
            }
        }

        private void OnCardThumbImageDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (sender is Image img)
            {
                BindThumbnail(img, e.NewValue as OrderRowItem);
            }
        }

        private void BindThumbnail(Image img, OrderRowItem? row)
        {
            CardThumbBindingState state = _thumbStates.GetOrCreateValue(img);
            long? nextId = row?.Id;
            string? nextKey = row?.ThumbKey;

            bool identityChanged = state.OrderId != nextId ||
                !string.Equals(state.ThumbKey, nextKey, StringComparison.Ordinal);

            if (identityChanged)
            {
                CancelStateLoad(state);
                // Synchronously clear stale recycled image before scheduling next load.
                img.Source = null;
                state.OrderId = nextId;
                state.ThumbKey = nextKey;
            }

            if (row is null || string.IsNullOrWhiteSpace(nextKey) || _scheduler is null || _imageCache is null)
            {
                return;
            }

            if (_imageCache.TryGet(nextKey!, 160, out BitmapSource? cached) && cached is not null)
            {
                img.Source = cached;
                return;
            }

            if (state.LoadCts is not null)
            {
                return;
            }

            var cts = new CancellationTokenSource();
            state.LoadCts = cts;
            long capturedOrderId = row.Id;
            int? capturedFileVersion = row.FileVersion > 0 ? row.FileVersion : (int?)null;
            string capturedKey = nextKey!;
            _ = LoadCardThumbnailAsync(img, state, capturedOrderId, capturedFileVersion, capturedKey, cts);
        }

        private async Task LoadCardThumbnailAsync(
            Image img,
            CardThumbBindingState state,
            long orderId,
            int? fileVersion,
            string thumbKey,
            CancellationTokenSource cts)
        {
            try
            {
                if (_scheduler is null || _imageCache is null)
                {
                    return;
                }
                var req = new ThumbnailRequest(
                    thumbKey,
                    ThumbnailTargetKind.Order,
                    ThumbnailPriority.Grid,
                    orderId: orderId,
                    fileVersion: fileVersion);
                ThumbnailResult result = await _scheduler.FetchAsync(req, cts.Token);
                if (cts.IsCancellationRequested ||
                    result.State != ThumbnailLoadState.Ready ||
                    result.Bytes is null ||
                    result.Bytes.Length == 0)
                {
                    return;
                }
                BitmapSource? bmp = _imageCache.DecodeAndCache(thumbKey, result.Bytes, 160);
                if (cts.IsCancellationRequested || bmp is null)
                {
                    return;
                }
                if (state.OrderId == orderId && string.Equals(state.ThumbKey, thumbKey, StringComparison.Ordinal))
                {
                    img.Source = bmp;
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when card scrolls out of viewport or is recycled.
            }
            catch
            {
                // Card falls back cleanly to placeholder icon.
            }
            finally
            {
                if (ReferenceEquals(state.LoadCts, cts))
                {
                    state.LoadCts = null;
                }
                cts.Dispose();
            }
        }

        private static void CancelStateLoad(CardThumbBindingState state)
        {
            CancellationTokenSource? cts = state.LoadCts;
            state.LoadCts = null;
            if (cts is not null)
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Ignore already-disposed token source.
                }
            }
        }

        private void OnCardMouseLeftButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.DataContext is OrderRowItem row)
            {
                OrderSelected?.Invoke(this, row);
            }
        }

        private void OnCardStageCheckBoxClick(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (sender is CheckBox cb && cb.DataContext is OrderRowItem row)
            {
                CardStageToggled?.Invoke(this, row);
            }
        }

        private void OnCardOpenFileClick(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (sender is FrameworkElement fe && fe.DataContext is OrderRowItem row)
            {
                OpenFileRequested?.Invoke(this, row);
            }
        }

        private void OnCardCompleteClick(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (sender is FrameworkElement fe && fe.DataContext is OrderRowItem row)
            {
                CompleteRequested?.Invoke(this, row);
            }
        }

        private static T? FindVisualChild<T>(DependencyObject root) where T : DependencyObject
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is T match)
                {
                    return match;
                }
                T? nested = FindVisualChild<T>(child);
                if (nested is not null)
                {
                    return nested;
                }
            }
            return null;
        }
    }
}
