using System.Collections.ObjectModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using NewPlayer.Controls;
using NewPlayer.Models;
using NewPlayer.Services;
using Windows.System;
using Windows.UI.Core;

namespace NewPlayer.Views;

public sealed partial class ArtistDetailPage : Page
{
    private string _artistId = string.Empty;
    private string _artistName = string.Empty;
    private bool _artistSubscribed;
    private bool _descExpanded;
    private string? _pendingFocusTrackId;
    private string? _pendingInitialTab;
    private List<TrackItem> _hotSongs = [];
    private readonly ObservableCollection<TrackItem> _allSongs = [];
    private readonly ObservableCollection<AlbumSummary> _allAlbums = [];
    private bool _allSongsLoaded;
    private bool _allSongsHasMore;
    private bool _allSongsLoading;
    private bool _allAlbumsLoaded;
    private bool _allAlbumsHasMore;
    private bool _allAlbumsLoading;

    public ArtistDetailPage()
    {
        InitializeComponent();
        AllSongsList.ItemsSource = _allSongs;
        AllAlbumsGrid.ItemsSource = _allAlbums;
        var hotSel = TrackSelectionController.GetOrCreate(HotSongsList);
        hotSel.SourceProvider = () => new PlaybackSourceInfo { Kind = "artist-hot", Id = _artistId, Title = _artistName };
        var allSel = TrackSelectionController.GetOrCreate(AllSongsList);
        allSel.SourceProvider = () => new PlaybackSourceInfo { Kind = "artist-all", Id = _artistId, Title = _artistName };
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        string? artistId = null;
        _pendingFocusTrackId = null;
        _pendingInitialTab = null;

        if (e.Parameter is ArtistNavigationArgs navArgs)
        {
            artistId = navArgs.ArtistId;
            _pendingInitialTab = navArgs.InitialTab;
            _pendingFocusTrackId = navArgs.FocusTrackId;
        }
        else if (e.Parameter is string id)
        {
            artistId = id;
        }

        if (!string.IsNullOrWhiteSpace(artistId))
        {
            _artistId = artistId;
            _allSongs.Clear();
            _allAlbums.Clear();
            _allSongsLoaded = _allAlbumsLoaded = false;
            _allSongsHasMore = _allAlbumsHasMore = false;
            LoadMoreSongsBtn.Visibility = Visibility.Collapsed;
            LoadMoreAlbumsBtn.Visibility = Visibility.Collapsed;
            if (_pendingInitialTab == "all-songs")
                ArtistTabs.SelectedItem = TabAllSongs;
            else
                ArtistTabs.SelectedItem = TabHotSongs;
            _ = LoadAsync(artistId);
        }
    }

    private void ArtistTabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (PanelHotSongs is null || PanelHotAlbums is null || PanelAllSongs is null || PanelAllAlbums is null)
            return;
        PanelHotSongs.Visibility = ArtistTabs.SelectedItem == TabHotSongs ? Visibility.Visible : Visibility.Collapsed;
        PanelHotAlbums.Visibility = ArtistTabs.SelectedItem == TabHotAlbums ? Visibility.Visible : Visibility.Collapsed;
        PanelAllSongs.Visibility = ArtistTabs.SelectedItem == TabAllSongs ? Visibility.Visible : Visibility.Collapsed;
        PanelAllAlbums.Visibility = ArtistTabs.SelectedItem == TabAllAlbums ? Visibility.Visible : Visibility.Collapsed;

