using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using BlueFire.Toolkit.WinUI3;
using BlueFire.Toolkit.WinUI3.SystemBackdrops;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using NewPlayer.Models;
using NewPlayer.Services;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using Windows.UI.Text;
using WinRT.Interop;

namespace NewPlayer.Controls;

/// <summary>
/// Crash-proof, thread-safe HotLyric desktop lyric window (exact HotLyric Hide/Show lifecycle):
/// - Inherits BlueFire.Toolkit.WinUI3.WindowEx with TransparentBackdrop (no conflicting DesktopWindowTarget)
/// - UI-thread Composition Opacity + Scale implicit animation (0.27s) on both hover Acrylic plate & titlebar
/// - 8-direction HotLyricResizePanel + pointer drag-move/resize with native Windows resize cursors
/// - Reliable click-through lock via WS_EX_LAYERED | WS_EX_TRANSPARENT
/// - HideWindow()/ShowWindow() lifecycle (never destroys CanvasAnimatedControl on toggle; pauses cleanly)
/// - All Win2D CanvasCachedGeometry objects are strictly owned by the Draw thread (zero cross-thread disposal)
/// </summary>
public sealed partial class DesktopLyricWindow : WindowEx
{
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
    private const uint WS_BORDER = 0x00800000;
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_APPWINDOW = 0x00040000;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WM_STYLECHANGING = 0x007C;
    private const uint WM_DISPLAYCHANGE = 0x007E;
    private const uint WM_DPICHANGED = 0x02E0;
    private static readonly nint HWND_TOPMOST = new(-1);
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const int WH_MOUSE_LL = 14;
    private const int WM_LBUTTONDOWN = 0x0201;

    private const string PlayPathData = "M 6,4.5 C 6,3.5 7.1,2.9 8,3.4 L 20,10.9 C 20.8,11.4 20.8,12.6 20,13.1 L 8,20.6 C 7.1,21.1 6,20.5 6,19.5 Z";
    private const string PausePathData = "M 6,4 C 5.4,4 5,4.4 5,5 L 5,19 C 5,19.6 5.4,20 6,20 L 9.5,20 C 10.1,20 10.5,19.6 10.5,19 L 10.5,5 C 10.5,4.4 10.1,4 9.5,4 Z M 14.5,4 C 13.9,4 13.5,4.4 13.5,5 L 13.5,19 C 13.5,19.6 13.9,20 14.5,20 L 18,20 C 18.6,20 19,19.6 19,19 L 19,5 C 19,4.4 18.6,4 18,4 Z";

    private const double ShowInitScale = 0.8;
    private const double HideFinalScale = 0.8;
    private const double FastScaleSeconds = 0.4;
    private const double SlowScaleSeconds = 0.8;

    private readonly AudioPlaybackService _playback;
    private readonly SettingsService _settings;
    private readonly HotLyricAcrylicHost _acrylicHost = new();
    private readonly LyricDisplay _display = new();
    private volatile DesktopHdrSurface? _hdr;
    private readonly Action<CanvasDrawingSession, LyricLuminance> _drawLyrics;
    private bool _hdrVisible;
    private readonly DispatcherTimer _transientBgTimer;
    private readonly DispatcherTimer _topmostTimer;

    private nint _hwnd;
    private nint _mouseHook;
    private LowLevelMouseProc? _mouseHookProc;
    private long _lastClickTicks;
    private POINT _lastClickPt;
    private WindowManager? _windowManager;
    private ExpressionAnimation? _barCenterBind;
    private ExpressionAnimation? _barScaleBind;

    private volatile bool _isHovering;
    private volatile bool _isTransientBgVisible;
    private volatile bool _isExiting;
    private volatile bool _isStyleDirty = true;
    private volatile bool _resetLineState;
    private bool _hiddenByFullscreen;
    private bool _hiddenByPause;
    private bool _isOnBattery;
    private DateTimeOffset _lastPowerCheck = DateTimeOffset.MinValue;

    // Owned STRICTLY by the Win2D Draw thread (never touched or disposed from UI thread while active)
    private CanvasDevice? _geomDevice;
    private CachedLineGeometry? _mainGeom;
    private CachedLineGeometry? _secondaryGeom;
    private CachedLineGeometry? _removingGeom;
    private int _lastActiveLineIndex = -1;
    private DateTimeOffset _lineSwitchTime = DateTimeOffset.MinValue;
    private (float Width, float Main, float Secondary, float Stroke) _dimensions;
    private string _compositeFont = "";
    private Color _lyricColor, _karaokeColor, _lyricStroke, _karaokeStroke;
    private bool _secondaryIsTranslation;

    public event Action? OpenSettingsRequested;

