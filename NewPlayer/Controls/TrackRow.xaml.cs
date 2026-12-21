using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using NewPlayer.Models;
using NewPlayer.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace NewPlayer.Controls;

public sealed partial class TrackRow : UserControl
{
    private static readonly SolidColorBrush LikedHeartBrush = new(ColorHelper.FromArgb(255, 255, 82, 91));
    private static readonly SolidColorBrush UnlikedHeartBrush = new(Colors.White);

    private TrackItem? _track;
    private ListView? _list;
    private TrackSelectionController? _selection;
    private bool _hovered, _focused, _menuOpen, _compact;

    public bool ShowQuickActions
    {
        get => More.Visibility == Visibility.Collapsed;
        set
        {
            More.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
            Download.Visibility = PlayNext.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            ActionsColumn.Width = new GridLength(value ? 104 : 68);
        }
    }

    public TrackItem? Track
    {
        get => _track;
        set
        {
            if (_track == value) return;
            _track = value;
            ImageLoader.Load(Cover, value?.CoverThumb, 100);
            BindCredits();
            if (value is null) return;
            Number.Text = value.IndexText;
            Title.Text = value.Name;
            ToolTipService.SetToolTip(Title, value.Name);
            Duration.Text = value.DurationText;
            Badge.Visibility = value.IsVip || value.IsCloudTrack ? Visibility.Visible : Visibility.Collapsed;
            BadgeText.Text = value.IsCloudTrack ? "云盘" : "VIP";
            Share.IsEnabled = value.CanShare;
            Share.Opacity = value.CanShare ? 1.0 : 0.35;
            ToolTipService.SetToolTip(Share, value.CanShare ? "分享歌曲链接" : "未匹配到网易云歌曲，无法分享");
            UpdateSelectionVisual();
            UpdateActions();
        }
    }

    public TrackRow()
    {
        InitializeComponent();
        ShowQuickActions = false;
        Loaded += (_, _) =>
        {
            DependencyObject? owner = this;
            while (owner is not null && owner is not ListView)
                owner = VisualTreeHelper.GetParent(owner);
            _list = owner as ListView;
            if (_list is null) return;
            _selection = TrackSelectionController.GetOrCreate(_list);
            _selection.SelectionChanged += UpdateSelectionVisual;
            _list.SizeChanged += List_SizeChanged;
            LayoutForWidth(_list.ActualWidth);
            UpdateSelectionVisual();
        };
        Unloaded += (_, _) =>
        {
            if (_selection is not null)
            {
                _selection.SelectionChanged -= UpdateSelectionVisual;
                _selection = null;
            }
            if (_list is not null) _list.SizeChanged -= List_SizeChanged;
            _list = null;
            _hovered = _focused = _menuOpen = false;
            UpdateActions();
        };
    }

    private void List_SizeChanged(object sender, SizeChangedEventArgs e) => LayoutForWidth(e.NewSize.Width);

    private void LayoutForWidth(double width)
    {
        bool compact = width < 640;
        if (_compact == compact) return;
        _compact = compact;
        ArtistsColumn.Width = compact ? new GridLength(0) : new GridLength(2, GridUnitType.Star);
        AlbumColumn.Width = compact ? new GridLength(0) : new GridLength(3, GridUnitType.Star);
        Grid.SetColumn(Duration, compact ? 4 : 6);
        Grid.SetColumn(Actions, compact ? 4 : 6);
        Grid.SetColumnSpan(Duration, compact ? 3 : 1);
        Grid.SetColumnSpan(Actions, compact ? 3 : 1);
        Artists.Visibility = Album.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactLinks.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        BindCredits();
    }

    private void BindCredits()
    {
        Artists.Track = Album.Track = _compact ? null : Track;
        CompactLinks.Track = _compact ? Track : null;
    }

