using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using NewPlayer.Models;
using NewPlayer.Services;

namespace NewPlayer.Views;

public sealed partial class PlaybackDetailPage : UserControl
{
    private readonly DispatcherTimer _timer;
    private bool _seeking;
    private bool _suppressVol;
    private bool _suppressSizeCombo;

    public event Action? CollapseRequested;
    public event Action<string>? ArtistClicked;

    public PlaybackDetailPage()
    {
        InitializeComponent();

        LyricCanvas.BindPositionProvider(() => AppServices.Playback.Position);
        LyricCanvas.ShowTranslation = AppServices.Settings.Settings.ShowTranslationInPlayer;
        LyricCanvas.ShowRomaji = AppServices.Settings.Settings.ShowRomajiInPlayer;
        LyricCanvas.ScaleMode = AppServices.Settings.Settings.PlayerLyricScaleMode;
        LyricCanvas.ScalePercent = AppServices.Settings.Settings.PlayerLyricScalePercent;
        LyricCanvas.SeekRequested += pos => AppServices.Playback.Seek(pos);

        TransToggle.IsChecked = AppServices.Settings.Settings.ShowTranslationInPlayer;
        RomaToggle.IsChecked = AppServices.Settings.Settings.ShowRomajiInPlayer;
        FloatLyricToggle.IsChecked = AppServices.Settings.Settings.DesktopLyric.Enabled;
        FluidBg.IsFluidEnabled = AppServices.Settings.Settings.EnableFluidBackground;
        SyncFontSizeCombo();

        _suppressVol = true;
        DetailVolumeSlider.Value = AppServices.Playback.Volume * 100.0;
        DetailVolumeText.Text = $"{(int)Math.Round(DetailVolumeSlider.Value)}";
        UpdateVolumeGlyph(DetailVolumeSlider.Value);
        _suppressVol = false;

        AppServices.Playback.CurrentTrackChanged += track => DispatcherQueue.TryEnqueue(() => UpdateTrack(track));
        AppServices.Playback.LyricsChanged += lyrics => DispatcherQueue.TryEnqueue(() => LyricCanvas.SetLyrics(lyrics));
        AppServices.Playback.CoverReady += path => DispatcherQueue.TryEnqueue(() =>
        {
            FluidBg.SetCoverImagePath(path);
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                BigCoverImage.Source = new BitmapImage(new Uri(path));
        });
        AppServices.Playback.PlaybackStateChanged += playing => DispatcherQueue.TryEnqueue(() => UpdatePlayGlyph(playing));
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
        AppServices.Netease.LikedSongsChanged += () => DispatcherQueue.TryEnqueue(RefreshLikeIcon);

        AppServices.Settings.DesktopLyricSettingsChanged += () => DispatcherQueue.TryEnqueue(() =>
            FloatLyricToggle.IsChecked = AppServices.Settings.Settings.DesktopLyric.Enabled);
        AppServices.Settings.SettingsChanged += () => DispatcherQueue.TryEnqueue(() =>
        {
            var st = AppServices.Settings.Settings;
            FluidBg.IsFluidEnabled = st.EnableFluidBackground;
            LyricCanvas.ScaleMode = st.PlayerLyricScaleMode;
            LyricCanvas.ScalePercent = st.PlayerLyricScalePercent;
            LyricCanvas.InvalidateStyle();
            SyncFontSizeCombo();
        });

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) =>
        {
            if (_seeking) return;
            var dur = AppServices.Playback.Duration;
            var pos = AppServices.Playback.Position;
            if (dur.TotalSeconds > 0)
            {
                DetailSeekSlider.Maximum = dur.TotalSeconds;
                DetailSeekSlider.Value = Math.Clamp(pos.TotalSeconds, 0, dur.TotalSeconds);
                DetailPosText.Text = pos.ToString(@"m\:ss");
                DetailDurText.Text = dur.ToString(@"m\:ss");
            }
        };
        _timer.Start();

