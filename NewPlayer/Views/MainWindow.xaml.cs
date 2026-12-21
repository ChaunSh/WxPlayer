using System.Numerics;
using System.Runtime.InteropServices;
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
using NewPlayer.AnimatedVisuals;
using NewPlayer.Models;
using NewPlayer.Services;
using Windows.Graphics;
using WinRT.Interop;

namespace NewPlayer.Views;

public sealed partial class MainWindow : Window
{
    private static readonly SolidColorBrush ToastSuccessBrush = new(ColorHelper.FromArgb(255, 46, 189, 110));
    private static readonly SolidColorBrush ToastWarningBrush = new(ColorHelper.FromArgb(255, 230, 162, 60));
    private static readonly SolidColorBrush ToastErrorBrush = new(ColorHelper.FromArgb(255, 229, 72, 77));
    private static readonly SolidColorBrush ToastFallbackInfoBrush = new(ColorHelper.FromArgb(255, 77, 182, 172));

    private readonly DispatcherTimer _progressTimer;
    private readonly List<NavigationViewItem> _dynamicPlaylistNavItems = [];
    private DesktopLyricWindow? _desktopLyricWindow;
    private AppWindow? _appWindow;
    private CompositionScopedBatch? _immersiveAnimBatch;
    private bool _isImmersiveOpen;
    private bool _fullscreenChrome;
    private PlaybackDetailPage? _playerView;
    private readonly PlaybackTimeline _timeline;
    private readonly DispatcherTimer _toastTimer = new();
    private bool _queueDirty = true;
    private bool _windowVisible = true;
    private bool _isRealExit;
    private bool _suppressVolumeEvent;
    private bool _suppressNavEvent;
    private UIElement? _popupKeyRoot;

