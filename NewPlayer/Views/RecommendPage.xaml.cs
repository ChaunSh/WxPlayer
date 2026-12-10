using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using NewPlayer.Models;
using NewPlayer.Services;

namespace NewPlayer.Views;

public sealed partial class RecommendPage : Page
{
    private List<TrackItem> _dailySongs = [];

    public RecommendPage()
    {
        InitializeComponent();
        Loaded += (_, _) => AppServices.Netease.AuthStateChanged += OnAuthChanged;
        Unloaded += (_, _) => AppServices.Netease.AuthStateChanged -= OnAuthChanged;
    }

    private void OnAuthChanged() => DispatcherQueue.TryEnqueue(() => _ = LoadDataAsync());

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
            var nick = AppServices.Netease.CurrentUser?.Nickname;
            RecommendPlaylistsHeader.Text = AppServices.Netease.IsLoggedIn && !string.IsNullOrWhiteSpace(nick)
                ? $"{nick}的推荐歌单"
                : "推荐歌单";

            var dailyTask = AppServices.Netease.IsLoggedIn
                ? AppServices.Netease.GetDailyRecommendSongsAsync()
                : AppServices.Netease.GetNewSongsAsync(25);
            var recTask = AppServices.Netease.GetRecommendPlaylistsAsync();
            var topTask = AppServices.Netease.GetToplistsAsync();

            await Task.WhenAll(dailyTask, recTask, topTask);

            _dailySongs = dailyTask.Result;
            if (_dailySongs.Count == 0)
            {
                DailyEmptyHint.Visibility = Visibility.Visible;
                DailyColumnsRepeater.ItemsSource = null;
            }
            else
            {
                DailyEmptyHint.Visibility = Visibility.Collapsed;
                DailyColumnsRepeater.ItemsSource = BuildFiveRowColumns(_dailySongs);
            }

            RecommendPlaylistRepeater.ItemsSource = recTask.Result.Take(16).ToList();
            ToplistRepeater.ItemsSource = topTask.Result.Take(16).ToList();
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    private static List<TrackColumnGroup> BuildFiveRowColumns(IReadOnlyList<TrackItem> tracks)
    {
        const int rowsPerCol = 5;
        var cols = new List<TrackColumnGroup>();
        for (int i = 0; i < tracks.Count; i += rowsPerCol)
        {
            cols.Add(new TrackColumnGroup
            {
                Tracks = tracks.Skip(i).Take(rowsPerCol).ToList()
            });
        }
        return cols;
    }

    private void PlayAllDailyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_dailySongs.Count > 0)
            _ = AppServices.Playback.PlayQueueAsync(_dailySongs, 0);
    }

    private void DailyTrackItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            int idx = _dailySongs.FindIndex(t => t.Id == id);
            if (idx >= 0) _ = AppServices.Playback.PlayQueueAsync(_dailySongs, idx);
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
}
