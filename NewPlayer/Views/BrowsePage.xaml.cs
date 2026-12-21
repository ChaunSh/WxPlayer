using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI;
using System.Numerics;
using NewPlayer.Models;
using NewPlayer.Controls;
using Windows.System;
using NewPlayer.Services;

namespace NewPlayer.Views;

public sealed partial class BrowsePage : Page
{
    private List<TrackItem> _newSongs = [];
    private readonly DispatcherTimer _rotation = new() { Interval = TimeSpan.FromSeconds(6) };
    private readonly List<BannerCard> _cards = [];
    private List<BannerItem> _banners = [];
    private int _selected;
    private bool _pointing, _focused;

    private sealed record BannerCard(Button Button, Image Image, Border Shade, Border Badge, TextBlock Label);

    public BrowsePage()
    {
        InitializeComponent();
        _rotation.Tick += (_, _) => Move(1);
        Loaded += (_, _) => UpdateRotation();
        Unloaded += (_, _) => _rotation.Stop();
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
            _banners = await bannerTask;
            if (_banners.Count > 0)
            {
                BannerHost.Visibility = Visibility.Visible;
                BannerPips.NumberOfPages = _banners.Count;
                BannerPips.SelectedPageIndex = 0;
                PreviousBanner.Visibility = NextBanner.Visibility = BannerPips.Visibility =
                    _banners.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
                int count = _banners.Count == 1 ? 1 : 3;
                for (int i = 0; i < count; i++) _cards.Add(CreateCard());
                ArrangeDeck(false);
                UpdateRotation();
            }
            await Task.WhenAll(hotTask, newTask);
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

    private BannerCard CreateCard()
    {
        var image = new Image { Stretch = Stretch.UniformToFill };
        var shade = new Border { Background = new SolidColorBrush(Colors.Black) };
        var label = new TextBlock { Foreground = new SolidColorBrush(Colors.White), FontSize = 13 };
        var badge = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(12), Padding = new Thickness(10, 5, 10, 5),
            Background = new SolidColorBrush(ColorHelper.FromArgb(225, 0, 126, 129)),
            CornerRadius = new CornerRadius(6), Child = label
        };
        var surface = new Grid { CornerRadius = new CornerRadius(10), Children = { image, shade, badge } };
        var button = new Button
        {
            Padding = new Thickness(0), BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(10),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Content = surface
        };
        var card = new BannerCard(button, image, shade, badge, label);
        button.Click += (sender, e) =>
        {
            int offset = _cards.IndexOf(card) - _cards.Count / 2;
            if (offset == 0) BannerItem_Click(sender, e);
            else Move(offset);
        };
        Deck.Children.Add(button);
        return card;
    }

    private void ArrangeDeck(bool animate)
    {
        if (_cards.Count == 0 || BannerStage.ActualWidth <= 0) return;
        double width = BannerStage.ActualWidth;
        double cardWidth = Math.Min(860, width * (_cards.Count == 1 ? 1 : 0.78));
        double height = Math.Clamp(cardWidth / 2.72, 108, 314);
        BannerStage.Height = Math.Ceiling(height);
        const float sideScale = 0.855f;
        float offset = (float)(width - cardWidth * sideScale) / 2;
        for (int i = 0; i < _cards.Count; i++)
        {
            var card = _cards[i];
            int slot = i - _cards.Count / 2;
            var item = _banners[(_selected + slot + _banners.Count) % _banners.Count];
            var button = card.Button;
            bool center = slot == 0;
            bool recycled = !ReferenceEquals(button.Tag, item);
            if (recycled)
            {
                card.Image.Source = new BitmapImage { DecodePixelType = DecodePixelType.Logical, DecodePixelWidth = 860, UriSource = new Uri(item.ImageUrl) };
                card.Label.Text = item.TypeTitle;
                button.Tag = item;
            }
            AutomationProperties.SetName(button, center ? $"打开横幅 {item.TypeTitle}" : slot < 0 ? "上一张" : "下一张");
            button.IsTabStop = center;
            button.Width = cardWidth;
            button.Height = height;
            button.CenterPoint = new Vector3((float)cardWidth / 2, (float)height / 2, 0);
            Canvas.SetZIndex(button, center ? 2 : 0);
            var duration = TimeSpan.FromMilliseconds(390);
            bool slide = animate && Motion.Enabled && !recycled;
            button.TranslationTransition = slide ? new Vector3Transition { Duration = duration } : null;
            button.ScaleTransition = slide ? new Vector3Transition { Duration = duration } : null;
            card.Shade.OpacityTransition = slide ? new ScalarTransition { Duration = duration } : null;
            button.Translation = new Vector3(slot * offset, 0, 0);
            button.Scale = center ? Vector3.One : new Vector3(sideScale, sideScale, 1);
            card.Shade.Opacity = center ? 0 : 0.38;
            card.Badge.Visibility = center && item.TypeTitle.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (animate && recycled) Motion.FadeIn(card.Image, 320);
        }
    }

    private void Move(int steps)
    {
        if (_banners.Count < 2 || _cards.Count < 3) return;
        _selected = (_selected + steps + _banners.Count) % _banners.Count;
        if (steps > 0) { var left = _cards[0]; _cards.RemoveAt(0); _cards.Add(left); }
        else { var right = _cards[^1]; _cards.RemoveAt(2); _cards.Insert(0, right); }
        BannerPips.SelectedPageIndex = _selected;
        ArrangeDeck(true);
        _rotation.Stop();
        UpdateRotation();
    }

    internal void UpdateRotation()
    {
        if (IsLoaded && _banners.Count > 1 && !_pointing && !_focused && Motion.Enabled &&
            BrowseScroller.VerticalOffset < BannerHost.ActualHeight && App.MainWindowInstance?.IsContentVisible == true)
            _rotation.Start();
        else _rotation.Stop();
    }

    private void BrowseScroller_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e) => UpdateRotation();
    private void BannerStage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ArrangeDeck(false);
        UpdateRotation();
    }
    private void Banner_Entered(object sender, PointerRoutedEventArgs e) { _pointing = true; UpdateRotation(); }
    private void Banner_Exited(object sender, PointerRoutedEventArgs e) { _pointing = false; UpdateRotation(); }
    private void Banner_FocusChanged(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null) return;
        var current = FocusManager.GetFocusedElement(XamlRoot) as DependencyObject;
        while (current is not null && current != BannerHost) current = VisualTreeHelper.GetParent(current);
        _focused = current is not null;
        UpdateRotation();
    }
    private void Banner_Swiped(object sender, ManipulationCompletedRoutedEventArgs e)
    {
        if (Math.Abs(e.Cumulative.Translation.X) > 36) Move(e.Cumulative.Translation.X < 0 ? 1 : -1);
    }
    private void Banner_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Left or VirtualKey.Right)) return;
        Move(e.Key == VirtualKey.Left ? -1 : 1);
        e.Handled = true;
    }
    private void PreviousBanner_Click(object sender, RoutedEventArgs e) => Move(-1);
    private void NextBanner_Click(object sender, RoutedEventArgs e) => Move(1);
    private void BannerPips_Changed(PipsPager sender, PipsPagerSelectedIndexChangedEventArgs args)
    {
        if (sender.SelectedPageIndex >= 0 && sender.SelectedPageIndex != _selected)
            Move(sender.SelectedPageIndex - _selected);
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

    private void NewSongItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
        {
            int idx = _newSongs.FindIndex(t => t.Id == id);
            if (idx >= 0) _ = AppServices.Playback.PlayQueueAsync(_newSongs, idx);
        }
    }
}
