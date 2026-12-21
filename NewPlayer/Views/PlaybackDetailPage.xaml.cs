using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using NewPlayer.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using NewPlayer.Models;
using NewPlayer.Services;

namespace NewPlayer.Views;

public sealed partial class PlaybackDetailPage : UserControl
{
    private static readonly SolidColorBrush DetailLikedBrush = new(Windows.UI.Color.FromArgb(255, 236, 65, 65));
    private static readonly SolidColorBrush DetailUnlikedBrush = new(Windows.UI.Color.FromArgb(255, 255, 255, 255));

    private readonly PlaybackTimeline _timeline;
    private bool _visible;
    private readonly PlayerPaneState _panes = new();
    private Microsoft.UI.Composition.CompositionScopedBatch? _transportSlideBatch;
    private Microsoft.UI.Composition.CompositionScopedBatch? _sideSlideBatch;
    private bool _playing;
    private bool _coverDirty = true;
    private bool _queueDirty = true;
    private bool _suppressVol;
    private bool _suppressSizeCombo;

    public event Action? CollapseRequested;

    public PlaybackDetailPage()
    {
        InitializeComponent();
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(CoverFrame, true);
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(CoverFrame)
            .Properties.InsertVector3("Translation", new System.Numerics.Vector3(0, 0, 24));

        _timeline = new PlaybackTimeline(DetailSeekSlider, (position, duration) =>
        {
            DetailPosText.Text = position;
            DetailDurText.Text = duration;
        });
        _timeline.AttachRail(DetailRail);
        _timeline.AttachRailHdrGlow(HdrBackdropHost, () => LyricCanvas.IsHdrActive, (active, rect, x, ratio, onPlayed) =>
            LyricCanvas.SetSeekGlow(active, rect, x, ratio, onPlayed));
        LyricCanvas.HdrStateChanged += () => _timeline.RefreshRailGlow();
        LyricsPaneGrid.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(LyricCanvas.OnWheel), true);
        LyricCanvas.AttachHdrBackdrop(HdrBackdropHost, FluidBg);
        LyricCanvas.BindPositionProvider(() => AppServices.Playback.Position);
        LyricCanvas.SeekRequested += AppServices.Playback.Seek;
        LyricCanvas.BrowsingChanged += browsing =>
            FollowButton.Visibility = browsing ? Visibility.Visible : Visibility.Collapsed;
        FloatLyricToggle.IsChecked = AppServices.Settings.Settings.DesktopLyric.Enabled;
        ApplyPreferences();

        _suppressVol = true;
        DetailVolumeSlider.Value = AppServices.Playback.Volume * 100.0;
        DetailVolumeText.Text = $"{(int)Math.Round(DetailVolumeSlider.Value)}";
        UpdateVolumeGlyph(DetailVolumeSlider.Value);
        _suppressVol = false;
        UpdateVolumeControlEnabled(AppServices.Playback.IsExclusiveAudioActive);

        AppServices.Playback.CurrentTrackChanged += track => DispatcherQueue.TryEnqueue(() => UpdateTrack(track));
        AppServices.Playback.LyricsChanged += _ => DispatcherQueue.TryEnqueue(ApplyLyrics);
        AppServices.Playback.CoverReady += _ => DispatcherQueue.TryEnqueue(() =>
        {
            _coverDirty = true;
            if (_visible) RefreshCover();
        });
        AppServices.Playback.QualityChanged += () => DispatcherQueue.TryEnqueue(UpdateQuality);
        AppServices.Playback.SeekCompleted += () => DispatcherQueue.TryEnqueue(LyricCanvas.RefreshPosition);
        AppServices.Playback.PlaybackRequestChanged += () => DispatcherQueue.TryEnqueue(RefreshPlayback);
        AppServices.Playback.PlaybackStateChanged += _ => DispatcherQueue.TryEnqueue(RefreshPlayback);
        AppServices.Playback.BufferingStateChanged += _ => DispatcherQueue.TryEnqueue(RefreshPlayback);
        AppServices.Playback.PlaybackModeChanged += mode => DispatcherQueue.TryEnqueue(() => UpdateModeIcon(mode));
        AppServices.Playback.QueueChanged += () => DispatcherQueue.TryEnqueue(RefreshQueue);
        AppServices.Playback.VolumeChanged += v => DispatcherQueue.TryEnqueue(() =>
        {
            _suppressVol = true;
            DetailVolumeSlider.Value = v * 100.0;
            DetailVolumeText.Text = $"{(int)Math.Round(DetailVolumeSlider.Value)}";
            UpdateVolumeGlyph(DetailVolumeSlider.Value);
            _suppressVol = false;
        });
        AppServices.Playback.ExclusiveAudioStateChanged += exclusive => DispatcherQueue.TryEnqueue(() =>
            UpdateVolumeControlEnabled(exclusive));
        AppServices.Netease.LikedSongsChanged += () => DispatcherQueue.TryEnqueue(RefreshLikeIcon);