        WireSeekSlider();
        UpdateTrack(AppServices.Playback.CurrentTrack);
        UpdateModeIcon(AppServices.Playback.Mode);
        UpdatePlayGlyph(AppServices.Playback.IsPlaying);
        RefreshQueue();
        LyricCanvas.SetLyrics(AppServices.Playback.CurrentLyrics);
        SetOverlayVisible(false);
    }

    public void SetOverlayVisible(bool visible)
    {
        FluidBg.SetOverlayVisible(visible);
        LyricCanvas.SetOverlayVisible(visible);
        if (visible) _timer.Start();
        else _timer.Stop();
    }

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

    private void WireSeekSlider()
    {
        DetailSeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => _seeking = true), handledEventsToo: true);

        void FinishSeek()
        {
            if (!_seeking) return;
            _seeking = false;
            AppServices.Playback.Seek(TimeSpan.FromSeconds(DetailSeekSlider.Value));
        }

        DetailSeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => FinishSeek()), handledEventsToo: true);
        DetailSeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => FinishSeek()), handledEventsToo: true);
        DetailSeekSlider.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) => _seeking = false), handledEventsToo: true);
    }

    private void UpdatePlayGlyph(bool playing)
    {
        DetailPlayIcon.Glyph = GetFluentGlyph(playing ? "FluentFontIconPause" : "FluentFontIconPlayFilled");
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
        DetailQueueCountText.Text = $"共 {AppServices.Playback.Queue.Count} 首歌曲";
        DetailQueueList.ItemsSource = null;
        DetailQueueList.ItemsSource = AppServices.Playback.Queue;
    }

    private void RefreshLikeIcon()
    {
        var cur = AppServices.Playback.CurrentTrack;
        bool liked = cur is not null && AppServices.Netease.LikedSongIds.Contains(cur.Id);
        // Active = Red, Inactive = Pure White
        DetailLikeIcon.Glyph = GetFluentGlyph(liked ? "FluentFontIconHeart" : "FluentFontIconHeartRegular");
        DetailLikeIcon.Foreground = liked
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 236, 65, 65))
            : new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255));
    }

    private void UpdateTrack(TrackItem? track)
    {
        _seeking = false;
        if (track is null)
        {
            BigTitleText.Text = "未在播放";
            BigArtistText.Text = "—";
            DetailQualityIndicator.Text = string.Empty;
            return;
        }
        BigTitleText.Text = track.Name;
        BigArtistText.Text = track.Subtitle;
        var qName = AppServices.Playback.CurrentQualityFullName
                    ?? AudioQualityHelper.ToChineseName(AppServices.Settings.Settings.PreferredQuality);
        DetailQualityIndicator.Text = qName;
        QualitySubMenu.Text = $"音质：{qName}";

        if (!string.IsNullOrWhiteSpace(track.CoverUrl))
            BigCoverImage.Source = new BitmapImage(new Uri(track.CoverUrl + "?param=500y500"));
        RefreshLikeIcon();
    }

    private void CollapseBtn_Click(object sender, RoutedEventArgs e) => CollapseRequested?.Invoke();

    private void BigArtistBtn_Click(object sender, RoutedEventArgs e)
    {
        var id = AppServices.Playback.CurrentTrack?.PrimaryArtistId;
        if (!string.IsNullOrWhiteSpace(id)) ArtistClicked?.Invoke(id);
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
        FullScreenIcon.Glyph = GetFluentGlyph(
            FullScreenToggle.IsChecked == true ? "FluentFontIconExitFullScreen" : "FluentFontIconEnterFullScreen");
    }

    private void LyricsPaneToggle_Click(object sender, RoutedEventArgs e)
    {
        LyricsPaneToggle.IsChecked = true;
        QueuePaneToggle.IsChecked = false;
        LyricsPaneGrid.Visibility = Visibility.Visible;
        QueuePaneGrid.Visibility = Visibility.Collapsed;
        LyricsPaneIcon.Glyph = GetFluentGlyph("FluentFontIconLyricsFilled");
        QueuePaneIcon.Glyph = GetFluentGlyph("FluentFontIconListRegular");
    }

    private void QueuePaneToggle_Click(object sender, RoutedEventArgs e)
    {
        QueuePaneToggle.IsChecked = true;
        LyricsPaneToggle.IsChecked = false;
        LyricsPaneGrid.Visibility = Visibility.Collapsed;
        QueuePaneGrid.Visibility = Visibility.Visible;
        LyricsPaneIcon.Glyph = GetFluentGlyph("FluentFontIconLyricsRegular");
        QueuePaneIcon.Glyph = GetFluentGlyph("FluentFontIconListFilled");
        RefreshQueue();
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
            int idx = AppServices.Playback.Queue.ToList().FindIndex(t => t.Id == track.Id);
            if (idx >= 0) _ = AppServices.Playback.PlayIndexAsync(idx);
        }
    }

    private void RemoveQueueItemBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id })
            AppServices.Playback.RemoveFromQueue(id);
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
        LyricCanvas.ShowTranslation = on;
        LyricCanvas.InvalidateStyle();
    }

    private void RomaToggle_Click(object sender, RoutedEventArgs e)
    {
        bool on = RomaToggle.IsChecked == true;
        AppServices.Settings.Settings.ShowRomajiInPlayer = on;
        AppServices.Settings.SaveSettings();
        LyricCanvas.ShowRomaji = on;
        LyricCanvas.InvalidateStyle();
    }

    private void FloatLyricToggle_Click(object sender, RoutedEventArgs e)
    {
        AppServices.Settings.Settings.DesktopLyric.Enabled = FloatLyricToggle.IsChecked == true;
        AppServices.Settings.NotifyDesktopLyricChanged();
    }
}
