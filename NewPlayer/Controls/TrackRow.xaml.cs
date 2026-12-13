using Microsoft.UI;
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

namespace NewPlayer.Controls;

public sealed partial class TrackRow : UserControl
{
    private TrackItem? _track;
    private ListView? _list;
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
            if (value is null) return;
            Number.Text = value.IndexText;
            Title.Text = value.Name;
            ToolTipService.SetToolTip(Title, value.Name);
            Duration.Text = value.DurationText;
            Badge.Visibility = value.IsVip || value.IsCloudTrack ? Visibility.Visible : Visibility.Collapsed;
            BadgeText.Text = value.IsCloudTrack ? "云盘" : "VIP";
            Cover.Source = new BitmapImage { DecodePixelWidth = 100, UriSource = new Uri(value.CoverThumb) };
            BindCredits();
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
            _list.SizeChanged += List_SizeChanged;
            LayoutForWidth(_list.ActualWidth);
        };
        Unloaded += (_, _) =>
        {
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
        Heart.Foreground = new SolidColorBrush(liked ? ColorHelper.FromArgb(255, 255, 82, 91) : Colors.White);
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (Track is null || _list?.ItemsSource is not List<TrackItem> tracks) return;
        int index = tracks.IndexOf(Track);
        if (index >= 0) _ = AppServices.Playback.PlayQueueAsync(tracks, index);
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
        var menu = new MenuFlyout();
        var next = new MenuFlyoutItem { Text = "下一首播放", Icon = new SymbolIcon(Symbol.Next) };
        next.Click += PlayNext_Click;
        menu.Items.Add(next);
        var download = new MenuFlyoutItem { Text = "下载歌曲", Icon = new SymbolIcon(Symbol.Download) };
        download.Click += Download_Click;
        menu.Items.Add(download);
        var share = new MenuFlyoutItem
        {
            Text = "分享歌曲链接",
            Icon = new FontIcon
            {
                FontFamily = (FontFamily)Application.Current.Resources["FluentIcons"],
                Glyph = (string)Application.Current.Resources["FluentFontIconShare"]
            }
        };
        share.Click += Share_Click;
        menu.Items.Add(share);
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
}
