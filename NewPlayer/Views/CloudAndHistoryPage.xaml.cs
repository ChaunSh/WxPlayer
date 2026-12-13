using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using NewPlayer.Controls;
using NewPlayer.Models;
using NewPlayer.Services;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;

namespace NewPlayer.Views;

public sealed partial class CloudAndHistoryPage : Page
{
    private string _mode = "cloud";
    private string? _focusTrackId;
    private int _loadVersion;
    private bool _cloudDirty;
    private List<TrackItem> _tracks = [];

    public CloudAndHistoryPage()
    {
        InitializeComponent();
        var sel = TrackSelectionController.GetOrCreate(TracksListView);
        sel.OnCloudTrackDelete = DeleteCloudTrackAsync;
        sel.SourceProvider = () => _mode == "cloud"
            ? new PlaybackSourceInfo { Kind = "cloud", Title = "音乐云盘" }
            : null;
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
        if (e.Parameter is DetailNavigationArgs dArgs)
        {
            _mode = dArgs.Kind == "cloud" ? "cloud" : "history";
            _focusTrackId = dArgs.FocusTrackId;
        }
        else
        {
            _mode = e.Parameter as string ?? "cloud";
            _focusTrackId = null;
        }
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
            if (!string.IsNullOrWhiteSpace(_focusTrackId))
            {
                var target = _tracks.FirstOrDefault(t => t.Id == _focusTrackId);
                _focusTrackId = null;
                if (target is not null)
                {
                    TracksListView.UpdateLayout();
                    TracksListView.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
                }
            }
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

    private async Task DeleteCloudTrackAsync(TrackItem track)
    {
        if (_mode != "cloud") return;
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
        {
            TagSource(_tracks);
            _ = AppServices.Playback.PlayQueueAsync(_tracks, 0);
        }
    }

    private void TagSource(IList<TrackItem> list)
    {
        if (_mode != "cloud") return;
        var src = new PlaybackSourceInfo { Kind = "cloud", Title = "音乐云盘" };
        foreach (var t in list) t.Source = src;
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
        if (e.ClickedItem is not TrackItem track) return;
        var sel = TrackSelectionController.TryGet(TracksListView);
        if (sel is { IsSelecting: true })
        {
            bool shift = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
            bool ctrl = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
            sel.HandleClick(track, _tracks, shift, ctrl);
            return;
        }
        int idx = _tracks.FindIndex(t => t.Id == track.Id);
        if (idx >= 0)
        {
            TagSource(_tracks);
            _ = AppServices.Playback.PlayQueueAsync(_tracks, idx);
        }
    }
}
