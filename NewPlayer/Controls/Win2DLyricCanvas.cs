using System.Diagnostics;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NewPlayer.Models;
using Windows.Foundation;
using Windows.UI;

namespace NewPlayer.Controls;

/// <summary>
/// Seamless alpha-transparent Win2D immersive lyric renderer using CanvasControl + CompositionTarget.Rendering
/// (avoids SwapChainPanel-over-SwapChainPanel light-box compositing artifacts over FluidCoverBackground).
/// </summary>
public sealed class Win2DLyricCanvas : UserControl
{
    private readonly CanvasControl _canvas;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastFrameTimeSec;
    private ParsedLyrics _lyrics = ParsedLyrics.Empty;
    private Func<TimeSpan>? _positionProvider;

    private float _scrollY;
    private float _scrollVelocity;
    private float _targetScrollY;
    private DateTimeOffset _manualScrollUntil = DateTimeOffset.MinValue;
    private int _activeIndex = -1;
    private int _hoveredIndex = -1;

    private readonly List<LineLayoutCache> _layouts = [];
    private float _lastLayoutWidth;
    private float _lastLayoutHeight;
    private bool _layoutsDirty = true;
    private bool _isRenderingHooked;
    private bool _overlayVisible;

    public bool ShowTranslation { get; set; } = true;
    public bool ShowRomaji { get; set; } = false;
    public string ScaleMode { get; set; } = "Auto"; // "Auto" | "Custom"
    public int ScalePercent { get; set; } = 100;    // 60 ~ 180 (%)

    public event Action<TimeSpan>? SeekRequested;