        if (ArtistTabs.SelectedItem == TabAllSongs && !_allSongsLoaded && !string.IsNullOrEmpty(_artistId))
            _ = LoadMoreAllSongsAsync();
        else if (ArtistTabs.SelectedItem == TabAllAlbums && !_allAlbumsLoaded && !string.IsNullOrEmpty(_artistId))
            _ = LoadMoreAllAlbumsAsync();
    }

    private async Task LoadAsync(string artistId)
    {
        LoadingRing.IsActive = true;
        try
        {
            var detailTask = AppServices.Netease.GetArtistDetailAsync(artistId);
            var subTask = AppServices.Netease.GetArtistSubscribedAsync(artistId);
            await Task.WhenAll(detailTask, subTask);
            var (info, songs, albums) = detailTask.Result;
            bool available = !string.IsNullOrWhiteSpace(info?.Name) || songs.Count > 0 || albums.Count > 0;
            AppServices.Artists.Report(artistId, available);
            if (!available)
            {
                if (Frame is { CanGoBack: true } && ReferenceEquals(Frame.Content, this)) Frame.GoBack();
                else ArtistNameText.Text = "暂无艺人资料";
                return;
            }
            _hotSongs = songs;
            if (info is not null)
            {
                _artistName = info.Name;
                ArtistNameText.Text = info.Name;
                ArtistStatsText.Text = $"单曲 {info.MusicCount} · 专辑 {info.AlbumCount}";
                ArtistDescText.Text = info.BriefDesc;
                ResetDesc();
                if (!string.IsNullOrWhiteSpace(info.AvatarUrl))
                    ArtistAvatar.ProfilePicture = new BitmapImage { DecodePixelType = DecodePixelType.Logical, DecodePixelWidth = 240, UriSource = new Uri(ImageUrlHelper.Resize(info.AvatarUrl, 240)) };
            }
            _artistSubscribed = subTask.Result;
            UpdateSubscribeArtistButton();

            HotSongsList.ItemsSource = _hotSongs;
            HotAlbumsGrid.ItemsSource = albums.Take(12).ToList();

            if (!string.IsNullOrWhiteSpace(_pendingFocusTrackId) && ArtistTabs.SelectedItem == TabHotSongs)
            {
                var target = _hotSongs.FirstOrDefault(t => t.Id == _pendingFocusTrackId);
                _pendingFocusTrackId = null;
                if (target is not null)
                {
                    HotSongsList.UpdateLayout();
                    HotSongsList.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            if (ReferenceEquals(Frame?.Content, this)) ArtistNameText.Text = "暂时无法加载艺人资料";
        }
        finally
        {
            LoadingRing.IsActive = false;
        }
    }

    private void ResetDesc()
    {
        _descExpanded = false;
        ArtistDescText.MaxLines = 3;
        ArtistDescToggleBtn.Content = "展开";
        UpdateDescVisibility();
    }

    private void UpdateDescVisibility()
    {
        bool hasText = !string.IsNullOrWhiteSpace(ArtistDescText.Text);
        ArtistDescPanel.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        ArtistDescToggleBtn.Visibility = hasText && (_descExpanded || ArtistDescText.IsTextTrimmed)
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ArtistDescText_IsTextTrimmedChanged(TextBlock sender, IsTextTrimmedChangedEventArgs args) =>
        UpdateDescVisibility();

    private void ArtistDescToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _descExpanded = !_descExpanded;
        ArtistDescText.MaxLines = _descExpanded ? 0 : 3;
        ArtistDescToggleBtn.Content = _descExpanded ? "收起" : "展开";
        UpdateDescVisibility();
    }

    private void UpdateSubscribeArtistButton()
    {
        SubscribeArtistIcon.Glyph = (string)Application.Current.Resources[_artistSubscribed ? "FluentFontIconCheck" : "FluentFontIconAdd"];
        SubscribeArtistLabel.Text = _artistSubscribed ? "已收藏艺人" : "收藏艺人";
    }

    private async void SubscribeArtistBtn_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_artistId)) return;
        if (!AppServices.Netease.IsLoggedIn)
        {
            await App.MainWindowInstance!.OpenLoginDialogAsync();
            return;
        }
        SubscribeArtistBtn.IsEnabled = false;
        try
        {
            bool next = !_artistSubscribed;
            if (await AppServices.Netease.SetArtistSubscriptionAsync(_artistId, next))
            {
                _artistSubscribed = next;
                UpdateSubscribeArtistButton();
                App.MainWindowInstance?.ShowToast(next ? $"已收藏艺人「{_artistName}」。" : $"已取消收藏艺人「{_artistName}」。", InfoBarSeverity.Success);
            }
            else
            {
                App.MainWindowInstance?.ShowToast("更新艺人收藏状态失败。", InfoBarSeverity.Warning);
            }
        }
        finally
        {
            SubscribeArtistBtn.IsEnabled = true;
        }
    }

    private async Task LoadMoreAllSongsAsync()
    {
        if (_allSongsLoading || string.IsNullOrEmpty(_artistId)) return;
        _allSongsLoading = true;
        AllSongsLoadingRing.IsActive = true;
        LoadMoreSongsBtn.IsEnabled = false;
        try
        {
            var (songs, hasMore, _) = await AppServices.Netease.GetArtistAllSongsAsync(_artistId, _allSongs.Count, 100);
            foreach (var s in songs) _allSongs.Add(s);
            _allSongsLoaded = true;
            _allSongsHasMore = hasMore && songs.Count > 0;
            LoadMoreSongsBtn.Visibility = _allSongsHasMore ? Visibility.Visible : Visibility.Collapsed;

            if (!string.IsNullOrWhiteSpace(_pendingFocusTrackId) && ArtistTabs.SelectedItem == TabAllSongs)
            {
                var target = _allSongs.FirstOrDefault(t => t.Id == _pendingFocusTrackId);
                if (target is not null)
                {
                    _pendingFocusTrackId = null;
                    AllSongsList.UpdateLayout();
                    AllSongsList.ScrollIntoView(target, ScrollIntoViewAlignment.Leading);
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
        finally
        {
            _allSongsLoading = false;
            AllSongsLoadingRing.IsActive = false;
            LoadMoreSongsBtn.IsEnabled = true;
        }
    }

    private async Task LoadMoreAllAlbumsAsync()
    {
        if (_allAlbumsLoading || string.IsNullOrEmpty(_artistId)) return;
        _allAlbumsLoading = true;
        AllAlbumsLoadingRing.IsActive = true;
        LoadMoreAlbumsBtn.IsEnabled = false;
        try
        {
            var (albums, hasMore) = await AppServices.Netease.GetArtistAlbumsAsync(_artistId, _artistName, _allAlbums.Count, 30);
            foreach (var a in albums) _allAlbums.Add(a);
            _allAlbumsLoaded = true;
            _allAlbumsHasMore = hasMore && albums.Count > 0;
            LoadMoreAlbumsBtn.Visibility = _allAlbumsHasMore ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
        finally
        {
            _allAlbumsLoading = false;
            AllAlbumsLoadingRing.IsActive = false;
            LoadMoreAlbumsBtn.IsEnabled = true;
        }
    }

    private void LoadMoreSongsBtn_Click(object sender, RoutedEventArgs e) => _ = LoadMoreAllSongsAsync();
    private void LoadMoreAlbumsBtn_Click(object sender, RoutedEventArgs e) => _ = LoadMoreAllAlbumsAsync();

    private void TagSource(IList<TrackItem> list, string kind)
    {
        var src = new PlaybackSourceInfo { Kind = kind, Id = _artistId, Title = _artistName };
        foreach (var t in list) t.Source = src;
    }

    private void PlayAllHotBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_hotSongs.Count > 0)
        {
            TagSource(_hotSongs, "artist-hot");
            _ = AppServices.Playback.PlayQueueAsync(_hotSongs, 0);
        }
    }

    private void PlayAllSongsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_allSongs.Count > 0)
        {
            var list = _allSongs.ToList();
            TagSource(list, "artist-all");
            _ = AppServices.Playback.PlayQueueAsync(list, 0);
        }
    }

    private async void AddHotToPlaylistBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_hotSongs.Count == 0) return;
        await TrackSelectionController.ShowBulkAddToPlaylistDialogAsync(
            XamlRoot, _hotSongs, $"{_artistName} 热门单曲 Top50", requireSecondConfirm: true);
    }

    private async void AddAllSongsToPlaylistBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_allSongs.Count == 0) return;
        await TrackSelectionController.ShowBulkAddToPlaylistDialogAsync(
            XamlRoot, _allSongs.ToList(), $"{_artistName} 全部单曲（已加载 {_allSongs.Count} 首）", requireSecondConfirm: true);
    }

    private static bool IsKeyDown(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;

    private void HotSongsList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not TrackItem t) return;
        var sel = TrackSelectionController.TryGet(HotSongsList);
        if (sel is { IsSelecting: true })
        {
            sel.HandleClick(t, _hotSongs, IsKeyDown(VirtualKey.Shift), IsKeyDown(VirtualKey.Control));
            return;
        }
        int idx = _hotSongs.IndexOf(t);
        if (idx >= 0)
        {
            TagSource(_hotSongs, "artist-hot");
            _ = AppServices.Playback.PlayQueueAsync(_hotSongs, idx);
        }
    }

    private void AllSongsList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not TrackItem t) return;
        var sel = TrackSelectionController.TryGet(AllSongsList);
        if (sel is { IsSelecting: true })
        {
            sel.HandleClick(t, _allSongs, IsKeyDown(VirtualKey.Shift), IsKeyDown(VirtualKey.Control));
            return;
        }
        int idx = _allSongs.IndexOf(t);
        if (idx >= 0)
        {
            var list = _allSongs.ToList();
            TagSource(list, "artist-all");
            _ = AppServices.Playback.PlayQueueAsync(list, idx);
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
