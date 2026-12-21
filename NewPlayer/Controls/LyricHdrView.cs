using System.Diagnostics;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NewPlayer.Models;
using Windows.Foundation;
using Windows.Graphics.DirectX;

namespace NewPlayer.Controls;

// WinUI 3 composes CompositionDrawingSurface content into an SDR target, so FP16 pixels
// above 1.0 are clipped there. On an HDR output the lyric viewport is drawn into a linear
// scRGB swap chain instead, which DWM presents without clipping.
// Because WinUI 3 SwapChainPanel punches a hole through XAML behind it, the swap chain
// renders the opaque dark/fluid backdrop as well so Light-theme Mica never bleeds through.
internal sealed class LyricHdrView : ILyricView
{
    private const float ActiveScale = LyricSurface.ActiveScale;
    private const float TranslationAlpha = 212 / 255f, RomajiAlpha = 176 / 255f, HoverAlpha = 23 / 255f;
    private const float Far = 100000;
    private const double FluidStepSeconds = 1.0 / 18.0;
    private readonly Grid _panelHost;
    private readonly ILyricBackdrop? _backdrop;
    private readonly ParsedLyrics _lyrics;
    private readonly bool _translation, _romaji;
    private readonly LyricLuminance _light;
    private readonly Func<double> _clock;
    private readonly CanvasDevice _device;
    private readonly CanvasTextFormat _main, _sub;
    private readonly float _width, _height, _inset, _gap, _tolerance;
    private readonly float _panelWidth, _panelHeight, _lyricX, _lyricY;
    private readonly Dictionary<int, Row> _rows = [];
    private LyricSwapChain? _output;
    private CanvasSolidColorBrush? _ink;
    private CanvasLinearGradientBrush? _baseGradient, _veilGradient, _glowFade;
    private CanvasRenderTarget? _scaledCover;
    private int _first, _last, _active = -1, _hover = -1, _outgoing = -1;
    private LyricTravel _travel;
    private double _positionMs, _positionAt;
    private bool _animating;
    private double _fluidElapsed, _fluidAnchor, _lastDraw = double.NegativeInfinity;
    private bool _browsing, _playing, _motion, _rendering, _failed, _closed, _dirty = true;
    private bool _drawLyrics = true;
    private float _lyricHighlight, _seekGlowHighlight;
    private bool _glowActive, _glowOnPlayed;
    private Rect _glowRailRect;
    private float _glowCursorX, _glowRatio;

    /// <summary>Raised on the UI thread when presenting fails, e.g. after a device loss.</summary>
    public event Action? Failed;