    public Win2DLyricCanvas()
    {
        Background = new SolidColorBrush(Colors.Transparent);

        _canvas = new CanvasControl
        {
            ClearColor = Color.FromArgb(0, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        _canvas.Draw += Canvas_Draw;
        _canvas.PointerWheelChanged += Canvas_PointerWheelChanged;
        _canvas.PointerMoved += Canvas_PointerMoved;
        _canvas.PointerExited += (_, _) => _hoveredIndex = -1;
        _canvas.PointerPressed += Canvas_PointerPressed;

        Content = _canvas;
        Loaded += (_, _) => HookRendering(_overlayVisible);
        Unloaded += (_, _) =>
        {
            HookRendering(false);
            ClearLayouts();
            _canvas.RemoveFromVisualTree();
        };
    }

    public void SetOverlayVisible(bool visible)
    {
        _overlayVisible = visible;
        HookRendering(visible && IsLoaded);
        if (visible)
            _canvas.Invalidate();
    }

    private void HookRendering(bool enable)
    {
        if (enable && !_isRenderingHooked)
        {
            _lastFrameTimeSec = _clock.Elapsed.TotalSeconds;
            CompositionTarget.Rendering += OnCompositionRendering;
            _isRenderingHooked = true;
        }
        else if (!enable && _isRenderingHooked)
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            _isRenderingHooked = false;
        }
    }

    private void OnCompositionRendering(object? sender, object e)
    {
        if (!_canvas.ReadyToDraw || ActualWidth <= 0 || ActualHeight <= 0 || Visibility != Visibility.Visible)
            return;

        double now = _clock.Elapsed.TotalSeconds;
        float dt = Math.Clamp((float)(now - _lastFrameTimeSec), 0.001f, 0.05f);
        _lastFrameTimeSec = now;

        UpdatePhysics(dt);
        _canvas.Invalidate();
    }

    public void BindPositionProvider(Func<TimeSpan> provider) => _positionProvider = provider;

    public void SetLyrics(ParsedLyrics lyrics)
    {
        _lyrics = lyrics ?? ParsedLyrics.Empty;
        _activeIndex = -1;
        _scrollY = 0;
        _scrollVelocity = 0;
        _targetScrollY = 0;
        _layoutsDirty = true;
        _canvas.Invalidate();
    }

    public void InvalidateStyle()
    {
        _layoutsDirty = true;
        _canvas.Invalidate();
    }

    private void ClearLayouts()
    {
        foreach (var l in _layouts)
        {
            l.MainLayout?.Dispose();
            l.TransLayout?.Dispose();
            l.RomaLayout?.Dispose();
        }
        _layouts.Clear();
    }

    private void RebuildLayouts(ICanvasResourceCreator creator, float width, float height)
    {
        ClearLayouts();
        _lastLayoutWidth = width;
        _lastLayoutHeight = height;
        _layoutsDirty = false;

        float usableWidth = MathF.Max(200f, width - 64f);
        float mainFontSize;
        if (string.Equals(ScaleMode, "Custom", StringComparison.OrdinalIgnoreCase))
        {
            float ratio = Math.Clamp(ScalePercent, 60, 180) / 100f;
            mainFontSize = 27f * ratio;
        }
        else
        {
            // Responsive auto font size adapting cleanly to viewport width & height
            mainFontSize = Math.Clamp(MathF.Min(width * 0.044f, height * 0.046f), 20f, 38f);
        }
        float subFontSize = MathF.Max(12f, mainFontSize * 0.62f);

        using var mainFormat = new CanvasTextFormat
        {
            FontFamily = "Microsoft YaHei UI",
            FontSize = mainFontSize,
            FontWeight = FontWeights.Bold,
            WordWrapping = CanvasWordWrapping.Wrap
        };
        using var subFormat = new CanvasTextFormat
        {
            FontFamily = "Microsoft YaHei UI",
            FontSize = subFontSize,
            FontWeight = FontWeights.Normal,
            WordWrapping = CanvasWordWrapping.Wrap
        };

        float y = 0f;
        for (int i = 0; i < _lyrics.Lines.Count; i++)
        {
            var line = _lyrics.Lines[i];
            var mainLayout = new CanvasTextLayout(creator, line.Text, mainFormat, usableWidth, 400f);
            float h = (float)mainLayout.LayoutBounds.Height + 6f;

            CanvasTextLayout? transLayout = null;
            if (ShowTranslation && !string.IsNullOrWhiteSpace(line.Translation))
            {
                transLayout = new CanvasTextLayout(creator, line.Translation, subFormat, usableWidth, 200f);
                h += (float)transLayout.LayoutBounds.Height + 6f;
            }

            CanvasTextLayout? romaLayout = null;
            if (ShowRomaji && !string.IsNullOrWhiteSpace(line.Romaji))
            {
                romaLayout = new CanvasTextLayout(creator, line.Romaji, subFormat, usableWidth, 200f);
                h += (float)romaLayout.LayoutBounds.Height + 4f;
            }

            _layouts.Add(new LineLayoutCache
            {
                Line = line,
                MainLayout = mainLayout,
                TransLayout = transLayout,
                RomaLayout = romaLayout,
                TopY = y,
                Height = h,
                CurrentScale = 0.94f,
                CurrentOpacity = 0.35f
            });

            y += h + 26f;
        }
    }

    private void UpdatePhysics(float dt)
    {
        long posMs = (long)(_positionProvider?.Invoke().TotalMilliseconds ?? 0);

        if (_lyrics.Lines.Count > 0)
        {
            int idx = _lyrics.FindActiveLineIndex(posMs);
            _activeIndex = idx;

            if (DateTimeOffset.UtcNow >= _manualScrollUntil && idx >= 0 && idx < _layouts.Count)
            {
                float viewportH = (float)ActualHeight;
                float focusY = viewportH * 0.38f;
                var active = _layouts[idx];
                _targetScrollY = active.TopY + active.Height * 0.5f - focusY;
            }
        }

        const float stiffness = 115f;
        const float damping = 21.5f;
        float displacement = _targetScrollY - _scrollY;
        float accel = displacement * stiffness - _scrollVelocity * damping;
        _scrollVelocity += accel * dt;
        _scrollY += _scrollVelocity * dt;

        for (int i = 0; i < _layouts.Count; i++)
        {
            var item = _layouts[i];
            bool isActive = i == _activeIndex;
            bool isHovered = i == _hoveredIndex;
            int dist = _activeIndex >= 0 ? Math.Abs(i - _activeIndex) : i;

            float targetScale = isActive ? 1.04f : (isHovered ? 0.98f : 0.93f);
            float targetOpacity = isActive ? 1.0f : (isHovered ? 0.72f : MathF.Max(0.18f, 0.50f - dist * 0.075f));

            float lerp = 1f - MathF.Exp(-10f * dt);
            item.CurrentScale += (targetScale - item.CurrentScale) * lerp;
            item.CurrentOpacity += (targetOpacity - item.CurrentOpacity) * lerp;
        }
    }

    private void Canvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        float w = (float)sender.ActualWidth;
        float h = (float)sender.ActualHeight;
        if (w <= 0 || h <= 0) return;

        if (_lyrics.Lines.Count == 0)
        {
            using var emptyFmt = new CanvasTextFormat
            {
                FontFamily = "Microsoft YaHei UI",
                FontSize = 20f,
                HorizontalAlignment = CanvasHorizontalAlignment.Center,
                VerticalAlignment = CanvasVerticalAlignment.Center
            };
            ds.DrawText(_lyrics.IsInstrumental ? "纯音乐，请欣赏" : "暂无歌词", new Rect(0, 0, w, h),
                Color.FromArgb(165, 235, 235, 240), emptyFmt);
            return;
        }

        if (_layoutsDirty || MathF.Abs(w - _lastLayoutWidth) > 8f ||
            (string.Equals(ScaleMode, "Auto", StringComparison.OrdinalIgnoreCase) && MathF.Abs(h - _lastLayoutHeight) > 12f))
        {
            RebuildLayouts(sender, w, h);
        }

        long posMs = (long)(_positionProvider?.Invoke().TotalMilliseconds ?? 0);
        const float leftMargin = 28f;

        for (int i = 0; i < _layouts.Count; i++)
        {
            var item = _layouts[i];
            float drawY = item.TopY - _scrollY;
            if (drawY + item.Height < -80f || drawY > h + 80f)
                continue;

            float edgeFactor = 1f;
            if (drawY < 60f) edgeFactor = Math.Clamp((drawY + 40f) / 100f, 0f, 1f);
            else if (drawY > h - 90f) edgeFactor = Math.Clamp((h - drawY + 20f) / 110f, 0f, 1f);

            float alpha = Math.Clamp(item.CurrentOpacity * edgeFactor, 0f, 1f);
            if (alpha <= 0.01f) continue;

            byte aByte = (byte)(alpha * 255);
            bool isActive = i == _activeIndex;

            if (i == _hoveredIndex)
            {
                ds.FillRoundedRectangle(leftMargin - 12f, drawY - 6f, w - leftMargin * 2f + 16f, item.Height + 12f, 10f, 10f,
                    Color.FromArgb(22, 255, 255, 255));
            }

            var prevTransform = ds.Transform;
            ds.Transform = Matrix3x2.CreateScale(item.CurrentScale, new Vector2(leftMargin, drawY + item.Height * 0.5f));

            if (isActive && item.MainLayout is not null)
                DrawActiveKaraokeLine(ds, item, leftMargin, drawY, posMs, alpha);
            else if (item.MainLayout is not null)
                ds.DrawTextLayout(item.MainLayout, leftMargin, drawY, Color.FromArgb(aByte, 244, 244, 245));

            float subY = drawY + (float)(item.MainLayout?.LayoutBounds.Height ?? 0) + 6f;
            if (item.TransLayout is not null)
            {
                byte subA = (byte)(alpha * (isActive ? 215 : 165));
                ds.DrawTextLayout(item.TransLayout, leftMargin, subY, Color.FromArgb(subA, 224, 224, 234));
                subY += (float)item.TransLayout.LayoutBounds.Height + 4f;
            }
            if (item.RomaLayout is not null)
            {
                byte romaA = (byte)(alpha * 150);
                ds.DrawTextLayout(item.RomaLayout, leftMargin, subY, Color.FromArgb(romaA, 200, 200, 215));
            }

            ds.Transform = prevTransform;
        }
    }

