using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using NewPlayer.Models;
using NewPlayer.Services;

namespace NewPlayer.Views;

public sealed partial class SearchPage : Page
{
    private List<TrackItem> _songs = [];

    public SearchPage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string keyword && !string.IsNullOrWhiteSpace(keyword))
        {
            SearchBox.Text = keyword;
            _ = DoSearchAsync(keyword);
        }
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (!string.IsNullOrWhiteSpace(args.QueryText))
            _ = DoSearchAsync(args.QueryText.Trim());
    }

    private async Task DoSearchAsync(string keyword)
    {
        LoadingRing.IsActive = true;
        try
        {
            var res = await AppServices.Netease.SearchAsync(keyword);
            _songs = res.Songs;
            SongsList.ItemsSource = _songs;
            PlaylistsGrid.ItemsSource = res.Playlists;
            AlbumsGrid.ItemsSource = res.Albums;
            ArtistsGrid.ItemsSource = res.Artists;
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    private void SongsList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is TrackItem track)
        {
            int idx = _songs.IndexOf(track);
            if (idx >= 0) _ = AppServices.Playback.PlayQueueAsync(_songs, idx);
        }
    }

    private void EnqueueNext_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItem track })
        {
            AppServices.Playback.EnqueueNext(track);
            App.MainWindowInstance?.ShowToast($"已将《{track.Name}》添加到下一首播放。");
        }
    }

    private async void DownloadSong_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItem track })
        {
            App.MainWindowInstance?.ShowToast($"正在下载《{track.Name}》...");
            var (ok, msg) = await AppServices.Download.DownloadTrackAsync(track);
            App.MainWindowInstance?.ShowToast(msg, ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
    }

    private void PlaylistsGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PlaylistSummary pl)
        {
            App.MainWindowInstance?.NavigateToDetail(new DetailNavigationArgs
            {
                Kind = "playlist",
                Id = pl.Id,
                Title = pl.Name,
                CoverUrl = pl.CoverUrl,
                Subtitle = pl.CreatorName
            });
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
