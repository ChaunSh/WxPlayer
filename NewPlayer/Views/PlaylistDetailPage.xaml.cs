using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using NewPlayer.Models;
using NewPlayer.Services;
using Windows.ApplicationModel.DataTransfer;

namespace NewPlayer.Views;

public sealed partial class PlaylistDetailPage : Page
{
    private DetailNavigationArgs? _args;
    private List<TrackItem> _allTracks = [];
    private List<TrackItem> _displayedTracks = [];

    public PlaylistDetailPage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is DetailNavigationArgs args)
        {
            _args = args;
            TitleText.Text = string.IsNullOrWhiteSpace(args.Title) ? "歌单详情" : args.Title;
            MetaText.Text = args.Subtitle;
            if (!string.IsNullOrWhiteSpace(args.CoverUrl))
                CoverImage.Source = new BitmapImage(new Uri(args.CoverUrl + "?param=500y500"));
            _ = LoadDetailAsync(args);
        }
    }

    private async Task LoadDetailAsync(DetailNavigationArgs args)
    {
        LoadingRing.IsActive = true;
        try
        {
            if (args.Kind == "album")
            {
                var (info, tracks) = await AppServices.Netease.GetAlbumDetailAsync(args.Id);
                _allTracks = tracks;
                if (info is not null)
                {
                    TitleText.Text = info.Name;
                    CreatorText.Text = info.ArtistName;
                    MetaText.Text = $"专辑 · {info.PublishYear} · {tracks.Count} 首歌曲";
                    if (!string.IsNullOrWhiteSpace(info.CoverUrl))
                        CoverImage.Source = new BitmapImage(new Uri(info.CoverUrl + "?param=500y500"));
                }
            }
            else if (args.Kind == "daily")
            {
                _allTracks = await AppServices.Netease.GetDailyRecommendSongsAsync();
                TitleText.Text = "每日歌曲推荐";
                CreatorText.Text = "网易云音乐 · 个性推荐";
                MetaText.Text = $"根据你的音乐口味生成 · 共 {_allTracks.Count} 首歌曲";
            }
            else
            {
                var (info, tracks) = await AppServices.Netease.GetPlaylistDetailAsync(args.Id);
                _allTracks = tracks;
                if (info is not null)
                {
                    TitleText.Text = info.Name;
                    CreatorText.Text = info.CreatorName;
                    var desc = string.IsNullOrWhiteSpace(info.Description) ? string.Empty : $" · {info.Description}";
                    MetaText.Text = $"{tracks.Count} 首歌曲{desc}";
                    if (!string.IsNullOrWhiteSpace(info.CoverUrl))
                        CoverImage.Source = new BitmapImage(new Uri(info.CoverUrl + "?param=500y500"));
                }
            }

            ApplySortAndFilter();
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    private void ApplySortAndFilter()
    {
        IEnumerable<TrackItem> query = _allTracks;

        var keyword = FilterBox?.Text?.Trim();
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            query = query.Where(t =>
                t.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                t.Artists.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                t.AlbumName.Contains(keyword, StringComparison.OrdinalIgnoreCase));
        }

        var sortTag = (SortComboBox?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "original";
        query = sortTag switch
        {
            "title" => query.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase),
            "artist" => query.OrderBy(t => t.Artists, StringComparer.CurrentCultureIgnoreCase),
            "album" => query.OrderBy(t => t.AlbumName, StringComparer.CurrentCultureIgnoreCase),
            _ => query
        };

        _displayedTracks = query.ToList();
        TracksListView.ItemsSource = _displayedTracks;
    }

    private void SortFilterToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        SortAndFilterPanel.Visibility = SortFilterToggleBtn.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplySortAndFilter();
    }

    private void FilterBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (!IsLoaded) return;
        ApplySortAndFilter();
    }

    private void ResetSortFilterBtn_Click(object sender, RoutedEventArgs e)
    {
        SortComboBox.SelectedIndex = 0;
        FilterBox.Text = string.Empty;
        ApplySortAndFilter();
    }

    private void PlayAllBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_displayedTracks.Count > 0)
            _ = AppServices.Playback.PlayQueueAsync(_displayedTracks, 0);
    }

    private void ShufflePlayBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_displayedTracks.Count == 0) return;
        AppServices.Playback.Mode = PlaybackMode.Shuffle;
        _ = AppServices.Playback.PlayQueueAsync(_displayedTracks, Random.Shared.Next(_displayedTracks.Count));
    }

    private void CopyLinkBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_args is null || string.IsNullOrWhiteSpace(_args.Id)) return;
        var url = _args.Kind == "album"
            ? $"https://music.163.com/#/album?id={_args.Id}"
            : $"https://music.163.com/#/playlist?id={_args.Id}";
        var dp = new DataPackage();
        dp.SetText(url);
        Clipboard.SetContent(dp);
        App.MainWindowInstance?.ShowToast("已复制链接到剪贴板。");
    }

    private void TracksListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is TrackItem track)
        {
            int idx = _displayedTracks.FindIndex(t => t.Id == track.Id);
            if (idx >= 0) _ = AppServices.Playback.PlayQueueAsync(_displayedTracks, idx);
        }
    }

    private void QueueNextBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItem track })
        {
            AppServices.Playback.EnqueueNext(track);
            App.MainWindowInstance?.ShowToast($"已将《{track.Name}》添加到下一首播放。");
        }
    }

    private async void DownloadTrackBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItem track })
        {
            App.MainWindowInstance?.ShowToast($"正在下载《{track.Name}》...");
            var (ok, msg) = await AppServices.Download.DownloadTrackAsync(track);
            App.MainWindowInstance?.ShowToast(msg, ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
    }

    private async void DownloadAllBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_displayedTracks.Count == 0) return;
        var list = _displayedTracks.ToList();
        App.MainWindowInstance?.ShowToast($"已将 {list.Count} 首歌曲加入下载队列，可在侧边栏「下载管理」查看实时进度。");
        var (ok, skipped, fail) = await AppServices.Download.DownloadBatchAsync(list);
        App.MainWindowInstance?.ShowToast($"批量下载完成：成功 {ok} 首，跳过 {skipped} 首，失败 {fail} 首。",
            fail == 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }
}
