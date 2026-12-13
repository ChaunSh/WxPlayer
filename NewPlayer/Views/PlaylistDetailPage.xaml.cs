using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Composition;
using System.Numerics;
using NewPlayer.Controls;
using Microsoft.UI.Xaml.Navigation;
using NewPlayer.Models;
using NewPlayer.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;
using Windows.UI.Core;

namespace NewPlayer.Views;

public sealed partial class PlaylistDetailPage : Page
{
    private DetailNavigationArgs? _args;
    private CancellationTokenSource? _loadCts;
    private List<TrackItem> _allTracks = [];
    private List<TrackItem> _displayedTracks = [];

    private PlaylistSummary? _playlist;
    private bool _albumSubscribed;
    private ScrollViewer? _scroll;
    private bool _sticky, _descriptionExpanded;
    private double _lastScrollOffset;
    private readonly DispatcherTimer _filterTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };

    public PlaylistDetailPage()
    {
        InitializeComponent();
        var sel = TrackSelectionController.GetOrCreate(TracksListView);
        sel.SourceProvider = BuildPlaybackSource;
        sel.OnTracksRemoved = async () =>
        {
            if (_args is { } args) await LoadDetailAsync(args);
        };
        _filterTimer.Tick += (_, _) => ApplySortAndFilter();
        Loaded += (_, _) =>
        {
            _scroll = FindScrollViewer(TracksListView);
            if (_scroll is not null) _scroll.ViewChanged += Scroll_ViewChanged;
            LayoutHeader(ActualWidth);
            if (!LoadingRing.IsActive) RestorePosition();
        };
        Unloaded += (_, _) =>
        {
            _filterTimer.Stop();
            if (_scroll is not null) _scroll.ViewChanged -= Scroll_ViewChanged;
        };
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject element)
    {
        if (element is ScrollViewer viewer) return viewer;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(element, i)) is { } found) return found;
        return null;
    }

    private void Page_SizeChanged(object sender, SizeChangedEventArgs args) => LayoutHeader(args.NewSize.Width);

    private void LayoutHeader(double width)
    {
        if (width < 1) return;
        bool compact = width < 640;
        bool chart = _playlist?.IsChart == true;
        bool official = !chart && OfficialTitle.Source is not null;
        bool centered = chart || compact && !official;
        bool stacked = chart || compact;
        bool backdrop = chart || compact && official;
        double side = compact ? Math.Clamp(width - 64, 90, 300) : official ? 200 : 260;
        HeaderCard.Padding = new Thickness(compact && !backdrop ? 0 : 20);
        HeaderCard.ColumnSpacing = stacked ? 0 : 20;
        HeaderCard.RowDefinitions[0].Height = backdrop ? new GridLength(chart ? 160 : 60) : GridLength.Auto;
        HeroBackdrop.Visibility = backdrop ? Visibility.Visible : Visibility.Collapsed;
        ChartTitle.Visibility = chart ? Visibility.Visible : Visibility.Collapsed;
        HeaderKind.Text = chart ? "排行榜" : "官方动态歌单";
        HeaderKind.Visibility = chart || official ? Visibility.Visible : Visibility.Collapsed;
        Artwork.Visibility = backdrop ? Visibility.Collapsed : Visibility.Visible;
        ArtworkColumn.Width = new GridLength(stacked ? 0 : side);
        Grid.SetColumn(Artwork, stacked ? 1 : 0);
        Artwork.Width = Artwork.Height = side;
        Artwork.CornerRadius = new CornerRadius(compact ? 8 : 4);
        Artwork.Margin = compact ? new Thickness(0, 20, 0, 20) : new Thickness(0);
        Artwork.Translation = new Vector3(0, 0, compact ? 26 : 0);
        Grid.SetRow(InfoPanel, stacked ? 1 : 0);
        Grid.SetRow(SortFilterToggleBtn, stacked ? 1 : 0);
        Grid.SetRow(SortAndFilterPanel, stacked ? 2 : 1);
        InfoPanel.RowSpacing = chart ? 0 : compact && !official ? 5 : 10;
        InfoPanel.HorizontalAlignment = stacked ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        var alignment = centered ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        TitleText.HorizontalAlignment = CreatorButton.HorizontalAlignment = MetaText.HorizontalAlignment =
            SharedPanel.HorizontalAlignment = AlbumArtists.HorizontalAlignment = Actions.HorizontalAlignment =
            DescriptionToggleBtn.HorizontalAlignment = alignment;
        TitleText.TextAlignment = DescriptionText.TextAlignment = centered ? TextAlignment.Center : TextAlignment.Left;
        DescriptionPanel.Margin = compact ? new Thickness(20, 10, 20, 10) : new Thickness(0);
        Actions.Margin = centered ? new Thickness(0, compact && !chart ? 10 : 0, width < 400 ? 40 : 0, 0) : new Thickness(0, 0, 42, 0);
        SortAndFilterPanel.Margin = compact && !backdrop ? new Thickness(6, 10, 6, 0) : new Thickness(0, 20, 0, -6);
        StickyHeader.Padding = compact ? new Thickness(16, 0, 12, 0) : new Thickness(48, 0, 32, 0);
    }

    private void OfficialTitle_Opened(object sender, RoutedEventArgs e) => TitleText.Visibility = Visibility.Collapsed;

    private void ApplyPlaylistHeader(PlaylistSummary info)
    {
        if (info.IsChart)
        {
            TitleText.Visibility = CreatorButton.Visibility = MetaText.Visibility = Visibility.Collapsed;
            DescriptionText.Text = "";
        }
        else if (Uri.TryCreate(info.TitleImageUrl, UriKind.Absolute, out var titleUri) && titleUri.Scheme is "http" or "https")
        {
            CreatorButton.Visibility = Visibility.Collapsed;
            DescriptionText.Text = "";
            OfficialTitle.Visibility = Visibility.Visible;
            OfficialTitle.Source = new BitmapImage(titleUri);
            if (!string.IsNullOrWhiteSpace(info.UpdateFrequency)) MetaText.Text = info.UpdateFrequency;
        }
        else if (info.SharedUsers.Length > 0)
        {
            SharedPanel.Visibility = Visibility.Visible;
            SharedButton.Content = new TextBlock { Text = string.Join("、", info.SharedUsers.Select(u => u.Nickname)),
                TextTrimming = TextTrimming.CharacterEllipsis };
            var menu = new MenuFlyout();
            foreach (var user in info.SharedUsers)
            {
                var item = new MenuFlyoutItem { Text = user.Nickname };
                item.Click += (_, _) => App.MainWindowInstance?.NavigateToUser(user.UserId);
                menu.Items.Add(item);
            }
            SharedButton.Click += (_, _) => menu.ShowAt(SharedButton);
        }
        if ((info.IsChart || OfficialTitle.Source is not null) && !string.IsNullOrWhiteSpace(info.CoverUrl))
        {
            // A tiny texture creates a soft wash without a live blur or an image measuring the card.
            HeroBrush.ImageSource = new BitmapImage { DecodePixelWidth = 9, UriSource = new Uri(ImageUrlHelper.Resize(info.CoverUrl, 48)) };
        }
        LayoutHeader(ActualWidth);
    }

    private void Scroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (_scroll is null) return;
        double offset = _scroll.VerticalOffset;
        double delta = offset - _lastScrollOffset;
        _lastScrollOffset = offset;

        bool show;
        if (offset <= HeaderCard.ActualHeight + 16)
            show = false;
        else if (delta > 2)
            show = true;
        else if (delta < -2)
            show = false;
        else
            return;

        if (show == _sticky) return;
        _sticky = show;
        StickyHeader.IsHitTestVisible = show;
        if (!Motion.Enabled)
        {
            StickyHeader.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        StickyHeader.Visibility = Visibility.Visible;
        ElementCompositionPreview.SetIsTranslationEnabled(StickyHeader, true);
        var visual = ElementCompositionPreview.GetElementVisual(StickyHeader);
        var compositor = visual.Compositor;
        var slide = compositor.CreateVector3KeyFrameAnimation();
        var up = new Vector3(0, -96, 0);
        slide.InsertKeyFrame(0, show ? up : Vector3.Zero);
        slide.InsertKeyFrame(1, show ? Vector3.Zero : up, show
            ? compositor.CreateCubicBezierEasingFunction(new(0.215f, 0.61f), new(0.355f, 1))
            : compositor.CreateCubicBezierEasingFunction(new(0.55f, 0.055f), new(0.675f, 0.19f)));
        slide.Duration = TimeSpan.FromMilliseconds(show ? 300 : 150);
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        batch.Completed += (_, _) =>
        {
            if (!_sticky && !show) StickyHeader.Visibility = Visibility.Collapsed;
            batch.Dispose();
        };
        visual.StartAnimation("Translation", slide);
        batch.End();
    }

    private void BackToTop_Click(object sender, RoutedEventArgs e) => _scroll?.ChangeView(null, 0, null, !Motion.Enabled);

    private void CreatorButton_Click(object sender, RoutedEventArgs e)
    {
        if (_playlist is not null) App.MainWindowInstance?.NavigateToUser(_playlist.CreatorId);
    }

    private void UpdateSubscriptionButton(bool subscribed)
    {
        SubscribeIcon.Glyph = (string)Application.Current.Resources[subscribed ? "FluentFontIconCheck" : "FluentFontIconAdd"];
        SubscribeLabel.Text = subscribed ? "已收藏" : "收藏";
    }

    private async void SubscribeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_playlist is not { } playlist) return;
        if (!AppServices.Netease.IsLoggedIn) { await App.MainWindowInstance!.OpenLoginDialogAsync(); return; }
        SubscribeBtn.IsEnabled = false;
        try
        {
            if (await AppServices.Netease.SetPlaylistSubscriptionAsync(playlist.Id, !playlist.Subscribed))
            {
                playlist.Subscribed = !playlist.Subscribed;
                UpdateSubscriptionButton(playlist.Subscribed);
            }
            else App.MainWindowInstance?.ShowToast("未能更新收藏状态。", InfoBarSeverity.Warning);
        }
        finally { SubscribeBtn.IsEnabled = true; }
    }

    private async void HeartModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_playlist is null || _displayedTracks.Count == 0) return;
        var songs = await AppServices.Netease.GetIntelligencePlaylistAsync(_playlist.Id, _displayedTracks[0].Id);
        if (songs.Count > 0)
        {
            var intelSrc = new PlaybackSourceInfo { Kind = "intelligence", Title = "心动模式" };
            foreach (var s in songs) s.Source = intelSrc;
            await AppServices.Playback.PlayQueueAsync(songs);
        }
        else App.MainWindowInstance?.ShowToast("暂时无法开启心动模式。", InfoBarSeverity.Warning);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        if (_args is { } args)
        {
            if (!LoadingRing.IsActive && _scroll is not null) args.ScrollOffset = _scroll.VerticalOffset;
            args.SortIndex = SortComboBox.SelectedIndex;
            args.FilterExpanded = SortFilterToggleBtn.IsChecked == true;
            args.Filter = FilterBox.Text;
        }
        _loadCts?.Cancel();
        base.OnNavigatedFrom(e);
    }

    private void RestorePosition()
    {
        if (!IsLoaded || _scroll is null || _args is not { ScrollOffset: > 0 } args) return;
        TracksListView.UpdateLayout();
        _scroll.ChangeView(null, args.ScrollOffset, null, true);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is DetailNavigationArgs args)
        {
            _args = args;
            SortComboBox.SelectedIndex = args.SortIndex;
            FilterBox.Text = args.Filter;
            if (args.FilterExpanded)
            {
                SortFilterToggleBtn.IsChecked = true;
                SetFilterVisibility(false);
            }
            TitleText.Text = string.IsNullOrWhiteSpace(args.Title) ? "歌单详情" : args.Title;
            DescriptionText.Text = args.Subtitle;
            ResetDescription();
            if (!string.IsNullOrWhiteSpace(args.CoverUrl))
                ImageLoader.Load(CoverImage, ImageUrlHelper.Resize(args.CoverUrl, 600));
            _ = LoadDetailAsync(args);
        }
    }

    private async Task LoadDetailAsync(DetailNavigationArgs args)
    {
        _loadCts?.Cancel();
        using var cts = new CancellationTokenSource();
        _loadCts = cts;
        LoadingRing.Visibility = Visibility.Visible;
        LoadingRing.IsActive = true;
        try
        {
            if (args.Kind == "album")
            {
                var detailTask = AppServices.Netease.GetAlbumDetailAsync(args.Id, cts.Token);
                var subTask = AppServices.Netease.GetAlbumSubscribedAsync(args.Id);
                await Task.WhenAll(detailTask, subTask);
                if (cts.IsCancellationRequested) return;
                var (info, tracks) = detailTask.Result;
                _allTracks = tracks;
                _playlist = null;
                SubscribeBtn.Visibility = Visibility.Collapsed;
                MakePublicBtn.Visibility = Visibility.Collapsed;
                MakePublicMenuItem.Visibility = Visibility.Collapsed;
                AlbumSubscribeBtn.Visibility = Visibility.Visible;
                _albumSubscribed = subTask.Result;
                UpdateAlbumSubscribeButton();
                TrackSelectionController.GetOrCreate(TracksListView).OwnedPlaylistId = null;
                if (info is not null)
                {
                    TitleText.Text = info.Name;
                    AlbumArtists.Track = info.ArtistLinks;
                    AlbumArtists.Visibility = Visibility.Visible;
                    DescriptionText.Text = info.Description;
                    MetaText.Text = $"专辑 · {info.PublishYear} · {tracks.Count} 首歌曲";
                    if (!string.IsNullOrWhiteSpace(info.CoverUrl) && info.CoverUrl != args.CoverUrl)
                        ImageLoader.Load(CoverImage, ImageUrlHelper.Resize(info.CoverUrl, 600));
                }
            }
            else if (args.Kind == "daily")
            {
                var tracks = await AppServices.Netease.GetDailyRecommendSongsAsync(cts.Token);
                if (cts.IsCancellationRequested) return;
                _allTracks = tracks;
                _playlist = null;
                SubscribeBtn.Visibility = Visibility.Collapsed;
                AlbumSubscribeBtn.Visibility = Visibility.Collapsed;
                MakePublicBtn.Visibility = Visibility.Collapsed;
                MakePublicMenuItem.Visibility = Visibility.Collapsed;
                TrackSelectionController.GetOrCreate(TracksListView).OwnedPlaylistId = null;
                TitleText.Text = "每日歌曲推荐";
                DescriptionText.Text = "网易云音乐 · 个性推荐";
                MetaText.Text = $"根据你的音乐口味生成 · 共 {_allTracks.Count} 首歌曲";
            }
            else
            {
                var (info, tracks) = await AppServices.Netease.GetPlaylistDetailAsync(args.Id, cts.Token);
                if (cts.IsCancellationRequested) return;
                _allTracks = tracks;
                AlbumSubscribeBtn.Visibility = Visibility.Collapsed;
                if (info is not null)
                {
                    TitleText.Text = info.Name;
                    _playlist = info;
                    CreatorText.Text = info.CreatorName;
                    CreatorButton.Visibility = info.CreatorName.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                    CreatorButton.IsEnabled = info.CreatorId.Length > 0;
                    bool own = info.CreatorId == AppServices.Netease.CurrentUser?.UserId;
                    info.IsOwned = own;
                    TrackSelectionController.GetOrCreate(TracksListView).OwnedPlaylistId = own ? info.Id : null;
                    SubscribeBtn.Visibility = own ? Visibility.Collapsed : Visibility.Visible;
                    UpdateSubscriptionButton(info.Subscribed);
                    bool canMakePublic = own && info.IsPrivate && info.Id != AppServices.Netease.LikedSongsPlaylistId;
                    MakePublicBtn.Visibility = canMakePublic ? Visibility.Visible : Visibility.Collapsed;
                    MakePublicMenuItem.Visibility = canMakePublic ? Visibility.Visible : Visibility.Collapsed;
                    HeartModeBtn.Visibility = info.Id == AppServices.Netease.LikedSongsPlaylistId ? Visibility.Visible : Visibility.Collapsed;
                    var updated = info.UpdateTime > 0 && info.UpdateTime < 253402300800000
                        ? $"{DateTimeOffset.FromUnixTimeMilliseconds(info.UpdateTime).ToLocalTime():yyyy-MM-dd} 更新" : null;
                    MetaText.Text = string.Join(" · ", new[] { $"{tracks.Count} 首歌曲",
                        info.IsPrivate ? "私密歌单" : null,
                        info.PlayCount > 0 ? $"{info.PlayCountText} 次播放" : null, info.UpdateFrequency ?? updated }
                        .Where(text => !string.IsNullOrWhiteSpace(text)));
                    DescriptionText.Text = info.Description;
                    if (!string.IsNullOrWhiteSpace(info.CoverUrl) && info.CoverUrl != args.CoverUrl)
                        ImageLoader.Load(CoverImage, ImageUrlHelper.Resize(info.CoverUrl, 600));
                    ApplyPlaylistHeader(info);
                }
            }

            ResetDescription();
            ApplySortAndFilter();
            if (!string.IsNullOrWhiteSpace(args.FocusTrackId))
            {
                var target = _displayedTracks.FirstOrDefault(t => t.Id == args.FocusTrackId);
                args.FocusTrackId = null;
                if (target is not null)
                {
                    TracksListView.UpdateLayout();
                    TracksListView.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
                }
            }
            else
            {
                RestorePosition();
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested)
                App.MainWindowInstance?.ShowToast($"歌单加载失败，{ex.Message}", InfoBarSeverity.Warning);
        }
        finally
        {
            if (_loadCts == cts)
            {
                _loadCts = null;
                LoadingRing.IsActive = false;
                LoadingRing.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ResetDescription()
    {
        _descriptionExpanded = false;
        DescriptionText.MaxLines = 3;
        DescriptionToggleBtn.Content = "展开";
        UpdateDescriptionVisibility();
    }

    private void UpdateDescriptionVisibility()
    {
        bool hasText = !string.IsNullOrWhiteSpace(DescriptionText.Text);
        DescriptionPanel.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        DescriptionToggleBtn.Visibility = hasText && (_descriptionExpanded || DescriptionText.IsTextTrimmed)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DescriptionText_IsTextTrimmedChanged(TextBlock sender, IsTextTrimmedChangedEventArgs args) =>
        UpdateDescriptionVisibility();

    private void DescriptionToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _descriptionExpanded = !_descriptionExpanded;
        DescriptionText.MaxLines = _descriptionExpanded ? 0 : 3;
        DescriptionToggleBtn.Content = _descriptionExpanded ? "收起" : "展开";
        UpdateDescriptionVisibility();
    }

    private void ApplySortAndFilter()
    {
        _filterTimer.Stop();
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

        _displayedTracks = ReferenceEquals(query, _allTracks) ? _allTracks : query.ToList();
        PlayAllBtn.IsEnabled = _displayedTracks.Count > 0;
        NoTracks.Visibility = _displayedTracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoTracks.Text = _allTracks.Count == 0 ? "暂无可显示的歌曲" : "没有匹配的歌曲";
        TracksListView.ItemsSource = _displayedTracks;
    }

    private void SortFilterToggleBtn_Click(object sender, RoutedEventArgs e) => SetFilterVisibility(true);

    private void SetFilterVisibility(bool animate)
    {
        FilterChevron.CenterPoint = new Vector3(8, 8, 0);
        FilterChevron.Rotation = SortFilterToggleBtn.IsChecked == true ? 180 : 0;
        if (animate && SortFilterToggleBtn.IsChecked == true) Motion.FadeIn(SortAndFilterPanel, 200, -8);
        SortAndFilterPanel.Visibility = SortFilterToggleBtn.IsChecked == true
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SortComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        ApplySortAndFilter();
    }

    private void FilterBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (!IsLoaded) return;
        _filterTimer.Stop();
        ApplySortAndFilter();
    }

    private void ResetSortFilterBtn_Click(object sender, RoutedEventArgs e)
    {
        SortComboBox.SelectedIndex = 0;
        FilterBox.Text = string.Empty;
        ApplySortAndFilter();
    }

    private PlaybackSourceInfo? BuildPlaybackSource()
    {
        if (_args is null) return null;
        return new PlaybackSourceInfo
        {
            Kind = _args.Kind,
            Id = _args.Id,
            Title = TitleText?.Text ?? _args.Title,
            CoverUrl = _args.CoverUrl,
            Subtitle = _args.Subtitle
        };
    }

    private void TagSource(IList<TrackItem> list)
    {
        var src = BuildPlaybackSource();
        if (src is null) return;
        foreach (var t in list) t.Source = src;
    }

    private void UpdateAlbumSubscribeButton()
    {
        AlbumSubscribeIcon.Glyph = (string)Application.Current.Resources[_albumSubscribed ? "FluentFontIconCheck" : "FluentFontIconAdd"];
        AlbumSubscribeLabel.Text = _albumSubscribed ? "已收藏专辑" : "收藏专辑";
    }

    private async void AlbumSubscribeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_args is null || _args.Kind != "album" || string.IsNullOrWhiteSpace(_args.Id)) return;
        if (!AppServices.Netease.IsLoggedIn) { await App.MainWindowInstance!.OpenLoginDialogAsync(); return; }
        AlbumSubscribeBtn.IsEnabled = false;
        try
        {
            bool next = !_albumSubscribed;
            if (await AppServices.Netease.SetAlbumSubscriptionAsync(_args.Id, next))
            {
                _albumSubscribed = next;
                UpdateAlbumSubscribeButton();
                App.MainWindowInstance?.ShowToast(next ? "已收藏该专辑。" : "已取消收藏该专辑。", InfoBarSeverity.Success);
            }
            else
            {
                App.MainWindowInstance?.ShowToast("未能更新专辑收藏状态。", InfoBarSeverity.Warning);
            }
        }
        finally { AlbumSubscribeBtn.IsEnabled = true; }
    }

    private async void MakePublicBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_playlist is not { IsOwned: true, IsPrivate: true } pl) return;
        var dlg = new ContentDialog
        {
            Title = "将私密歌单设为公开",
            Content = $"确认将私密歌单「{pl.Name}」改为公开歌单吗？公开后将无法恢复为私密歌单。",
            PrimaryButtonText = "确认公开",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;

        MakePublicBtn.IsEnabled = false;
        try
        {
            var (ok, err) = await AppServices.Netease.SetPlaylistPublicAsync(pl.Id);
            if (ok)
            {
                pl.IsPrivate = false;
                MakePublicBtn.Visibility = Visibility.Collapsed;
                MakePublicMenuItem.Visibility = Visibility.Collapsed;
                App.MainWindowInstance?.ShowToast($"歌单「{pl.Name}」已设为公开。", InfoBarSeverity.Success);
                if (_args is not null) _ = LoadDetailAsync(_args);
            }
            else
            {
                App.MainWindowInstance?.ShowToast(err ?? "修改失败。", InfoBarSeverity.Error);
            }
        }
        finally { MakePublicBtn.IsEnabled = true; }
    }

    private async void AddAllToPlaylistBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_displayedTracks.Count == 0) return;
        await TrackSelectionController.ShowBulkAddToPlaylistDialogAsync(
            XamlRoot, _displayedTracks, TitleText.Text, requireSecondConfirm: true);
    }

    private void PlayAllBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_displayedTracks.Count > 0)
        {
            TagSource(_displayedTracks);
            _ = AppServices.Playback.PlayQueueAsync(_displayedTracks, 0);
        }
    }

    private void ShufflePlayBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_displayedTracks.Count == 0) return;
        TagSource(_displayedTracks);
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
        if (e.ClickedItem is not TrackItem track) return;
        var sel = TrackSelectionController.TryGet(TracksListView);
        if (sel is { IsSelecting: true })
        {
            bool shift = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
            bool ctrl = (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;
            sel.HandleClick(track, _displayedTracks, shift, ctrl);
            return;
        }
        int idx = _displayedTracks.FindIndex(t => t.Id == track.Id);
        if (idx >= 0)
        {
            TagSource(_displayedTracks);
            _ = AppServices.Playback.PlayQueueAsync(_displayedTracks, idx);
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