    private void Row_Entered(object sender, PointerRoutedEventArgs e) { _hovered = true; UpdateActions(); }
    private void Row_Exited(object sender, PointerRoutedEventArgs e) { _hovered = false; UpdateActions(); }
    private void Row_GotFocus(object sender, RoutedEventArgs e) { _focused = true; UpdateActions(); }
    private void Row_LostFocus(object sender, RoutedEventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            _focused = XamlRoot is not null && FocusManager.GetFocusedElement(XamlRoot) is DependencyObject child &&
                (child == Play || child == Like || child == More || child == Download || child == PlayNext || child == Share);
            UpdateActions();
        });
    }

    private void UpdateActions()
    {
        bool show = _hovered || _focused || _menuOpen;
        HoverPlate.Opacity = show ? 1 : 0;
        Like.Visibility = Play.Visibility = Actions.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Duration.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        if (!show || Track is null) return;
        bool liked = AppServices.Netease.LikedSongIds.Contains(Track.Id);
        Heart.Glyph = (string)Application.Current.Resources[liked ? "FluentFontIconHeart" : "FluentFontIconHeartRegular"];
        Heart.Foreground = liked ? LikedHeartBrush : UnlikedHeartBrush;
    }

    private void UpdateSelectionVisual()
    {
        bool selecting = _selection?.IsSelecting == true;
        bool selected = _selection?.IsSelected(_track) == true;
        SelectPlate.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        SelectCheck.Visibility = selecting ? Visibility.Visible : Visibility.Collapsed;
        NumberBtn.Visibility = selecting ? Visibility.Collapsed : Visibility.Visible;
        SelectCheck.IsChecked = selected;
        Number.Text = _track?.IndexText ?? "";
    }

    private static bool IsKeyDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;

    private IList<TrackItem>? GetListTracks() => _list?.ItemsSource as IList<TrackItem>;

    private void NumberBtn_Click(object sender, RoutedEventArgs e)
    {
        if (Track is null || _selection is null || GetListTracks() is not { } tracks) return;
        _selection.HandleClick(Track, tracks, IsKeyDown(VirtualKey.Shift), IsKeyDown(VirtualKey.Control));
    }

    private void SelectCheck_Click(object sender, RoutedEventArgs e)
    {
        if (Track is null || _selection is null || GetListTracks() is not { } tracks) return;
        _selection.HandleClick(Track, tracks, IsKeyDown(VirtualKey.Shift), IsKeyDown(VirtualKey.Control));
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (Track is null || GetListTracks() is not { } tracks) return;
        if (_selection is { IsSelecting: true })
        {
            _selection.HandleClick(Track, tracks, IsKeyDown(VirtualKey.Shift), IsKeyDown(VirtualKey.Control));
            return;
        }
        int index = tracks.IndexOf(Track);
        if (index >= 0)
        {
            var src = _selection?.SourceProvider?.Invoke();
            if (src is not null)
                foreach (var t in tracks) t.Source = src;
            _ = AppServices.Playback.PlayQueueAsync(tracks.ToList(), index);
        }
    }

    private async void Like_Click(object sender, RoutedEventArgs e)
    {
        if (Track is not { } track) return;
        if (!AppServices.Netease.IsLoggedIn)
        {
            App.MainWindowInstance?.ShowToast("请先扫码登录。", InfoBarSeverity.Warning);
            return;
        }
        Like.IsEnabled = false;
        try
        {
            if (!await AppServices.Netease.ToggleLikeSongAsync(track.Id))
                App.MainWindowInstance?.ShowToast("未能更新红心状态。", InfoBarSeverity.Warning);
            UpdateActions();
            Motion.Scale(Heart, 1, 280, 0.65f);
        }
        finally { Like.IsEnabled = true; }
    }

    private void Row_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        e.Handled = true;
        ShowMenu(Root, e.GetPosition(Root));
    }

    private void More_Click(object sender, RoutedEventArgs e) => ShowMenu(More, null);

    private void PlayNext_Click(object sender, RoutedEventArgs e)
    {
        if (Track is not { } track) return;
        AppServices.Playback.EnqueueNext(track);
        App.MainWindowInstance?.ShowToast($"已将《{track.Name}》添加到下一首。");
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (Track is not { } track) return;
        var (ok, message) = await AppServices.Download.DownloadTrackAsync(track);
        App.MainWindowInstance?.ShowToast(message, ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }

    private void Share_Click(object sender, RoutedEventArgs e) => CopySongLink(Track);

    internal static void CopySongLink(TrackItem? track)
    {
        if (track is null || string.IsNullOrWhiteSpace(track.Id))
        {
            App.MainWindowInstance?.ShowToast("当前歌曲暂无可分享链接。", InfoBarSeverity.Warning);
            return;
        }
        var dp = new DataPackage();
        dp.SetText($"https://music.163.com/#/song?id={track.Id}");
        Clipboard.SetContent(dp);
        App.MainWindowInstance?.ShowToast($"已复制《{track.Name}》链接到剪贴板。");
    }

    private void ShowMenu(FrameworkElement anchor, Point? position)
    {
        if (Track is null || _menuOpen) return;
        if (_selection is { IsSelecting: true } && GetListTracks() is { } allTracks)
        {
            ShowSelectionMenu(anchor, position, allTracks);
            return;
        }
        var menu = new MenuFlyout();
        var next = new MenuFlyoutItem
        {
            Text = "下一首播放",
            Icon = new FontIcon
            {
                FontFamily = (FontFamily)Application.Current.Resources["FluentIcons"],
                Glyph = (string)Application.Current.Resources["FluentFontIconPlayNext"]
            }
        };
        next.Click += PlayNext_Click;
        menu.Items.Add(next);
        var download = new MenuFlyoutItem { Text = "下载歌曲", Icon = new SymbolIcon(Symbol.Download) };
        download.Click += Download_Click;
        menu.Items.Add(download);
        var share = new MenuFlyoutItem
        {
            Text = Track.CanShare ? "分享歌曲链接" : "分享歌曲链接（未匹配网易云）",
            IsEnabled = Track.CanShare,
            Icon = new FontIcon
            {
                FontFamily = (FontFamily)Application.Current.Resources["FluentIcons"],
                Glyph = (string)Application.Current.Resources["FluentFontIconShare"]
            }
        };
        share.Click += Share_Click;
        menu.Items.Add(share);
        var addToPlaylist = new MenuFlyoutItem { Text = "添加到歌单…", Icon = new SymbolIcon(Symbol.Add) };
        addToPlaylist.Click += async (_, _) =>
        {
            if (Track is { } t && XamlRoot is not null)
                await TrackSelectionController.ShowBulkAddToPlaylistDialogAsync(XamlRoot, [t], t.Name, requireSecondConfirm: false);
        };
        menu.Items.Add(addToPlaylist);
        if (_selection?.OnCloudTrackDelete is { } cloudDelete && Track.IsCloudTrack)
        {
            var delCloud = new MenuFlyoutItem { Text = "从云盘删除", Icon = new SymbolIcon(Symbol.Delete) };
            delCloud.Click += async (_, _) => { if (Track is { } t) await cloudDelete(t); };
            menu.Items.Add(delCloud);
        }
        var artists = (_compact ? CompactLinks : Artists).CreateMenu();
        var album = _compact ? null : Album.CreateMenu();
        if (artists.Items.Count + (album?.Items.Count ?? 0) > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            foreach (var source in new[] { artists, album })
                while (source is { Items.Count: > 0 })
                {
                    var item = source.Items[0];
                    source.Items.RemoveAt(0);
                    menu.Items.Add(item);
                }
        }
        menu.Closed += (_, _) => { _menuOpen = false; UpdateActions(); };
        _menuOpen = true;
        UpdateActions();
        if (position.HasValue)
            menu.ShowAt(anchor, new FlyoutShowOptions { Position = position.Value });
        else
            menu.ShowAt(anchor);
    }

    private void ShowSelectionMenu(FrameworkElement anchor, Point? position, IList<TrackItem> allTracks)
    {
        if (_selection is null || Track is null) return;
        if (!_selection.IsSelected(Track))
            _selection.HandleClick(Track, allTracks, false, true);

        var selected = _selection.GetSelectedInOrder(allTracks);
        if (selected.Count == 0) return;

        var menu = new MenuFlyout();

        if (!string.IsNullOrWhiteSpace(_selection.OwnedPlaylistId))
        {
            var removeItem = new MenuFlyoutItem
            {
                Text = $"从当前歌单移除 ({selected.Count} 首)",
                Icon = new SymbolIcon(Symbol.Delete)
            };
            removeItem.Click += async (_, _) =>
            {
                var pid = _selection.OwnedPlaylistId!;
                var ids = selected.Select(t => t.Id).ToList();
                var (ok, err) = await AppServices.Netease.EditPlaylistTracksAsync(pid, ids, isAdd: false);
                App.MainWindowInstance?.ShowToast(
                    ok ? $"已从歌单移除 {ids.Count} 首歌曲。" : (err ?? "移除失败。"),
                    ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
                if (ok)
                {
                    _selection.Clear();
                    if (_selection.OnTracksRemoved is { } refresh) await refresh();
                }
            };
            menu.Items.Add(removeItem);
        }

        var addExisting = new MenuFlyoutItem
        {
            Text = $"添加到现有歌单 ({selected.Count} 首)",
            Icon = new SymbolIcon(Symbol.Add)
        };
        addExisting.Click += async (_, _) =>
        {
            if (XamlRoot is null) return;
            await TrackSelectionController.ShowBulkAddToPlaylistDialogAsync(
                XamlRoot, selected, $"已选 {selected.Count} 首歌曲", requireSecondConfirm: false);
            _selection.Clear();
        };
        menu.Items.Add(addExisting);

        var addNew = new MenuFlyoutItem
        {
            Text = $"添加到新建歌单 ({selected.Count} 首)",
            Icon = new SymbolIcon(Symbol.NewFolder)
        };
        addNew.Click += async (_, _) =>
        {
            if (XamlRoot is null) return;
            await TrackSelectionController.ShowCreatePlaylistAndAddAsync(XamlRoot, selected);
            _selection.Clear();
        };
        menu.Items.Add(addNew);

        menu.Items.Add(new MenuFlyoutSeparator());

        var selectAll = new MenuFlyoutItem { Text = "全选列表", Icon = new SymbolIcon(Symbol.SelectAll) };
        selectAll.Click += (_, _) => _selection.SelectAll(allTracks);
        menu.Items.Add(selectAll);

        var cancelSel = new MenuFlyoutItem { Text = "退出多选模式", Icon = new SymbolIcon(Symbol.Cancel) };
        cancelSel.Click += (_, _) => _selection.Clear();
        menu.Items.Add(cancelSel);

        menu.Closed += (_, _) => { _menuOpen = false; UpdateActions(); };
        _menuOpen = true;
        UpdateActions();
        if (position.HasValue)
            menu.ShowAt(anchor, new FlyoutShowOptions { Position = position.Value });
        else
            menu.ShowAt(anchor);
    }
}