    private static void DrawActiveKaraokeLine(
        CanvasDrawingSession ds,
        LineLayoutCache item,
        float x,
        float y,
        long posMs,
        float alpha)
    {
        var layout = item.MainLayout!;
        byte dimA = (byte)(alpha * 115);
        byte brightA = (byte)(alpha * 255);

        ds.DrawTextLayout(layout, x, y, Color.FromArgb(dimA, 244, 244, 245));

        if (item.Line.HasSyllables)
        {
            int charCursor = 0;
            foreach (var syl in item.Line.Syllables)
            {
                int len = syl.Text.Length;
                if (len <= 0) continue;

                float sylProgress = syl.DurationMs <= 0
                    ? (posMs >= syl.StartMs ? 1f : 0f)
                    : Math.Clamp((posMs - syl.StartMs) / (float)syl.DurationMs, 0f, 1f);

                if (sylProgress > 0f)
                {
                    var regions = layout.GetCharacterRegions(charCursor, len);
                    foreach (var reg in regions)
                    {
                        var b = reg.LayoutBounds;
                        float clipW = (float)b.Width * sylProgress;
                        var clipRect = new Rect(x + b.X - 1, y + b.Y - 4, clipW + 2, b.Height + 8);
                        using var layer = ds.CreateLayer(1f, clipRect);
                        ds.DrawTextLayout(layout, x, y, Color.FromArgb(brightA, 255, 255, 255));
                    }
                }
                charCursor += len;
            }
        }
        else
        {
            float progress = Math.Clamp((posMs - item.Line.StartMs) / (float)Math.Max(300, item.Line.DurationMs), 0f, 1f);
            var bounds = layout.LayoutBounds;
            var clipRect = new Rect(x - 2, y - 4, (bounds.Width + 6) * progress, bounds.Height + 12);
            using var layer = ds.CreateLayer(1f, clipRect);
            ds.DrawTextLayout(layout, x, y, Color.FromArgb(brightA, 255, 255, 255));
        }
    }