    public LyricHdrView(Grid host, ParsedLyrics lyrics, bool translation, bool romaji, float font,
        LyricLuminance light, Func<double> clock, Grid? backdropHost = null, ILyricBackdrop? backdrop = null,
        int lyricNits = 600, int seekGlowNits = 600, bool drawLyrics = true)
    {
        if (!light.IsHdr) throw new ArgumentException("An HDR output is required.", nameof(light));
        _lyrics = lyrics;
        _translation = translation;
        _romaji = romaji;
        _light = light;
        _lyricHighlight = light.ResolveTarget(lyricNits);
        _seekGlowHighlight = light.ResolveTarget(seekGlowNits);
        _drawLyrics = drawLyrics;
        _clock = clock;
        _backdrop = backdrop;
        _width = MathF.Max(1f, (float)host.ActualWidth);
        _height = MathF.Max(1f, (float)host.ActualHeight);
        bool useBackdropHost = backdropHost is { IsLoaded: true, ActualWidth: >= 1, ActualHeight: >= 1 };
        _panelHost = useBackdropHost ? backdropHost! : host;
        _panelWidth = MathF.Max(1f, (float)_panelHost.ActualWidth);
        _panelHeight = MathF.Max(1f, (float)_panelHost.ActualHeight);
        if (useBackdropHost && host.ActualWidth >= 1 && host.ActualHeight >= 1)
        {
            var origin = host.TransformToVisual(_panelHost).TransformPoint(new Point(0, 0));
            _lyricX = (float)origin.X;
            _lyricY = (float)origin.Y;
        }
        var root = host.XamlRoot ?? _panelHost.XamlRoot;
        float dpi = 96 * (float)(root?.RasterizationScale ?? 1.0);
        _gap = LyricSurface.RowGap(font);
        _inset = LyricSurface.SideInset(_width);
        _tolerance = CanvasGeometry.ComputeFlatteningTolerance(dpi, ActiveScale);
        _device = CanvasDevice.GetSharedDevice();
        _main = LyricSurface.Format(font);
        _main.FontWeight = FontWeights.Bold;
        _sub = LyricSurface.Format(Math.Max(12, font * 0.62f));
        _fluidAnchor = clock();
        try
        {
            _ink = CanvasSolidColorBrush.CreateHdr(_device, Vector4.One);
            CreateBackdropBrushes();
            _output = new LyricSwapChain(_panelWidth, _panelHeight, dpi);
            _output.Panel.HorizontalAlignment = HorizontalAlignment.Left;
            _output.Panel.VerticalAlignment = VerticalAlignment.Top;
            _panelHost.Children.Add(_output.Panel);
            if (_backdrop is not null)
            {
                _backdrop.BackdropChanged += OnBackdropChanged;
                _backdrop.SetExternalRender(true);
                RebuildScaledCover();
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void CreateBackdropBrushes()
    {
        float w = _light.PaperWhite;
        static float VeilAlpha(byte srgbAlpha) => 1f - MathF.Pow(1f - srgbAlpha / 255f, 2.2f);
        static Vector4 LinearWithAlpha(byte r, byte g, byte b, float alpha, float white)
        {
            var c = LyricLuminance.LinearColor(r, g, b, 255, white);
            return new(c.X, c.Y, c.Z, alpha);
        }

        _baseGradient = CanvasLinearGradientBrush.CreateHdr(_device,
            [
                new(0.00f, LyricLuminance.LinearColor(46, 65, 71, 255, w)),
                new(0.65f, LyricLuminance.LinearColor(25, 28, 40, 255, w)),
                new(1.00f, LyricLuminance.LinearColor(41, 35, 48, 255, w))
            ],
            CanvasEdgeBehavior.Clamp, CanvasAlphaMode.Premultiplied,
            CanvasColorSpace.ScRgb, CanvasColorSpace.ScRgb, CanvasBufferPrecision.Precision16Float);
        _baseGradient.StartPoint = Vector2.Zero;
        _baseGradient.EndPoint = new Vector2(_panelWidth, _panelHeight);

        _veilGradient = CanvasLinearGradientBrush.CreateHdr(_device,
            [
                new(0.00f, LinearWithAlpha(9, 9, 18, VeilAlpha(0x6B), w)),
                new(0.54f, LinearWithAlpha(10, 10, 19, VeilAlpha(0x86), w)),
                new(1.00f, LinearWithAlpha(8, 9, 17, VeilAlpha(0xB1), w))
            ],
            CanvasEdgeBehavior.Clamp, CanvasAlphaMode.Premultiplied,
            CanvasColorSpace.ScRgb, CanvasColorSpace.ScRgb, CanvasBufferPrecision.Precision16Float);
        _veilGradient.StartPoint = Vector2.Zero;
        _veilGradient.EndPoint = new Vector2(_panelWidth * 0.35f, _panelHeight);
    }

    private void OnBackdropChanged()
    {
        if (_closed || _failed) return;
        try { RebuildScaledCover(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Debug.WriteLine(ex); }
        _dirty = true;
        RequestFrame();
    }

    private void RebuildScaledCover()
    {
        _scaledCover?.Dispose();
        _scaledCover = null;
        if (_backdrop?.BlurredBitmap is not { } source) return;
        float w = _light.PaperWhite;
        var scaled = new CanvasRenderTarget(_device, (float)source.Size.Width, (float)source.Size.Height, 96,
            DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
        try
        {
            using var scale = new ColorMatrixEffect
            {
                Source = source,
                ColorMatrix = new Matrix5x4 { M11 = w, M22 = w, M33 = w, M44 = 1 }
            };
            using var ds = scaled.CreateDrawingSession();
            ds.Clear(default(Windows.UI.Color));
            ds.DrawImage(scale);
            _scaledCover = scaled;
        }
        catch
        {
            scaled.Dispose();
            throw;
        }
    }

    private Row CreateRow(int index)
    {
        var line = _lyrics.Lines[index];
        float maxWidth = LyricSurface.MaxTextWidth(_width, _inset);
        using var main = new CanvasTextLayout(_device, line.Text, _main, maxWidth, 4096);
        CanvasTextLayout? Sub(string? text) => string.IsNullOrWhiteSpace(text)
            ? null : new CanvasTextLayout(_device, text, _sub, maxWidth, 4096);
        using var translation = Sub(_translation ? line.Translation : null);
        using var romaji = Sub(_romaji ? line.Romaji : null);
        var row = new Row(index);
        try
        {
            float mainHeight = (float)main.LayoutBounds.Height, height = mainHeight;
            row.GlowBounds = LyricGlow.Measure((float)main.LayoutBounds.Width, mainHeight, _main.FontSize);
            if (!string.IsNullOrWhiteSpace(line.Text)) row.Main = Cache(main);
            if (line.HasTimedWords) row.Bands = LyricSurface.MeasureWords(main, line);
            float y = mainHeight + 5;
            if (translation is not null)
            {
                float h = (float)translation.LayoutBounds.Height;
                row.Translation = Cache(translation);
                row.TranslationY = y;
                y += h + 5;
                height += 5 + h;
            }
            if (romaji is not null)
            {
                row.Romaji = Cache(romaji);
                row.RomajiY = y;
                height += 5 + (float)romaji.LayoutBounds.Height;
            }
            row.Height = height;
        }
        catch
        {
            row.Dispose();
            throw;
        }
        _rows.Add(index, row);
        return row;
    }

    // Text is filled as geometry: DrawTextLayout's contrast correction misbehaves for
    // scRGB values above 1, and one realization serves both sides of a word boundary.
    private CanvasCachedGeometry Cache(CanvasTextLayout layout)
    {
        using var glyphs = CanvasGeometry.CreateText(layout);
        return CanvasCachedGeometry.CreateFill(glyphs, _tolerance);
    }

    private Row Get(int index)
    {
        if (_rows.Count == 0)
        {
            _first = _last = index;
            CreateRow(index).Top = 0;
        }
        while (index < _first)
        {
            var top = _rows[_first].Top;
            var row = CreateRow(--_first);
            row.Top = top - row.Height - _gap;
        }
        while (index > _last)
        {
            var prev = _rows[_last];
            CreateRow(++_last).Top = prev.Top + prev.Height + _gap;
        }
        return _rows[index];
    }

    private void Evict(int index)
    {
        if (_rows.Remove(index, out var row)) row.Dispose();
    }

    private void ClearRows()
    {
        foreach (var row in _rows.Values) row.Dispose();
        _rows.Clear();
    }

    // Same curve as the compositor's CubicBezier (1/3,1)-(2/3,1) used by LyricSurface.
    private static float Ease(double from, double to, double t)
    {
        double remain = 1 - Math.Clamp(t, 0, 1);
        return (float)(to + (from - to) * remain * remain * remain);
    }

    public int HitTest(double y, double now)
    {
        y -= _travel.At(now);
        foreach (var row in _rows.Values)
            if (Math.Abs(y - row.Center - row.Lift.At(now)) <= row.Height * 0.5f + 6) return row.Index;
        return -1;
    }

    public void Update(double line, int active, bool browsing, int hover, double positionMs,
        bool playing, bool resync, bool snap, bool motion, double now)
    {
        if (_failed || _closed) return;
        if (_playing && _motion) _fluidElapsed += Math.Max(0, now - _fluidAnchor);
        _fluidAnchor = now;

        if (!_drawLyrics || _lyrics.Lines.Count == 0 || _width < 2 || _height < 2)
        {
            if (_rows.Count > 0) ClearRows();
            _active = active;
            _hover = hover;
            _browsing = browsing;
            _positionMs = positionMs;
            _positionAt = now;
            _playing = playing;
            _motion = motion;
            _dirty = true;
            RequestFrame();
            return;
        }

        int last = _lyrics.Lines.Count - 1;
        int anchor = Math.Clamp((int)line, 0, last);
        bool jump = _rows.Count == 0 || anchor < _first - 8 || anchor > _last + 8;
        if (jump) ClearRows();
        var center = Get(anchor);
        var next = Get(Math.Min(anchor + 1, last));
        float y = _height * 0.40f - center.Center - (float)(line - anchor) * (next.Center - center.Center);
        bool move = Math.Abs(y - _travel.Target) > 0.01f;
        bool instant = jump || snap || !motion;
        bool stateChanged = active != _active || browsing != _browsing || hover != _hover;
        if (move || instant)
        {
            float from = _travel.At(now);

            // Keep an overscan margin on both sides, including the departure viewport.
            float top = -y - 180, bottom = -y + _height + 180;
            while (_first > 0 && _rows[_first].Top > top) Get(_first - 1);
            while (_last < last && _rows[_last].Bottom < bottom) Get(_last + 1);
            float keepTop = Math.Min(top, -from - 80) - 180;
            float keepBottom = Math.Max(bottom, _height - from + 80) + 180;
            while (_first < anchor && _rows[_first].Bottom < keepTop) Evict(_first++);
            while (_last > anchor && _rows[_last].Top > keepBottom) Evict(_last--);
            double available = anchor < last ? _lyrics.Lines[anchor + 1].StartMs - positionMs : 1000;
            bool follow = !browsing && !_browsing && Math.Abs(active - _active) == 1;
            _travel.Move(_rows, anchor, y, _height, now, available, instant, browsing, follow);
        }
        if (move || instant || stateChanged || resync)
        {
            if (active != _active) _outgoing = _active;
            foreach (var row in _rows.Values)
            {
                bool current = row.Index == active, hovered = row.Index == hover;
                int distance = Math.Abs(row.Index - Math.Max(0, active));
                float opacity = current ? 1 : hovered ? 0.91f : browsing ? 0.65f : Math.Max(0.26f, 0.66f - distance * 0.078f);
                float edge = Math.Min(row.Bottom + y, _height - row.Top - y) / Math.Min(88, _height * 0.24f);
                float alpha = opacity * Math.Clamp(edge, 0, 1);
                row.Scale.Set(LyricSurface.RowScale(distance, current, hovered, browsing), now, 0.44, instant, 0);
                row.Opacity.Set(alpha, now, 0.32, instant, 0.001f);
                row.Luminance.Set(RowLuminance(row.Index, active), now, 0.32, instant, 0.005f);
                row.Hovered = hovered;
                row.Lit = current && alpha > 0;
                row.GlowOpacity.Set(row.Lit ? 1 : 0, now,
                    row.Lit ? LyricGlow.FadeIn : LyricGlow.FadeOut, instant, 0);
                if (row.Lit) PrepareGlow(row);
                else if (instant || row.Index != _outgoing) row.ReleaseGlow();
            }
        }
        _active = active;
        _hover = hover;
        _browsing = browsing;
        _positionMs = positionMs;
        _positionAt = now;
        _playing = playing;
        _motion = motion;
        _dirty = true;
        RequestFrame();
    }

    public void SetLuminanceTargets(int lyricNits, int seekGlowNits)
    {
        if (_closed || _failed) return;
        float nextLyric = _light.ResolveTarget(lyricNits);
        float nextGlow = _light.ResolveTarget(seekGlowNits);
        if (MathF.Abs(nextLyric - _lyricHighlight) < 0.001f &&
            MathF.Abs(nextGlow - _seekGlowHighlight) < 0.001f) return;
        bool relight = MathF.Abs(nextLyric - _lyricHighlight) >= 0.001f;
        _lyricHighlight = nextLyric;
        _seekGlowHighlight = nextGlow;
        double now = _clock();
        foreach (var row in _rows.Values)
        {
            row.Luminance.Set(RowLuminance(row.Index, _active), now, 0, true, 0);
            if (!relight) continue;
            row.ReleaseGlow();
            if (row.Lit) PrepareGlow(row);
        }
        _dirty = true;
        RequestFrame();
    }

    public void SetLyricsVisible(bool visible)
    {
        if (_closed || _failed || _drawLyrics == visible) return;
        _drawLyrics = visible;
        if (!visible)
        {
            ClearRows();
            _travel = default;
        }
        _dirty = true;
        RequestFrame();
    }

    public void SetSeekGlow(bool active, Rect railRect, float cursorX, float ratio, bool onPlayed)
    {
        if (_closed || _failed) return;
        if (!active && !_glowActive) return;
        _glowActive = active;
        _glowRailRect = railRect;
        _glowCursorX = cursorX;
        _glowRatio = Math.Clamp(ratio, 0f, 1f);
        _glowOnPlayed = onPlayed;
        _dirty = true;
        RequestFrame();
    }

    private void RequestFrame()
    {
        if (_rendering || _closed || _failed) return;
        _rendering = true;
        CompositionTarget.Rendering += OnRendering;
    }

    private void StopRendering()
    {
        if (!_rendering) return;
        _rendering = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private float RowLuminance(int index, int active)
    {
        if (active < 0) return _light.PaperWhite;
        float boost = Math.Abs(index - active) switch
        {
            0 => 1.00f,
            1 => 0.55f,
            2 => 0.28f,
            3 => 0.10f,
            _ => 0f
        };
        return _light.PaperWhite + (_lyricHighlight - _light.PaperWhite) * boost;
    }

    private bool HasFluidMotion => _playing && _motion && _scaledCover is not null;

    private void OnRendering(object? sender, object args)
    {
        if (_closed || _failed || _output is null || _ink is null)
        {
            StopRendering();
            return;
        }
        double now = _clock();
        bool fluid = HasFluidMotion;
        // Draw one final frame at the exact resting position before going idle.
        if (!_dirty && !_animating)
        {
            if (!fluid)
            {
                StopRendering();
                return;
            }
            if (now - _lastDraw < FluidStepSeconds) return;
        }
        try
        {
            _dirty = false;
            _lastDraw = now;
            _animating = Draw(now);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Debug.WriteLine(ex);
            _failed = true;
            StopRendering();
            Failed?.Invoke();
            return;
        }
        if (!_animating && !fluid) StopRendering();
    }

    private bool Draw(double now)
    {
        bool animating = _travel.Slide.Moving(now);
        float offset = _travel.At(now);
        double ms = _positionMs + (_playing ? (now - _positionAt) * 1000 : 0);
        double fluidTime = _fluidElapsed + (HasFluidMotion ? Math.Max(0, now - _fluidAnchor) : 0);
        fluidTime = Math.Floor(fluidTime / FluidStepSeconds) * FluidStepSeconds;
        using (var ds = _output!.Begin())
        {
            DrawBackdrop(ds, fluidTime);
            DrawSeekGlow(ds);
            if (_drawLyrics && _rows.Count > 0 && _width >= 2 && _height >= 2)
            {
                ds.Antialiasing = CanvasAntialiasing.Aliased;
                using (ds.CreateLayer(1, new Rect(_lyricX, _lyricY, _width, _height)))
                {
                    ds.Antialiasing = CanvasAntialiasing.Antialiased;
                    foreach (var row in _rows.Values)
                    {
                        float opacity = row.Opacity.Sample(now, ref animating);
                        float scale = row.Scale.Sample(now, ref animating);
                        float level = row.Luminance.Sample(now, ref animating, _light.PaperWhite);
                        float glow = row.GlowOpacity.Sample(now, ref animating, 0);
                        if (!row.Lit && glow <= 0) row.ReleaseGlow();
                        animating |= row.Lift.Moving(now);
                        float top = row.Top + offset + row.Lift.At(now), half = row.Height * 0.5f;
                        float reach = half * scale + (row.Glow is null ? 8 : row.GlowBounds.Pad * scale);
                        if (opacity < 0.004f || top + half + reach < 0 || top + half - reach > _height) continue;
                        ds.Transform = Matrix3x2.CreateScale(scale, new Vector2(0, half))
                                     * Matrix3x2.CreateTranslation(_lyricX + _inset, _lyricY + top);
                        DrawRow(ds, row, opacity, level, glow, ms, ref animating);
                    }
                    ds.Transform = Matrix3x2.Identity;
                }
            }
        }
        _output.Present();
        return animating;
    }

    private void DrawBackdrop(CanvasDrawingSession ds, double fluidTime)
    {
        var full = new Rect(0, 0, _panelWidth, _panelHeight);
        ds.FillRectangle(full, _baseGradient!);
        if (_scaledCover is { } cover)
        {
            var center = new Vector2(_panelWidth * 0.5f, _panelHeight * 0.5f);
            float scale = 1.10f * MathF.Sqrt(center.X * center.X + center.Y * center.Y)
                        / Math.Max(1, Math.Min(center.X, center.Y));
            float angle1 = (float)(fluidTime / 56.0 * Math.Tau);
            float angle2 = (float)(113.0 * Math.PI / 180.0 - fluidTime / 39.0 * Math.Tau);
            ds.Transform = Matrix3x2.CreateRotation(angle1, center) * Matrix3x2.CreateScale(scale, center);
            ds.DrawImage(cover, full, cover.Bounds, 1f, CanvasImageInterpolation.Linear);
            ds.Transform = Matrix3x2.CreateRotation(angle2, center) * Matrix3x2.CreateScale(scale, center);
            ds.DrawImage(cover, full, cover.Bounds, 0.48f, CanvasImageInterpolation.Linear);
            ds.Transform = Matrix3x2.Identity;
        }
        ds.FillRectangle(full, _veilGradient!);
    }

    private void DrawSeekGlow(CanvasDrawingSession ds)
    {
        if (!_glowActive) return;
        RenderSeekGlow(ds, _ink!, _glowRailRect, _glowCursorX, _glowRatio, _glowOnPlayed,
            _light.PaperWhite, _seekGlowHighlight);
    }

    // Draws the expanded seek bar and focused vertical HDR soft-glow bar directly with
    // CanvasSolidColorBrush.CreateHdr (the exact same FP16 path as HDR lyric glyphs),
    // avoiding 2-arg CanvasLinearGradientBrush.CreateHdr which defaults to 8-bit UNORM and clamps scRGB > 1.0.
    internal static void RenderSeekGlow(
        CanvasDrawingSession ds,
        CanvasSolidColorBrush ink,
        Rect railRect,
        float cursorX,
        float ratio,
        bool onPlayed,
        float paperWhite,
        float glowHighlight)
    {
        if (railRect.Width <= 1 || railRect.Height <= 1) return;
        float x = (float)railRect.X;
        float y = (float)railRect.Y;
        float w = (float)railRect.Width;
        float h = (float)railRect.Height;
        float r = h * 0.5f;

        static void SetInk(CanvasSolidColorBrush brush, float level, float alpha) =>
            brush.ColorHdr = new Vector4(level, level, level, Math.Clamp(alpha, 0f, 1f));

        using var clipGeo = CanvasGeometry.CreateRoundedRectangle(ds, x, y, w, h, r, r);
        using (ds.CreateLayer(1f, clipGeo))
        {
            // Base expanded seek bar in FP16 (matches XAML ImmersiveRail expanded colors at SDR paper white).
            SetInk(ink, paperWhite * 0.52f, 0.25f);
            ds.FillRectangle(x, y, w, h, ink);

            float playedW = Math.Clamp(ratio, 0f, 1f) * w;
            if (playedW > 0.5f)
            {
                SetInk(ink, paperWhite, 1.0f);
                ds.FillRectangle(x, y, playedW, h, ink);
            }

            float peak = onPlayed
                ? glowHighlight
                : paperWhite + (glowHighlight - paperWhite) * 0.62f;
            if (peak <= paperWhite) return;

            float coreHalf = onPlayed ? 1.25f : 0.85f;
            float feather = onPlayed ? 5.25f : 4.15f;
            float halfW = coreHalf + feather;
            float peakAlpha = onPlayed ? 1.0f : 0.94f;

            float step = Math.Clamp(96f / Math.Max(96f, ds.Dpi), 0.25f, 1f);
            float startX = MathF.Max(x, MathF.Floor((cursorX - halfW) / step) * step);
            float endX = MathF.Min(x + w, MathF.Ceiling((cursorX + halfW) / step) * step);

            var prevAa = ds.Antialiasing;
            ds.Antialiasing = CanvasAntialiasing.Aliased;
            try
            {
                for (float colX = startX; colX < endX - 1e-4f; colX += step)
                {
                    float sliceW = MathF.Min(step, endX - colX);
                    float center = colX + sliceW * 0.5f;
                    float dist = MathF.Abs(center - cursorX);
                    float weight;
                    if (dist <= coreHalf)
                    {
                        weight = 1.0f;
                    }
                    else if (dist < halfW)
                    {
                        float t = (dist - coreHalf) / feather;
                        float cosine = 0.5f * (1f + MathF.Cos(MathF.PI * t));
                        weight = MathF.Pow(cosine, 1.15f);
                    }
                    else
                    {
                        continue;
                    }

                    float alpha = peakAlpha * weight;
                    if (alpha <= 0.003f) continue;
                    SetInk(ink, peak, alpha);
                    ds.FillRectangle(colX, y, sliceW, h, ink);
                }
            }
            finally
            {
                ds.Antialiasing = prevAa;
            }
        }
    }

    private void PrepareGlow(Row row)
    {
        var bounds = row.GlowBounds;
        if (row.Glow is not null || row.GlowFailed || row.Main is null || !bounds.CanDraw(row.Bands)) return;
        try
        {
            // Blur the cached main geometry once in linear light. Keep the halo below
            // the glyph highlight so bright HDR settings don't wash out nearby text.
            float white = _light.PaperWhite;
            float level = Math.Min(white * 1.65f, white + 0.32f * (_lyricHighlight - white));
            using var ink = CanvasSolidColorBrush.CreateHdr(_device, new Vector4(level, level, level, 1));
            using var glyphs = new CanvasCommandList(_device);
            using (var ds = glyphs.CreateDrawingSession())
                ds.DrawCachedGeometry(row.Main, bounds.Pad, bounds.Pad, ink);
            if (row.Bands is { Count: > 0 })
                _glowFade ??= new CanvasLinearGradientBrush(_device, LyricGlow.FadeStops);
            row.Glow = new CanvasRenderTarget(_device, bounds.Width, bounds.TextureHeight(row.Bands), 96,
                DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
            using var target = row.Glow.CreateDrawingSession();
            bounds.Draw(target, glyphs, row.Bands, hdr: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            row.ReleaseGlow();
            row.GlowFailed = true;
            Debug.WriteLine(ex);
        }
    }

    private void DrawGlow(CanvasDrawingSession ds, Row row, float opacity, double ms)
    {
        if (row.Glow is not { } image || opacity < 0.004f) return;
        var bounds = row.GlowBounds;
        if (row.Bands is not { Count: > 0 } bands)
        {
            ds.DrawImage(image, -bounds.Pad, -bounds.Pad, image.Bounds, opacity);
            return;
        }

        // Freeze the previous line at its last visible position during a seek.
        if (row.Lit) row.GlowTime = ms;
        for (int i = 0; i < bands.Count; i++)
        {
            var (source, dest) = bounds.Tile(bands, i);
            if (!_motion)
            {
                ds.DrawImage(image, dest, source, opacity);
                continue;
            }
            ds.DrawImage(image, dest, source, opacity * LyricGlow.Unplayed);
            var band = bands[i];
            float x = band.Position(row.GlowTime);
            if (x <= 0) continue;
            if (x >= band.Points[^1].X)
            {
                ds.DrawImage(image, dest, source, opacity);
                continue;
            }
            // Only the currently sung band needs an opacity layer. The brush
            // lives in row coordinates, while SweepCenter includes texture padding.
            float center = bounds.SweepCenter(x, band.Points[^1].X) - bounds.Pad;
            var fade = _glowFade!;
            fade.StartPoint = new(center - bounds.Feather, 0);
            fade.EndPoint = new(center + bounds.Feather, 0);
            using (ds.CreateLayer(fade, dest))
                ds.DrawImage(image, dest, source, opacity);
        }
    }

    private void DrawRow(CanvasDrawingSession ds, Row row, float opacity, float level,
        float glow, double ms, ref bool animating)
    {
        float white = _light.PaperWhite;
        if (row.Hovered)
        {
            Paint(white, opacity * HoverAlpha);
            ds.FillRoundedRectangle(-10, -6, Math.Max(1, _width - 2 * _inset + 20), row.Height + 12, 9, 9, _ink!);
        }
        if (row.Main is { } main)
        {
            DrawGlow(ds, row, glow * opacity, ms);
            if (!row.Lit) Fill(ds, main, 0, level, opacity);
            else if (_motion && row.Bands is { Count: > 0 } bands) Sweep(ds, main, bands, opacity, level, ms, ref animating);
            else Fill(ds, main, 0, level, opacity);
        }
        if (row.Translation is { } translation) Fill(ds, translation, row.TranslationY, white, opacity * TranslationAlpha);
        if (row.Romaji is { } romaji) Fill(ds, romaji, row.RomajiY, white, opacity * RomajiAlpha);
    }

    // Sung glyphs at the highlight level, the rest at half opacity paper white, as in
    // the SDR sweep. Each band is one wrapped line of the cached row layout.
    private void Sweep(CanvasDrawingSession ds, CanvasCachedGeometry main, List<LyricSweep> bands,
        float opacity, float lit, double ms, ref bool animating)
    {
        float white = _light.PaperWhite, dim = opacity * 0.5f;
        float covered = -Far;
        foreach (var band in bands)
        {
            float x = band.Position(ms);
            if (_playing && ms < band.Points[^1].Time) animating = true;
            float top = band.Top, bottom = band.Top + band.Height;
            Clipped(ds, main, -Far, covered, Far, top, white, dim);
            Clipped(ds, main, -Far, Math.Max(top, covered), x, bottom, lit, opacity);
            Clipped(ds, main, x, Math.Max(top, covered), Far, bottom, white, dim);
            covered = Math.Max(covered, bottom);
        }
        Clipped(ds, main, -Far, covered, Far, Far, white, dim);
    }

    private void Clipped(CanvasDrawingSession ds, CanvasCachedGeometry geometry,
        float left, float top, float right, float bottom, float level, float alpha)
    {
        if (right <= left || bottom <= top) return;
        // Aliased clips hand every pixel to exactly one side of the moving boundary,
        // so bright and dim ink never double up on antialiased glyph edges.
        ds.Antialiasing = CanvasAntialiasing.Aliased;
        using (ds.CreateLayer(1, new Rect(left, top, right - left, bottom - top)))
        {
            ds.Antialiasing = CanvasAntialiasing.Antialiased;
            Fill(ds, geometry, 0, level, alpha);
        }
    }

    private void Fill(CanvasDrawingSession ds, CanvasCachedGeometry geometry, float y, float level, float alpha)
    {
        Paint(level, alpha);
        ds.DrawCachedGeometry(geometry, 0, y, _ink!);
    }

    // Linear scRGB, 1.0 = 80 nits. Paper white matches the system's SDR white level.
    private void Paint(float level, float alpha) =>
        _ink!.ColorHdr = new Vector4(level, level, level, Math.Clamp(alpha, 0, 1));

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        StopRendering();
        if (_backdrop is not null)
        {
            _backdrop.BackdropChanged -= OnBackdropChanged;
            _backdrop.SetExternalRender(false);
        }
        ClearRows();
        if (_output is not null)
        {
            _panelHost.Children.Remove(_output.Panel);
            _output.Dispose();
            _output = null;
        }
        _scaledCover?.Dispose();
        _scaledCover = null;
        _baseGradient?.Dispose();
        _baseGradient = null;
        _veilGradient?.Dispose();
        _veilGradient = null;
        _glowFade?.Dispose();
        _glowFade = null;
        _ink?.Dispose();
        _ink = null;
        _main.Dispose();
        _sub.Dispose();
    }

    private struct Tween
    {
        private float _from, _to;
        private double _start, _duration;
        private bool _set;

        // An unstyled row shows at rest, like a visual whose properties were never set.
        public float Sample(double now, ref bool animating, float fallback = 1)
        {
            if (!_set) return fallback;
            if (_duration <= 0 || now >= _start + _duration) return _to;
            animating = true;
            return Ease(_from, _to, (now - _start) / _duration);
        }

        // Retargeting starts from the current animated value, as a composition animation does.
        public void Set(float value, double now, double seconds, bool snap, float epsilon)
        {
            if (!snap && _set && Math.Abs(value - _to) <= epsilon) return;
            bool ignored = false;
            bool jump = !_set || snap;
            _from = jump ? value : Sample(now, ref ignored);
            _to = value;
            _start = now;
            _duration = jump ? 0 : seconds;
            _set = true;
        }
    }

    private sealed class Row(int index) : ILyricRow, IDisposable
    {
        public readonly int Index = index;
        public float Top { get; set; }
        public float Height, TranslationY, RomajiY;
        public CanvasCachedGeometry? Main, Translation, Romaji;
        public CanvasRenderTarget? Glow;
        public LyricGlow GlowBounds;
        public double GlowTime;
        public bool GlowFailed;
        public List<LyricSweep>? Bands;
        public LyricLift Lift { get; private set; }
        public void Move(LyricLift lift) => Lift = lift;
        public Tween Scale, Opacity, Luminance, GlowOpacity;
        public bool Hovered, Lit;
        public float Center => Top + Height * 0.5f;
        public float Bottom => Top + Height;

        public void ReleaseGlow()
        {
            Glow?.Dispose();
            Glow = null;
        }

        public void Dispose()
        {
            ReleaseGlow();
            Main?.Dispose();
            Translation?.Dispose();
            Romaji?.Dispose();
            Main = Translation = Romaji = null;
        }
    }
}
