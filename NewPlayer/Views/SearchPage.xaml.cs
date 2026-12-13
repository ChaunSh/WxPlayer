using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using NewPlayer.Models;
using NewPlayer.Controls;
using NewPlayer.Services;

namespace NewPlayer.Views;

public sealed partial class SearchPage : Page
{
    private List<TrackItem> _songs = [];

    private readonly List<string> _recent = AppServices.Settings.LoadRecentSearches();
    private CancellationTokenSource? _suggestions, _query;
    private string? _keyword;
    private bool _failed;

    public SearchPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Enabled;
        ShowRecent();
        _ = LoadTrendingAsync();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string keyword && !string.IsNullOrWhiteSpace(keyword))
            _ = DoSearchAsync(keyword.Trim());
        else if (e.NavigationMode == NavigationMode.New) ShowLanding();
        else if (_keyword is not null && LoadingRing.IsActive) _ = DoSearchAsync(_keyword);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _suggestions?.Cancel();
        _query?.Cancel();
        SearchBox.ItemsSource = null;
        base.OnNavigatedFrom(e);
    }

    private void Page_SizeChanged(object sender, SizeChangedEventArgs args) => LayoutHeader();

    private void LayoutHeader()
    {
        bool landing = _keyword is null;
        double pad = ActualWidth < 520 ? 16 : 42;
        // Centre an integral number of 160px covers plus each container's 14px gutter.
        const int cellWidth = 174;
        double rowWidth = Math.Max(1, Math.Floor((ActualWidth - 12) / cellWidth)) * cellWidth;
        PlaylistsGrid.MaxWidth = AlbumsGrid.MaxWidth = ArtistsGrid.MaxWidth = rowWidth;
        Heading.Visibility = landing ? Visibility.Visible : Visibility.Collapsed;
        SearchHeader.RowSpacing = landing ? 20 : 0;
        SearchHeader.Padding = new Thickness(pad, landing ? Math.Clamp(ActualHeight * 0.09, 20, 90) : 24, pad, landing ? 20 : 8);
        Suggestions.Padding = new Thickness(pad, 4, pad, 112);
        Suggestions.Visibility = landing ? Visibility.Visible : Visibility.Collapsed;
        Results.Visibility = landing ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowLanding(bool clearInput = true)
    {
        _query?.Cancel();
        _suggestions?.Cancel();
        _keyword = null;
        if (clearInput) SearchBox.Text = "";
        SearchBox.ItemsSource = null;
        LoadingRing.IsActive = false;
        LayoutHeader();
        ClearResults();
    }

    private void ClearResults()
    {
        _songs = [];
        SongsList.ItemsSource = AlbumsGrid.ItemsSource = PlaylistsGrid.ItemsSource = ArtistsGrid.ItemsSource = null;
    }

    private async Task LoadTrendingAsync()
    {
        RetryTrending.Visibility = Visibility.Collapsed;
        TrendingBusy.IsActive = true;
        var words = await AppServices.Netease.GetTrendingSearchesAsync();
        TrendingBusy.IsActive = false;
        FillTerms(TrendingWords, words);
        RetryTrending.Visibility = words.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowRecent()
    {
        FillTerms(RecentWords, _recent);
        NoHistory.Visibility = _recent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearHistory.Visibility = _recent.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FillTerms(Panel target, IEnumerable<string> words)
    {
        target.Children.Clear();
        foreach (var word in words)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = word, TextTrimming = TextTrimming.CharacterEllipsis },
                CornerRadius = new CornerRadius(16), Height = 32, Padding = new Thickness(14, 0, 14, 0)
            };
            button.Click += (_, _) => _ = DoSearchAsync(word);
            target.Children.Add(button);
        }
    }

    private void ClearHistory_Click(object sender, RoutedEventArgs e)
    {
        _recent.Clear();
        AppServices.Settings.SaveRecentSearches(_recent);
        ShowRecent();
    }

    private void RetryTrending_Click(object sender, RoutedEventArgs e) => _ = LoadTrendingAsync();

    private void RetrySearch_Click(object sender, RoutedEventArgs e)
    {
        if (_keyword is not null) _ = DoSearchAsync(_keyword);
    }

    private async void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        _suggestions?.Cancel();
        string text = sender.Text.Trim();
        sender.ItemsSource = null;
        if (text.Length == 0)
        {
            // Whitespace isn't a query, but it is still part of the user's edit.
            if (_keyword is not null) ShowLanding(clearInput: false);
            return;
        }
        using var cts = new CancellationTokenSource();
        _suggestions = cts;
        try
        {
            await Task.Delay(280, cts.Token);
            var suggestions = await AppServices.Netease.GetSearchSuggestionsAsync(text, cts.Token);
            if (!cts.IsCancellationRequested && sender.Text.Trim() == text)
                sender.ItemsSource = suggestions;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        finally { if (_suggestions == cts) _suggestions = null; }
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        string text = (args.ChosenSuggestion as string ?? args.QueryText).Trim();
        if (text.Length == 0) ShowLanding();
        else _ = DoSearchAsync(text);
    }

    private async Task DoSearchAsync(string keyword)
    {
        _suggestions?.Cancel();
        _query?.Cancel();
        using var cts = new CancellationTokenSource();
        _query = cts;
        _keyword = keyword;
        _failed = false;
        SearchBox.Text = keyword;
        SearchBox.ItemsSource = null;
        _recent.RemoveAll(item => item.Equals(keyword, StringComparison.OrdinalIgnoreCase));
        _recent.Insert(0, keyword);
        if (_recent.Count > 12) _recent.RemoveRange(12, _recent.Count - 12);
        AppServices.Settings.SaveRecentSearches(_recent);
        ShowRecent();
        LayoutHeader();
        LoadingRing.IsActive = true;
        ClearResults();
        Categories.SelectedItem = SongsTab;
        UpdateResults();
        try
        {
            var result = await AppServices.Netease.SearchAsync(keyword, ct: cts.Token);
            if (cts.IsCancellationRequested) return;
            _songs = result.Songs;
            SongsList.ItemsSource = _songs;
            PlaylistsGrid.ItemsSource = result.Playlists;
            AlbumsGrid.ItemsSource = result.Albums;
            ArtistsGrid.ItemsSource = result.Artists;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception) { if (!cts.IsCancellationRequested) _failed = true; }
        finally
        {
            if (_query == cts)
            {
                _query = null;
                if (!cts.IsCancellationRequested)
                {
                    LoadingRing.IsActive = false;
                    UpdateResults();
                }
            }
        }
    }

    private void CategoryChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (IsLoaded) UpdateResults();
    }

    private void UpdateResults()
    {
        ListViewBase selected = Categories.SelectedItem == ArtistsTab ? ArtistsGrid :
            Categories.SelectedItem == AlbumsTab ? AlbumsGrid : Categories.SelectedItem == ListsTab ? PlaylistsGrid : SongsList;
        foreach (var view in new ListViewBase[] { SongsList, ArtistsGrid, AlbumsGrid, PlaylistsGrid })
            view.Visibility = selected == view ? Visibility.Visible : Visibility.Collapsed;
        bool busy = LoadingRing.IsActive;
        bool empty = selected.Items.Count == 0;
        MessagePanel.Visibility = busy || empty ? Visibility.Visible : Visibility.Collapsed;
        Message.Text = busy ? "正在搜索…" : _failed ? "搜索暂时不可用，请检查网络连接" :
            $"没有找到与“{_keyword}”相关的{Categories.SelectedItem?.Text}";
        RetrySearch.Visibility = _failed ? Visibility.Visible : Visibility.Collapsed;
        if (!busy && !empty) Motion.FadeIn(selected, 230, 10);
    }

    private void SongsList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is TrackItem track)
        {
            int idx = _songs.IndexOf(track);
            if (idx >= 0) _ = AppServices.Playback.PlayQueueAsync(_songs, idx);
        }
    }

    private void AlbumsGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is AlbumSummary alb)
        {
            App.MainWindowInstance?.NavigateToDetail(new DetailNavigationArgs
            {
                Kind = "album",
                Id = alb.Id,
                Title = alb.Name,
                CoverUrl = alb.CoverUrl,
                Subtitle = alb.ArtistName
            });
        }
    }

    private void ArtistsGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ArtistSummary art)
            App.MainWindowInstance?.NavigateToArtist(art.Id);
    }
}