    private void Canvas_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(_canvas).Properties.MouseWheelDelta;
        _manualScrollUntil = DateTimeOffset.UtcNow.AddSeconds(3.5);
        float maxScroll = _layouts.Count > 0 ? _layouts[^1].TopY : 0f;
        _targetScrollY = Math.Clamp(_targetScrollY - delta * 0.85f, -120f, maxScroll);
        e.Handled = true;
    }

    private void Canvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(_canvas).Position;
        _hoveredIndex = HitTestLine((float)pt.Y);
    }

    private void Canvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pt = e.GetCurrentPoint(_canvas).Position;
        int idx = HitTestLine((float)pt.Y);
        if (idx >= 0 && idx < _layouts.Count)
        {
            _manualScrollUntil = DateTimeOffset.MinValue;
            SeekRequested?.Invoke(TimeSpan.FromMilliseconds(_layouts[idx].Line.StartMs));
        }
    }

    private int HitTestLine(float pointerY)
    {
        float contentY = pointerY + _scrollY;
        for (int i = 0; i < _layouts.Count; i++)
        {
            var l = _layouts[i];
            if (contentY >= l.TopY - 8f && contentY <= l.TopY + l.Height + 8f)
                return i;
        }
        return -1;
    }

    private sealed class LineLayoutCache
    {
        public required LyricLine Line { get; init; }
        public CanvasTextLayout? MainLayout { get; init; }
        public CanvasTextLayout? TransLayout { get; init; }
        public CanvasTextLayout? RomaLayout { get; init; }
        public float TopY { get; init; }
        public float Height { get; init; }
        public float CurrentScale { get; set; }
        public float CurrentOpacity { get; set; }
    }
}
