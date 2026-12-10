using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using NewPlayer.Controls;
using NewPlayer.Models;
using NewPlayer.Services;
using Windows.Graphics;
using WinRT.Interop;

namespace NewPlayer.Views;

public sealed partial class MainWindow : Window
{
    private readonly DispatcherTimer _progressTimer;
    private readonly List<NavigationViewItem> _dynamicPlaylistNavItems = [];
    private DesktopLyricWindow? _desktopLyricWindow;
    private AppWindow? _appWindow;
    private CompositionScopedBatch? _immersiveAnimBatch;
    private bool _isImmersiveOpen;
    private bool _isUserSeeking;
    private bool _isRealExit;
    private bool _suppressVolumeEvent;
    private bool _suppressNavEvent;

    public MainWindow()
    {
        InitializeComponent();

        SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        ConfigureAppWindow();
        AppServices.Download.AttachUiDispatcher(DispatcherQueue);
        AppServices.Download.ActiveCountChanged += count => DispatcherQueue.TryEnqueue(() =>
        {
            DownloadsActiveBadge.Value = count;
            DownloadsActiveBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        });
        ApplyThemeFromSettings();
        WireServices();
        WireSeekSlider();

        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _progressTimer.Tick += ProgressTimer_Tick;
        _progressTimer.Start();

        _suppressVolumeEvent = true;
        BarVolumeSlider.Value = AppServices.Playback.Volume * 100.0;
        BarVolumeText.Text = $"{(int)Math.Round(BarVolumeSlider.Value)}";
        UpdateVolumeGlyph(BarVolumeSlider.Value);
        _suppressVolumeEvent = false;
        UpdatePlaybackModeIcon(AppServices.Playback.Mode);
        RefreshQueueList();
        SyncDesktopLyricWindow();

        NavView.SelectedItem = NavRecommend;
        ContentFrame.CacheSize = 0;
        ContentFrame.Navigated += (_, _) =>
        {
            while (ContentFrame.BackStack.Count > 4)
                ContentFrame.BackStack.RemoveAt(0);
            BackNavBtn.IsEnabled = ContentFrame.CanGoBack;
        };
    }

    private FontIcon CreateFluentIcon(string glyphResourceKey)
    {
        var font = (FontFamily)Application.Current.Resources["FluentIcons"];
        var glyph = (string)Application.Current.Resources[glyphResourceKey];
        return new FontIcon { FontFamily = font, Glyph = glyph };
    }

    private static string GetFluentGlyph(string key) => (string)Application.Current.Resources[key];

