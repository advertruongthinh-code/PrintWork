using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using MahApps.Metro.IconPacks;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Services;

namespace PrintWork.Desktop.Controls
{
    public partial class DetailThumbnailPreview : UserControl
    {
        public const int DetailDecodePixelWidth = 320;

        public static readonly DependencyProperty PreviewOnlyProperty = DependencyProperty.Register(
            nameof(PreviewOnly), typeof(bool), typeof(DetailThumbnailPreview), new PropertyMetadata(false));

        private ThumbnailFetchScheduler? _scheduler;
        private WpfThumbnailImageCache? _imageCache;
        private Func<Task>? _onKeyChanged;
        private CancellationTokenSource? _loadCts;
        private long? _activeOrderId;
        private string? _activeThumbKey;
        private bool _isDisposed;

        public DetailThumbnailPreview()
        {
            InitializeComponent();
        }

        public bool PreviewOnly
        {
            get => (bool)GetValue(PreviewOnlyProperty);
            set => SetValue(PreviewOnlyProperty, value);
        }

        public event RoutedEventHandler? OpenFileRequested;

        public void Configure(
            ThumbnailFetchScheduler scheduler,
            WpfThumbnailImageCache imageCache,
            Func<Task>? onKeyChanged = null)
        {
            _scheduler = scheduler;
            _imageCache = imageCache;
            _onKeyChanged = onKeyChanged;
        }

        public void Clear()
        {
            CancelActiveLoad();
            _activeOrderId = null;
            _activeThumbKey = null;
            PreviewImage.Source = null;
            PreviewImage.Visibility = Visibility.Collapsed;
            PlaceholderPanel.Visibility = Visibility.Visible;
            PlaceholderIcon.Kind = PackIconLucideKind.Image;
            PlaceholderText.Text = DesktopLocalizationProvider.Instance.Get(LocalizationKeys.ThumbNoPreview);
            FileSummaryText.Text = "-";
            FileSummaryText.ToolTip = null;
            OpenFileBtn.IsEnabled = false;
        }

        public void DisposeResources()
        {
            _isDisposed = true;
            Clear();
        }

        public void LoadOrderThumbnail(
            long? orderId,
            string? thumbKey,
            int? fileVersion,
            string? filePathDisplay,
            bool canOpenFile)
        {
            CancelActiveLoad();
            PreviewImage.Source = null;
            PreviewImage.Visibility = Visibility.Collapsed;
            PlaceholderPanel.Visibility = Visibility.Visible;

            _activeOrderId = orderId;
            _activeThumbKey = thumbKey;
            OpenFileBtn.IsEnabled = canOpenFile;
            string summary = string.IsNullOrWhiteSpace(filePathDisplay) ? "-" : filePathDisplay!;
            FileSummaryText.Text = summary;
            FileSummaryText.ToolTip = string.IsNullOrWhiteSpace(filePathDisplay) ? null : filePathDisplay;

            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            if (!orderId.HasValue || string.IsNullOrWhiteSpace(thumbKey))
            {
                PlaceholderIcon.Kind = PackIconLucideKind.Image;
                PlaceholderText.Text = loc.Get(LocalizationKeys.ThumbNoPreview);
                return;
            }

            if (_imageCache is not null &&
                _imageCache.TryGet(thumbKey, DetailDecodePixelWidth, out BitmapSource? cached) &&
                cached is not null)
            {
                ShowImage(cached);
                return;
            }

            if (_scheduler is null || _imageCache is null || _isDisposed)
            {
                PlaceholderIcon.Kind = PackIconLucideKind.ImageOff;
                PlaceholderText.Text = loc.Get(LocalizationKeys.ThumbUnavailable);
                return;
            }

            PlaceholderIcon.Kind = PackIconLucideKind.LoaderCircle;
            PlaceholderText.Text = loc.Get(LocalizationKeys.ThumbLoading);

            var cts = new CancellationTokenSource();
            _loadCts = cts;
            _ = LoadAsync(orderId.Value, thumbKey!, fileVersion, cts.Token);
        }

