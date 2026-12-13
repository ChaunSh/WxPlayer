using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using NewPlayer.Models;
using NewPlayer.Services;
using Windows.ApplicationModel.DataTransfer;

namespace NewPlayer.Controls;

public sealed partial class PlaylistCard : UserControl
{
    private PlaylistSummary? _playlist;
    private bool _hover, _focus, _menu, _busy;

    public PlaylistSummary? Playlist
    {
        get => _playlist;
        set
        {
            if (_playlist == value) return;
            _playlist = value;
            if (value is null) return;
            Title.Text = value.Name;
            Cover.Source = new BitmapImage { DecodePixelWidth = 240, UriSource = new Uri(value.CoverThumb) };
            CountLabel.Text = value.PlayCountText;
            CountBadge.Visibility = value.PlayCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(Open, value.Name);
            ToolTipService.SetToolTip(Open, value.Name);
        }
    }

    public string Subtitle
    {
        get => Caption.Text;
        set
        {
            Caption.Text = value;
            Caption.Visibility = string.IsNullOrWhiteSpace(value) ? Visibility.Collapsed : Visibility.Visible;
            Title.TextAlignment = TextAlignment.Left;
            Title.MaxLines = 1;
        }
    }

    public PlaylistCard()
    {
        InitializeComponent();
        Open.RegisterPropertyChangedCallback(Button.IsPressedProperty, (_, _) => UpdateActions());
        Unloaded += (_, _) => { _hover = _focus = _menu = false; UpdateActions(); };
    }

    private void Card_Entered(object sender, PointerRoutedEventArgs e) { _hover = true; UpdateActions(); }
    private void Card_Exited(object sender, PointerRoutedEventArgs e) { _hover = false; UpdateActions(); }
    private void Card_GotFocus(object sender, RoutedEventArgs e) { _focus = true; UpdateActions(); }
    private void Card_LostFocus(object sender, RoutedEventArgs e) => DispatcherQueue.TryEnqueue(() =>
    {
        var focused = XamlRoot is null ? null : FocusManager.GetFocusedElement(XamlRoot) as Button;
        _focus = focused == Open || focused == Play || focused == More;
        UpdateActions();
    });

    private void UpdateActions()
    {
        bool show = _hover || _focus || _menu || _busy;
        Shade.Opacity = Open.IsPressed ? 0.4 : show ? 0.2 : 0;
        Operations.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Play.IsEnabled = More.IsEnabled = !_busy;
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (Playlist is not { } item) return;
        App.MainWindowInstance?.NavigateToDetail(new DetailNavigationArgs
        {
            Kind = "playlist", Id = item.Id, Title = item.Name, CoverUrl = item.CoverUrl, Subtitle = item.Description
        });
    }

    private void Play_Click(object sender, RoutedEventArgs e) => _ = PlayAsync(false);

    private async Task PlayAsync(bool shuffle)
    {
        if (Playlist is not { } item || _busy) return;
        _busy = true;
        UpdateActions();
        try
        {
            var (_, songs) = await AppServices.Netease.GetPlaylistDetailAsync(item.Id);
            if (songs.Count == 0)
            {
                App.MainWindowInstance?.ShowToast("歌单中暂无可播放的歌曲。", InfoBarSeverity.Warning);
                return;
            }
            if (shuffle) AppServices.Playback.Mode = PlaybackMode.Shuffle;
            await AppServices.Playback.PlayQueueAsync(songs, shuffle ? Random.Shared.Next(songs.Count) : 0);
        }
        catch (Exception ex) { App.MainWindowInstance?.ShowToast($"歌单播放失败，{ex.Message}", InfoBarSeverity.Warning); }
        finally { _busy = false; UpdateActions(); }
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        if (Playlist is not { } item) return;
        var menu = new MenuFlyout();
        var shuffle = new MenuFlyoutItem { Text = "随机播放", Icon = new SymbolIcon(Symbol.Shuffle) };
        shuffle.Click += (_, _) => _ = PlayAsync(true);
        var copy = new MenuFlyoutItem { Text = "复制链接", Icon = new SymbolIcon(Symbol.Link) };
        copy.Click += (_, _) =>
        {
            var data = new DataPackage();
            data.SetText($"https://music.163.com/#/playlist?id={item.Id}");
            Clipboard.SetContent(data);
            App.MainWindowInstance?.ShowToast("已复制歌单链接。");
        };
        menu.Items.Add(shuffle);
        menu.Items.Add(copy);
        menu.Closed += (_, _) => { _menu = false; UpdateActions(); };
        _menu = true;
        menu.ShowAt(More);
    }
}