    private void WireSeekSlider()
    {
        BarSeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) =>
        {
            _isUserSeeking = true;
        }), handledEventsToo: true);

        void FinishSeek()
        {
            if (!_isUserSeeking) return;
            _isUserSeeking = false;
            AppServices.Playback.Seek(TimeSpan.FromSeconds(BarSeekSlider.Value));
        }

        BarSeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => FinishSeek()), handledEventsToo: true);
        BarSeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => FinishSeek()), handledEventsToo: true);
        BarSeekSlider.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) => _isUserSeeking = false), handledEventsToo: true);
    }

    private void ConfigureAppWindow()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _appWindow.Resize(new SizeInt32(1320, 840));

        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(icoPath))
            _appWindow.SetIcon(icoPath);

        _appWindow.Closing += (_, args) =>
        {
            if (!_isRealExit && AppServices.Settings.Settings.MinimizeToTrayOnClose)
            {
                args.Cancel = true;
                _appWindow.Hide();
            }
        };

        AppServices.Tray.IsDesktopLyricEnabledQuery = () => AppServices.Settings.Settings.DesktopLyric.Enabled;
        AppServices.Tray.IsDesktopLyricLockedQuery = () => AppServices.Settings.Settings.DesktopLyric.IsLocked;
        AppServices.Tray.ShowMainWindowRequested += () => DispatcherQueue.TryEnqueue(RestoreMainWindow);
        AppServices.Tray.PlayPauseRequested += () => DispatcherQueue.TryEnqueue(() => AppServices.Playback.TogglePlayPause());
        AppServices.Tray.NextTrackRequested += () => DispatcherQueue.TryEnqueue(() => _ = AppServices.Playback.NextAsync());
        AppServices.Tray.PrevTrackRequested += () => DispatcherQueue.TryEnqueue(() => _ = AppServices.Playback.PreviousAsync());
        AppServices.Tray.ToggleDesktopLyricRequested += () => DispatcherQueue.TryEnqueue(ToggleDesktopLyric);
        AppServices.Tray.ToggleLockDesktopLyricRequested += () => DispatcherQueue.TryEnqueue(ToggleLockDesktopLyric);
        AppServices.Tray.ExitRequested += () => DispatcherQueue.TryEnqueue(ExitApp);
        AppServices.Tray.Attach(hwnd, icoPath, AppServices.Settings.Settings.EnableGlobalHotkeys);
    }

    private void WireServices()
    {
        AppServices.Netease.AuthStateChanged += () => DispatcherQueue.TryEnqueue(() =>
        {
            RefreshUserProfileUi();
            _ = RefreshSidebarPlaylistsAsync();
        });
        AppServices.Netease.UserPlaylistsChanged += () => DispatcherQueue.TryEnqueue(() => _ = RefreshSidebarPlaylistsAsync());
        AppServices.Netease.LikedSongsChanged += () => DispatcherQueue.TryEnqueue(RefreshLikeIcon);

        AppServices.Playback.CurrentTrackChanged += track => DispatcherQueue.TryEnqueue(() => OnCurrentTrackChanged(track));
        AppServices.Playback.PlaybackStateChanged += playing => DispatcherQueue.TryEnqueue(() => UpdatePlayPauseGlyph(playing));
        AppServices.Playback.CoverReady += coverPath => DispatcherQueue.TryEnqueue(() => ApplyCoverToBar(coverPath));
        AppServices.Playback.QueueChanged += () => DispatcherQueue.TryEnqueue(RefreshQueueList);
        AppServices.Playback.PlaybackModeChanged += mode => DispatcherQueue.TryEnqueue(() => UpdatePlaybackModeIcon(mode));
        AppServices.Playback.VolumeChanged += v => DispatcherQueue.TryEnqueue(() =>
        {
            _suppressVolumeEvent = true;
            BarVolumeSlider.Value = v * 100.0;
            BarVolumeText.Text = $"{(int)Math.Round(BarVolumeSlider.Value)}";
            UpdateVolumeGlyph(BarVolumeSlider.Value);
            _suppressVolumeEvent = false;
        });
        AppServices.Playback.PlaybackStatusMessage += msg => DispatcherQueue.TryEnqueue(() => ShowToast(msg, InfoBarSeverity.Warning));

        AppServices.Settings.SettingsChanged += () => DispatcherQueue.TryEnqueue(() =>
        {
            ApplyThemeFromSettings();
            AppServices.Tray.SetGlobalHotkeysEnabled(AppServices.Settings.Settings.EnableGlobalHotkeys);
        });
        AppServices.Settings.DesktopLyricSettingsChanged += () => DispatcherQueue.TryEnqueue(SyncDesktopLyricWindow);

        ImmersivePlayerView.CollapseRequested += HideImmersiveOverlay;
        ImmersivePlayerView.ArtistClicked += artistId =>
        {
            HideImmersiveOverlay();
            NavigateToArtist(artistId);
        };
    }

    public void RestoreMainWindow()
    {
        _appWindow?.Show();
        Activate();
    }

    public void ExitApp()
    {
        _isRealExit = true;
        _progressTimer.Stop();
        _desktopLyricWindow?.DestroyForAppExit();
        _desktopLyricWindow = null;
        AppServices.Tray.Dispose();
        AppServices.Playback.Dispose();
        Close();
    }

    public void ShowToast(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
    }

    public void NavigateToDetail(DetailNavigationArgs args) => ContentFrame.Navigate(typeof(PlaylistDetailPage), args);

    public void NavigateToArtist(string artistId)
    {
        if (!string.IsNullOrWhiteSpace(artistId))
            ContentFrame.Navigate(typeof(ArtistDetailPage), artistId);
    }

    public void NavigateToSettings(string? section = null)
    {
        _suppressNavEvent = true;
        NavView.SelectedItem = NavSettings;
        _suppressNavEvent = false;
        ContentFrame.Navigate(typeof(SettingsPage), section);
    }

    public void ResetDesktopLyricPosition() => _desktopLyricWindow?.ResetWindowPosition();

    public void ToggleFullscreenWindow()
    {
        if (_appWindow is null) return;
        _appWindow.SetPresenter(_appWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen
            ? AppWindowPresenterKind.Default
            : AppWindowPresenterKind.FullScreen);
    }

    private void ShowImmersiveOverlay()
    {
        if (_isImmersiveOpen) return;
        _isImmersiveOpen = true;
        _immersiveAnimBatch?.Dispose();
        _immersiveAnimBatch = null;

        ImmersiveOverlay.Visibility = Visibility.Visible;
        ImmersiveOverlay.IsHitTestVisible = true;
        ImmersivePlayerView.SetOverlayVisible(true);
        ElementCompositionPreview.SetIsTranslationEnabled(ImmersiveOverlay, true);

        var visual = ElementCompositionPreview.GetElementVisual(ImmersiveOverlay);
        var compositor = visual.Compositor;
        float slideFrom = (float)(RootLayout.ActualHeight > 100 ? RootLayout.ActualHeight : 840);

        visual.StopAnimation("Translation");
        visual.StopAnimation("Opacity");

        var easeOut = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.3f, 1f));
        var transAnim = compositor.CreateVector3KeyFrameAnimation();
        transAnim.InsertKeyFrame(0f, new Vector3(0, slideFrom, 0));
        transAnim.InsertKeyFrame(1f, Vector3.Zero, easeOut);
        transAnim.Duration = TimeSpan.FromMilliseconds(360);

        var fadeAnim = compositor.CreateScalarKeyFrameAnimation();
        fadeAnim.InsertKeyFrame(0f, 0.25f);
        fadeAnim.InsertKeyFrame(1f, 1f, easeOut);
        fadeAnim.Duration = TimeSpan.FromMilliseconds(240);

        visual.StartAnimation("Translation", transAnim);
        visual.StartAnimation("Opacity", fadeAnim);
    }

    private void HideImmersiveOverlay()
    {
        if (!_isImmersiveOpen) return;
        _isImmersiveOpen = false;
        _immersiveAnimBatch?.Dispose();
        _immersiveAnimBatch = null;

        ImmersiveOverlay.IsHitTestVisible = false;
        ElementCompositionPreview.SetIsTranslationEnabled(ImmersiveOverlay, true);

        var visual = ElementCompositionPreview.GetElementVisual(ImmersiveOverlay);
        var compositor = visual.Compositor;
        float slideTo = (float)(RootLayout.ActualHeight > 100 ? RootLayout.ActualHeight : 840);

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _immersiveAnimBatch = batch;

        var easeIn = compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0f), new Vector2(1f, 1f));
        var transAnim = compositor.CreateVector3KeyFrameAnimation();
        transAnim.InsertKeyFrame(0f, Vector3.Zero);
        transAnim.InsertKeyFrame(1f, new Vector3(0, slideTo, 0), easeIn);
        transAnim.Duration = TimeSpan.FromMilliseconds(300);

        var fadeAnim = compositor.CreateScalarKeyFrameAnimation();
        fadeAnim.InsertKeyFrame(0f, 1f);
        fadeAnim.InsertKeyFrame(1f, 0.15f, easeIn);
        fadeAnim.Duration = TimeSpan.FromMilliseconds(260);

        visual.StartAnimation("Translation", transAnim);
        visual.StartAnimation("Opacity", fadeAnim);

        batch.Completed += (_, _) =>
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_isImmersiveOpen)
                {
                    ImmersivePlayerView.SetOverlayVisible(false);
                    ImmersiveOverlay.Visibility = Visibility.Collapsed;
                    visual.Properties.InsertVector3("Translation", Vector3.Zero);
                    visual.Opacity = 1f;
                }
            });
        };
        batch.End();
    }

    private void ApplyThemeFromSettings()
    {
        var theme = AppServices.Settings.Settings.Theme switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        RootLayout.RequestedTheme = theme;

        if (_appWindow is not null && AppWindowTitleBar.IsCustomizationSupported())
        {
            bool isDark = theme == ElementTheme.Dark || (theme == ElementTheme.Default && RootLayout.ActualTheme == ElementTheme.Dark);
            _appWindow.TitleBar.ButtonForegroundColor = isDark ? Colors.White : Colors.Black;
            _appWindow.TitleBar.ButtonInactiveForegroundColor = isDark
                ? Windows.UI.Color.FromArgb(140, 255, 255, 255)
                : Windows.UI.Color.FromArgb(140, 0, 0, 0);
        }

        RefreshLikeIcon();
    }

    private void RefreshUserProfileUi()
    {
        var user = AppServices.Netease.CurrentUser;
        if (user is not null && AppServices.Netease.IsLoggedIn)
        {
            SidebarUserNameText.Text = user.Nickname;
            if (!string.IsNullOrWhiteSpace(user.AvatarUrl))
            {
                SidebarUserAvatar.ProfilePicture = new BitmapImage(new Uri(user.AvatarUrl + "?param=80y80"));
                SidebarUserAvatar.Visibility = Visibility.Visible;
                NavUserProfile.Icon = null;
            }
            else
            {
                SidebarUserAvatar.Visibility = Visibility.Collapsed;
                NavUserProfile.Icon = CreateFluentIcon("FluentFontIconPerson");
            }
        }
        else
        {
            SidebarUserNameText.Text = "点击登录";
            SidebarUserAvatar.ProfilePicture = null;
            SidebarUserAvatar.Visibility = Visibility.Collapsed;
            NavUserProfile.Icon = CreateFluentIcon("FluentFontIconPerson");
        }
    }

    private async Task RefreshSidebarPlaylistsAsync()
    {
        foreach (var item in _dynamicPlaylistNavItems)
            NavView.MenuItems.Remove(item);
        _dynamicPlaylistNavItems.Clear();

        if (!AppServices.Netease.IsLoggedIn) return;

        var playlists = await AppServices.Netease.GetUserPlaylistsAsync();
        foreach (var pl in playlists)
        {
            if (pl.IsLikedSongs) continue;

            var navItem = new NavigationViewItem
            {
                Content = pl.Name,
                Tag = $"playlist:{pl.Id}",
                Icon = CreateFluentIcon(pl.IsPrivate ? "FluentFontIconLock" : "FluentFontIconListFilled")
            };
            ToolTipService.SetToolTip(navItem, pl.Name);
            _dynamicPlaylistNavItems.Add(navItem);
            NavView.MenuItems.Add(navItem);
        }
    }

    private void UpdatePlayPauseGlyph(bool playing)
    {
        BarPlayPauseIcon.Glyph = GetFluentGlyph(playing ? "FluentFontIconPause" : "FluentFontIconPlayFilled");
    }

    private void UpdateVolumeGlyph(double val)
    {
        BarVolumeIcon.Glyph = val <= 0.1
            ? GetFluentGlyph("FluentFontIconVolume0")
            : val < 50 ? GetFluentGlyph("FluentFontIconVolume1")
            : GetFluentGlyph("FluentFontIconVolume2");
    }

    private void OnCurrentTrackChanged(TrackItem? track)
    {
        _isUserSeeking = false;
        if (track is null)
        {
            BarTitleText.Text = "未在播放";
            BarArtistText.Text = "点击任意歌曲开始播放";
            BarTimeSummaryText.Text = string.Empty;
            BarSeekSlider.Value = 0;
            QualityBadgeBtn.Visibility = Visibility.Collapsed;
            return;
        }

        BarTitleText.Text = track.Name;
        BarArtistText.Text = track.Subtitle;

        if (!string.IsNullOrWhiteSpace(AppServices.Playback.CurrentQualityLabel))
        {
            QualityBadgeText.Text = AppServices.Playback.CurrentQualityLabel;
            ToolTipService.SetToolTip(QualityBadgeBtn, AppServices.Playback.CurrentQualityFullName ?? AppServices.Playback.CurrentQualityLabel);
            QualityBadgeBtn.Visibility = Visibility.Visible;
        }
        else
        {
            QualityBadgeBtn.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(track.CoverUrl))
            BarCoverImage.Source = new BitmapImage(new Uri(track.CoverUrl + "?param=150y150"));

        RefreshLikeIcon();
    }

    private void ApplyCoverToBar(string? localPath)
    {
        if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
            BarCoverImage.Source = new BitmapImage(new Uri(localPath));
    }

    private void RefreshLikeIcon()
    {
        var cur = AppServices.Playback.CurrentTrack;
        bool liked = cur is not null && AppServices.Netease.LikedSongIds.Contains(cur.Id);
        bool isDark = RootLayout.ActualTheme == ElementTheme.Dark;
        BarLikeIcon.Glyph = GetFluentGlyph(liked ? "FluentFontIconHeart" : "FluentFontIconHeartRegular");
        BarLikeIcon.Foreground = liked
            ? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 236, 65, 65))
            : new SolidColorBrush(isDark ? Colors.White : Windows.UI.Color.FromArgb(200, 32, 32, 32));
    }

    private void RefreshQueueList()
    {
        QueueHeaderText.Text = $"播放队列 ({AppServices.Playback.Queue.Count})";
        QueueListView.ItemsSource = null;
        QueueListView.ItemsSource = AppServices.Playback.Queue;
        if (AppServices.Playback.CurrentIndex >= 0 && AppServices.Playback.CurrentIndex < AppServices.Playback.Queue.Count)
            QueueListView.SelectedIndex = AppServices.Playback.CurrentIndex;
    }

    private void UpdatePlaybackModeIcon(PlaybackMode mode)
    {
        BarModeIcon.Glyph = mode switch
        {
            PlaybackMode.RepeatOne => "\uE8ED",
            PlaybackMode.Shuffle => "\uE8B1",
            PlaybackMode.Sequence => "\uE8AB",
            _ => "\uE8EE"
        };
        ModeRepeatAllItem.IsChecked = mode == PlaybackMode.RepeatAll;
        ModeRepeatOneItem.IsChecked = mode == PlaybackMode.RepeatOne;
        ModeShuffleItem.IsChecked = mode == PlaybackMode.Shuffle;
        ModeSequenceItem.IsChecked = mode == PlaybackMode.Sequence;
    }

    private void SyncDesktopLyricWindow()
    {
        var cfg = AppServices.Settings.Settings.DesktopLyric;
        DesktopLyricToggle.IsChecked = cfg.Enabled;

        if (cfg.Enabled)
        {
            if (_desktopLyricWindow is null)
            {
                _desktopLyricWindow = new DesktopLyricWindow(AppServices.Playback, AppServices.Settings);
                _desktopLyricWindow.OpenSettingsRequested += () => DispatcherQueue.TryEnqueue(() =>
                {
                    RestoreMainWindow();
                    NavigateToSettings("desktop-lyric");
                });
                _desktopLyricWindow.XamlWindow.Closed += (_, _) => _desktopLyricWindow = null;
                _desktopLyricWindow.Activate();
            }
            else
            {
                _desktopLyricWindow.ShowWindow();
            }
        }
        else if (_desktopLyricWindow is not null)
        {
            _desktopLyricWindow.HideWindow();
        }
    }

    private void ToggleDesktopLyric()
    {
        AppServices.Settings.Settings.DesktopLyric.Enabled = !AppServices.Settings.Settings.DesktopLyric.Enabled;
        AppServices.Settings.NotifyDesktopLyricChanged();
    }

    private void ToggleLockDesktopLyric()
    {
        AppServices.Settings.Settings.DesktopLyric.IsLocked = !AppServices.Settings.Settings.DesktopLyric.IsLocked;
        AppServices.Settings.NotifyDesktopLyricChanged();
        ShowToast(AppServices.Settings.Settings.DesktopLyric.IsLocked
            ? "桌面歌词已锁定（鼠标穿透）。可按 Ctrl+Alt+L 或右键托盘图标解锁。"
            : "桌面歌词已解锁，可拖动移动位置。");
    }

    private void ProgressTimer_Tick(object? sender, object e)
    {
        var dur = AppServices.Playback.Duration;
        var pos = AppServices.Playback.Position;
        if (dur.TotalSeconds > 0 && !_isUserSeeking)
        {
            BarSeekSlider.Maximum = dur.TotalSeconds;
            BarSeekSlider.Value = Math.Clamp(pos.TotalSeconds, 0, dur.TotalSeconds);
            BarTimeSummaryText.Text = $"· {FormatTime(pos)} / {FormatTime(dur)}";
        }
    }

    private static string FormatTime(TimeSpan ts) =>
        ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");

    private async void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_suppressNavEvent) return;
        if (args.SelectedItemContainer?.Tag is not string tag) return;

        if (tag.StartsWith("playlist:", StringComparison.Ordinal))
        {
            var pid = tag["playlist:".Length..];
            var title = args.SelectedItemContainer.Content?.ToString() ?? "歌单";
            ContentFrame.Navigate(typeof(PlaylistDetailPage), new DetailNavigationArgs
            {
                Kind = "playlist",
                Id = pid,
                Title = title
            });
            return;
        }

        switch (tag)
        {
            case "search": ContentFrame.Navigate(typeof(SearchPage)); break;
            case "recommend": ContentFrame.Navigate(typeof(RecommendPage)); break;
            case "browse": ContentFrame.Navigate(typeof(BrowsePage)); break;
            case "fm": ContentFrame.Navigate(typeof(PersonalFmPage)); break;
            case "library": ContentFrame.Navigate(typeof(LibraryPage)); break;
            case "cloud": ContentFrame.Navigate(typeof(CloudAndHistoryPage), "cloud"); break;
            case "history": ContentFrame.Navigate(typeof(CloudAndHistoryPage), "history"); break;
            case "downloads": ContentFrame.Navigate(typeof(DownloadManagerPage)); break;
            case "liked":
                if (!AppServices.Netease.IsLoggedIn)
                {
                    ShowToast("请先登录网易云账号查看「我喜欢的音乐」。", InfoBarSeverity.Warning);
                    await OpenLoginDialogAsync();
                }
                else
                {
                    if (string.IsNullOrEmpty(AppServices.Netease.LikedSongsPlaylistId))
                        await AppServices.Netease.GetUserPlaylistsAsync();

                    if (!string.IsNullOrEmpty(AppServices.Netease.LikedSongsPlaylistId))
                    {
                        ContentFrame.Navigate(typeof(PlaylistDetailPage), new DetailNavigationArgs
                        {
                            Kind = "playlist",
                            Id = AppServices.Netease.LikedSongsPlaylistId,
                            Title = $"{AppServices.Netease.CurrentUser?.Nickname}喜欢的音乐"
                        });
                    }
                }
                break;
            case "user":
                if (AppServices.Netease.IsLoggedIn)
                    ContentFrame.Navigate(typeof(UserDetailPage));
                else
                    await OpenLoginDialogAsync();
                break;
            case "settings": ContentFrame.Navigate(typeof(SettingsPage)); break;
        }
    }

    public async Task OpenLoginDialogAsync()
    {
        var loginDialog = new LoginDialog { XamlRoot = Content.XamlRoot };
        await loginDialog.ShowAsync();
    }

    private async void CreatePlaylistBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!AppServices.Netease.IsLoggedIn)
        {
            ShowToast("请先登录后再新建歌单。", InfoBarSeverity.Warning);
            return;
        }

        var nameBox = new TextBox { PlaceholderText = "输入新歌单标题..." };
        var privateCheck = new CheckBox { Content = "设为隐私歌单", Margin = new Thickness(0, 10, 0, 0) };
        var panel = new StackPanel();
        panel.Children.Add(nameBox);
        panel.Children.Add(privateCheck);

        var dlg = new ContentDialog
        {
            Title = "新建歌单",
            Content = panel,
            PrimaryButtonText = "创建",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(nameBox.Text))
        {
            var (ok, err) = await AppServices.Netease.CreatePlaylistAsync(nameBox.Text, privateCheck.IsChecked == true);
            ShowToast(ok ? $"已创建歌单「{nameBox.Text.Trim()}」。" : (err ?? "创建失败"),
                ok ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        }
    }

    private async void HeartModeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!AppServices.Netease.IsLoggedIn)
        {
            ShowToast("请先登录网易云账号后开启心动模式。", InfoBarSeverity.Warning);
            return;
        }
        if (string.IsNullOrEmpty(AppServices.Netease.LikedSongsPlaylistId))
            await AppServices.Netease.GetUserPlaylistsAsync();

        var pid = AppServices.Netease.LikedSongsPlaylistId;
        var seed = AppServices.Netease.LikedSongIds.FirstOrDefault() ?? AppServices.Playback.CurrentTrack?.Id;
        if (string.IsNullOrEmpty(pid) || string.IsNullOrEmpty(seed))
        {
            ShowToast("未找到我喜欢的音乐歌单或种子歌曲。", InfoBarSeverity.Warning);
            return;
        }

        ShowToast("正在为你生成心动模式歌单...");
        var tracks = await AppServices.Netease.GetIntelligencePlaylistAsync(pid, seed);
        if (tracks.Count > 0)
        {
            await AppServices.Playback.PlayQueueAsync(tracks, 0);
            ShowToast($"已开启心动模式（{tracks.Count} 首）。", InfoBarSeverity.Success);
        }
        else
        {
            ShowToast("心动模式加载失败。", InfoBarSeverity.Warning);
        }
    }

    private void BackNavBtn_Click(object sender, RoutedEventArgs e)
    {
        if (ContentFrame.CanGoBack) ContentFrame.GoBack();
    }

    private void OpenImmersiveBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_isImmersiveOpen) HideImmersiveOverlay();
        else ShowImmersiveOverlay();
    }

    private async void BarLikeBtn_Click(object sender, RoutedEventArgs e)
    {
        var cur = AppServices.Playback.CurrentTrack;
        if (cur is null) return;
        if (!AppServices.Netease.IsLoggedIn)
        {
            ShowToast("请先登录网易云账号后再收藏红心歌曲。", InfoBarSeverity.Warning);
            return;
        }
        await AppServices.Netease.ToggleLikeSongAsync(cur.Id);
    }

    private void BarModeItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleMenuFlyoutItem { Tag: string tag } && Enum.TryParse<PlaybackMode>(tag, out var mode))
            AppServices.Playback.SetPlaybackMode(mode);
    }

    private void BarPrevBtn_Click(object sender, RoutedEventArgs e) => _ = AppServices.Playback.PreviousAsync();
    private void BarPlayPauseBtn_Click(object sender, RoutedEventArgs e) => AppServices.Playback.TogglePlayPause();
    private void BarNextBtn_Click(object sender, RoutedEventArgs e) => _ = AppServices.Playback.NextAsync();

    private void BarVolumeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (BarVolumeText is not null)
            BarVolumeText.Text = $"{(int)Math.Round(e.NewValue)}";
        UpdateVolumeGlyph(e.NewValue);
        if (_suppressVolumeEvent) return;
        AppServices.Playback.Volume = e.NewValue / 100.0;
    }

    private void DesktopLyricToggle_Click(object sender, RoutedEventArgs e)
    {
        AppServices.Settings.Settings.DesktopLyric.Enabled = DesktopLyricToggle.IsChecked == true;
        AppServices.Settings.NotifyDesktopLyricChanged();
    }

    private void QueueListView_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is TrackItem track)
        {
            int idx = AppServices.Playback.Queue.ToList().FindIndex(t => t.Id == track.Id);
            if (idx >= 0) _ = AppServices.Playback.PlayIndexAsync(idx);
        }
    }

    private void ClearQueueBtn_Click(object sender, RoutedEventArgs e) => AppServices.Playback.ClearQueue();
}