        private async Task LoadAsync(long orderId, string thumbKey, int? fileVersion, CancellationToken ct)
        {
            try
            {
                ThumbnailResult result = await _scheduler!.FetchAsync(
                    new ThumbnailRequest(
                        thumbKey,
                        ThumbnailTargetKind.Order,
                        ThumbnailPriority.Detail,
                        orderId: orderId,
                        fileVersion: fileVersion > 0 ? fileVersion : null),
                    ct);

                if (ct.IsCancellationRequested || _isDisposed ||
                    _activeOrderId != orderId ||
                    !string.Equals(_activeThumbKey, thumbKey, StringComparison.Ordinal))
                {
                    return;
                }

                ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
                switch (result.State)
                {
                    case ThumbnailLoadState.Ready when result.Bytes is not null && result.Bytes.Length > 0:
                    {
                        BitmapSource? decoded = await Task.Run(
                            () => _imageCache!.DecodeAndCache(thumbKey, result.Bytes, DetailDecodePixelWidth),
                            ct);
                        if (ct.IsCancellationRequested || _isDisposed ||
                            _activeOrderId != orderId ||
                            !string.Equals(_activeThumbKey, thumbKey, StringComparison.Ordinal))
                        {
                            return;
                        }
                        if (decoded is not null)
                        {
                            ShowImage(decoded);
                        }
                        else
                        {
                            ShowFallback(PackIconLucideKind.ImageOff, loc.Get(LocalizationKeys.ThumbFailed));
                        }
                        break;
                    }
                    case ThumbnailLoadState.Unsupported:
                        ShowFallback(PackIconLucideKind.FileX, loc.Get(LocalizationKeys.ThumbUnsupported));
                        break;
                    case ThumbnailLoadState.Unavailable:
                        ShowFallback(PackIconLucideKind.CloudOff, loc.Get(LocalizationKeys.ThumbUnavailable));
                        break;
                    case ThumbnailLoadState.KeyChanged:
                        ShowFallback(PackIconLucideKind.RefreshCw, loc.Get(LocalizationKeys.ThumbLoading));
                        if (_onKeyChanged is not null)
                        {
                            await _onKeyChanged();
                        }
                        break;
                    case ThumbnailLoadState.Missing:
                        ShowFallback(PackIconLucideKind.Image, loc.Get(LocalizationKeys.ThumbNoPreview));
                        break;
                    case ThumbnailLoadState.Cancelled:
                        break;
                    default:
                        ShowFallback(PackIconLucideKind.ImageOff, loc.Get(LocalizationKeys.ThumbFailed));
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                // Ignored when switching orders quickly.
            }
            catch
            {
                if (!ct.IsCancellationRequested && !_isDisposed)
                {
                    ShowFallback(
                        PackIconLucideKind.ImageOff,
                        DesktopLocalizationProvider.Instance.Get(LocalizationKeys.ThumbFailed));
                }
            }
        }

        private void ShowImage(BitmapSource image)
        {
            PreviewImage.Source = image;
            PreviewImage.Visibility = Visibility.Visible;
            PlaceholderPanel.Visibility = Visibility.Collapsed;
        }

        private void ShowFallback(PackIconLucideKind icon, string message)
        {
            PreviewImage.Source = null;
            PreviewImage.Visibility = Visibility.Collapsed;
            PlaceholderIcon.Kind = icon;
            PlaceholderText.Text = message;
            PlaceholderPanel.Visibility = Visibility.Visible;
        }

        private void CancelActiveLoad()
        {
            if (_loadCts is not null)
            {
                try
                {
                    _loadCts.Cancel();
                }
                finally
                {
                    _loadCts.Dispose();
                    _loadCts = null;
                }
            }
        }

        private void OnOpenFileButtonClick(object sender, RoutedEventArgs e)
        {
            OpenFileRequested?.Invoke(this, e);
        }
    }
}
