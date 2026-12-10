using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using NewPlayer.Models;
using NewPlayer.Services;

namespace NewPlayer.Views;

public sealed partial class BrowsePage : Page
{
    private List<TrackItem> _newSongs = [];

    public BrowsePage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _ = LoadDataAsync();
    }

    private async Task LoadDataAsync()
    {
        LoadingRing.IsActive = true;
        try
        {
            var bannerTask = AppServices.Netease.GetBannersAsync();
            var hotTask = AppServices.Netease.GetHotPlaylistsAsync(24);
            var newTask = AppServices.Netease.GetNewSongsAsync(25);
            await Task.WhenAll(bannerTask, hotTask, newTask);

            var banners = bannerTask.Result;
            if (banners.Count > 0)
            {
                BannerFlipView.ItemsSource = banners;
                BannerHost.Visibility = Visibility.Visible;
            }
            else
            {
                BannerHost.Visibility = Visibility.Collapsed;
            }

            var hot = hotTask.Result;
            int half = (hot.Count + 1) / 2;
            HotPlaylistsRow1.ItemsSource = hot.Take(half).ToList();
            HotPlaylistsRow2.ItemsSource = hot.Skip(half).ToList();

            _newSongs = newTask.Result;
            var cols = new List<TrackColumnGroup>();
            for (int i = 0; i < _newSongs.Count; i += 5)
            {
                cols.Add(new TrackColumnGroup { Tracks = _newSongs.Skip(i).Take(5).ToList() });
            }
            NewSongsColumnsRepeater.ItemsSource = cols;
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    private async void BannerItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BannerItem b } || string.IsNullOrWhiteSpace(b.TargetId) || b.TargetId == "0")
            return;

        if (b.TargetType == 1) // Song
        {
            var songs = await AppServices.Netease.GetSongsByIdsAsync([b.TargetId]);
            if (songs.Count > 0) await AppServices.Playback.PlayQueueAsync(songs, 0);
        }
        else if (b.TargetType == 10) // Album
        {
            App.MainWindowInstance?.NavigateToDetail(new DetailNavigationArgs
            {
                Kind = "album",
                Id = b.TargetId,
                Title = b.TypeTitle
            });
        }
        else if (b.TargetType == 1000) // Playlist
        {
            App.MainWindowInstance?.NavigateToDetail(new DetailNavigationArgs
            {
                Kind = "playlist",
                Id = b.TargetId,
                Title = b.TypeTitle
            });
        }
    }

    private void PlaylistCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: PlaylistSummary pl })
        {
            App.MainWindowInstance?.NavigateToDetail(new DetailNavigationArgs
            {
                Kind = "playlist",
                Id = pl.Id,
                Title = pl.Name,
                CoverUrl = pl.CoverUrl,
                Subtitle = pl.Description
            });
        }
    }

    private void NewSongItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            int idx = _newSongs.FindIndex(t => t.Id == id);
            if (idx >= 0) _ = AppServices.Playback.PlayQueueAsync(_newSongs, idx);
        }
    }
}
