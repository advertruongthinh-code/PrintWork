using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PrintWork.Core.Contracts;
using PrintWork.Core.Services;
using PrintWork.Core.ViewModels;
using PrintWork.Desktop.Resources;
using PrintWork.Desktop.Services;

namespace PrintWork.Desktop.Controls
{
    public partial class DropzoneExplorerView : UserControl
    {
        public const int GridDecodePixelWidth = 160;
        public const int BulkConfirmThreshold = 5;

        private readonly ConditionalWeakTable<Image, ImageLoadState> _imageStates = new();
        private readonly HashSet<Image> _activeImages = new();
        private readonly GridView _detailsGridView;
        private readonly DataTemplate _contentTemplate;

        private OfficeShellViewModel? _vm;
        private ThumbnailFetchScheduler? _scheduler;
        private WpfThumbnailImageCache? _imageCache;
        private bool _isDisposed;
        private bool _syncingSelection;

        public DropzoneExplorerView()
        {
            InitializeComponent();
            _contentTemplate = (DataTemplate)Resources["ContentModeItemTemplate"];
            _detailsGridView = BuildDetailsGridView();

            DataContextChanged += OnDataContextChanged;
            Unloaded += OnControlUnloaded;
            ApplyViewMode(DropzoneViewMode.Details);
        }

        public Func<string, string, bool>? ConfirmBulkAction { get; set; }
        public Action<string, string>? ShowLimitWarning { get; set; }

        public void ConfigureThumbnails(ThumbnailFetchScheduler scheduler, WpfThumbnailImageCache imageCache)
        {
            _scheduler = scheduler;
            _imageCache = imageCache;
            ReloadVisibleThumbnails();
        }

        public void DisposeResources()
        {
            _isDisposed = true;
            DataContextChanged -= OnDataContextChanged;
            Unloaded -= OnControlUnloaded;
            if (_vm is not null)
            {
                _vm.PropertyChanged -= OnVmPropertyChanged;
                _vm = null;
            }
            CancelAllRowThumbnails();
        }

