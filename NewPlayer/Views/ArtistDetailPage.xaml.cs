using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using NewPlayer.Models;
using NewPlayer.Services;

namespace NewPlayer.Views;

public sealed partial class ArtistDetailPage : Page
{
    private List<TrackItem> _hotSongs = [];

    public ArtistDetailPage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string artistId && !string.IsNullOrWhiteSpace(artistId))
            _ = LoadAsync(artistId);
    }

    private async Task LoadAsync(string artistId)
    {
        LoadingRing.IsActive = true;
        try
        {
            var (info, songs, albums) = await AppServices.Netease.GetArtistDetailAsync(artistId);
            _hotSongs = songs;
            if (info is not null)
            {
                ArtistNameText.Text = info.Name;
                ArtistStatsText.Text = $"单曲 {info.MusicCount} · 专辑 {info.AlbumCount}";
                ArtistDescText.Text = info.BriefDesc;
                if (!string.IsNullOrWhiteSpace(info.AvatarUrl))
                    ArtistAvatar.ProfilePicture = new BitmapImage(new Uri(info.AvatarUrl + "?param=240y240"));
            }
            HotSongsList.ItemsSource = _hotSongs;
            AlbumsGrid.ItemsSource = albums;
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    private void PlayAllHotBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_hotSongs.Count > 0) _ = AppServices.Playback.PlayQueueAsync(_hotSongs, 0);
    }

    private void HotSongsList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is TrackItem t)
        {
            int idx = _hotSongs.IndexOf(t);
            if (idx >= 0) _ = AppServices.Playback.PlayQueueAsync(_hotSongs, idx);
        }
    }

    private async void DownloadHotSong_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItem track })
        {
            App.MainWindowInstance?.ShowToast($"正在下载《{track.Name}》...");
            var (ok, msg) = await AppServices.Download.DownloadTrackAsync(track);
            App.MainWindowInstance?.ShowToast(msg, ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
    }

    private void AlbumsGrid_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is AlbumSummary album)
        {
            App.MainWindowInstance?.NavigateToDetail(new DetailNavigationArgs
            {
                Kind = "album",
                Id = album.Id,
                Title = album.Name,
                CoverUrl = album.CoverUrl,
                Subtitle = album.ArtistName
            });
        }
    }
}
