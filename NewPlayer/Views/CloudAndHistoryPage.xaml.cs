using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using NewPlayer.Models;
using NewPlayer.Services;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace NewPlayer.Views;

public sealed partial class CloudAndHistoryPage : Page
{
    private string _mode = "cloud";
    private int _loadVersion;
    private bool _cloudDirty;
    private List<TrackItem> _tracks = [];

    public CloudAndHistoryPage()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (_mode != "cloud") return;
            UploadList.ItemsSource = AppServices.Uploads.Tasks;
            AppServices.Uploads.Changed += UpdateUploads;
            AppServices.Uploads.CloudChanged += OnCloudChanged;
            AppServices.Netease.AuthStateChanged += OnCloudChanged;
            UpdateUploads();
        };
        Unloaded += (_, _) =>
        {
            AppServices.Uploads.Changed -= UpdateUploads;
            AppServices.Uploads.CloudChanged -= OnCloudChanged;
            AppServices.Netease.AuthStateChanged -= OnCloudChanged;
            UploadList.ItemsSource = null;
        };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _mode = e.Parameter as string ?? "cloud";
        CloudTabsHost.Visibility = _mode == "cloud" ? Visibility.Visible : Visibility.Collapsed;
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        int version = ++_loadVersion;
        _cloudDirty = false;
        LoadingRing.IsActive = true;
        try
        {
            if (_mode == "history")
            {
                PageTitleText.Text = "最近播放";
                ClearHistoryBtn.Visibility = Visibility.Visible;
                UploadCloudBtn.Visibility = Visibility.Collapsed;
                _tracks = AppServices.Settings.PlayHistory.ToList();
                for (int i = 0; i < _tracks.Count; i++)
                    _tracks[i].DisplayIndex = i + 1;
                EmptyHintText.Text = "还没有最近播放记录，去发现一些喜欢的歌曲吧。";
            }
            else
            {
                PageTitleText.Text = "音乐云盘";
                ClearHistoryBtn.Visibility = Visibility.Collapsed;
                UploadCloudBtn.Visibility = Visibility.Visible;
                if (!AppServices.Netease.IsLoggedIn)
                {
                    _tracks = [];
                    EmptyHintText.Text = "请先登录网易云账号后访问我的音乐云盘。";
                }
                else
                {
                    var songs = await AppServices.Netease.GetCloudDiskSongsAsync(200, 0);
                    if (version != _loadVersion) return;
                    _tracks = songs;
                    EmptyHintText.Text = "音乐云盘暂无歌曲，点击右上角「上传」添加本地音频。";
                }
            }

            TracksListView.ItemsSource = _tracks;
            EmptyHintText.Visibility = _tracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            if (version == _loadVersion) LoadingRing.IsActive = false;
        }
    }

    private async void UploadCloudBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!AppServices.Netease.IsLoggedIn)
        {
            App.MainWindowInstance?.ShowToast("请先登录网易云账号后再上传到音乐云盘。", InfoBarSeverity.Warning);
            return;
        }
        if (App.MainWindowInstance is null) return;

        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.MusicLibrary
        };
        foreach (var ext in new[] { ".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".ape", ".wma" })
            picker.FileTypeFilter.Add(ext);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.MainWindowInstance));

        var files = await picker.PickMultipleFilesAsync();
        if (files is null || files.Count == 0) return;

        AppServices.Uploads.Enqueue(files.Select(f => f.Path));
        CloudTabs.SelectedItem = UploadsTab;
    }

    private void CloudTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (SongsPanel is null || UploadsPanel is null) return;
        bool uploads = sender.SelectedItem == UploadsTab;
        SongsPanel.Visibility = PlayAllCircleBtn.Visibility = uploads ? Visibility.Collapsed : Visibility.Visible;
        UploadsPanel.Visibility = ClearUploads.Visibility = uploads ? Visibility.Visible : Visibility.Collapsed;
        if (!uploads && _cloudDirty) _ = LoadAsync();
        Controls.Motion.FadeIn(uploads ? UploadsPanel : SongsPanel, 200, 8);
    }

    private void UpdateUploads()
    {
        var tasks = AppServices.Uploads.Tasks;
        int active = tasks.Count(t => t.Active);
        UploadsTab.Text = active > 0 ? $"上传管理 ({active})" : "上传管理";
        UploadsEmpty.Visibility = tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearUploads.IsEnabled = tasks.Count > active;
    }

    private void OnCloudChanged()
    {
        _cloudDirty = true;
        if (CloudTabs.SelectedItem == SongsTab) _ = LoadAsync();
    }

    private void CancelUpload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: CloudUpload task }) AppServices.Uploads.Cancel(task);
    }

    private void RetryUpload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: CloudUpload task }) AppServices.Uploads.Retry(task);
    }

    private void ClearUploads_Click(object sender, RoutedEventArgs e) => AppServices.Uploads.ClearFinished();

    private async void DownloadTrackBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItem track })
        {
            App.MainWindowInstance?.ShowToast($"正在下载《{track.Name}》...");
            var (ok, msg) = await AppServices.Download.DownloadTrackAsync(track);
            App.MainWindowInstance?.ShowToast(msg, ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        }
    }

    private async void DeleteCloudTrackBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_mode != "cloud" || sender is not Button { Tag: TrackItem track }) return;
        var dlg = new ContentDialog
        {
            Title = "从云盘删除",
            Content = $"确认将《{track.Name}》从网易云音乐云盘中永久删除吗？",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
        {
            bool ok = await AppServices.Netease.DeleteCloudDiskSongAsync(track.Id);
            App.MainWindowInstance?.ShowToast(
                ok ? $"已从云盘删除《{track.Name}》。" : "删除失败，请稍后重试。",
                ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
            if (ok) await LoadAsync();
        }
    }

    private void PlayAllBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_tracks.Count > 0)
            _ = AppServices.Playback.PlayQueueAsync(_tracks, 0);
    }

    private void ClearHistoryBtn_Click(object sender, RoutedEventArgs e)
    {
        AppServices.Settings.ClearHistory();
        _tracks = [];
        TracksListView.ItemsSource = null;
        EmptyHintText.Visibility = Visibility.Visible;
    }

    private void TracksListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is TrackItem track)
        {
            int idx = _tracks.FindIndex(t => t.Id == track.Id);
            if (idx >= 0) _ = AppServices.Playback.PlayQueueAsync(_tracks, idx);
        }
    }
}
