using System.Diagnostics;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NewPlayer.Models;

namespace NewPlayer.Controls;

/// <summary>Schedules lyric changes and gestures. Composition owns all motion between changes.</summary>
public sealed class Win2DLyricCanvas : UserControl
{
    private readonly Grid _host = new();
    private readonly Grid _canvas = new();
    private readonly TextBlock _empty = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        FontSize = 20, Foreground = new SolidColorBrush(Colors.White), Opacity = 0.68,
        Visibility = Visibility.Collapsed
    };
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _followTimer = new(), _lineTimer = new();
    private readonly LyricScroll _scroll = new();
    private readonly LyricDisplay _display = new();
    private ParsedLyrics _lyrics = ParsedLyrics.Empty;
    private Func<TimeSpan>? _positionProvider;
    private ILyricView? _surface;
    private Grid? _hdrBackdropHost;
    private ILyricBackdrop? _hdrBackdrop;
    private XamlRoot? _attachedRoot;
    private ListView? _textView;
    private int _textIndex = -2, _active = -1, _hover = -1;
    private bool _open, _playing, _disposed, _pendingLayout, _hdrFailed, _followOnSeek;
    private double _rasterScale, _lastGesture, _sampleAt, _sampleMs;
    private double Now => _clock.Elapsed.TotalSeconds;
    private double PositionMs => _sampleMs + (_playing ? (Now - _sampleAt) * 1000 : 0);
    private bool Visible => _open && !_disposed && (IsLoaded || _hdrBackdropHost is { IsLoaded: true });

    public bool ShowTranslation { get; set; } = true;
    public bool ShowRomaji { get; set; }
    public string ScaleMode { get; set; } = "Auto";
    public int ScalePercent { get; set; } = 100;
    public bool HdrEnabled { get; set; }
    public bool HdrSeekGlowEnabled { get; set; } = true;
    public bool ShowLyricsContent { get; private set; } = true;
    public bool IsHdrActive => _surface is LyricHdrView;
    internal WindowId? OutputWindow { get; set; }
    public int HdrNits { get; set; } = 600;
    public int HdrSeekGlowNits { get; set; } = 600;
    public event Action<TimeSpan>? SeekRequested;
    public event Action<bool>? BrowsingChanged;
    public event Action? HdrStateChanged;

    public void SetSeekGlow(bool active, Windows.Foundation.Rect railRect, float cursorX, float ratio, bool onPlayed)
    {
        if (_surface is LyricHdrView hdr)
            hdr.SetSeekGlow(active, railRect, cursorX, ratio, onPlayed);
    }

    public Win2DLyricCanvas()
    {
        _display.Changed += () => { _hdrFailed = false; InvalidateStyle(); };
        HorizontalContentAlignment = HorizontalAlignment.Stretch;
        VerticalContentAlignment = VerticalAlignment.Stretch;
        Background = _host.Background = _canvas.Background = new SolidColorBrush(Colors.Transparent);
        _host.Children.Add(_canvas);
        _host.Children.Add(_empty);
        Content = _host;
        _canvas.SizeChanged += (_, _) => InvalidateStyle();
        _canvas.PointerMoved += (_, e) =>
        {
            if (_scroll.Browsing && Now - _lastGesture < 0.265) return;
            SetHover(HitTest(e.GetCurrentPoint(_canvas).Position.Y));
        };
        _canvas.PointerExited += (_, _) => SetHover(-1);
        _canvas.Tapped += (_, e) =>
        {
            int index = HitTest(e.GetPosition(_canvas).Y);
            if (index < 0 || index >= _lyrics.Lines.Count) return;
            // Keep the tapped row onscreen until the player confirms the new
            // time. Following the old clock first would scroll back and forth.
            _followOnSeek = _scroll.Browsing && index != _active && SeekRequested is not null;
            SeekRequested?.Invoke(TimeSpan.FromMilliseconds(_lyrics.Lines[index].StartMs));
            if (!_followOnSeek) FollowPlayback();
            e.Handled = true;
        };
        _followTimer.Tick += (_, _) => ScheduleFollow();
        _lineTimer.Tick += (_, _) =>
        {
            _lineTimer.Stop();
            if (Visible && _playing) UpdateLine(PositionMs, false);
        };
        Loaded += (_, _) =>
        {
            if (_disposed) return;
            _attachedRoot = XamlRoot;
            _rasterScale = _attachedRoot.RasterizationScale;
            _attachedRoot.Changed += RootChanged;
            if (_open) Resume();
        };
        Unloaded += (_, _) => { DetachRoot(); Suspend(); };
    }

    private void RootChanged(XamlRoot root, XamlRootChangedEventArgs args)
    {
        if (_rasterScale == root.RasterizationScale) return;
        _rasterScale = root.RasterizationScale;
        InvalidateStyle();
    }

    private void DetachRoot()
    {
        if (_attachedRoot is not null) _attachedRoot.Changed -= RootChanged;
        _attachedRoot = null;
    }

    public void Release()
    {
        if (_disposed) return;
        _disposed = true;
        DetachRoot();
        Suspend();
    }

    private void Suspend(bool keepDisplay = false)
    {
        if (!keepDisplay)
        {
            _display.Dispose();
            _hdrFailed = false;
        }
        _lineTimer.Stop();
        EndBrowsing();
        _hover = -1;
        bool wasHdr = _surface is LyricHdrView;
        _surface?.Dispose();
        _surface = null;
        if (wasHdr) HdrStateChanged?.Invoke();
        if (_textView is not null)
        {
            _host.Children.Remove(_textView);
            _textView = null;
        }
    }

    private void Resume()
    {
        UpdateDisplay();
        Sample(_positionProvider?.Invoke() ?? TimeSpan.FromMilliseconds(PositionMs));
        _active = _lyrics.FindActiveLineIndex((long)PositionMs);
        InvalidateStyle();
        ScheduleLine();
    }

    public void BindPositionProvider(Func<TimeSpan> provider) => _positionProvider = provider;

    internal void AttachHdrBackdrop(Grid host, ILyricBackdrop backdrop)
    {
        if (_hdrBackdropHost is not null) _hdrBackdropHost.SizeChanged -= OnBackdropHostSizeChanged;
        _hdrBackdropHost = host;
        _hdrBackdrop = backdrop;
        _hdrBackdropHost.SizeChanged += OnBackdropHostSizeChanged;
    }

    private void OnBackdropHostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_surface is LyricHdrView) InvalidateStyle();
    }

    internal void UpdateDisplay()
    {
        var root = XamlRoot ?? _hdrBackdropHost?.XamlRoot;
        int targetNits = HdrSeekGlowEnabled ? Math.Max(HdrNits, HdrSeekGlowNits) : HdrNits;
        if (!HdrEnabled) _display.Dispose();
        else if (Visible && (OutputWindow ?? root?.ContentIslandEnvironment?.AppWindowId) is { } id)
            _display.Configure(id, HdrEnabled, targetNits);
    }

    public void UpdateLuminance()
    {
        UpdateDisplay();
        if (_surface is LyricHdrView hdr)
            hdr.SetLuminanceTargets(HdrNits, HdrSeekGlowNits);
    }

    public void SetLyricsContentVisible(bool visible)
    {
        if (ShowLyricsContent == visible) return;
        ShowLyricsContent = visible;
        _empty.Visibility = visible && _lyrics.Lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!Visible) return;
        if (visible)
        {
            Resume();
            return;
        }
        // Keep the HDR backdrop alive without scheduling hidden lines or retaining glyphs.
        if (_surface is LyricHdrView hdr)
        {
            _lineTimer.Stop();
            EndBrowsing();
            _hover = -1;
            hdr.SetLyricsVisible(false);
        }
        else
        {
            Suspend(keepDisplay: true);
        }
    }

    public void SetOverlayVisible(bool visible)
    {
        if (_open == visible || _disposed) return;
        _open = visible;
        if (!visible) Suspend();
        else if (IsLoaded) Resume();
    }

    public void SetLyrics(ParsedLyrics lyrics)
    {
        if (ReferenceEquals(_lyrics, lyrics)) return;
        Suspend(keepDisplay: Visible);
        _lyrics = lyrics;
        if (Visible) Resume();
    }

    public void SetPlaying(bool playing)
    {
        if (_playing == playing) return;
        double position = PositionMs;
        _playing = playing;
        Sample(Visible && _positionProvider != null ? _positionProvider() : TimeSpan.FromMilliseconds(position));
        if (Visible) UpdateLine(PositionMs, true);
    }

    private void Sample(TimeSpan position)
    {
        _sampleAt = Now;
        _sampleMs = position.TotalMilliseconds;
    }

    public void RefreshPosition()
    {
        if (!Visible) return;
        if (_positionProvider != null) Sample(_positionProvider());
        if (_followOnSeek) EndBrowsing();
        UpdateLine(PositionMs, true);
    }

    public void SamplePosition(TimeSpan position)
    {
        if (!Visible || !ShowLyricsContent) return;
        double correction = position.TotalMilliseconds - PositionMs;
        Sample(position);
        // Keep the in-flight masks on the compositor. Rebuild only for a seek,
        // a stalled media clock, or entry into a different line.
        bool discontinuity = Math.Abs(correction) >= 120;
        int current = _lyrics.FindActiveLineIndex((long)_sampleMs);
        if (discontinuity || current > _active)
            UpdateLine(_sampleMs, discontinuity);
        else if (Math.Abs(correction) > 30) ScheduleLine();
    }

    private void UpdateLine(double ms, bool resync)
    {
        int next = _lyrics.FindActiveLineIndex((long)ms);
        if (next != _active || resync)
        {
            _active = next;
            if (_textView != null) UpdateTextView(TimeSpan.FromMilliseconds(ms));
            else Render(resync: true);
        }
        ScheduleLine();
    }

    private void ScheduleLine()
    {
        _lineTimer.Stop();
        if (!_playing || !Visible || !ShowLyricsContent || _active + 1 >= _lyrics.Lines.Count) return;
        double delay = _lyrics.Lines[_active + 1].StartMs - PositionMs;
        _lineTimer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(delay, 1, 60000));
        _lineTimer.Start();
    }

    public void InvalidateStyle()
    {
        if (!Visible || _pendingLayout) return;
        _pendingLayout = true;
        // A layout pass can change width, height, DPI and preferences together.
        DispatcherQueue.TryEnqueue(() =>
        {
            _pendingLayout = false;
            if (!Visible) return;
            bool wasHdr = _surface is LyricHdrView;
            _surface?.Dispose();
            _surface = null;
            _empty.Text = _lyrics.IsInstrumental ? "纯音乐，请欣赏" : "暂无歌词";
            _empty.Visibility = ShowLyricsContent && _lyrics.Lines.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_textView != null) FillTextView();
            else Render(resync: true, snap: true);
            if (wasHdr != (_surface is LyricHdrView)) HdrStateChanged?.Invoke();
        });
    }

    private void Render(bool resync = false, bool snap = false)
    {
        if (!Visible || _pendingLayout || _textView != null) return;
        bool hasLyricArea = ShowLyricsContent && _lyrics.Lines.Count > 0 &&
                            _canvas.ActualWidth >= 1 && _canvas.ActualHeight >= 1;
        bool canHdrBackdrop = _display.Light.IsHdr && !_hdrFailed &&
                              _hdrBackdropHost is { IsLoaded: true, ActualWidth: >= 1, ActualHeight: >= 1 };
        if (!hasLyricArea && !canHdrBackdrop) return;
        try
        {
            if (_surface is null)
            {
                double cw = _canvas.ActualWidth >= 1 ? _canvas.ActualWidth : 640;
                double ch = _canvas.ActualHeight >= 1 ? _canvas.ActualHeight : 480;
                float font = ScaleMode == "Custom" ? 27f * Math.Clamp(ScalePercent, 60, 180) / 100f
                    : (float)Math.Clamp(Math.Min(cw * 0.056, ch * 0.064), 20, 38);
                _surface = CreateView(font, hasLyricArea);
                snap = true;
                HdrStateChanged?.Invoke();
            }
            bool motion = Motion.Enabled;
            _scroll.Track(_active, snap || !motion);
            _surface.Update(_scroll.Target, _active, _scroll.Browsing, _hover, PositionMs,
                _playing, resync, snap, motion, Now);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine(ex);
            bool wasHdr = _surface is LyricHdrView;
            _surface?.Dispose();
            _surface = null;
            if (wasHdr) HdrStateChanged?.Invoke();
            if (hasLyricArea) ShowTextView();
        }
    }

    private ILyricView CreateView(float font, bool drawLyrics)
    {
        if (_display.Light.IsHdr && !_hdrFailed)
        {
            try
            {
                var hdr = new LyricHdrView(_canvas, _lyrics, ShowTranslation, ShowRomaji, font, _display.Light, () => Now,
                    _hdrBackdropHost, _hdrBackdrop, HdrNits, HdrSeekGlowNits, drawLyrics);
                hdr.Failed += () =>
                {
                    if (_surface != hdr) return;
                    _hdrFailed = true;
                    InvalidateStyle();
                };
                return hdr;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Debug.WriteLine(ex);
                _hdrFailed = true;
            }
        }
        return new LyricSurface(_canvas, _lyrics, ShowTranslation, ShowRomaji, font);
    }

    public void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        if (!Visible || _textView != null || _lyrics.Lines.Count == 0) return;
        var input = e.GetCurrentPoint(_canvas).Properties;
        if (input.IsHorizontalMouseWheel || input.MouseWheelDelta == 0) return;
        e.Handled = true;
        ScrollBy(input.MouseWheelDelta);
    }

    internal void ScrollBy(int delta)
    {
        if (!Visible || _textView != null || _lyrics.Lines.Count == 0) return;
        _followOnSeek = false;
        double now = Now;
        bool starting = !_scroll.Browsing;
        if (starting) _scroll.Track(_active, true);
        else _scroll.Advance(now - _lastGesture);
        _lastGesture = now;
        _scroll.Wheel(delta, _lyrics.Lines.Count, now);
        _hover = -1;
        if (starting)
        {
            BrowsingChanged?.Invoke(true);
            ScheduleFollow();
        }
        Render();
    }

    private void ScheduleFollow()
    {
        _followTimer.Stop();
        double remaining = _scroll.Remaining(Now);
        if (remaining <= 0) { FollowPlayback(); return; }
        _followTimer.Interval = TimeSpan.FromSeconds(Math.Max(0.016, remaining));
        _followTimer.Start();
    }

    public void FollowPlayback()
    {
        EndBrowsing();
        Render();
    }

    private void EndBrowsing()
    {
        _followOnSeek = false;
        _followTimer.Stop();
        if (!_scroll.Browsing) return;
        _scroll.Follow();
        BrowsingChanged?.Invoke(false);
    }

    private int HitTest(double y) => _surface?.HitTest(y, Now) ?? -1;

    private void SetHover(int index)
    {
        if (_hover == index) return;
        _hover = index;
        Render();
    }

    private void ShowTextView()
    {
        EndBrowsing();
        _textView = new ListView
        {
            Background = new SolidColorBrush(Colors.Transparent), Foreground = new SolidColorBrush(Colors.White),
            FontSize = 20, IsItemClickEnabled = true, IsTabStop = false
        };
        _textView.ItemClick += (_, e) =>
        {
            if (e.ClickedItem is TextBlock { Tag: LyricLine line })
                SeekRequested?.Invoke(TimeSpan.FromMilliseconds(line.StartMs));
        };
        _host.Children.Add(_textView);
        FillTextView();
    }

    private void FillTextView()
    {
        if (_textView is null) return;
        _textIndex = -2;
        _textView.Items.Clear();
        double fontSize = ScaleMode == "Custom" ? 24 * Math.Clamp(ScalePercent, 60, 180) / 100d : 24;
        foreach (var line in _lyrics.Lines)
        {
            string text = line.Text;
            if (ShowTranslation && !string.IsNullOrWhiteSpace(line.Translation)) text += "\n" + line.Translation;
            if (ShowRomaji && !string.IsNullOrWhiteSpace(line.Romaji)) text += "\n" + line.Romaji;
            _textView.Items.Add(new TextBlock
            {
                Tag = line, Text = text, Opacity = 0.6, TextWrapping = TextWrapping.Wrap,
                FontSize = fontSize, Margin = new Thickness(6, 10, 6, 10)
            });
        }
        if (_lyrics.Lines.Count == 0)
            _textView.Items.Add(_lyrics.IsInstrumental ? "纯音乐，请欣赏" : "暂无歌词");
        UpdateTextView(TimeSpan.FromMilliseconds(PositionMs));
    }

    private void UpdateTextView(TimeSpan time)
    {
        if (!_open || _textView is null) return;
        int active = _lyrics.FindActiveLineIndex((long)time.TotalMilliseconds);
        if (_textIndex == active) return;
        if (_textIndex >= 0 && _textView.Items[_textIndex] is TextBlock old) old.Opacity = 0.6;
        _textView.SelectedIndex = _textIndex = active;
        if (active < 0) return;
        var current = (TextBlock)_textView.Items[active];
        current.Opacity = 1;
        _textView.ScrollIntoView(current);
    }
}