        public async Task ExecuteCreateDraftsFromSelectionAsync()
        {
            if (_vm is null)
            {
                return;
            }
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            List<DropzoneRowItem> selected = GetSelectedRows();
            if (selected.Count == 0)
            {
                _vm.SetStatusMessage(loc.Get(LocalizationKeys.MsgDropzoneNothingSelected));
                return;
            }

            List<string> eligible = selected
                .Where(r => r.IsSelectableForDraft)
                .Select(r => r.RelPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (eligible.Count == 0)
            {
                _vm.SetStatusMessage(loc.Get(LocalizationKeys.MsgDropzoneNoSelectableFiles));
                return;
            }

            if (eligible.Count > OfficeShellViewModel.MaxBatchDraftFiles)
            {
                string msg = loc.Format(LocalizationKeys.DropzoneBatchLimitExceeded, eligible.Count);
                string title = loc.Get(LocalizationKeys.BtnCreateBatchDraft);
                if (ShowLimitWarning is not null)
                {
                    ShowLimitWarning(msg, title);
                }
                else
                {
                    MessageBox.Show(Window.GetWindow(this), msg, title, MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                return;
            }

            if (eligible.Count > BulkConfirmThreshold)
            {
                string confirmMsg = loc.Format(LocalizationKeys.DropzoneConfirmBulkCreateFormat, eligible.Count);
                string title = loc.Get(LocalizationKeys.BtnCreateBatchDraft);
                if (!ConfirmAction(confirmMsg, title))
                {
                    return;
                }
            }

            await _vm.CreateBatchDraftsFromDropzoneAsync(eligible);
        }

        public async Task ExecuteRemoveFromSelectionAsync()
        {
            if (_vm is null)
            {
                return;
            }
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            List<DropzoneRowItem> selected = GetSelectedRows();
            if (selected.Count == 0)
            {
                _vm.SetStatusMessage(loc.Get(LocalizationKeys.MsgDropzoneNothingSelected));
                return;
            }

            List<string> paths = selected
                .Select(r => r.RelPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (paths.Count > BulkConfirmThreshold)
            {
                string confirmMsg = loc.Format(LocalizationKeys.DropzoneConfirmBulkRemoveFormat, paths.Count);
                string title = loc.Get(LocalizationKeys.BtnDropzoneRemove);
                if (!ConfirmAction(confirmMsg, title))
                {
                    return;
                }
            }

            await _vm.RemoveDropzoneFilesAsync(paths);
        }

        private bool ConfirmAction(string message, string title)
        {
            if (ConfirmBulkAction is not null)
            {
                return ConfirmBulkAction(message, title);
            }
            return MessageBox.Show(
                Window.GetWindow(this),
                message,
                title,
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) == MessageBoxResult.Yes;
        }

        private List<DropzoneRowItem> GetSelectedRows()
        {
            if (ExplorerListView.SelectedItems.Count > 0)
            {
                return ExplorerListView.SelectedItems.OfType<DropzoneRowItem>().ToList();
            }
            return _vm?.DropzoneFiles.Where(r => r.IsSelected).ToList() ?? new List<DropzoneRowItem>();
        }

        private GridView BuildDetailsGridView()
        {
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            var gv = new GridView { AllowsColumnReorder = false };

            // Col 1: Thumbnail + Filename (104px)
            var nameCol = new GridViewColumn
            {
                Header = BuildHeader(loc.Get(LocalizationKeys.ColFileName)),
                Width = 104,
                CellTemplate = (DataTemplate)Resources["DetailsNameCellTemplate"],
            };

            // Col 2: Size (44px)
            var sizeCol = new GridViewColumn
            {
                Header = BuildHeader(loc.Get(LocalizationKeys.ColSizeBytes)),
                Width = 44,
                CellTemplate = BuildTextCellTemplate("SizeText", HorizontalAlignment.Right, isMuted: true),
            };

            // Col 3: ModifiedAt (44px)
            var modCol = new GridViewColumn
            {
                Header = BuildHeader(loc.Get(LocalizationKeys.ColModifiedAt)),
                Width = 44,
                CellTemplate = BuildTextCellTemplate("ModifiedAtText", HorizontalAlignment.Left, isMuted: true),
            };

            // Col 4: Status (43px)
            var statusCol = new GridViewColumn
            {
                Header = BuildHeader(loc.Get(LocalizationKeys.ColStatus)),
                Width = 43,
                CellTemplate = BuildStatusCellTemplate(),
            };

            gv.Columns.Add(nameCol);
            gv.Columns.Add(sizeCol);
            gv.Columns.Add(modCol);
            gv.Columns.Add(statusCol);
            return gv;
        }

        private static object BuildHeader(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = text,
            };
        }

        private static DataTemplate BuildTextCellTemplate(string bindingPath, HorizontalAlignment align, bool isMuted)
        {
            var template = new DataTemplate(typeof(DropzoneRowItem));
            var txt = new FrameworkElementFactory(typeof(TextBlock));
            txt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding(bindingPath));
            txt.SetValue(TextBlock.FontSizeProperty, 10.5);
            txt.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            txt.SetValue(HorizontalAlignmentProperty, align);
            txt.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            if (isMuted)
            {
                txt.SetResourceReference(TextBlock.ForegroundProperty, "InkMutedBrush");
            }
            template.VisualTree = txt;
            return template;
        }

        private static DataTemplate BuildStatusCellTemplate()
        {
            var template = new DataTemplate(typeof(DropzoneRowItem));
            var txt = new FrameworkElementFactory(typeof(TextBlock));
            txt.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("StateText"));
            txt.SetBinding(TagProperty, new System.Windows.Data.Binding("StateTone"));
            txt.SetResourceReference(StyleProperty, "ToneChipTextStyle");
            txt.SetValue(TextBlock.FontSizeProperty, 10.5);
            txt.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            txt.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
            template.VisualTree = txt;
            return template;
        }

        private void ApplyViewMode(DropzoneViewMode mode)
        {
            CancelAllRowThumbnails();
            if (mode == DropzoneViewMode.Content)
            {
                ExplorerListView.View = null;
                ExplorerListView.ItemTemplate = _contentTemplate;
                DetailsModeBtn.IsChecked = false;
                ContentModeBtn.IsChecked = true;
            }
            else
            {
                ExplorerListView.ItemTemplate = null;
                ExplorerListView.View = _detailsGridView;
                DetailsModeBtn.IsChecked = true;
                ContentModeBtn.IsChecked = false;
            }
        }

        private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_vm is not null)
            {
                _vm.PropertyChanged -= OnVmPropertyChanged;
            }
            _vm = DataContext as OfficeShellViewModel;
            if (_vm is not null)
            {
                _vm.PropertyChanged += OnVmPropertyChanged;
                ApplyViewMode(_vm.DropzoneViewMode);
            }
        }

