using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using PrintWork.Core.Services;
using PrintWork.Desktop.Themes;

namespace PrintWork.Desktop.Views
{
    public partial class HelpWindow : Window
    {
        private readonly HelpContentService _service;
        private readonly App _app;
        private IReadOnlyList<HelpSearchResult> _currentResults = Array.Empty<HelpSearchResult>();

        public HelpWindow(HelpContentService service, App app, string? initialScreenKey = null, string? roleCode = null)
        {
            InitializeComponent();
            _service = service;
            _app = app;

            bool autoSupported = ThemePolicy.IsAutoThemeSupported(Environment.OSVersion.Version);
            ThemeAutoBtn.Visibility = autoSupported ? Visibility.Visible : Visibility.Collapsed;
            ThemeAutoBtn.IsEnabled = autoSupported;
            SyncThemePills(ThemeManager.CurrentRequestedMode);
            ThemeManager.ThemeChanged += OnThemeChanged;
            Closed += OnWindowClosed;

            RefreshSearchResults();
            NavigateToContext(initialScreenKey, roleCode);
        }

        public void NavigateToContext(string? screenKey, string? roleCode)
        {
            if (!string.IsNullOrEmpty(SearchBox.Text))
            {
                SearchBox.Text = string.Empty;
            }

            string targetId = _service.ResolveInitialChapterId(screenKey, roleCode);
            HelpSearchResult? match = _currentResults.FirstOrDefault(
                r => string.Equals(r.Chapter.Id, targetId, StringComparison.OrdinalIgnoreCase))
                ?? _currentResults.FirstOrDefault();

            if (match is not null)
            {
                ChaptersList.SelectedItem = match;
            }
        }

        private void RefreshSearchResults()
        {
            string query = SearchBox.Text ?? string.Empty;
            ClearSearchButton.Visibility = string.IsNullOrWhiteSpace(query) ? Visibility.Collapsed : Visibility.Visible;

            _currentResults = _service.Search(query);
            ChaptersList.ItemsSource = _currentResults;

            if (_currentResults.Count == 0)
            {
                DocViewer.Visibility = Visibility.Collapsed;
                EmptyStatePanel.Visibility = Visibility.Visible;
                DocViewer.Document = null;
                return;
            }

            EmptyStatePanel.Visibility = Visibility.Collapsed;
            DocViewer.Visibility = Visibility.Visible;
            if (ChaptersList.SelectedItem is not HelpSearchResult selected || !_currentResults.Contains(selected))
            {
                ChaptersList.SelectedIndex = 0;
            }
        }

        private void RenderChapter(HelpSearchResult? item)
        {
            if (item is null)
            {
                DocViewer.Document = null;
                return;
            }

            var doc = new FlowDocument
            {
                PagePadding = new Thickness(0, 0, 8, 24),
                FontFamily = FontFamily,
                FontSize = 13.5,
            };
            doc.SetResourceReference(FlowDocument.ForegroundProperty, "InkPrimaryBrush");

            var title = new Paragraph(new Run(item.Chapter.Title))
            {
                FontSize = 20,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 14),
            };
            title.SetResourceReference(TextElement.ForegroundProperty, "InkPrimaryBrush");
            doc.Blocks.Add(title);

            foreach (HelpSection section in item.MatchingSections)
            {
                var heading = new Paragraph(new Run(section.Heading))
                {
                    FontSize = 15.5,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 12, 0, 6),
                };
                heading.SetResourceReference(TextElement.ForegroundProperty, "StampAccentBrush");
                doc.Blocks.Add(heading);

                if (!string.IsNullOrWhiteSpace(section.Body))
                {
                    var body = new Paragraph(new Run(section.Body))
                    {
                        LineHeight = 22,
                        Margin = new Thickness(0, 0, 0, 8),
                    };
                    body.SetResourceReference(TextElement.ForegroundProperty, "InkPrimaryBrush");
                    doc.Blocks.Add(body);
                }

                if (section.Bullets is { Count: > 0 })
                {
                    var list = new List
                    {
                        MarkerStyle = TextMarkerStyle.Disc,
                        Margin = new Thickness(18, 0, 0, 10),
                    };
                    foreach (string bullet in section.Bullets)
                    {
                        var p = new Paragraph(new Run(bullet))
                        {
                            LineHeight = 21,
                            Margin = new Thickness(0, 0, 0, 4),
                        };
                        p.SetResourceReference(TextElement.ForegroundProperty, "InkMutedBrush");
                        list.ListItems.Add(new ListItem(p));
                    }
                    doc.Blocks.Add(list);
                }
            }

            DocViewer.Document = doc;
        }

        private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
            => RefreshSearchResults();

        private void OnClearSearchClick(object sender, RoutedEventArgs e)
        {
            SearchBox.Text = string.Empty;
            SearchBox.Focus();
        }

        private void OnChapterSelectionChanged(object sender, SelectionChangedEventArgs e)
            => RenderChapter(ChaptersList.SelectedItem as HelpSearchResult);

        private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        }

        private void SyncThemePills(ThemeMode requestedMode)
        {
            bool autoSupported = ThemeAutoBtn.IsEnabled;
            ThemeMode effective = ThemePolicy.NormalizeThemeMode(requestedMode, Environment.OSVersion.Version);
            ThemeLightBtn.IsChecked = effective == ThemeMode.Light;
            ThemeDarkBtn.IsChecked = effective == ThemeMode.Dark;
            ThemeAutoBtn.IsChecked = effective == ThemeMode.Auto && autoSupported;
        }

        private void OnThemeChanged(object? sender, EventArgs e)
        {
            if (!Dispatcher.CheckAccess())
            {
                _ = Dispatcher.BeginInvoke(new Action(() => SyncThemePills(ThemeManager.CurrentRequestedMode)));
                return;
            }
            SyncThemePills(ThemeManager.CurrentRequestedMode);
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
            Closed -= OnWindowClosed;
        }

        private void OnThemePillClick(object sender, RoutedEventArgs e)
        {
            ThemeMode mode = ThemeDarkBtn.IsChecked == true
                ? ThemeMode.Dark
                : (ThemeAutoBtn.IsChecked == true ? ThemeMode.Auto : ThemeMode.Light);
            _app.SetThemeMode(mode);
        }
    }
}