    public DesktopLyricWindow(AudioPlaybackService playback, SettingsService settings)
    {
        InitializeComponent();
        _playback = playback;
        _settings = settings;
        _drawLyrics = DrawLyrics;
        _display.Changed += RebuildHdr;
        HdrHost.SizeChanged += (_, _) => RebuildHdr();
        HdrHost.Loaded += (_, _) => RebuildHdr();
        _settings.SettingsChanged += OnHdrSettings;

        _transientBgTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _transientBgTimer.Tick += (_, _) =>
        {
            _transientBgTimer.Stop();
            _isTransientBgVisible = false;
            UpdateChromeVisibility();
        };

        _topmostTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _topmostTimer.Tick += (_, _) =>
        {
            CheckFullscreenState();
            EnsureTopmost();
        };

        ConfigureHotLyricWindow();
        InitCompositionAnimations();

        _playback.CurrentTrackChanged += OnTrackChanged;
        _playback.PlaybackRequestChanged += OnPlaybackRequestChanged;
        _playback.PlaybackStateChanged += OnPlaybackStateChanged;
        _playback.BufferingStateChanged += OnPlaybackStateChanged;
        _playback.LyricsChanged += OnLyricsChanged;
        _settings.DesktopLyricSettingsChanged += ApplySettings;

        // HotLyric exact lifecycle: intercept Closing and hide instead of destroying unless app is exiting
        AppWindow.Closing += (_, args) =>
        {
            if (!_isExiting)
            {
                args.Cancel = true;
                _settings.Settings.DesktopLyric.Enabled = false;
                _settings.NotifyDesktopLyricChanged();
            }
        };

        XamlWindow.Closed += (_, _) => CleanupResources();

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_isExiting) return;
            if (_settings.Settings.DesktopLyric.AutoResetWindowPos && IsWindowOutsideScreen())
                ResetWindowPosition();
            ApplySettings();
            OnTrackChanged(_playback.CurrentTrack);
            SetHdrVisible(_settings.Settings.DesktopLyric.Enabled && !_hiddenByPause && !_hiddenByFullscreen);
            if (_settings.Settings.DesktopLyric.Enabled)
                _topmostTimer.Start();
        });
    }

    private void ConfigureHotLyricWindow()
    {
        _hwnd = WindowNative.GetWindowHandle(XamlWindow);

        ApplyWindowStyles();
        ApplyDisplayAffinity();
        _windowManager = WindowManager.Get(AppWindow);
        if (_windowManager is not null)
            _windowManager.WindowMessageReceived += WindowManager_WindowMessageReceived;

        SystemBackdrop = new TransparentBackdrop();
        _acrylicHost.Attach(XamlWindow, _hwnd, ContentRoot.Margin, 8f);

        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = true;
            presenter.IsMaximizable = false;
            presenter.IsMinimizable = false;
            presenter.IsResizable = true;
            presenter.SetBorderAndTitleBar(false, false);
        }
        SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

        var cfg = _settings.Settings.DesktopLyric;
        int w = Math.Clamp(cfg.WindowWidth, 360, 1800);
        int h = Math.Clamp(cfg.WindowHeight, 100, 360);

        if (cfg.WindowX >= 0 && cfg.WindowY >= 0)
        {
            var rect = new RectInt32(cfg.WindowX, cfg.WindowY, w, h);
            AppWindow.MoveAndResize(rect);
            AppWindow.MoveAndResize(rect);
        }
        else
        {
            ResetWindowPosition();
        }

        AppWindow.Changed += (_, args) =>
        {
            if (_isExiting) return;
            if (args.DidPositionChange || args.DidSizeChange)
            {
                SaveWindowBounds();
                if (args.DidSizeChange) _isStyleDirty = true;
            }
        };
    }

    private void InitCompositionAnimations()
    {
        AttachHotLyricImplicitAnim(NonContentPanel, "32f", out _barCenterBind, out _barScaleBind);
    }

    private static void AttachHotLyricImplicitAnim(
        UIElement element,
        string scalePixels,
        out ExpressionAnimation centerBind,
        out ExpressionAnimation scaleBind)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var compositor = visual.Compositor;

        var imp = compositor.CreateImplicitAnimationCollection();
        var opAnim = compositor.CreateScalarKeyFrameAnimation();
        opAnim.InsertExpressionKeyFrame(1, "this.FinalValue");
        opAnim.Duration = TimeSpan.FromSeconds(0.27);
        opAnim.Target = "Opacity";
        imp[opAnim.Target] = opAnim;
        visual.ImplicitAnimations = imp;

        centerBind = compositor.CreateExpressionAnimation("Vector3(this.Target.Size.X / 2, this.Target.Size.Y / 2, 0)");
        visual.StartAnimation("CenterPoint", centerBind);

        scaleBind = compositor.CreateExpressionAnimation(
            $"Vector3(({scalePixels} / max(this.Target.Size.X, 1f)) * (1 - this.Target.Opacity) + 1, ({scalePixels} / max(this.Target.Size.Y, 1f)) * (1 - this.Target.Opacity) + 1, 1)");
        visual.StartAnimation("Scale", scaleBind);
    }

    public void ShowWindow()
    {
        if (_isExiting) return;
        var cfg = _settings.Settings.DesktopLyric;
        _hiddenByFullscreen = cfg.HideOnFullscreen && IsFullscreenAppRunning();
        _hiddenByPause = cfg.HideOnPaused && !_playback.PlayRequested;
        SyncVisibility();
    }

    public void HideWindow()
    {
        if (_isExiting) return;
        UnhookMouseUnlock();
        _transientBgTimer.Stop();
        _topmostTimer.Stop();
        _isHovering = false;
        _isTransientBgVisible = false;
        _acrylicHost.SetOpacity(0f);
        LyricCanvas.Paused = true;
        SetHdrVisible(false);
        ReleaseHdr();
        AppWindow.Hide();
    }

    public void DestroyForAppExit()
    {
        _isExiting = true;
        CleanupResources();
        try { XamlWindow.Close(); } catch { }
    }

    private void CleanupResources()
    {
        UnhookMouseUnlock();
        _transientBgTimer.Stop();
        _topmostTimer.Stop();
        _playback.CurrentTrackChanged -= OnTrackChanged;
        _playback.PlaybackRequestChanged -= OnPlaybackRequestChanged;
        _playback.PlaybackStateChanged -= OnPlaybackStateChanged;
        _playback.BufferingStateChanged -= OnPlaybackStateChanged;
        _playback.LyricsChanged -= OnLyricsChanged;
        _settings.DesktopLyricSettingsChanged -= ApplySettings;
        _settings.SettingsChanged -= OnHdrSettings;
        _display.Changed -= RebuildHdr;
        _display.Dispose();
        ReleaseHdr();
        if (_windowManager is not null)
        {
            _windowManager.WindowMessageReceived -= WindowManager_WindowMessageReceived;
            _windowManager = null;
        }
        try { _acrylicHost.Dispose(); } catch { }
        try { LyricCanvas.Paused = true; } catch { }
        try { SaveWindowBounds(); } catch { }
    }

    private unsafe void WindowManager_WindowMessageReceived(WindowManager sender, WindowMessageReceivedEventArgs e)
    {
        if (_isExiting) return;
        if (e.MessageId == WM_STYLECHANGING)
        {
            var s = (STYLESTRUCT*)e.LParam.ToPointer();
            uint style = s->styleNew;
            uint dummy = 0;
            bool locked = _settings.Settings.DesktopLyric.IsLocked;
            if ((int)e.WParam == GWL_STYLE)
                EnforceWindowFlags(ref style, ref dummy, locked);
            else
                EnforceWindowFlags(ref dummy, ref style, locked);
            s->styleNew = style;
            e.Handled = true;
        }
        else if (e.MessageId is WM_DISPLAYCHANGE or WM_DPICHANGED)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_isExiting) return;
                if (_settings.Settings.EnableHdrLyrics)
                {
                    _display.Refresh();
                    RebuildHdr();
                }
                if (_settings.Settings.DesktopLyric.AutoResetWindowPos && IsWindowOutsideScreen())
                    ResetWindowPosition();
            });
        }
    }

    private void ApplyWindowStyles()
    {
        if (_hwnd == 0 || _isExiting) return;
        bool locked = _settings.Settings.DesktopLyric.IsLocked;
        uint style = unchecked((uint)GetWindowLongPtrW(_hwnd, GWL_STYLE).ToInt64());
        uint exStyle = unchecked((uint)GetWindowLongPtrW(_hwnd, GWL_EXSTYLE).ToInt64());
        EnforceWindowFlags(ref style, ref exStyle, locked);
        SetWindowLongPtrW(_hwnd, GWL_STYLE, new nint(unchecked((int)style)));
        SetWindowLongPtrW(_hwnd, GWL_EXSTYLE, new nint(unchecked((int)exStyle)));
    }

    private void ApplyDisplayAffinity()
    {
        if (_hwnd == 0 || _isExiting) return;
        uint affinity = _settings.Settings.DesktopLyric.ExcludeFromScreenCapture ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE;
        SetWindowDisplayAffinity(_hwnd, affinity);
    }

    private void UpdateDoubleClickUnlockHook()
    {
        var cfg = _settings.Settings.DesktopLyric;
        bool wantHook = !_isExiting && _hwnd != 0 && cfg.Enabled && cfg.IsLocked &&
                        cfg.DoubleClickToUnlock && !_hiddenByFullscreen && !_hiddenByPause && XamlWindow.Visible;
        if (wantHook)
        {
            if (_mouseHook == 0)
            {
                _mouseHookProc ??= MouseHookCallback;
                _lastClickTicks = 0;
                _mouseHook = SetWindowsHookExW(WH_MOUSE_LL, _mouseHookProc, GetModuleHandleW(null), 0);
            }
        }
        else
        {
            UnhookMouseUnlock();
        }
    }

    private void UnhookMouseUnlock()
    {
        _lastClickTicks = 0;
        if (_mouseHook != 0)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = 0;
        }
    }

    private unsafe nint MouseHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && wParam == WM_LBUTTONDOWN && _hwnd != 0 && !_isExiting)
        {
            var info = *(MSLLHOOKSTRUCT*)lParam.ToPointer();
            if (GetWindowRect(_hwnd, out var rect) &&
                info.pt.X >= rect.Left && info.pt.X <= rect.Right &&
                info.pt.Y >= rect.Top && info.pt.Y <= rect.Bottom)
            {
                long now = Environment.TickCount64;
                uint dblMs = Math.Clamp(GetDoubleClickTime(), 200u, 1000u);
                if (_lastClickTicks > 0 && (now - _lastClickTicks) <= dblMs &&
                    Math.Abs(info.pt.X - _lastClickPt.X) <= 8 &&
                    Math.Abs(info.pt.Y - _lastClickPt.Y) <= 8)
                {
                    _lastClickTicks = 0;
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (_isExiting || !_settings.Settings.DesktopLyric.IsLocked) return;
                        _settings.Settings.DesktopLyric.IsLocked = false;
                        _settings.NotifyDesktopLyricChanged();
                        ShowBackgroundTransient(TimeSpan.FromSeconds(3));
                    });
                }
                else
                {
                    _lastClickTicks = now;
                    _lastClickPt = info.pt;
                }
            }
            else
            {
                _lastClickTicks = 0;
            }
        }
        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private static void EnforceWindowFlags(ref uint style, ref uint exStyle, bool locked)
    {
        style &= ~(WS_OVERLAPPEDWINDOW | WS_BORDER);
        style |= WS_POPUP;

        exStyle &= ~WS_EX_APPWINDOW;
        exStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;

        if (locked)
            exStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT;
        else
            exStyle &= ~(WS_EX_LAYERED | WS_EX_TRANSPARENT);
    }

    private void EnsureTopmost()
    {
        if (_hwnd == 0 || _isExiting || !XamlWindow.Visible || _hiddenByFullscreen || _hiddenByPause) return;
        SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public void ApplySettings()
    {
        if (_isExiting) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isExiting) return;
            var cfg = _settings.Settings.DesktopLyric;
            ApplyWindowStyles();
            ApplyDisplayAffinity();
            UpdateDoubleClickUnlockHook();

            var bg = ParseHexColor(cfg.BackgroundColor, Color.FromArgb(255, 44, 44, 44));
            var border = ParseHexColor(cfg.BorderColor, Color.FromArgb(84, 143, 143, 143));
            _acrylicHost.UpdateThemeColors(bg, border, 0.62);

            double lum = 0.299 * bg.R + 0.587 * bg.G + 0.114 * bg.B;
            var fgBrush = new SolidColorBrush(lum > 165 ? Color.FromArgb(235, 24, 24, 24) : Color.FromArgb(245, 255, 255, 255));
            HeaderTrackText.Foreground = fgBrush;
            PrevIconPath.Fill = fgBrush;
            PlayPauseIconPath.Fill = fgBrush;
            NextIconPath.Fill = fgBrush;
            LockIconPath.Fill = fgBrush;
            SettingsIconPath.Fill = fgBrush;
            HideIconPath.Fill = fgBrush;

            ResizePanel.Visibility = cfg.IsLocked ? Visibility.Collapsed : Visibility.Visible;
            UpdateChromeVisibility();
            UpdateFrameRateTarget();
            _isStyleDirty = true;
            UpdatePlayPausePath(_playback.PlayRequested);

            SyncPauseVisibility();
        });
    }

    public void ResetWindowPosition()
    {
        if (_isExiting) return;
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        var workArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary).WorkArea;
        int w = 680, h = 152;
        int x = workArea.X + (workArea.Width - w) / 2;
        int y = workArea.Y + workArea.Height - h - 28;
        AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
        SaveWindowBounds();
    }

    private bool IsWindowOutsideScreen()
    {
        if (!GetWindowRect(_hwnd, out var rect)) return false;
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        var area = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary).OuterBounds;
        int cx = (rect.Left + rect.Right) / 2;
        int cy = (rect.Top + rect.Bottom) / 2;
        return cx < area.X || cx > area.X + area.Width || cy < area.Y || cy > area.Y + area.Height;
    }

    private bool IsBackgroundCurrentlyVisible()
    {
        var cfg = _settings.Settings.DesktopLyric;
        if (cfg.IsLocked) return cfg.AlwaysShowBackground;
        return cfg.AlwaysShowBackground || _isHovering || _isTransientBgVisible;
    }

    private void UpdateChromeVisibility()
    {
        if (_isExiting) return;
        var cfg = _settings.Settings.DesktopLyric;
        bool bgVis = IsBackgroundCurrentlyVisible();
        bool barVis = !cfg.IsLocked && (_isHovering || _isTransientBgVisible);

        _acrylicHost.SetOpacity(bgVis ? 1f : 0f);
        NonContentPanel.Opacity = barVis ? 1.0 : 0.0;
        NonContentPanel.IsHitTestVisible = barVis;
    }

    private void ShowBackgroundTransient(TimeSpan duration)
    {
        if (_isExiting || _settings.Settings.DesktopLyric.IsLocked) return;
        _isTransientBgVisible = true;
        _transientBgTimer.Interval = duration;
        _transientBgTimer.Stop();
        _transientBgTimer.Start();
        UpdateChromeVisibility();
    }

    private bool? _pauseGlyphShown;

    private void UpdatePlayPausePath(bool playing)
    {
        if (_pauseGlyphShown == playing) return;
        _pauseGlyphShown = playing;
        PlayPauseIconPath.Data = (Geometry)XamlBindingHelper.ConvertValue(
            typeof(Geometry),
            playing ? PausePathData : PlayPathData);
    }

    private void OnLyricsChanged(ParsedLyrics _)
    {
        _resetLineState = true;
        _isStyleDirty = true;
    }

    private void OnTrackChanged(TrackItem? track)
    {
        if (_isExiting) return;
        _resetLineState = true;
        _isStyleDirty = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isExiting) return;
            HeaderTrackText.Text = track is null ? "WxPlayer" : $"{track.Name} - {track.Artists}";
        });
    }

    private void OnPlaybackStateChanged(bool _) => OnPlaybackRequestChanged();

    private void OnPlaybackRequestChanged()
    {
        if (_isExiting) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isExiting) return;
            UpdatePlayPausePath(_playback.PlayRequested);
            UpdateFrameRateTarget();
            SyncPauseVisibility();
        });
    }

    private void SyncPauseVisibility()
    {
        bool hide = _settings.Settings.DesktopLyric.HideOnPaused && !_playback.PlayRequested;
        if (_hiddenByPause == hide) return;
        _hiddenByPause = hide;
        SyncVisibility();
    }

    private void CheckFullscreenState()
    {
        if (_isExiting || !_settings.Settings.DesktopLyric.Enabled) return;
        if (!_settings.Settings.DesktopLyric.HideOnFullscreen)
        {
            if (_hiddenByFullscreen)
            {
                _hiddenByFullscreen = false;
                SyncVisibility();
            }
            return;
        }
        bool fs = IsFullscreenAppRunning();
        if (fs != _hiddenByFullscreen)
        {
            _hiddenByFullscreen = fs;
            SyncVisibility();
        }
    }

    private void SyncVisibility()
    {
        if (_isExiting) return;
        if (!_settings.Settings.DesktopLyric.Enabled)
            _topmostTimer.Stop();
        else if (!_topmostTimer.IsEnabled)
            _topmostTimer.Start();

        if (!_settings.Settings.DesktopLyric.Enabled || _hiddenByFullscreen || _hiddenByPause)
        {
            UnhookMouseUnlock();
            LyricCanvas.Paused = true;
            SetHdrVisible(false);
            ReleaseHdr();
            AppWindow.Hide();
        }
        else
        {
            AppWindow.Show(false);
            _acrylicHost.SyncSize();
            ApplyDisplayAffinity();
            SetHdrVisible(true);
            RebuildHdr();
            UpdateFrameRateTarget();
            LyricCanvas.Paused = false;
            EnsureTopmost();
            UpdateDoubleClickUnlockHook();
        }
    }

    public void TrimResources()
    {
        if (_isExiting) return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_isExiting) return;
            _resetLineState = true;
            if (!_settings.Settings.DesktopLyric.Enabled || _hiddenByFullscreen || _hiddenByPause)
                ReleaseHdr();
        });
    }

    private void OnHdrSettings() => DispatcherQueue.TryEnqueue(() =>
    {
        if (_isExiting) return;
        bool vis = _settings.Settings.DesktopLyric.Enabled && !_hiddenByPause && !_hiddenByFullscreen && XamlWindow.Visible;
        SetHdrVisible(vis);
        _display.Refresh();
        RebuildHdr();
    });

    private void SetHdrVisible(bool visible)
    {
        if (_isExiting) return;
        _hdrVisible = visible;
        var settings = _settings.Settings;
        _display.Configure(AppWindow.Id, visible && settings.EnableHdrLyrics, settings.HdrLyricNits);
    }

    private void ReleaseHdr()
    {
        var previous = _hdr;
        _hdr = null;
        if (previous is not null)
        {
            _isStyleDirty = true;
            previous.Dispose();
        }
    }

    private void RebuildHdr()
    {
        if (_isExiting || !_display.Light.IsHdr || !HdrHost.IsLoaded ||
            HdrHost.ActualWidth < 1 || HdrHost.ActualHeight < 1)
        {
            ReleaseHdr();
            return;
        }
        float width = (float)HdrHost.ActualWidth;
        float height = (float)HdrHost.ActualHeight;
        float dpi = (float)(96 * HdrHost.XamlRoot.RasterizationScale);
        if (_hdr is { } existing)
        {
            existing.UpdateLight(_display.Light);
            existing.Resize(width, height, dpi);
            return;
        }
        try
        {
            _hdr = new DesktopHdrSurface(HdrHost, _display.Light);
            _isStyleDirty = true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Debug.WriteLine(ex); }
    }

    private void UpdateFrameRateTarget()
    {
        if (!_playback.IsPlaying)
        {
            // Avoid burning 20-60 FPS GPU/D2D passes while lyrics are paused and static.
            LyricCanvas.TargetElapsedTime = TimeSpan.FromMilliseconds(500);
            return;
        }
        var mode = _settings.Settings.DesktopLyric.LowPowerMode;
        bool lowFps = mode == "On" || (mode == "Auto" && _isOnBattery);
        LyricCanvas.TargetElapsedTime = lowFps
            ? TimeSpan.FromSeconds(1.0 / 20.0)
            : TimeSpan.FromSeconds(1.0 / 60.0);
    }

    private void SaveWindowBounds()
    {
        var cfg = _settings.Settings.DesktopLyric;
        cfg.WindowX = AppWindow.Position.X;
        cfg.WindowY = AppWindow.Position.Y;
        cfg.WindowWidth = AppWindow.Size.Width;
        cfg.WindowHeight = AppWindow.Size.Height;
    }

    private void LyricCanvas_Update(ICanvasAnimatedControl sender, CanvasAnimatedUpdateEventArgs args)
    {
        if (_isExiting) return;
        var now = DateTimeOffset.UtcNow;

        if (now - _lastPowerCheck > TimeSpan.FromSeconds(15))
        {
            _lastPowerCheck = now;
            if (GetSystemPowerStatus(out var ps))
            {
                bool onBattery = ps.ACLineStatus == 0 || ps.SystemStatusFlag == 1;
                if (onBattery != _isOnBattery)
                {
                    _isOnBattery = onBattery;
                    DispatcherQueue.TryEnqueue(UpdateFrameRateTarget);
                }
            }
        }
    }

    private void LyricCanvas_Draw(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
    {
        if (_isExiting) return;
        var size = sender.Size;
        _frameWidth = (float)size.Width;
        _frameHeight = (float)size.Height;
        if (_hdr is { } hdr)
        {
            try { if (hdr.Draw(_drawLyrics)) return; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                ResetDrawThreadGeometries();
                DispatcherQueue.TryEnqueue(() => { if (_hdr == hdr) ReleaseHdr(); });
                _isStyleDirty = true;
            }
        }
        try
        {
            DrawLyrics(args.DrawingSession, default);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            ResetDrawThreadGeometries();
            _isStyleDirty = true;
        }
    }

    private void ResetDrawThreadGeometries()
    {
        try { _mainGeom?.Dispose(); } catch { }
        try { _secondaryGeom?.Dispose(); } catch { }
        try { _removingGeom?.Dispose(); } catch { }
        _mainGeom = null;
        _secondaryGeom = null;
        _removingGeom = null;
        _geomDevice = null;
    }

    private float _frameWidth, _frameHeight;

    private void DrawLyrics(CanvasDrawingSession ds, LyricLuminance light)
    {
        float totalW = _frameWidth, totalH = _frameHeight;
        if (totalW <= 24 || totalH <= 24) return;

        if (!ReferenceEquals(_geomDevice, ds.Device))
        {
            ResetDrawThreadGeometries();
            _geomDevice = ds.Device;
        }

        var cfg = _settings.Settings.DesktopLyric;
        bool lowFps = cfg.LowPowerMode == "On" || (cfg.LowPowerMode == "Auto" && _isOnBattery);
        bool clipToPadding = IsBackgroundCurrentlyVisible();

        const float padLeft = 10f, padRight = 10f, padTop = 38f, padBottom = 8f;
        float width = MathF.Max(60f, totalW - padLeft - padRight);
        float height = MathF.Max(36f, totalH - padTop - padBottom);

        bool doubleLine = cfg.SecondRowType != "SingleLine";
        float mainH = doubleLine ? (float)(height / (1.0 + ShowInitScale)) : height;
        float secH = doubleLine ? (height - mainH) : 0f;

        var track = _playback.CurrentTrack;
        var lyrics = _playback.CurrentLyrics;
        long posMs = (long)_playback.Position.TotalMilliseconds + cfg.LyricOffsetMs;

        LyricLine? activeLine = null;
        string mainText;
        string? secondaryText = null;
        bool secIsTrans = false;
        int activeIdx = -1;

        if (lyrics.Lines.Count > 0)
        {
            activeIdx = lyrics.FindActiveLineIndex(posMs);
            if (activeIdx >= 0)
            {
                activeLine = lyrics.Lines[activeIdx];
                mainText = activeLine.Text;

                if (doubleLine)
                {
                    if (cfg.SecondRowType is "TranslationOrNext" or "TranslationOnly" &&
                        !string.IsNullOrWhiteSpace(activeLine.Translation))
                    {
                        secondaryText = activeLine.Translation;
                        secIsTrans = true;
                    }
                    else if (cfg.SecondRowType is "TranslationOrNext" or "NextLineOnly" &&
                             activeIdx + 1 < lyrics.Lines.Count)
                    {
                        secondaryText = lyrics.Lines[activeIdx + 1].Text;
                    }
                }
            }
            else
            {
                mainText = track is not null ? track.Name : "WxPlayer";
                secondaryText = doubleLine ? track?.Artists : null;
            }
        }
        else
        {
            mainText = track is not null ? track.Name : "WxPlayer · 热词桌面歌词";
            secondaryText = doubleLine ? track?.Artists : null;
        }

        bool strokeFlag = cfg.TextStrokeType == "Enabled" || (cfg.TextStrokeType == "Auto" && height > 100f);
        float strokeWidth = strokeFlag
            ? (height < 60f ? 60f / 160f : height < 160f ? height / 160f : 1.0f)
            : 0f;

        bool styleChanged = _isStyleDirty;
        if (styleChanged)
        {
            _isStyleDirty = false;
            _compositeFont = cfg.GetCompositeFontFamily();
            _lyricColor = ParseHexColor(cfg.LyricColor, Colors.White);
            _karaokeColor = ParseHexColor(cfg.KaraokeColor, Color.FromArgb(255, 255, 160, 77));
            _lyricStroke = ParseHexColor(cfg.LyricStrokeColor, Colors.Black);
            _karaokeStroke = ParseHexColor(cfg.KaraokeStrokeColor, Colors.Black);
        }
        var lyricColor = _lyricColor;
        var karaokeColor = _karaokeColor;
        var lyricStroke = _lyricStroke;
        var karaokeStroke = _karaokeStroke;

        byte glowAlpha = cfg.TextShadowEnabled ? (byte)((strokeFlag ? 0.25 : 0.90) * 255) : (byte)0;
        var glowColor = Color.FromArgb(glowAlpha, 0, 0, 0);

        var dimensions = (width, mainH, secH, strokeWidth);

        if (_resetLineState)
        {
            _resetLineState = false;
            _lastActiveLineIndex = -1;
            _removingGeom?.Dispose();
            _removingGeom = null;
        }

        if (styleChanged || _dimensions != dimensions)
        {
            _mainGeom?.Dispose(); _mainGeom = null;
            _secondaryGeom?.Dispose(); _secondaryGeom = null;
            _removingGeom?.Dispose(); _removingGeom = null;
            _dimensions = dimensions;
        }

        if (activeIdx != _lastActiveLineIndex && activeIdx >= 0)
        {
            _removingGeom?.Dispose();
            _removingGeom = _mainGeom;
            _mainGeom = null;
            _lastActiveLineIndex = activeIdx;
            _lineSwitchTime = DateTimeOffset.UtcNow;
        }

        if (_mainGeom is null || _mainGeom.Text != mainText)
        {
            _mainGeom?.Dispose();
            _mainGeom = BuildCachedLine(ds, mainText, _compositeFont, cfg.IsBold, cfg.IsItalic, mainH, strokeWidth);
        }

        if (doubleLine && !string.IsNullOrWhiteSpace(secondaryText))
        {
            if (_secondaryGeom is null || _secondaryGeom.Text != secondaryText)
            {
                _secondaryGeom?.Dispose();
                _secondaryGeom = BuildCachedLine(ds, secondaryText, _compositeFont, cfg.IsBold, cfg.IsItalic, secH, strokeWidth);
            }
        }
        else if (_secondaryGeom is not null)
        {
            _secondaryGeom.Dispose();
            _secondaryGeom = null;
        }
        _secondaryIsTranslation = secIsTrans;

        double playProgress = activeLine?.HighlightProgress(posMs) ?? 0;
        // Long LRC lines still pan horizontally even though the full line lights up at once.
        double panProgress = activeLine is { HasTimedWords: false }
            ? Math.Clamp((posMs - activeLine.StartMs) / (double)Math.Max(300, activeLine.DurationMs), 0, 1)
            : playProgress;

        double animDuration = cfg.ScrollAnimationMode switch
        {
            "Slow" => SlowScaleSeconds,
            "Disabled" => 0.0,
            _ => FastScaleSeconds
        };

        double rawScale = 1.0;
        if (animDuration > 0 && !lowFps && !_secondaryIsTranslation && _lineSwitchTime != DateTimeOffset.MinValue)
        {
            double elapsed = (DateTimeOffset.UtcNow - _lineSwitchTime).TotalSeconds;
            rawScale = Math.Clamp(elapsed / animDuration, 0.0, 1.0);
        }

        double easedScale = EaseOutExponential(rawScale, 4.5);
        double moveProgress = 1.0 - easedScale;
        if (_secondaryIsTranslation || lowFps)
        {
            easedScale = 1.0;
            moveProgress = 0.0;
        }

        float masterOpacity = (float)Math.Clamp(cfg.LyricOpacity, 0.1, 1.0);
        CanvasActiveLayer? masterLayer = null;
        CanvasImageBrush? maskBrush = null;

        try
        {
            if (cfg.TextOpacityMask && !lowFps)
            {
                const float borderAmount = 0.06f;
                using var colorSrc = new ColorSourceEffect
                {
                    Color = Color.FromArgb((byte)(masterOpacity * 255), 0, 0, 0)
                };
                using var crop = new CropEffect
                {
                    SourceRectangle = new Rect(0, -totalH * borderAmount, totalW, totalH * (1 + borderAmount * 2)),
                    Source = colorSrc
                };
                using var vignette = new VignetteEffect
                {
                    Amount = borderAmount,
                    Curve = 1f,
                    Color = Color.FromArgb(0, 0, 0, 0),
                    Source = crop
                };
                maskBrush = new CanvasImageBrush(ds, vignette) { SourceRectangle = new Rect(0, 0, totalW, totalH) };
                masterLayer = ds.CreateLayer(maskBrush);
            }
            else
            {
                masterLayer = ds.CreateLayer(masterOpacity);
            }

            var baseMatrix = Matrix3x2.CreateTranslation(padLeft, padTop);

            if (_removingGeom is not null && !lowFps && 1.0 - easedScale > 0.005)
            {
                float opProg = (float)EaseOutExponential(1.0 - rawScale, 4.5);
                CanvasActiveLayer remOuter = clipToPadding
                    ? ds.CreateLayer(opProg, new Rect(padLeft, padTop, width, height))
                    : ds.CreateLayer(opProg);
                try
                {
                    using var remInner = ds.CreateLayer((float)(1.0 - easedScale));
                    var remMatrix = baseMatrix
                        * Matrix3x2.CreateTranslation(0, (float)(-mainH * HideFinalScale))
                        * Matrix3x2.CreateTranslation(0, (float)(moveProgress * mainH * HideFinalScale));

                    if (clipToPadding)
                    {
                        ds.Transform = remMatrix;
                        DrawLineClassic(ds, _removingGeom, width, mainH, cfg.Alignment, 1.0, 1.0 - easedScale,
                            cfg.KaraokeEnabled, lowFps, lyricColor, karaokeColor, lyricStroke, karaokeStroke, glowColor, light: light);
                    }
                    else
                    {
                        using var cmd = new CanvasCommandList(ds);
                        using (var cds = cmd.CreateDrawingSession())
                        {
                            cds.Transform = remMatrix;
                            DrawLineClassic(cds, _removingGeom, width, mainH, cfg.Alignment, 1.0, 1.0 - easedScale,
                                cfg.KaraokeEnabled, true, lyricColor, karaokeColor, lyricStroke, karaokeStroke, glowColor, light: light);
                        }
                        using var blur = new GaussianBlurEffect
                        {
                            Source = cmd,
                            BlurAmount = (float)(24.0 * rawScale),
                            Optimization = EffectOptimization.Speed
                        };
                        ds.DrawImage(blur);
                    }
                }
                finally
                {
                    remOuter.Dispose();
                }
            }

            if (doubleLine && _secondaryGeom is not null)
            {
                using var secLayer = ds.CreateLayer((float)easedScale);
                ds.Transform = baseMatrix
                    * Matrix3x2.CreateTranslation(0, mainH)
                    * Matrix3x2.CreateTranslation(0, (float)(moveProgress * secH));

                double secPlay = _secondaryIsTranslation ? playProgress : 0.0;
                DrawLineClassic(ds, _secondaryGeom, width, secH, cfg.Alignment, secPlay, 1.0,
                    cfg.KaraokeEnabled && _secondaryIsTranslation, lowFps,
                    lyricColor, karaokeColor, lyricStroke, karaokeStroke, glowColor, _secondaryIsTranslation ? panProgress : 0, light);
            }

            if (_mainGeom is not null)
            {
                ds.Transform = baseMatrix * Matrix3x2.CreateTranslation(0, (float)(moveProgress * mainH));
                DrawLineClassic(ds, _mainGeom, width, mainH, cfg.Alignment, playProgress, easedScale,
                    cfg.KaraokeEnabled, lowFps,
                    lyricColor, karaokeColor, lyricStroke, karaokeStroke, glowColor, panProgress, light);
            }

            ds.Transform = Matrix3x2.Identity;
        }
        finally
        {
            masterLayer?.Dispose();
            maskBrush?.Dispose();
        }
    }

    private static CachedLineGeometry BuildCachedLine(
        ICanvasResourceCreator creator,
        string text,
        string fontFamily,
        bool isBold,
        bool isItalic,
        float targetHeight,
        float strokeWidth)
    {
        float fontSize = MathF.Max(14f, targetHeight * 0.72f);
        using var fmt = new CanvasTextFormat
        {
            FontFamily = fontFamily,
            FontSize = fontSize,
            FontWeight = isBold ? FontWeights.Bold : FontWeights.Normal,
            FontStyle = isItalic ? FontStyle.Italic : FontStyle.Normal,
            WordWrapping = CanvasWordWrapping.NoWrap
        };

        using var layout = new CanvasTextLayout(creator, text, fmt, 8000f, targetHeight * 2f);
        using var rawGeo = CanvasGeometry.CreateText(layout);
        var bounds = rawGeo.ComputeStrokeBounds(strokeWidth);

        using var shifted = rawGeo.Transform(Matrix3x2.CreateTranslation(-(float)bounds.Left, -(float)bounds.Top));
        var normBounds = new Rect(0, 0, Math.Max(1, bounds.Width), Math.Max(1, bounds.Height));

        var fill = CanvasCachedGeometry.CreateFill(shifted);
        CanvasCachedGeometry? stroke = strokeWidth > 0.05f
            ? CanvasCachedGeometry.CreateStroke(shifted, strokeWidth, new CanvasStrokeStyle
            {
                LineJoin = CanvasLineJoin.Round,
                TransformBehavior = strokeWidth > 1f ? CanvasStrokeTransformBehavior.Normal : CanvasStrokeTransformBehavior.Hairline
            })
            : null;

        return new CachedLineGeometry(text, fill, stroke, normBounds, fontSize);
    }

    // Win2D copies the stops into each native brush. Reuse the small managed arrays on the draw thread.
    private readonly CanvasGradientStop[] _stops = new CanvasGradientStop[4];
    private readonly CanvasGradientStopHdr[] _stopsHdr = new CanvasGradientStopHdr[4];

    private CanvasLinearGradientBrush SweepBrush(CanvasDrawingSession ds, Color lit, Color normal,
        float p, float feather, float width)
    {
        _stops[0] = new(0, lit);
        _stops[1] = new(p, lit);
        _stops[2] = new(feather, normal);
        _stops[3] = new(1, normal);
        return new CanvasLinearGradientBrush(ds, _stops) { StartPoint = Vector2.Zero, EndPoint = new(width, 0) };
    }

    private void DrawLineClassic(
        CanvasDrawingSession ds,
        CachedLineGeometry geom,
        float containerWidth,
        float containerHeight,
        string alignment,
        double playProgress,
        double scaleProgress,
        bool karaokeEnabled,
        bool lowFps,
        Color fillColor1,
        Color fillColor2,
        Color strokeColor1,
        Color strokeColor2,
        Color glowColor,
        double? panProgress = null,
        LyricLuminance light = default)
    {
        double scale = (1.0 - ShowInitScale) * scaleProgress + ShowInitScale;
        double textW = geom.Bounds.Width;
        double textH = geom.Bounds.Height;
        double actualW = textW * scale;

        double offsetX;
        if (containerWidth >= textW)
        {
            offsetX = alignment switch
            {
                "Left" => 0,
                "Right" => containerWidth - actualW,
                _ => (containerWidth - actualW) * 0.5
            };
        }
        else
        {
            double bias = Math.Clamp((textW / containerWidth) / 3.0 * 0.15 + 1.0, 0.0, 1.3);
            offsetX = -(textW - containerWidth) * Math.Clamp((panProgress ?? playProgress) * bias, 0.0, 1.0);
        }

        double offsetY = Math.Max(0, (containerHeight - textH * scale) * 0.5);

        var prev = ds.Transform;
        ds.Transform = Matrix3x2.CreateScale((float)scale) * Matrix3x2.CreateTranslation((float)offsetX, (float)offsetY) * prev;

        if (!lowFps && glowColor.A > 0)
        {
            using var cmd = new CanvasCommandList(ds);
            using (var cds = cmd.CreateDrawingSession())
                cds.DrawCachedGeometry(geom.Fill, glowColor);

            using var blur = new GaussianBlurEffect
            {
                Source = cmd,
                BlurAmount = MathF.Max(2.2f, geom.FontSize * 0.085f),
                Optimization = EffectOptimization.Speed
            };
            ds.DrawImage(blur);
        }

        if (light.IsHdr)
        {
            double progress = karaokeEnabled ? playProgress : 0;
            if (geom.Stroke is not null)
                DrawHdrInk(ds, geom.Stroke, strokeColor1, strokeColor2, light.PaperWhite, light.PaperWhite, progress, textW);
            DrawHdrInk(ds, geom.Fill, fillColor1, fillColor2, light.PaperWhite, light.Highlight, progress, textW);
        }
        else if (!karaokeEnabled || playProgress <= 0.001)
        {
            if (geom.Stroke is not null) ds.DrawCachedGeometry(geom.Stroke, strokeColor1);
            ds.DrawCachedGeometry(geom.Fill, fillColor1);
        }
        else if (playProgress >= 0.999)
        {
            if (geom.Stroke is not null) ds.DrawCachedGeometry(geom.Stroke, strokeColor2);
            ds.DrawCachedGeometry(geom.Fill, fillColor2);
        }
        else
        {
            float p = (float)playProgress;
            float feather = (float)Math.Min(p + 10.0 / Math.Max(1.0, textW), 1.0);

            if (geom.Stroke is not null)
            {
                using var sBrush = SweepBrush(ds, strokeColor2, strokeColor1, p, feather, (float)textW);
                ds.DrawCachedGeometry(geom.Stroke, sBrush);
            }

            using var fBrush = SweepBrush(ds, fillColor2, fillColor1, p, feather, (float)textW);
            ds.DrawCachedGeometry(geom.Fill, fBrush);
        }

        ds.Transform = prev;
    }

    private void DrawHdrInk(CanvasDrawingSession ds, CanvasCachedGeometry geometry,
        Color normal, Color lit, float white, float peak, double progress, double width)
    {
        static Vector4 Linear(Color c, float level) => LyricLuminance.LinearColor(c.R, c.G, c.B, c.A, level);
        if (progress <= 0.001 || progress >= 0.999 || (normal == lit && white == peak))
        {
            using var ink = CanvasSolidColorBrush.CreateHdr(ds,
                progress >= 0.999 ? Linear(lit, peak) : Linear(normal, white));
            ds.DrawCachedGeometry(geometry, ink);
            return;
        }
        float p = (float)progress;
        float end = (float)Math.Min(p + 10.0 / Math.Max(1, width), 1.0);
        var a = Linear(lit, peak);
        var b = Linear(normal, white);
        _stopsHdr[0] = new(0, a);
        _stopsHdr[1] = new(p, a);
        _stopsHdr[2] = new(end, b);
        _stopsHdr[3] = new(1, b);
        using var brush = CanvasLinearGradientBrush.CreateHdr(ds, _stopsHdr,
            CanvasEdgeBehavior.Clamp, CanvasAlphaMode.Premultiplied, CanvasColorSpace.ScRgb,
            CanvasColorSpace.ScRgb, CanvasBufferPrecision.Precision16Float);
        brush.StartPoint = Vector2.Zero;
        brush.EndPoint = new Vector2((float)width, 0);
        ds.DrawCachedGeometry(geometry, brush);
    }

    private static double EaseOutExponential(double t, double exponent)
    {
        t = Math.Clamp(t, 0.0, 1.0);
        return 1.0 - (Math.Exp(exponent * (1.0 - t)) - 1.0) / (Math.Exp(exponent) - 1.0);
    }

    private void ContentRoot_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (_isExiting || _settings.Settings.DesktopLyric.IsLocked) return;
        _isHovering = true;
        UpdateChromeVisibility();
    }

    private async void ContentRoot_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_isExiting || _settings.Settings.DesktopLyric.IsLocked) return;
        await Task.Delay(100);
        if (_isExiting) return;
        _isHovering = IsMouseInsideWindow();
        if (!_isHovering) _isTransientBgVisible = false;
        UpdateChromeVisibility();
    }

    private bool IsMouseInsideWindow()
    {
        if (_isExiting || !XamlWindow.Visible) return false;
        if (GetWindowRect(_hwnd, out var rect) && GetCursorPos(out var pt))
            return pt.X >= rect.Left && pt.X <= rect.Right && pt.Y >= rect.Top && pt.Y <= rect.Bottom;
        return false;
    }

    private void ContentRoot_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_isExiting || _settings.Settings.DesktopLyric.IsLocked) return;
        e.Handled = true;
        HotLyricResizePanel.BeginPointerDrag(XamlWindow, _hwnd, e, isResize: false, edge: HotLyricResizeEdge.Left);
    }

    private void ResizePanel_ResizeRequested(PointerRoutedEventArgs e, HotLyricResizeEdge edge)
    {
        if (_isExiting || _settings.Settings.DesktopLyric.IsLocked) return;
        ShowBackgroundTransient(TimeSpan.FromSeconds(4));
        HotLyricResizePanel.BeginPointerDrag(XamlWindow, _hwnd, e, isResize: true, edge: edge, minWidthDip: 360, minHeightDip: 100);
    }

    private void ContentRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        ShowBackgroundTransient(TimeSpan.FromSeconds(4));
    }

    private void PrevBtn_Click(object sender, RoutedEventArgs e) => _ = _playback.PreviousAsync();
    private void PlayPauseBtn_Click(object sender, RoutedEventArgs e) => _playback.TogglePlayPause();
    private void NextBtn_Click(object sender, RoutedEventArgs e) => _ = _playback.NextAsync();

    private void LockBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.Settings.DesktopLyric.IsLocked = true;
        _settings.NotifyDesktopLyricChanged();
    }

    private void SettingsBtn_Click(object sender, RoutedEventArgs e) => OpenSettingsRequested?.Invoke();

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.Settings.DesktopLyric.Enabled = false;
        _settings.NotifyDesktopLyricChanged();
    }

    private unsafe bool IsFullscreenAppRunning()
    {
        var fg = GetForegroundWindow();
        if (fg == 0 || fg == _hwnd || IsIconic(fg)) return false;

        // Ignore desktop wallpaper / taskbar shell windows
        char* classBuf = stackalloc char[64];
        int len = GetClassNameW(fg, classBuf, 64);
        if (len > 0)
        {
            var cls = new ReadOnlySpan<char>(classBuf, len);
            if (cls.SequenceEqual("Progman") || cls.SequenceEqual("WorkerW") ||
                cls.SequenceEqual("Shell_TrayWnd") || cls.SequenceEqual("Shell_SecondaryTrayWnd"))
                return false;
        }

        if (!GetWindowRect(fg, out var rect)) return false;
        var monitor = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
        if (monitor != 0)
        {
            var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(monitor, ref mi))
            {
                return rect.Left <= mi.rcMonitor.Left && rect.Top <= mi.rcMonitor.Top &&
                       rect.Right >= mi.rcMonitor.Right && rect.Bottom >= mi.rcMonitor.Bottom;
            }
        }
        int sw = GetSystemMetrics(0);
        int sh = GetSystemMetrics(1);
        return rect.Left <= 0 && rect.Top <= 0 && (rect.Right - rect.Left) >= sw && (rect.Bottom - rect.Top) >= sh;
    }

    private static Color ParseHexColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        hex = hex.Trim().TrimStart('#');
        try
        {
            if (hex.Length == 6)
                return Color.FromArgb(255, byte.Parse(hex[0..2], NumberStyles.HexNumber), byte.Parse(hex[2..4], NumberStyles.HexNumber), byte.Parse(hex[4..6], NumberStyles.HexNumber));
            if (hex.Length == 8)
                return Color.FromArgb(byte.Parse(hex[0..2], NumberStyles.HexNumber), byte.Parse(hex[2..4], NumberStyles.HexNumber), byte.Parse(hex[4..6], NumberStyles.HexNumber), byte.Parse(hex[6..8], NumberStyles.HexNumber));
        }
        catch { }
        return fallback;
    }

    private sealed class CachedLineGeometry(
        string text,
        CanvasCachedGeometry fill,
        CanvasCachedGeometry? stroke,
        Rect bounds,
        float fontSize) : IDisposable
    {
        public string Text { get; } = text;
        public CanvasCachedGeometry Fill { get; } = fill;
        public CanvasCachedGeometry? Stroke { get; } = stroke;
        public Rect Bounds { get; } = bounds;
        public float FontSize { get; } = fontSize;

        public void Dispose()
        {
            Fill.Dispose();
            Stroke?.Dispose();
        }
    }

    private delegate nint LowLevelMouseProc(int nCode, nint wParam, nint lParam);

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    [StructLayout(LayoutKind.Sequential)] private struct STYLESTRUCT { public uint styleOld; public uint styleNew; }
    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public nuint dwExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")] private static unsafe extern int GetClassNameW(nint hWnd, char* lpClassName, int nMaxCount);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hWnd, uint dwFlags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFO lpmi);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);
    [DllImport("user32.dll")] private static extern nint SetWindowsHookExW(int idHook, LowLevelMouseProc lpfn, nint hMod, uint dwThreadId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnhookWindowsHookEx(nint hhk);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern uint GetDoubleClickTime();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? lpModuleName);
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);
}