        private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(OfficeShellViewModel.DropzoneViewMode) && _vm is not null)
            {
                ApplyViewMode(_vm.DropzoneViewMode);
            }
        }

        private void OnControlUnloaded(object sender, RoutedEventArgs e)
        {
            CancelAllRowThumbnails();
        }

        private void OnDetailsModeClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null)
            {
                _vm.DropzoneViewMode = DropzoneViewMode.Details;
            }
            else
            {
                ApplyViewMode(DropzoneViewMode.Details);
            }
        }

        private void OnContentModeClick(object sender, RoutedEventArgs e)
        {
            if (_vm is not null)
            {
                _vm.DropzoneViewMode = DropzoneViewMode.Content;
            }
            else
            {
                ApplyViewMode(DropzoneViewMode.Content);
            }
        }

        private void OnExplorerSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingSelection)
            {
                return;
            }
            _syncingSelection = true;
            try
            {
                foreach (object? item in e.RemovedItems)
                {
                    if (item is DropzoneRowItem row)
                    {
                        row.IsSelected = false;
                    }
                }
                foreach (object? item in e.AddedItems)
                {
                    if (item is DropzoneRowItem row)
                    {
                        row.IsSelected = true;
                    }
                }
            }
            finally
            {
                _syncingSelection = false;
            }
        }

        private void OnExplorerPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.A && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && _vm is not null)
            {
                _syncingSelection = true;
                try
                {
                    ExplorerListView.SelectedItems.Clear();
                    foreach (DropzoneRowItem row in _vm.DropzoneFiles)
                    {
                        bool eligible = row.IsSelectableForExplorer;
                        row.IsSelected = eligible;
                        if (eligible)
                        {
                            ExplorerListView.SelectedItems.Add(row);
                        }
                    }
                }
                finally
                {
                    _syncingSelection = false;
                }
                e.Handled = true;
            }
        }

        private void OnExplorerPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            DependencyObject? current = e.OriginalSource as DependencyObject;
            while (current is not null && current is not ListViewItem)
            {
                current = VisualTreeHelper.GetParent(current);
            }
            if (current is ListViewItem item && item.IsSelected)
            {
                item.Focus();
                e.Handled = true;
            }
        }

        private void OnContextMenuOpened(object sender, RoutedEventArgs e)
        {
            ILocalizationProvider loc = DesktopLocalizationProvider.Instance;
            List<DropzoneRowItem> selected = GetSelectedRows();
            int eligibleDraft = selected.Count(r => r.IsSelectableForDraft);
            int totalSelected = selected.Count;

            CtxCreateDraftItem.Header = loc.Format(LocalizationKeys.DropzoneCtxCreateDraftFormat, eligibleDraft);
            CtxCreateDraftItem.IsEnabled = eligibleDraft > 0;

            CtxRemoveItem.Header = loc.Format(LocalizationKeys.DropzoneCtxRemoveFormat, totalSelected);
            CtxRemoveItem.IsEnabled = totalSelected > 0;
        }

        private async void OnCtxCreateDraftClick(object sender, RoutedEventArgs e)
            => await ExecuteCreateDraftsFromSelectionAsync();

        private async void OnCtxRemoveClick(object sender, RoutedEventArgs e)
            => await ExecuteRemoveFromSelectionAsync();

        private void OnRowThumbnailImageLoaded(object sender, RoutedEventArgs e)
        {
            if (sender is Image img)
            {
                LoadRowThumbnail(img);
            }
        }

        private void OnRowThumbnailImageUnloaded(object sender, RoutedEventArgs e)
        {
            if (sender is Image img)
            {
                CancelAndClearImage(img);
            }
        }

        private void OnRowThumbnailImageDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (sender is Image img)
            {
                CancelAndClearImage(img);
                if (img.IsLoaded)
                {
                    LoadRowThumbnail(img);
                }
            }
        }

        private void ReloadVisibleThumbnails()
        {
            foreach (Image img in _activeImages.ToList())
            {
                if (img.IsLoaded)
                {
                    LoadRowThumbnail(img);
                }
            }
        }

        private void CancelAllRowThumbnails()
        {
            foreach (Image img in _activeImages.ToList())
            {
                CancelAndClearImage(img);
            }
            _activeImages.Clear();
        }

        private void CancelAndClearImage(Image img)
        {
            // Synchronously clear stale bitmap on container reuse / unload.
            img.Source = null;
            if (_imageStates.TryGetValue(img, out ImageLoadState? state))
            {
                state.Cancel();
            }
            _activeImages.Remove(img);
        }

        private void LoadRowThumbnail(Image img)
        {
            if (_isDisposed)
            {
                return;
            }

            if (img.DataContext is not DropzoneRowItem row || string.IsNullOrWhiteSpace(row.ThumbKey))
            {
                CancelAndClearImage(img);
                return;
            }

            string thumbKey = row.ThumbKey!;
            if (_imageCache is not null &&
                _imageCache.TryGet(thumbKey, GridDecodePixelWidth, out BitmapSource? cached) &&
                cached is not null)
            {
                img.Source = cached;
                return;
            }

            if (_scheduler is null || _imageCache is null)
            {
                img.Source = null;
                return;
            }

            ImageLoadState state = _imageStates.GetOrCreateValue(img);
            CancellationToken ct = state.Restart(thumbKey);
            _activeImages.Add(img);
            _ = FetchRowThumbnailAsync(img, row, thumbKey, ct);
        }

        private async Task FetchRowThumbnailAsync(Image img, DropzoneRowItem row, string thumbKey, CancellationToken ct)
        {
            try
            {
                ThumbnailResult result = await _scheduler!.FetchAsync(
                    new ThumbnailRequest(
                        thumbKey,
                        ThumbnailTargetKind.Dropzone,
                        ThumbnailPriority.Grid,
                        relPath: row.RelPath),
                    ct);

                if (ct.IsCancellationRequested || _isDisposed || result.State != ThumbnailLoadState.Ready || result.Bytes is null)
                {
                    return;
                }

                BitmapSource? decoded = await Task.Run(
                    () => _imageCache!.DecodeAndCache(thumbKey, result.Bytes, GridDecodePixelWidth),
                    ct);

                if (ct.IsCancellationRequested || _isDisposed || decoded is null)
                {
                    return;
                }

                if (ReferenceEquals(img.DataContext, row))
                {
                    img.Source = decoded;
                }
            }
            catch (OperationCanceledException)
            {
                // Expected when scrolling out of viewport.
            }
            catch
            {
                // Keep placeholder icon on thumbnail decode failure.
            }
        }

        private sealed class ImageLoadState
        {
            private CancellationTokenSource? _cts;
            public string? ActiveThumbKey { get; private set; }

            public CancellationToken Restart(string thumbKey)
            {
                Cancel();
                ActiveThumbKey = thumbKey;
                _cts = new CancellationTokenSource();
                return _cts.Token;
            }

            public void Cancel()
            {
                ActiveThumbKey = null;
                if (_cts is not null)
                {
                    try
                    {
                        _cts.Cancel();
                    }
                    finally
                    {
                        _cts.Dispose();
                        _cts = null;
                    }
                }
            }
        }
    }
}