        AppServices.Settings.DesktopLyricSettingsChanged += () => DispatcherQueue.TryEnqueue(() =>
            FloatLyricToggle.IsChecked = AppServices.Settings.Settings.DesktopLyric.Enabled);
        AppServices.Settings.SettingsChanged += () => DispatcherQueue.TryEnqueue(ApplyPreferences);
        UpdateTrack(AppServices.Playback.CurrentTrack);
        UpdateModeIcon(AppServices.Playback.Mode);
        RefreshPlayback();
        ApplyLyrics();
    }

    private void ApplyLyrics()
    {
        var lyrics = AppServices.Playback.CurrentLyrics;
        TransToggle.Visibility = lyrics.HasTranslation ? Visibility.Visible : Visibility.Collapsed;
        RomaToggle.Visibility = lyrics.HasRomaji ? Visibility.Visible : Visibility.Collapsed;
        LyricCanvas.SetLyrics(lyrics);
    }

    private void ApplyPreferences()
    {
        var st = AppServices.Settings.Settings;
        FluidBg.IsFluidEnabled = st.EnableFluidBackground;
        LyricCanvas.HdrEnabled = st.EnableHdrLyrics;
        LyricCanvas.HdrSeekGlowEnabled = st.EnableHdrSeekGlow;
        LyricCanvas.OutputWindow = App.MainWindowInstance?.AppWindow.Id;
        LyricCanvas.HdrNits = st.HdrLyricNits;
        LyricCanvas.HdrSeekGlowNits = st.HdrSeekGlowNits;
        LyricCanvas.UpdateLuminance();
        _timeline.RefreshRailGlow();
        TransToggle.IsChecked = st.ShowTranslationInPlayer;
        RomaToggle.IsChecked = st.ShowRomajiInPlayer;
        if (LyricCanvas.ShowTranslation != st.ShowTranslationInPlayer ||
            LyricCanvas.ShowRomaji != st.ShowRomajiInPlayer ||
            LyricCanvas.ScaleMode != st.PlayerLyricScaleMode ||
            LyricCanvas.ScalePercent != st.PlayerLyricScalePercent)
        {
            LyricCanvas.ShowTranslation = st.ShowTranslationInPlayer;
            LyricCanvas.ShowRomaji = st.ShowRomajiInPlayer;
            LyricCanvas.ScaleMode = st.PlayerLyricScaleMode;
            LyricCanvas.ScalePercent = st.PlayerLyricScalePercent;
            LyricCanvas.InvalidateStyle();
        }
        SyncFontSizeCombo();
    }

    public void SetOverlayVisible(bool visible)
    {
        if (visible == _visible) return;
        _visible = visible;
        if (visible)
        {
            if (_coverDirty) RefreshCover();
            if (_panes.QueueVisible) ShowQueue();
            _timeline.Reset();
            if (_panes.HasSidePane) Motion.FadeIn(SidePane, 420, 24);
        }
        FluidBg.SetOverlayVisible(visible);
        LyricCanvas.SetLyricsContentVisible(_panes.LyricsVisible);
        LyricCanvas.SetOverlayVisible(visible);
        _timeline.RefreshRailGlow();
    }

    public void Release()
    {
        ReleaseStaleMedia(force: true);
        _timeline.ReleaseRail();
        LyricCanvas.Release();
    }

    public void UpdateProgress() => LyricCanvas.SamplePosition(_timeline.Update());

    public void SetFullscreen(bool fullscreen)
    {
        var glyph = GetFluentGlyph(fullscreen ? "FluentFontIconExitFullScreen" : "FluentFontIconEnterFullScreen");
        FullScreenToggle.IsChecked = fullscreen;
        FullScreenIcon.Glyph = glyph;
        LyricsOnlyFullScreenToggle.IsChecked = fullscreen;
        LyricsOnlyFullScreenIcon.Glyph = glyph;
    }

    private void PlayerRoot_SizeChanged(object sender, SizeChangedEventArgs e) =>
        LayoutPlayer(e.NewSize.Width, e.NewSize.Height);

    private void LayoutPlayer(double width, double height)
    {
        if (width <= 0 || height <= 0) return;
        bool lyricsOnly = _panes.LyricsOnlyActive;
        bool solo = !_panes.HasSidePane;
        bool compact = !solo && !lyricsOnly && width < 752;
        bool shortWindow = height < 640;
        double pad = width < 752 ? 12 : Math.Clamp((width - 720) * 0.11, 20, 72);
        double gap = compact || solo || lyricsOnly ? 0 : Math.Clamp(width * 0.034, 22, 60);
        double bottom = shortWindow ? 8 : 26;
        Stage.Margin = new Thickness(pad, 50, pad, bottom);
        Stage.ColumnSpacing = gap;

        if (!lyricsOnly)
        {
            Transport.Visibility = Visibility.Visible;
            Transport.IsHitTestVisible = true;
            Transport.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        else if (_transportSlideBatch is null)
        {
            Transport.Visibility = Visibility.Collapsed;
        }

        if (lyricsOnly)
        {
            CoreColumn.Width = new GridLength(0);
            CompactTransportRow.Height = new GridLength(0);
            if (_transportSlideBatch is not null)
            {
                Grid.SetRow(Transport, 0);
                Grid.SetColumn(Transport, 0);
                Grid.SetColumnSpan(Transport, 2);
                Transport.HorizontalAlignment = HorizontalAlignment.Left;
            }
            Grid.SetColumn(SidePane, 0);
            Grid.SetColumnSpan(SidePane, 2);
            return;
        }

        if (_sideSlideBatch is not null)
        {
            Grid.SetColumn(SidePane, 0);
            Grid.SetColumnSpan(SidePane, 2);
        }
        else
        {
            Grid.SetColumn(SidePane, 1);
            Grid.SetColumnSpan(SidePane, 1);
        }
        CoreColumn.Width = compact ? new GridLength(0) : new GridLength(44, GridUnitType.Star);
        CompactTransportRow.Height = compact ? GridLength.Auto : new GridLength(0);
        Grid.SetRow(Transport, compact ? 1 : 0);
        Grid.SetColumn(Transport, compact ? 1 : 0);
        Grid.SetColumnSpan(Transport, solo ? 2 : 1);
        Transport.Spacing = compact || shortWindow ? 5 : 14;
        PlaybackButtons.Spacing = width < 860 ? 10 : 20;
        double column = compact || solo ? width - pad * 2 : (width - pad * 2 - gap) * 0.44;
        double side = Math.Min(Math.Min(solo ? 480 : 400, column - 24), height - bottom - 50 - 214 - 4 * Transport.Spacing);
        bool useMini = compact || side < 105;
        CoverFrame.Visibility = useMini ? Visibility.Collapsed : Visibility.Visible;
        MiniCover.Visibility = useMini && width > 360 ? Visibility.Visible : Visibility.Collapsed;
        if (!useMini) CoverFrame.Width = CoverFrame.Height = Math.Floor(side);
        Transport.MaxWidth = compact ? 480 : Math.Min(solo ? 504 : 424, Math.Max(312, column));
        DetailQualityIndicator.Visibility = column < 300 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BigCoverImage_ImageOpened(object sender, RoutedEventArgs e)
    {
        if (!_visible) return;
        Motion.FadeIn(BigCoverImage, 360);
        Motion.Scale(CoverFrame, _playing ? 1 : 0.92f, 460, 0.86f);
    }

    private void RefreshCover()
    {
        _coverDirty = false;
        var path = AppServices.Playback.CurrentCoverLocalPath;
        FluidBg.SetCoverImagePath(path);
        var uri = new Uri(path ?? ImageUrlHelper.PlaceholderUri);
        if ((BigCoverImage.Source as BitmapImage)?.UriSource != uri)
            ImageLoader.Load(BigCoverImage, uri.AbsoluteUri, 640);
    }

    private void FollowButton_Click(object sender, RoutedEventArgs e) => LyricCanvas.FollowPlayback();

    private static string GetFluentGlyph(string key) => (string)Application.Current.Resources[key];

    private void SyncFontSizeCombo()
    {
        _suppressSizeCombo = true;
        var st = AppServices.Settings.Settings;
        string targetTag = st.PlayerLyricScaleMode == "Auto" ? "Auto" : st.PlayerLyricScalePercent.ToString();
        int idx = 0;
        for (int i = 0; i < LyricsFontSizeComboBox.Items.Count; i++)
        {
            if (LyricsFontSizeComboBox.Items[i] is ComboBoxItem ci && ci.Tag?.ToString() == targetTag)
            {
                idx = i;
                break;
            }
        }
        LyricsFontSizeComboBox.SelectedIndex = idx;
        _suppressSizeCombo = false;
    }

    private void RefreshPlayback()
    {
        bool playing = AppServices.Playback.IsPlaying;
        if (_visible && playing != _playing)
        {
            Motion.Scale(CoverFrame, playing ? 1 : 0.92f, 440);
            Motion.Scale(DetailPlayIcon, 1, 260, 0.72f);
        }
        if (_playing != playing)
        {
            _playing = playing;
            FluidBg.SetPlaying(playing);
            LyricCanvas.SetPlaying(playing);
        }
        var playGlyph = GetFluentGlyph(AppServices.Playback.PlayRequested ? "FluentFontIconPause" : "FluentFontIconPlayFilled");
        DetailPlayIcon.Glyph = playGlyph;
        LyricsOnlyPlayIcon.Glyph = playGlyph;
    }

    private void UpdateVolumeGlyph(double val)
    {
        DetailVolumeIcon.Glyph = val <= 0.1
            ? GetFluentGlyph("FluentFontIconVolume0")
            : val < 50 ? GetFluentGlyph("FluentFontIconVolume1")
            : GetFluentGlyph("FluentFontIconVolume2");
    }

    private void UpdateModeIcon(PlaybackMode mode)
    {
        DetailModeIcon.Glyph = mode switch
        {
            PlaybackMode.RepeatOne => "\uE8ED",
            PlaybackMode.Shuffle => "\uE8B1",
            PlaybackMode.Sequence => "\uE8AB",
            _ => "\uE8EE"
        };
        DetailModeRepeatAll.IsChecked = mode == PlaybackMode.RepeatAll;
        DetailModeRepeatOne.IsChecked = mode == PlaybackMode.RepeatOne;
        DetailModeShuffle.IsChecked = mode == PlaybackMode.Shuffle;
        DetailModeSequence.IsChecked = mode == PlaybackMode.Sequence;
    }

    private void RefreshQueue()
    {
        _queueDirty = true;
        if (_visible && _panes.QueueVisible) ShowQueue();
        else if (!_panes.QueueVisible || Parent is Grid { Visibility: Visibility.Collapsed })
            DetailQueueList.ItemsSource = null;
    }

    internal void ReleaseStaleMedia(bool force = false)
    {
        if (_visible) return;
        if (force || _queueDirty)
        {
            DetailQueueList.ItemsSource = null;
            _queueDirty = true;
        }
        if (!force && !_coverDirty) return;
        _coverDirty = true;
        ImageLoader.Load(BigCoverImage, null);
        FluidBg.ReleaseSurfaces();
    }

    private void ShowQueue()
    {
        var playback = AppServices.Playback;
        if (_queueDirty)
        {
            DetailQueueCountText.Text = playback.Queue.Count == 0 ? "队列为空" : $"共 {playback.Queue.Count} 首歌曲";
            ClearDetailQueueButton.IsEnabled = playback.Queue.Count > 0;
            DetailQueueList.ItemsSource = null;
            DetailQueueList.ItemsSource = playback.Queue;
            _queueDirty = false;
        }
        DetailQueueList.SelectedIndex = playback.CurrentIndex;
        if (playback.CurrentTrack is { } current) DetailQueueList.ScrollIntoView(current);
    }

    private void RefreshLikeIcon()
    {
        var cur = AppServices.Playback.CurrentTrack;
        bool liked = cur is not null && AppServices.Netease.LikedSongIds.Contains(cur.Id);
        // Active = Red, Inactive = Pure White
        DetailLikeIcon.Glyph = GetFluentGlyph(liked ? "FluentFontIconHeart" : "FluentFontIconHeartRegular");
        DetailLikeIcon.Foreground = liked ? DetailLikedBrush : DetailUnlikedBrush;
    }

    private void UpdateTrack(TrackItem? track)
    {
        _coverDirty = true;
        if (_visible)
        {
            _timeline.Reset();
            RefreshCover();
            if (_panes.QueueVisible) ShowQueue();
        }
        else if (Parent is Grid { Visibility: Visibility.Collapsed }) ReleaseStaleMedia();
        BigTitleText.Text = track?.Name ?? "未在播放";
        BigArtistText.Track = track;
        UpdateQuality();
        RefreshLikeIcon();
    }

    private void UpdateQuality()
    {
        var quality = AppServices.Playback.CurrentQualityFullName;
        DetailQualityIndicator.Text = quality ?? string.Empty;
        QualitySubMenu.Text = quality is null ? "切换音质" : $"音质：{quality}";
    }

    private void CollapseBtn_Click(object sender, RoutedEventArgs e) => CollapseRequested?.Invoke();

    private void ShowCredits_Click(object sender, RoutedEventArgs e)
    {
        var menu = BigArtistText.CreateMenu();
        if (menu.Items.Count > 0) menu.ShowAt(BigArtistText);
    }

    private async void DetailLikeBtn_Click(object sender, RoutedEventArgs e)
    {
        var cur = AppServices.Playback.CurrentTrack;
        if (cur is null) return;
        if (!AppServices.Netease.IsLoggedIn)
        {
            App.MainWindowInstance?.ShowToast("请先登录网易云账号后再红心收藏。", InfoBarSeverity.Warning);
            return;
        }
        await AppServices.Netease.ToggleLikeSongAsync(cur.Id);
    }

    private void DetailModeItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleMenuFlyoutItem { Tag: string tag } && Enum.TryParse<PlaybackMode>(tag, out var mode))
            AppServices.Playback.SetPlaybackMode(mode);
    }

    private void PrevBtn_Click(object sender, RoutedEventArgs e) => _ = AppServices.Playback.PreviousAsync();
    private void PlayPauseBtn_Click(object sender, RoutedEventArgs e) => AppServices.Playback.TogglePlayPause();
    private void NextBtn_Click(object sender, RoutedEventArgs e) => _ = AppServices.Playback.NextAsync();

    private void FullscreenBtn_Click(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.ToggleFullscreenWindow();
    }

    private void LyricsPaneToggle_Click(object sender, RoutedEventArgs e)
    {
        _panes.ToggleLyrics();
        ApplyPane();
    }

    private void QueuePaneToggle_Click(object sender, RoutedEventArgs e)
    {
        _panes.ToggleQueue();
        ApplyPane();
    }

    private System.Numerics.Vector2 TransportCenter() =>
        new System.Numerics.Vector2(Transport.ActualOffset.X, Transport.ActualOffset.Y) + Transport.ActualSize / 2;

    private void ApplyPane()
    {
        bool lyrics = _panes.LyricsVisible, queue = _panes.QueueVisible;
        bool lyricsOnly = _panes.LyricsOnlyActive;
        bool wasControlsVisible = Transport.Visibility == Visibility.Visible && _transportSlideBatch is null;
        bool wasLyricsOnly = !wasControlsVisible && LyricsPaneGrid.Visibility == Visibility.Visible && _sideSlideBatch is null;
        bool slideOutLeft = wasControlsVisible && lyricsOnly && Motion.Enabled;
        bool slideLyricsRightControlsIn = wasLyricsOnly && _panes.ControlsVisible && !lyrics && !queue && Motion.Enabled;
        bool move = wasControlsVisible && _panes.ControlsVisible &&
                    ((SidePane.Visibility == Visibility.Visible) != _panes.HasSidePane);
        var origin = TransportCenter();
        var sideOrigin = new System.Numerics.Vector2(SidePane.ActualOffset.X, SidePane.ActualOffset.Y) + SidePane.ActualSize / 2;

        _transportSlideBatch?.Dispose();
        _transportSlideBatch = null;
        _sideSlideBatch?.Dispose();
        _sideSlideBatch = null;

        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(SidePane, true);
        var sv = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(SidePane);
        sv.StopAnimation("Translation");
        sv.StopAnimation("Opacity");
        sv.Properties.InsertVector3("Translation", System.Numerics.Vector3.Zero);
        sv.Opacity = 1f;
        SidePane.IsHitTestVisible = true;

        if (_panes.ControlsVisible)
        {
            Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(Transport, true);
            var tv = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(Transport);
            tv.StopAnimation("Translation");
            tv.StopAnimation("Opacity");
            tv.Properties.InsertVector3("Translation", System.Numerics.Vector3.Zero);
            tv.Opacity = 1f;
            Transport.IsHitTestVisible = true;
        }

        LyricsPaneToggle.IsChecked = lyrics;
        QueuePaneToggle.IsChecked = queue;
        LyricsOnlyModeToggle.IsChecked = true;
        LyricsOnlyQueueToggle.IsChecked = queue;
        LyricsOnlyUtilityBar.Visibility = lyricsOnly ? Visibility.Visible : Visibility.Collapsed;
        LyricsOnlyTransportBar.Visibility = lyricsOnly ? Visibility.Visible : Visibility.Collapsed;
        LyricsPaneIcon.Glyph = GetFluentGlyph(lyrics ? "FluentFontIconLyricsFilled" : "FluentFontIconLyricsRegular");
        QueuePaneIcon.Glyph = "\uE90B";
        string lyricTip = queue
            ? "返回歌词视图"
            : _panes.Mode switch
            {
                PlayerDisplayMode.Both => "当前：全部显示（点击切换为仅显示歌词）",
                PlayerDisplayMode.LyricsOnly => "当前：仅显示歌词（点击切换为仅显示封面与控制）",
                _ => "当前：仅显示封面与控制（点击切换为全部显示）"
            };
        ToolTipService.SetToolTip(LyricsPaneToggle, lyricTip);
        ToolTipService.SetToolTip(LyricsOnlyModeToggle, lyricTip);
        ToolTipService.SetToolTip(QueuePaneToggle, queue ? "收起队列" : "播放队列");

        bool keepSdrLyricsForSlide = slideLyricsRightControlsIn && !LyricCanvas.IsHdrActive;
        LyricCanvas.SetLyricsContentVisible(lyrics || keepSdrLyricsForSlide);
        LyricsPaneGrid.Visibility = (lyrics || slideLyricsRightControlsIn) ? Visibility.Visible : Visibility.Collapsed;
        QueuePaneGrid.Visibility = queue ? Visibility.Visible : Visibility.Collapsed;
        SidePane.Visibility = (_panes.HasSidePane || slideLyricsRightControlsIn) ? Visibility.Visible : Visibility.Collapsed;

        if (slideOutLeft)
        {
            float slideDistance = MathF.Max(320f, Transport.ActualSize.X + 72f);
            Transport.IsHitTestVisible = false;
            Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(Transport, true);
            var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(Transport);
            var compositor = visual.Compositor;
            var slideEase = compositor.CreateCubicBezierEasingFunction(new(0.18f, 0.85f), new(0.25f, 1f));
            var fadeEase = compositor.CreateCubicBezierEasingFunction(new(0.16f, 1f), new(0.30f, 1f));

            var batch = compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
            _transportSlideBatch = batch;

            var transAnim = compositor.CreateVector3KeyFrameAnimation();
            transAnim.InsertKeyFrame(0f, System.Numerics.Vector3.Zero);
            transAnim.InsertKeyFrame(1f, new System.Numerics.Vector3(-slideDistance, 0f, 0f), slideEase);
            transAnim.Duration = TimeSpan.FromMilliseconds(240);

            var fadeAnim = compositor.CreateScalarKeyFrameAnimation();
            fadeAnim.InsertKeyFrame(0f, 1f);
            fadeAnim.InsertKeyFrame(1f, 0f, fadeEase);
            fadeAnim.Duration = TimeSpan.FromMilliseconds(150);

            visual.StartAnimation("Translation", transAnim);
            visual.StartAnimation("Opacity", fadeAnim);

            batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (_transportSlideBatch != batch) return;
                _transportSlideBatch = null;
                batch.Dispose();
                if (_panes.LyricsOnlyActive)
                {
                    Transport.Visibility = Visibility.Collapsed;
                    visual.Properties.InsertVector3("Translation", System.Numerics.Vector3.Zero);
                    visual.Opacity = 1f;
                }
            });
            batch.End();
        }
        else if (slideLyricsRightControlsIn)
        {
            float rightDistance = MathF.Max(360f, SidePane.ActualSize.X * 0.55f + 96f);
            SidePane.IsHitTestVisible = false;
            var compositor = sv.Compositor;
            var slideEase = compositor.CreateCubicBezierEasingFunction(new(0.18f, 0.85f), new(0.25f, 1f));
            var fadeEase = compositor.CreateCubicBezierEasingFunction(new(0.16f, 1f), new(0.30f, 1f));

            var batch = compositor.CreateScopedBatch(Microsoft.UI.Composition.CompositionBatchTypes.Animation);
            _sideSlideBatch = batch;

            var sideTrans = compositor.CreateVector3KeyFrameAnimation();
            sideTrans.InsertKeyFrame(0f, System.Numerics.Vector3.Zero);
            sideTrans.InsertKeyFrame(1f, new System.Numerics.Vector3(rightDistance, 0f, 0f), slideEase);
            sideTrans.Duration = TimeSpan.FromMilliseconds(220);

            var sideFade = compositor.CreateScalarKeyFrameAnimation();
            sideFade.InsertKeyFrame(0f, 1f);
            sideFade.InsertKeyFrame(1f, 0f, fadeEase);
            sideFade.Duration = TimeSpan.FromMilliseconds(140);

            sv.StartAnimation("Translation", sideTrans);
            sv.StartAnimation("Opacity", sideFade);

            batch.Completed += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (_sideSlideBatch != batch) return;
                _sideSlideBatch = null;
                batch.Dispose();
                if (!_panes.HasSidePane)
                {
                    LyricCanvas.SetLyricsContentVisible(_panes.LyricsVisible);
                    LyricsPaneGrid.Visibility = Visibility.Collapsed;
                    SidePane.Visibility = Visibility.Collapsed;
                    sv.Properties.InsertVector3("Translation", System.Numerics.Vector3.Zero);
                    sv.Opacity = 1f;
                    SidePane.IsHitTestVisible = true;
                }
            });
            batch.End();
        }

        LayoutPlayer(PlayerRoot.ActualWidth, PlayerRoot.ActualHeight);

        if (slideOutLeft)
        {
            Stage.UpdateLayout();
            var sideDest = new System.Numerics.Vector2(SidePane.ActualOffset.X, SidePane.ActualOffset.Y) + SidePane.ActualSize / 2;
            Motion.SlideFrom(SidePane, sideOrigin - sideDest, 380);
        }
        else if (slideLyricsRightControlsIn)
        {
            Stage.UpdateLayout();
            float leftDistance = MathF.Max(320f, Transport.ActualSize.X + 72f);
            Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.SetIsTranslationEnabled(Transport, true);
            var tv = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(Transport);
            var compositor = tv.Compositor;
            var slideEase = compositor.CreateCubicBezierEasingFunction(new(0.18f, 0.85f), new(0.25f, 1f));
            var fadeEase = compositor.CreateCubicBezierEasingFunction(new(0.16f, 1f), new(0.30f, 1f));
            var enterDelay = TimeSpan.FromMilliseconds(120);

            tv.Properties.InsertVector3("Translation", new System.Numerics.Vector3(-leftDistance, 0f, 0f));
            tv.Opacity = 0f;

            var inTrans = compositor.CreateVector3KeyFrameAnimation();
            inTrans.DelayTime = enterDelay;
            inTrans.InsertKeyFrame(0f, new System.Numerics.Vector3(-leftDistance, 0f, 0f));
            inTrans.InsertKeyFrame(1f, System.Numerics.Vector3.Zero, slideEase);
            inTrans.Duration = TimeSpan.FromMilliseconds(380);

            var inFade = compositor.CreateScalarKeyFrameAnimation();
            inFade.DelayTime = enterDelay;
            inFade.InsertKeyFrame(0f, 0f);
            inFade.InsertKeyFrame(1f, 1f, fadeEase);
            inFade.Duration = TimeSpan.FromMilliseconds(285);

            tv.StartAnimation("Translation", inTrans);
            tv.StartAnimation("Opacity", inFade);
        }
        else if (move && Motion.Enabled)
        {
            // Measure once at the destination. Only the compositor moves the transport.
            Stage.UpdateLayout();
            var destination = TransportCenter();
            Motion.SlideFrom(Transport, origin - destination, 380);
        }
        if (lyrics) LyricCanvas.SetOverlayVisible(_visible);
        _timeline.RefreshRailGlow();
        if (queue) ShowQueue();
        else if (DetailQueueList.ItemsSource is not null)
        {
            DetailQueueList.ItemsSource = null;
            _queueDirty = true;
        }
        if (_panes.HasSidePane && !slideOutLeft) Motion.FadeIn(queue ? QueuePaneGrid : LyricsPaneGrid, 285, 16);
    }

    private void UpdateVolumeControlEnabled(bool exclusive)
    {
        DetailVolumeBtn.IsEnabled = !exclusive;
        DetailVolumeSlider.IsEnabled = !exclusive;
        ToolTipService.SetToolTip(DetailVolumeBtn, exclusive ? "音频直通（独占）模式下已禁用应用内音量调节" : "音量");
    }

    private void DetailVolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (DetailVolumeText is not null)
            DetailVolumeText.Text = $"{(int)Math.Round(e.NewValue)}";
        UpdateVolumeGlyph(e.NewValue);
        if (_suppressVol) return;
        AppServices.Playback.Volume = e.NewValue / 100.0;
    }

    private void DetailQueueList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is TrackItem track)
        {
            int idx = AppServices.Playback.IndexOf(track);
            if (idx >= 0) _ = AppServices.Playback.PlayIndexAsync(idx);
        }
    }

    private void RemoveQueueItemBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: TrackItem track })
            AppServices.Playback.RemoveFromQueue(AppServices.Playback.IndexOf(track));
    }

    private void ClearQueueBtn_Click(object sender, RoutedEventArgs e) => AppServices.Playback.ClearQueue();

    private void QualityMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem item && item.Tag is string q)
            _ = AppServices.Playback.ReloadCurrentWithQualityAsync(q);
    }

    private async void DownloadCurrentTrack_Click(object sender, RoutedEventArgs e)
    {
        var cur = AppServices.Playback.CurrentTrack;
        if (cur is null) return;
        App.MainWindowInstance?.ShowToast($"正在下载《{cur.Name}》...");
        var (ok, msg) = await AppServices.Download.DownloadTrackAsync(cur);
        App.MainWindowInstance?.ShowToast(msg, ok ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
    }

    private void ShareCurrentTrack_Click(object sender, RoutedEventArgs e) =>
        TrackRow.CopySongLink(AppServices.Playback.CurrentTrack);

    private void LyricsFontSizeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSizeCombo || !IsLoaded) return;
        if (LyricsFontSizeComboBox.SelectedItem is ComboBoxItem { Tag: string tag })
        {
            var st = AppServices.Settings.Settings;
            if (tag == "Auto")
            {
                st.PlayerLyricScaleMode = "Auto";
            }
            else if (int.TryParse(tag, out int pct))
            {
                st.PlayerLyricScaleMode = "Custom";
                st.PlayerLyricScalePercent = Math.Clamp(pct, 60, 180);
            }
            AppServices.Settings.SaveSettings();
        }
    }

    private void TransToggle_Click(object sender, RoutedEventArgs e)
    {
        bool on = TransToggle.IsChecked == true;
        AppServices.Settings.Settings.ShowTranslationInPlayer = on;
        AppServices.Settings.SaveSettings();
    }

    private void RomaToggle_Click(object sender, RoutedEventArgs e)
    {
        bool on = RomaToggle.IsChecked == true;
        AppServices.Settings.Settings.ShowRomajiInPlayer = on;
        AppServices.Settings.SaveSettings();
    }

    private void FloatLyricToggle_Click(object sender, RoutedEventArgs e)
    {
        AppServices.Settings.Settings.DesktopLyric.Enabled = FloatLyricToggle.IsChecked == true;
        AppServices.Settings.NotifyDesktopLyricChanged();
    }
}