    public MainWindow()
    {
        AppAccent.Apply(AppServices.Settings.Settings.AccentColor);
        InitializeComponent();

        SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        NavView.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, (_, _) => UpdatePaneLayout());
        UpdatePaneLayout();
        RootLayout.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown), true);
        RootLayout.AddHandler(UIElement.PreviewKeyUpEvent, new KeyEventHandler(OnPreviewKeyUp), true);
        FocusManager.GotFocus += OnAppFocusChanged;
        InstallNavigationIcons();
        _timeline = new PlaybackTimeline(BarSeekSlider, (position, duration) =>
            BarTimeSummaryText.Text = AppServices.Playback.CurrentTrack is null ? "" : $"{position} / {duration}");
        _timeline.AttachBar(PlaybackControlBar, StaticProgressBar);
        // Probing every quality tier is only useful when the menu is about to open.
        QualityBadgeBtn.PointerEntered += (_, _) => PrefetchQualityMenu();
        QualityBadgeBtn.GotFocus += (_, _) => PrefetchQualityMenu();
        _progressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _progressTimer.Tick += (_, _) => UpdateProgress();
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            StatusTeachingTip.IsOpen = false;
        };
        ConfigureAppWindow();
        RootLayout.ActualThemeChanged += (_, _) => ApplyThemeFromSettings();
        VisibilityChanged += (_, args) => SetWindowVisible(args.Visible);
        Closed += (_, _) => Shutdown();
        AppServices.Download.AttachUiDispatcher(DispatcherQueue);
        AppServices.Download.ActiveCountChanged += count => DispatcherQueue.TryEnqueue(() =>
        {
            DownloadsActiveBadge.Value = count;
            DownloadsActiveBadge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        });
        ApplyThemeFromSettings();
        WireServices();
        OnCurrentTrackChanged(AppServices.Playback.CurrentTrack);
        AppServices.Playback.RestorePreview();
        var queueFlyout = (Flyout)QueueBtn.Flyout;
        queueFlyout.Opening += (_, _) => BindBarQueue();
        queueFlyout.Closed += (_, _) =>
        {
            QueueListView.ItemsSource = null;
            _queueDirty = true;
        };

        _suppressVolumeEvent = true;
        BarVolumeSlider.Value = AppServices.Playback.Volume * 100.0;
        BarVolumeText.Text = $"{(int)Math.Round(BarVolumeSlider.Value)}";
        UpdateVolumeGlyph(BarVolumeSlider.Value);
        _suppressVolumeEvent = false;
        UpdateVolumeControlEnabled(AppServices.Playback.IsExclusiveAudioActive);
        UpdatePlaybackModeIcon(AppServices.Playback.Mode);
        RefreshQueueList();
        SyncDesktopLyricWindow();

        ContentFrame.NavigationFailed += (_, args) =>
        {
            args.Handled = true;
            System.Diagnostics.Debug.WriteLine(args.Exception);
            ShowToast("页面加载失败，请稍后重试。", InfoBarSeverity.Error);
        };
        NavView.SelectedItem = NavRecommend;
        ContentFrame.CacheSize = 2;
        ContentFrame.Navigated += (_, args) =>
        {
            BackNavBtn.IsEnabled = ContentFrame.CanGoBack;
            while (ContentFrame.BackStack.Count > 4)
                ContentFrame.BackStack.RemoveAt(0);
            _suppressNavEvent = true;
            try
            {
                NavView.SelectedItem = args.Content switch
                {
                    RecommendPage => NavRecommend,
                    SearchPage => NavSearch,
                    BrowsePage => NavBrowse,
                    PersonalFmPage => NavFm,
                    LibraryPage => NavLibrary,
                    CloudAndHistoryPage => (args.Parameter as string == "cloud" || args.Parameter is DetailNavigationArgs { Kind: "cloud" }) ? NavCloud : NavHistory,
                    DownloadManagerPage => NavDownloads,
                    SettingsPage => NavSettings,
                    PlaylistDetailPage when args.Parameter is DetailNavigationArgs { Kind: "playlist" } liked
                        && liked.Id == AppServices.Netease.LikedSongsPlaylistId => NavLikedMusic,
                    PlaylistDetailPage when args.Parameter is DetailNavigationArgs { Kind: "playlist" } detail =>
                        _dynamicPlaylistNavItems.FirstOrDefault(item => item.Tag as string == $"playlist:{detail.Id}"),
                    _ => null
                };
            }
            finally { _suppressNavEvent = false; }
        };
    }

    private FontIcon CreateFluentIcon(string glyphResourceKey)
    {
        var font = (FontFamily)Application.Current.Resources["FluentIcons"];
        var glyph = (string)Application.Current.Resources[glyphResourceKey];
        return new FontIcon { FontFamily = font, Glyph = glyph };
    }

    private static string GetFluentGlyph(string key) => (string)Application.Current.Resources[key];

    private void InstallNavigationIcons()
    {
        if (!Motion.Enabled) return;
        static AnimatedIcon Install(NavigationViewItem item, IAnimatedVisualSource2 source)
        {
            var icon = new AnimatedIcon { Source = source };
            void Tint()
            {
                var color = item.ActualTheme == ElementTheme.Dark ? Colors.White : ColorHelper.FromArgb(255, 32, 32, 32);
                source.SetColorProperty("Color_000000", color);
            }
            Tint();
            item.ActualThemeChanged += (_, _) => Tint();
            item.Icon = icon;
            return icon;
        }
        Install(NavSearch, new SearchAnimatedIcon());
        Install(NavRecommend, new RecommendAnimatedIcon());
        Install(NavBrowse, new BrowseAnimatedIcon());
        Install(NavFm, new PersonalStationAnimatedIcon());
        Install(NavLibrary, new LibraryAnimatedIcon());
        Install(NavCloud, new CloudDriveAnimatedIcon());
        Install(NavHistory, new HistoryAnimatedIcon());
        Install(NavLikedMusic, new LikeAnimatedIcon());
        Install(NavSettings, new SettingsAnimatedIcon());
    }

    private void BackNavBtn_Click(object sender, RoutedEventArgs e) => GoBack();

    private bool GoBack()
    {
        if (_isImmersiveOpen) HideImmersiveOverlay();
        else if (ContentFrame.CanGoBack) ContentFrame.GoBack();
        else return false;
        return true;
    }

    // Flyouts and dialogs can have a separate XAML event route. Listen on the
    // active popup only, and never take Space from other windows or applications.
    private void OnAppFocusChanged(object? sender, FocusManagerGotFocusEventArgs e)
    {
        UIElement? popup = null;
        if (e.NewFocusedElement is UIElement focused && RootLayout.XamlRoot is { } root &&
            focused.XamlRoot == root)
        {
            var popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(root);
            if (popups.Count > 0)
            {
                for (DependencyObject? item = focused; item is not null && item != RootLayout;
                     item = VisualTreeHelper.GetParent(item))
                {
                    if (item is not UIElement element || !popups.Any(p => p.Child == element)) continue;
                    popup = element;
                    break;
                }
            }
        }
        if (_popupKeyRoot == popup) return;
        DetachPopupKeys();
        if (popup is null) return;
        _popupKeyRoot = popup;
        popup.PreviewKeyDown += OnPreviewKeyDown;
        popup.PreviewKeyUp += OnPreviewKeyUp;
    }

    private void DetachPopupKeys()
    {
        if (_popupKeyRoot is not { } popup) return;
        popup.PreviewKeyDown -= OnPreviewKeyDown;
        popup.PreviewKeyUp -= OnPreviewKeyUp;
        _popupKeyRoot = null;
    }

    private bool IsEditingText(KeyRoutedEventArgs e)
    {
        // AutoSuggestBox and editable combo boxes can focus a child of their template.
        var focused = RootLayout.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) : null;
        for (var node = (focused ?? e.OriginalSource) as UIElement; node is not null;
             node = VisualTreeHelper.GetParent(node) as UIElement)
        {
            if (node is TextBox text) return !text.IsReadOnly;
            if (node is RichEditBox richText) return !richText.IsReadOnly;
            if (node is PasswordBox or AutoSuggestBox or NumberBox or ComboBox { IsEditable: true })
                return true;
        }
        return false;
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Space)
        {
            if (e.Handled || IsEditingText(e)) return;
            // Consume both edges so the focused button won't activate again on release.
            e.Handled = true;
            if (!e.KeyStatus.WasKeyDown) AppServices.Playback.TogglePlayPause();
        }
        else if (e.Key == Windows.System.VirtualKey.Left && e.KeyStatus.IsMenuKeyDown &&
                 !e.KeyStatus.WasKeyDown)
        {
            e.Handled = GoBack();
        }
    }

    private void OnPreviewKeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Space && !IsEditingText(e)) e.Handled = true;
    }

    private void PlaybackControlBar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;
        BarCoverFrame.Width = BarCoverFrame.Height = width < 520 ? 44 : 60;
        DesktopLyricToggle.Visibility = width >= 610 ? Visibility.Visible : Visibility.Collapsed;
        BarLikeBtn.Visibility = width >= 520 ? Visibility.Visible : Visibility.Collapsed;
        BarModeBtn.Visibility = width >= 460 ? Visibility.Visible : Visibility.Collapsed;
        BarVolumeBtn.Visibility = width >= 390 ? Visibility.Visible : Visibility.Collapsed;
        BarQueuePanel.Width = Math.Clamp(width - 68, 234, 360);
        UpdateQuality();
    }

    public bool IsContentVisible => !_isRealExit && _windowVisible && !_isImmersiveOpen;

    private void SetWindowVisible(bool visible)
    {
        if (_isRealExit || visible == _windowVisible) return;
        _windowVisible = visible;
        (ContentFrame.Content as BrowsePage)?.UpdateRotation();
        _playerView?.SetOverlayVisible(visible && _isImmersiveOpen);
        SyncProgress();
        if (!visible)
            TrimIdleResources(trimWorkingSet: false);
    }

    private void UpdateProgress()
    {
        if (_isImmersiveOpen) _playerView?.UpdateProgress();
        else _timeline.Update();
    }

    private void SyncProgress()
    {
        if (_isRealExit) return;
        if (_windowVisible) UpdateProgress();
        if (_windowVisible && AppServices.Playback.IsPlaying) _progressTimer.Start();
        else _progressTimer.Stop();
    }

    private void ConfigureAppWindow()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        var work = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary).WorkArea;
        _appWindow.Resize(new SizeInt32(Math.Min(1320, work.Width), Math.Min(840, work.Height)));
        _appWindow.Changed += (_, e) =>
        {
            if (e.DidVisibilityChange || e.DidSizeChange || e.DidPresenterChange)
                SetWindowVisible(_appWindow.IsVisible &&
                    _appWindow.Presenter is not OverlappedPresenter { State: OverlappedPresenterState.Minimized });
            if (e.DidPresenterChange) SyncFullscreenChrome();
            if (_fullscreenChrome && (e.DidSizeChange || e.DidPresenterChange))
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, FitFullscreenContent);
        };

        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        if (File.Exists(icoPath))
            _appWindow.SetIcon(icoPath);
        SparsePackageService.ApplyWindowShellProperties(hwnd, icoPath);

        _appWindow.Closing += (_, args) =>
        {
            if (!_isRealExit && AppServices.Settings.Settings.MinimizeToTrayOnClose)
            {
                args.Cancel = true;
                _appWindow.Hide();
                TrimIdleResources(trimWorkingSet: true);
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
        AppServices.Tray.Attach(hwnd, icoPath, AppServices.Settings.Settings.EnableGlobalHotkeys, AppServices.Settings.Settings.Hotkeys);
        AppServices.Badge.IsEnabled = AppServices.Settings.Settings.EnableTaskbarBadge;
        _ = SparsePackageService.EnsureRegisteredAsync();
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
        AppServices.Playback.PlaybackRequestChanged += () => DispatcherQueue.TryEnqueue(UpdatePlayPauseGlyph);
        AppServices.Playback.PlaybackStateChanged += _ => DispatcherQueue.TryEnqueue(RefreshPlayback);
        AppServices.Playback.BufferingStateChanged += _ => DispatcherQueue.TryEnqueue(RefreshPlayback);
        AppServices.Playback.CoverReady += _ => DispatcherQueue.TryEnqueue(() => ApplyCoverToBar(AppServices.Playback.CurrentCoverLocalPath));
        AppServices.Playback.QualityChanged += () => DispatcherQueue.TryEnqueue(UpdateQuality);
        AppServices.Playback.SeekCompleted += () => DispatcherQueue.TryEnqueue(SyncProgress);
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
        AppServices.Playback.ExclusiveAudioStateChanged += exclusive => DispatcherQueue.TryEnqueue(() =>
            UpdateVolumeControlEnabled(exclusive));
        AppServices.Playback.PlaybackStatusMessage += msg => DispatcherQueue.TryEnqueue(() => ShowToast(msg, InfoBarSeverity.Warning));

        AppServices.Settings.SettingsChanged += () => DispatcherQueue.TryEnqueue(() =>
        {
            ApplyThemeFromSettings();
            AppServices.Tray.ApplyHotkeys(AppServices.Settings.Settings.EnableGlobalHotkeys, AppServices.Settings.Settings.Hotkeys);
            AppServices.Badge.IsEnabled = AppServices.Settings.Settings.EnableTaskbarBadge;
            UpdateAppBadge();
        });
        AppServices.Settings.DesktopLyricSettingsChanged += () => DispatcherQueue.TryEnqueue(SyncDesktopLyricWindow);

    }

    private void EnsurePlayer()
    {
        if (_playerView is not null) return;
        _playerView = new PlaybackDetailPage();
        ImmersiveOverlay.Children.Add(_playerView);
        _playerView.CollapseRequested += HideImmersiveOverlay;

    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    public void RestoreMainWindow()
    {
        _appWindow?.Show();
        if (_appWindow?.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        Activate();
        SetForegroundWindow(WindowNative.GetWindowHandle(this));
    }

    public void ExitApp()
    {
        Shutdown();
        Close();
        Application.Current.Exit();
    }

    private void Shutdown()
    {
        if (_isRealExit) return;
        _isRealExit = true;
        FocusManager.GotFocus -= OnAppFocusChanged;
        DetachPopupKeys();
        _playerView?.SetOverlayVisible(false);
        _playerView?.Release();
        _progressTimer.Stop();
        _toastTimer.Stop();
        _desktopLyricWindow?.DestroyForAppExit();
        _desktopLyricWindow = null;
        AppServices.Tray.Dispose();
        AppServices.Badge.Dispose();
        AppServices.Uploads.Stop();
        AppServices.Download.FlushHistory();
        AppServices.Playback.Dispose();
        SparsePackageService.RunDeferredUpgradeOnExit();
    }

    public void ShowToast(string message, InfoBarSeverity severity = InfoBarSeverity.Informational, bool autoClose = true, string? title = null)
    {
        if (_isRealExit) return;
        var (tipTitle, tipSubtitle) = ResolveToastTitleAndSubtitle(message, severity, title);
        var (glyph, accentBrush) = ResolveToastVisual(severity);

        StatusTeachingTip.Title = tipTitle;
        StatusTeachingTip.Subtitle = tipSubtitle;
        StatusTeachingTip.IconSource = new FontIconSource
        {
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            Glyph = glyph,
            Foreground = accentBrush
        };
        StatusTipProgress.Background = accentBrush;
        StatusTeachingTip.IsOpen = true;

        _toastTimer.Stop();
        var progress = ElementCompositionPreview.GetElementVisual(StatusTipProgress);
        progress.StopAnimation("Scale.X");
        progress.Scale = Vector3.One;
        if (!autoClose)
        {
            StatusTipProgress.Visibility = Visibility.Collapsed;
            return;
        }
        int sec = Math.Clamp(AppServices.Settings.Settings.InfoBarDurationSeconds, 1, 10);
        _toastTimer.Interval = TimeSpan.FromSeconds(sec);
        StatusTipProgress.Visibility = Visibility.Visible;
        // The compositor draws the countdown. The UI thread only wakes to dismiss it.
        using var linear = progress.Compositor.CreateLinearEasingFunction();
        using var countdown = progress.Compositor.CreateScalarKeyFrameAnimation();
        countdown.Duration = _toastTimer.Interval;
        countdown.InsertKeyFrame(0, 1);
        countdown.InsertKeyFrame(1, 0, linear);
        progress.StartAnimation("Scale.X", countdown);
        _toastTimer.Start();
    }

    private static (string Title, string Subtitle) ResolveToastTitleAndSubtitle(
        string message, InfoBarSeverity severity, string? explicitTitle)
    {
        string text = message?.Trim() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(explicitTitle))
            return (explicitTitle.Trim(), text);

        int colonIdx = text.IndexOf('：');
        if (colonIdx > 0 && colonIdx <= 14 && colonIdx < text.Length - 1)
        {
            string head = text[..colonIdx].Trim();
            string body = text[(colonIdx + 1)..].Trim();
            if (head.Length > 0 && body.Length > 0 && !head.AsSpan().ContainsAny("。！？，；"))
                return (head, body);
        }

        if (text.Contains(" · ", StringComparison.Ordinal))
            return ("音质切换提示", text);

        string defaultTitle = severity switch
        {
            InfoBarSeverity.Success => "操作成功",
            InfoBarSeverity.Warning => "提示",
            InfoBarSeverity.Error => "发生错误",
            _ => "通知"
        };
        return (defaultTitle, text);
    }

    private static (string Glyph, Brush Brush) ResolveToastVisual(InfoBarSeverity severity) => severity switch
    {
        InfoBarSeverity.Success => ("\uE73E", ToastSuccessBrush),
        InfoBarSeverity.Warning => ("\uE7BA", ToastWarningBrush),
        InfoBarSeverity.Error => ("\uEA39", ToastErrorBrush),
        _ => ("\uE946", Application.Current.Resources["AccentFillColorDefaultBrush"] as Brush ?? ToastFallbackInfoBrush)
    };

    public void ShowUnhandledException(string? message, Exception? ex)
    {
        if (_isRealExit) return;
        string detail = !string.IsNullOrWhiteSpace(ex?.Message)
            ? $"{ex.GetType().Name}: {ex.Message}"
            : (!string.IsNullOrWhiteSpace(message) ? message : "发生未捕获的未知异常");
        void Show() => ShowToast(detail, InfoBarSeverity.Error, autoClose: false, title: "未捕获异常");
        if (DispatcherQueue.HasThreadAccess) Show();
        else DispatcherQueue.TryEnqueue(Show);
    }

    private void StatusTeachingTip_Closed(TeachingTip sender, TeachingTipClosedEventArgs args)
    {
        _toastTimer.Stop();
        ElementCompositionPreview.GetElementVisual(StatusTipProgress).StopAnimation("Scale.X");
    }

    private void ReturnToContent()
    {
        if (_isImmersiveOpen) HideImmersiveOverlay();
        if (QueueBtn.Flyout.IsOpen) QueueBtn.Flyout.Hide();
        if (QualityTeachingTip.IsOpen) QualityTeachingTip.IsOpen = false;
    }

    public void NavigateToDetail(DetailNavigationArgs args)
    {
        ReturnToContent();
        ContentFrame.Navigate(typeof(PlaylistDetailPage), args);
    }

    public void NavigateToUser(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId)) return;
        ReturnToContent();
        ContentFrame.Navigate(typeof(UserDetailPage), userId);
    }

    public void NavigateToArtist(string artistId)
    {
        ReturnToContent();
        if (!string.IsNullOrWhiteSpace(artistId))
            ContentFrame.Navigate(typeof(ArtistDetailPage), artistId);
    }

    public void NavigateToArtist(ArtistNavigationArgs args)
    {
        ReturnToContent();
        if (!string.IsNullOrWhiteSpace(args.ArtistId))
            ContentFrame.Navigate(typeof(ArtistDetailPage), args);
    }

    public void NavigateToSettings(string? section = null)
    {
        _suppressNavEvent = true;
        NavView.SelectedItem = NavSettings;
        _suppressNavEvent = false;
        ContentFrame.Navigate(typeof(SettingsPage), section);
    }

    public void ResetDesktopLyricPosition() => _desktopLyricWindow?.ResetWindowPosition();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(nint hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize);

    private void TrimIdleResources(bool trimWorkingSet)
    {
        if (_isRealExit) return;
        // A minimized immersive page is still open, but its media can be recreated on restore.
        _playerView?.ReleaseStaleMedia(force: true);
        if (!QueueBtn.Flyout.IsOpen)
        {
            QueueListView.ItemsSource = null;
            _queueDirty = true;
        }
        AppServices.Netease.ClearTransientCaches(expiredOnly: true);
        if (trimWorkingSet)
        {
            _desktopLyricWindow?.TrimResources();
            try
            {
                GC.Collect(1, GCCollectionMode.Optimized, blocking: false);
                using var proc = System.Diagnostics.Process.GetCurrentProcess();
                SetProcessWorkingSetSize(proc.Handle, -1, -1);
            }
            catch { }
        }
    }

    public (double BeforeMb, double AfterMb) ReleaseUnusedMemory()
    {
        using var proc = System.Diagnostics.Process.GetCurrentProcess();
        proc.Refresh();
        double beforeMb = proc.WorkingSet64 / (1024.0 * 1024.0);

        // Evict cached inactive pages and navigation history while keeping current page & playback alive.
        ContentFrame.BackStack.Clear();
        BackNavBtn.IsEnabled = false;
        int prevCache = ContentFrame.CacheSize;
        ContentFrame.CacheSize = 0;
        ContentFrame.CacheSize = prevCache;

        if (!_isImmersiveOpen)
            _playerView?.ReleaseStaleMedia(force: true);

        if (!QueueBtn.Flyout.IsOpen)
        {
            QueueListView.ItemsSource = null;
            _queueDirty = true;
        }

        AppServices.Netease.ClearTransientCaches(expiredOnly: false);
        AppServices.Artists.ClearCache();
        _desktopLyricWindow?.TrimResources();

        System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
            System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

        try { SetProcessWorkingSetSize(proc.Handle, -1, -1); } catch { }

        proc.Refresh();
        double afterMb = proc.WorkingSet64 / (1024.0 * 1024.0);
        return (beforeMb, afterMb);
    }

    public void ToggleFullscreenWindow()
    {
        if (_appWindow is null) return;
        _appWindow.SetPresenter(_appWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen
            ? AppWindowPresenterKind.Default
            : AppWindowPresenterKind.FullScreen);
        SyncFullscreenChrome();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, uint attribute, ref uint value, uint size);

    private void SyncFullscreenChrome()
    {
        if (_appWindow is null) return;
        bool fullscreen = _appWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;
        _playerView?.SetFullscreen(fullscreen);
        if (_fullscreenChrome == fullscreen) return;
        _fullscreenChrome = fullscreen;
        TitleBarPanel.Visibility = fullscreen ? Visibility.Collapsed : Visibility.Visible;
        if (!fullscreen) SetTitleBar(_isImmersiveOpen ? null : AppTitleBar);
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            const uint DwmBorderColor = 34;
            uint color = fullscreen ? 0xFFFFFFFEu : 0xFFFFFFFFu; // DWMWA_COLOR_NONE / DEFAULT
            _ = DwmSetWindowAttribute(WindowNative.GetWindowHandle(this), DwmBorderColor, ref color, sizeof(uint));
        }
        if (!fullscreen) ApplyThemeFromSettings();
    }

    private void FitFullscreenContent()
    {
        if (_isRealExit || _appWindow?.Presenter.Kind != AppWindowPresenterKind.FullScreen) return;
        FullscreenClient.FillTopInset(WindowNative.GetWindowHandle(this), _appWindow.ClientSize);
    }

    private void ShowImmersiveOverlay()
    {
        if (_isImmersiveOpen) return;
        if (QualityTeachingTip.IsOpen) QualityTeachingTip.IsOpen = false;
        EnsurePlayer();
        _isImmersiveOpen = true;
        (ContentFrame.Content as BrowsePage)?.UpdateRotation();
        NavView.IsHitTestVisible = false;
        SetTitleBar(null);
        ApplyThemeFromSettings();
        _immersiveAnimBatch?.Dispose();
        _immersiveAnimBatch = null;

        ImmersiveOverlay.Visibility = Visibility.Visible;
        ImmersiveOverlay.IsHitTestVisible = true;
        _playerView!.SetOverlayVisible(true);
        _playerView.SetFullscreen(_appWindow?.Presenter.Kind == AppWindowPresenterKind.FullScreen);
        // Reopening during slide-out must not inherit its offset or partial opacity,
        // even when system animations have just been switched off.
        ElementCompositionPreview.SetIsTranslationEnabled(ImmersiveOverlay, true);
        var visual = ElementCompositionPreview.GetElementVisual(ImmersiveOverlay);
        visual.StopAnimation("Translation");
        visual.StopAnimation("Opacity");
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        visual.Opacity = 1;
        if (!Motion.Enabled) return;

        var compositor = visual.Compositor;
        float slideFrom = (float)(RootLayout.ActualHeight > 100 ? RootLayout.ActualHeight : 840);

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
        (ContentFrame.Content as BrowsePage)?.UpdateRotation();
        NavView.IsHitTestVisible = true;
        if (_appWindow?.Presenter.Kind == AppWindowPresenterKind.FullScreen) ToggleFullscreenWindow();
        SetTitleBar(AppTitleBar);
        ApplyThemeFromSettings();
        _playerView?.SetOverlayVisible(false);
        _timeline.Reset();
        _immersiveAnimBatch?.Dispose();
        _immersiveAnimBatch = null;

        ImmersiveOverlay.IsHitTestVisible = false;
        if (!Motion.Enabled)
        {
            ImmersiveOverlay.Visibility = Visibility.Collapsed;
            _playerView?.ReleaseStaleMedia(force: true);
            return;
        }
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
                if (!_isImmersiveOpen && _immersiveAnimBatch == batch)
                {
                    ImmersiveOverlay.Visibility = Visibility.Collapsed;
                    _playerView?.ReleaseStaleMedia(force: true);
                    visual.Properties.InsertVector3("Translation", Vector3.Zero);
                    visual.Opacity = 1f;
                }
            });
        };
        batch.End();
    }

    private void ApplyThemeFromSettings()
    {
        AppAccent.Apply(AppServices.Settings.Settings.AccentColor);
        var theme = AppServices.Settings.Settings.Theme switch
        {
            "Light" => ElementTheme.Light,
            "Dark" => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        RootLayout.RequestedTheme = theme;

        if (_appWindow is not null && AppWindowTitleBar.IsCustomizationSupported())
        {
            bool isDark = _isImmersiveOpen || theme == ElementTheme.Dark || (theme == ElementTheme.Default && RootLayout.ActualTheme == ElementTheme.Dark);
            _appWindow.TitleBar.ButtonForegroundColor = isDark ? Colors.White : Colors.Black;
            _appWindow.TitleBar.ButtonInactiveForegroundColor = isDark
                ? Windows.UI.Color.FromArgb(140, 255, 255, 255)
                : Windows.UI.Color.FromArgb(140, 0, 0, 0);
        }

        RefreshLikeIcon();
    }

    private async void ProfileButton_Click(object sender, RoutedEventArgs e)
    {
        if (!AppServices.Netease.IsLoggedIn) { await OpenLoginDialogAsync(); return; }
        if (ContentFrame.Content is UserDetailPage { IsSelf: true }) return;
        ContentFrame.Navigate(typeof(UserDetailPage));
    }

    private void UpdatePaneLayout()
    {
        bool expanded = NavView.IsPaneOpen;
        PlaylistHeaderContent.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        if (expanded) PlaylistHeader.Icon = null;
        else PlaylistHeader.Icon ??= CreateFluentIcon("FluentFontIconAdd");
        ProfileName.Visibility = expanded && AppServices.Netease.IsLoggedIn
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshUserProfileUi()
    {
        var user = AppServices.Netease.IsLoggedIn ? AppServices.Netease.CurrentUser : null;
        ProfileName.Text = user?.Nickname ?? "";
        UpdatePaneLayout();
        var label = user?.Nickname ?? "扫码登录";
        ToolTipService.SetToolTip(ProfileButton, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ProfileButton, label);
        ProfileFallback.Text = user is null ? "登录" : "我的";
        ProfileFallback.Visibility = Visibility.Visible;
        AvatarCircle.Visibility = Visibility.Collapsed;
        AvatarBrush.ImageSource = null;
        if (string.IsNullOrWhiteSpace(user?.AvatarUrl)) return;
        var image = new BitmapImage { DecodePixelWidth = 64 };
        image.ImageOpened += (_, _) =>
        {
            if (AvatarBrush.ImageSource != image) return;
            ProfileFallback.Visibility = Visibility.Collapsed;
            AvatarCircle.Visibility = Visibility.Visible;
        };
        AvatarBrush.ImageSource = image;
        image.UriSource = new Uri(ImageUrlHelper.Resize(user.AvatarUrl, 64));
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

    private void UpdatePlayPauseGlyph()
    {
        var glyph = GetFluentGlyph(AppServices.Playback.PlayRequested ? "FluentFontIconPause" : "FluentFontIconPlayFilled");
        if (BarPlayPauseIcon.Glyph != glyph && !_isImmersiveOpen && _windowVisible)
            Motion.Scale(BarPlayPauseIcon, 1, 260, 0.72f);
        BarPlayPauseIcon.Glyph = glyph;
        RefreshPlayback();
    }

    private void RefreshPlayback()
    {
        UpdateAppBadge();
        SyncProgress();
    }

    private void UpdateAppBadge()
    {
        if (_isRealExit) return;
        var pb = AppServices.Playback;
        AppBadgePlaybackState state;
        if (pb.CurrentTrack is null)
            state = AppBadgePlaybackState.None;
        else if (pb.IsBuffering)
            state = AppBadgePlaybackState.Buffering;
        else if (pb.IsPlaying)
            state = AppBadgePlaybackState.Playing;
        else
            state = AppBadgePlaybackState.Paused;
        AppServices.Badge.UpdateState(state);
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
        if (QualityTeachingTip.IsOpen) QualityTeachingTip.IsOpen = false;
        _timeline.Reset();
        BarTitleText.Text = track?.Name ?? "未在播放";
        BarArtistText.Track = BarAlbumText.Track = track;
        UpdateAppBadge();
        ApplyCoverToBar(AppServices.Playback.CurrentCoverLocalPath);
        UpdateQuality();
        RefreshLikeIcon();
        if (QueueBtn.Flyout.IsOpen) BindBarQueue(scrollToCurrentLeading: false);
    }

    private void QualityTeachingTipList_Loaded(object sender, RoutedEventArgs e)
    {
        // WinUI moves the template into a Popup. Both grids can retain the theme's
        // minimum width after leaving the TeachingTip's local resource scope.
        for (DependencyObject? node = (DependencyObject)sender; node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is not Grid { Name: "TailOcclusionGrid" } tail) continue;
            tail.MinWidth = 0;
            if (VisualTreeHelper.GetParent(tail) is Grid root) root.MinWidth = 0;
            break;
        }
    }

    private static void PrefetchQualityMenu()
    {
        if (AppServices.Playback.CurrentTrack is { } track)
            AppServices.Netease.PrefetchSongQualityReport(track.Id, track.DurationMs);
    }

    private async void QualityBadgeBtn_Click(object sender, RoutedEventArgs e)
    {
        if (QualityTeachingTip.IsOpen)
        {
            QualityTeachingTip.IsOpen = false;
            return;
        }

        var track = AppServices.Playback.CurrentTrack;
        if (track is null) return;

        QualityBadgeBtn.IsEnabled = false;
        SongQualityReport report;
        try
        {
            report = await AppServices.Netease.GetSongQualityReportAsync(track.Id, track.DurationMs);
        }
        finally
        {
            QualityBadgeBtn.IsEnabled = true;
        }

        if (track != AppServices.Playback.CurrentTrack) return;
        string? actualLevel = AppServices.Playback.CurrentActualLevel;

        QualityTeachingTipList.Children.Clear();

        foreach (var (tag, name, _) in AudioQualityHelper.AllOptions)
        {
            // Omit tiers that do not exist for this song (unless currently playing).
            if (!report.CatalogLevels.Contains(tag) && !string.Equals(actualLevel, tag, StringComparison.OrdinalIgnoreCase))
                continue;

            bool isCurrent = string.Equals(actualLevel, tag, StringComparison.OrdinalIgnoreCase);
            report.TierResults.TryGetValue(tag, out var probe);
            bool showResult = !track.IsCloudTrack && !isCurrent && probe is not null &&
                              probe.State != QualityState.Matched;
            bool trialOnly = showResult && probe?.State == QualityState.Trial;
            bool playable = !trialOnly;

            var rowGrid = new Grid { ColumnSpacing = 8 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            if (showResult) rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var checkIcon = new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = isCurrent ? Visibility.Visible : Visibility.Collapsed
            };
            Grid.SetColumn(checkIcon, 0);
            rowGrid.Children.Add(checkIcon);

            var nameText = new TextBlock
            {
                Text = name,
                FontSize = 13.5,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(nameText, 1);
            rowGrid.Children.Add(nameText);

            string? tip = null;
            if (showResult && probe is not null)
            {
                string badgeLabel = probe.Description;
                if (!trialOnly && !probe.CanSwitch) badgeLabel += " · 重试";
                tip = trialOnly ? "本次仅返回试听片段" : "单独请求该音质，匹配后才切换播放";
                var lockedBadge = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(1),
                    BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(180, 212, 175, 55)),
                    Background = new SolidColorBrush(Windows.UI.Color.FromArgb(36, 212, 175, 55)),
                    Padding = new Thickness(6, 1, 6, 1),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = badgeLabel,
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 10.5,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(230, 229, 193, 88))
                    }
                };
                Grid.SetColumn(lockedBadge, 2);
                rowGrid.Children.Add(lockedBadge);
            }

            string chosenTag = tag;
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 6, 8, 6),
                IsEnabled = playable,
                Opacity = playable ? 1.0 : 0.52,
                Content = rowGrid
            };
            if (!string.IsNullOrEmpty(tip))
                ToolTipService.SetToolTip(btn, tip);
            if (playable)
            {
                btn.Click += (_, _) =>
                {
                    QualityTeachingTip.IsOpen = false;
                    if (track != AppServices.Playback.CurrentTrack) return;
                    _ = AppServices.Playback.ReloadCurrentWithQualityAsync(chosenTag);
                };
            }
            QualityTeachingTipList.Children.Add(btn);
        }

        QualityTeachingTip.IsOpen = true;
    }

    private void UpdateQuality()
    {
        var quality = AppServices.Playback.CurrentQualityLabel;
        QualityBadgeBtn.Visibility = quality is not null && PlaybackControlBar.ActualWidth >= 720
            ? Visibility.Visible : Visibility.Collapsed;
        QualityBadgeText.Text = quality ?? "";
        ToolTipService.SetToolTip(QualityBadgeBtn, AppServices.Playback.CurrentQualityFullName ?? quality);
    }

    private void ApplyCoverToBar(string? localPath)
    {
        var uri = new Uri(localPath ?? ImageUrlHelper.PlaceholderUri);
        if ((BarCoverImage.Source as BitmapImage)?.UriSource == uri) return;
        BarCoverImage.Source = new BitmapImage { DecodePixelWidth = 120, UriSource = uri };
        if (localPath is not null && _windowVisible && !_isImmersiveOpen) Motion.FadeIn(BarCoverImage);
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
        _queueDirty = true;
        if (QueueBtn.Flyout.IsOpen) BindBarQueue(scrollToCurrentLeading: false);
        else QueueListView.ItemsSource = null;
    }

    private void BindBarQueue(bool scrollToCurrentLeading = true)
    {
        var playback = AppServices.Playback;
        if (_queueDirty)
        {
            ClearBarQueueButton.IsEnabled = playback.Queue.Count > 0;
            LocateCurrentQueueBtn.IsEnabled = playback.CurrentTrack is not null;
            QueueHeaderText.Text = playback.Queue.Count == 0 ? "队列为空" : $"播放队列 ({playback.Queue.Count})";
            QueueListView.ItemsSource = null;
            QueueListView.ItemsSource = playback.Queue;
            _queueDirty = false;
        }
        LocateCurrentQueueBtn.IsEnabled = playback.CurrentTrack is not null;
        BarQueuePanel.Height = Math.Clamp(RootLayout.ActualHeight - 166, 140, 440);
        QueueListView.SelectedIndex = playback.CurrentIndex;
        if (scrollToCurrentLeading && playback.CurrentTrack is { } current)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!QueueBtn.Flyout.IsOpen) return;
                QueueListView.UpdateLayout();
                QueueListView.ScrollIntoView(current, ScrollIntoViewAlignment.Leading);
            });
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject? root)
    {
        if (root is null) return null;
        if (root is ScrollViewer sv) return sv;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (FindScrollViewer(VisualTreeHelper.GetChild(root, i)) is { } found) return found;
        return null;
    }

    private void LocateCurrentQueueBtn_Click(object sender, RoutedEventArgs e)
    {
        var playback = AppServices.Playback;
        var current = playback.CurrentTrack;
        int idx = playback.CurrentIndex;
        if (current is null || idx < 0) return;

        QueueListView.UpdateLayout();
        var sv = FindScrollViewer(QueueListView);
        bool alreadyAtTop = false;
        if (sv is not null && QueueListView.ContainerFromIndex(idx) is FrameworkElement container)
        {
            var pt = container.TransformToVisual(sv).TransformPoint(new Windows.Foundation.Point(0, 0));
            bool atLeading = pt.Y >= -6 && pt.Y <= 14;
            bool atBottomClamp = sv.ScrollableHeight > 0 && (sv.ScrollableHeight - sv.VerticalOffset) <= 4 &&
                                 pt.Y >= -6 && pt.Y < sv.ViewportHeight;
            bool noScrollNeeded = sv.ScrollableHeight <= 1 && pt.Y >= -6;
            alreadyAtTop = atLeading || atBottomClamp || noScrollNeeded;
        }

        if (!alreadyAtTop)
        {
            QueueListView.ScrollIntoView(current, ScrollIntoViewAlignment.Leading);
            return;
        }

        var src = current.Source;
        if (src is not { CanJump: true })
        {
            string reason = src?.Kind switch
            {
                "fm" => "当前歌曲来自私人 FM，无对应歌单可跳转。",
                "intelligence" => "当前歌曲来自心动模式，无对应歌单可跳转。",
                _ => "当前歌曲暂无可跳转的来源歌单。"
            };
            ShowToast(reason, InfoBarSeverity.Informational);
            return;
        }

        if (QueueBtn.Flyout.IsOpen) QueueBtn.Flyout.Hide();

        switch (src.Kind)
        {
            case "artist-hot":
            case "artist-all":
                NavigateToArtist(new ArtistNavigationArgs
                {
                    ArtistId = src.Id,
                    InitialTab = src.Kind == "artist-all" ? "all-songs" : "hot-songs",
                    FocusTrackId = current.Id
                });
                break;
            case "cloud":
                ReturnToContent();
                ContentFrame.Navigate(typeof(CloudAndHistoryPage), new DetailNavigationArgs
                {
                    Kind = "cloud",
                    FocusTrackId = current.Id
                });
                break;
            default:
                NavigateToDetail(new DetailNavigationArgs
                {
                    Kind = src.Kind,
                    Id = src.Id,
                    Title = src.Title,
                    CoverUrl = src.CoverUrl,
                    Subtitle = src.Subtitle,
                    FocusTrackId = current.Id
                });
                break;
        }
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
            case "settings": ContentFrame.Navigate(typeof(SettingsPage)); break;
        }
    }

    public async Task OpenLoginDialogAsync()
    {
        var loginDialog = new LoginDialog { XamlRoot = Content.XamlRoot };
        await loginDialog.ShowAsync();
    }

    private async void NavView_ItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer != PlaylistHeader) return;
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
            var intelSrc = new PlaybackSourceInfo { Kind = "intelligence", Title = "心动模式" };
            foreach (var t in tracks) t.Source = intelSrc;
            await AppServices.Playback.PlayQueueAsync(tracks, 0);
            ShowToast($"已开启心动模式（{tracks.Count} 首）。", InfoBarSeverity.Success);
        }
        else
        {
            ShowToast("心动模式加载失败。", InfoBarSeverity.Warning);
        }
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

    private void UpdateVolumeControlEnabled(bool exclusive)
    {
        BarVolumeBtn.IsEnabled = !exclusive;
        BarVolumeSlider.IsEnabled = !exclusive;
        ToolTipService.SetToolTip(BarVolumeBtn, exclusive ? "音频直通（独占）模式下已禁用应用内音量调节" : "音量");
    }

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
            int idx = AppServices.Playback.IndexOf(track);
            if (idx >= 0) _ = AppServices.Playback.PlayIndexAsync(idx);
        }
    }

    private void ClearQueueBtn_Click(object sender, RoutedEventArgs e) => AppServices.Playback.ClearQueue();
}
