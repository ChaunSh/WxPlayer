using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.Graphics.DirectX;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using NewPlayer.Models;
using Windows.Foundation;
using Windows.UI;

namespace NewPlayer.Controls;

// Rasterize nearby rows only. The compositor animates line changes, manual
// scrolling and sweep masks without an application render loop.
// SDR only: WinUI 3 composes these surfaces into an SDR target, so FP16 pixels above
// 1.0 would be clipped. HDR outputs use LyricHdrView instead.
internal sealed class LyricSurface : ILyricView
{
    private readonly Grid _host;
    private readonly Compositor _compositor;
    private readonly CanvasDevice _device;
    private readonly CompositionGraphicsDevice _graphics;
    private readonly ContainerVisual _viewport, _strip;
    private readonly CanvasTextFormat _main, _sub;
    private readonly ParsedLyrics _lyrics;
    private readonly bool _translation, _romaji;
    internal const float ActiveScale = 1.04f;
    private readonly float _width, _height, _inset, _gap, _density;
    private readonly Dictionary<int, Row> _rows = [];
    // Detached rows have no running animations. Reuse them on a direction change,
    // but never retain the bitmap of every line of a long song.
    private readonly LinkedList<Row> _recent = [];
    private const long BrowsePixels = 2 * 1024 * 1024; // 8 MiB BGRA during manual scrolling
    private const long FollowPixels = 512 * 1024; // 2 MiB behind the live overscan
    private long _sparePixels;
    private readonly CubicBezierEasingFunction _ease;
    private readonly LinearEasingFunction _linear;
    private int _first, _last, _active = -1, _hover = -1, _outgoing = -1;
    private LyricTravel _travel;
    private bool _browsing;

    public LyricSurface(Grid host, ParsedLyrics lyrics, bool translation, bool romaji, float font)
    {
        _host = host;
        _lyrics = lyrics;
        _translation = translation;
        _romaji = romaji;
        _width = (float)host.ActualWidth;
        _height = (float)host.ActualHeight;
        _density = (float)host.XamlRoot.RasterizationScale * ActiveScale;
        _gap = RowGap(font);
        _inset = SideInset(_width);
        _compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
        _device = CanvasDevice.GetSharedDevice();
        _graphics = CanvasComposition.CreateCompositionGraphicsDevice(_compositor, _device);
        _viewport = _compositor.CreateContainerVisual();
        _viewport.Size = new(_width, _height);
        _viewport.Clip = _compositor.CreateInsetClip();
        _strip = _compositor.CreateContainerVisual();
        _viewport.Children.InsertAtTop(_strip);
        _ease = _compositor.CreateCubicBezierEasingFunction(new(1f/3, 1), new(2f/3, 1));
        _linear = _compositor.CreateLinearEasingFunction();
        _main = Format(font);
        _main.FontWeight = FontWeights.Bold;
        _sub = Format(Math.Max(12, font * 0.62f));
        ElementCompositionPreview.SetElementChildVisual(host, _viewport);
    }

    internal static float RowGap(float font) => Math.Clamp(font * 0.86f, 16, 30);
    internal static float SideInset(float width) => Math.Clamp(width * 0.055f, 14, 34);
    internal static float MaxTextWidth(float width, float inset) => Math.Max(1, (width - inset * 2) / 1.045f);
    internal static float RowScale(int distance, bool current, bool hovered, bool browsing) =>
        current ? ActiveScale : hovered ? 0.99f : browsing ? 0.95f :
        distance switch { <= 1 => 0.96f, 2 => 0.935f, _ => 0.915f };

    internal static CanvasTextFormat Format(float size) => new()
    {
        FontFamily = "Microsoft YaHei UI", FontSize = size, WordWrapping = CanvasWordWrapping.Wrap,
        Options = CanvasDrawTextOptions.NoPixelSnap
    };

    private Row CreateRow(int index)
    {
        for (var node = _recent.First; node is not null; node = node.Next)
        {
            var cached = node.Value;
            if (cached.Index != index) continue;
            _recent.Remove(node);
            _sparePixels -= cached.Pixels;
            _rows.Add(index, cached);
            _strip.Children.InsertAtTop(cached.Root);
            return cached;
        }
        var line = _lyrics.Lines[index];
        float maxWidth = MaxTextWidth(_width, _inset);
        using var main = new CanvasTextLayout(_device, line.Text, _main, maxWidth, 4096);
        CanvasTextLayout? Sub(string? str) => string.IsNullOrWhiteSpace(str)
            ? null : new CanvasTextLayout(_device, str, _sub, maxWidth, 4096);
        using var translation = Sub(_translation ? line.Translation : null);
        using var romaji = Sub(_romaji ? line.Romaji : null);
        float h = (float)main.LayoutBounds.Height;
        float mainHeight = h;
        float w = (float)main.LayoutBounds.Width;
        var glow = LyricGlow.Measure(w, h, _main.FontSize);
        if (translation != null) { h += 5 + (float)translation.LayoutBounds.Height; w = Math.Max(w, (float)translation.LayoutBounds.Width); }
        if (romaji != null) { h += 5 + (float)romaji.LayoutBounds.Height; w = Math.Max(w, (float)romaji.LayoutBounds.Width); }

        // A little padding protects overhanging glyphs at non-integer display scales.
        var pixels = new Size(Math.Ceiling((w + 8) * _density), Math.Ceiling((h + 8) * _density));
        var surface = _graphics.CreateDrawingSurface(pixels,
            DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXAlphaMode.Premultiplied);
        Row row;
        try
        {
            using (var ds = CanvasComposition.CreateDrawingSession(surface,
                new Rect(0, 0, pixels.Width, pixels.Height), 96 * _density))
            {
                ds.Clear(default(Color));
                ds.DrawTextLayout(main, 4, 4, Colors.White);
                float subY = 4 + mainHeight + 5;
                if (translation is not null)
                {
                    ds.DrawTextLayout(translation, 4, subY, Color.FromArgb(212, 255, 255, 255));
                    subY += (float)translation.LayoutBounds.Height + 5;
                }
                if (romaji is not null)
                    ds.DrawTextLayout(romaji, 4, subY, Color.FromArgb(176, 255, 255, 255));
            }
            row = new Row(this, index, surface, new((float)pixels.Width / _density, (float)pixels.Height / _density),
                h, mainHeight, glow, line.HasTimedWords ? MeasureWords(main, line) : null);
        }
        catch
        {
            surface.Dispose();
            throw;
        }
        _rows.Add(index, row);
        _strip.Children.InsertAtTop(row.Root);
        return row;
    }

    internal static List<LyricSweep> MeasureWords(CanvasTextLayout layout, LyricLine line)
    {
        var bands = new List<LyricSweep>();
        int cursor = 0;
        foreach (var word in line.Syllables)
        {
            int n = Math.Min(line.Text.Length - cursor, cursor == 0 ? word.Text.TrimStart().Length : word.Text.Length);
            if (n <= 0) continue;
            var regions = layout.GetCharacterRegions(cursor, n);
            cursor += n;
            double width = 0;
            foreach (var region in regions) width += region.LayoutBounds.Width;
            double time = word.StartMs;
            foreach (var region in regions)
            {
                var rect = region.LayoutBounds;
                if (rect.Width <= 0) continue;
                if (bands.Count == 0 || Math.Abs(bands[^1].Top - rect.Y) > 0.5)
                    bands.Add(new((float)rect.Y, (float)rect.Height));
                double end = time + word.DurationMs * rect.Width / Math.Max(1, width);
                bands[^1].Append(time, end, (float)rect.Left, (float)rect.Right);
                time = end;
            }
        }
        return bands;
    }

    private Row Get(int index)
    {
        if (_rows.Count == 0)
        {
            _first = _last = index;
            CreateRow(index).Place(0);
        }
        while (index < _first)
        {
            var top = _rows[_first].Top;
            var row = CreateRow(--_first);
            row.Place(top - row.Height - _gap);
        }
        while (index > _last)
        {
            var prev = _rows[_last];
            CreateRow(++_last).Place(prev.Top + prev.Height + _gap);
        }
        return _rows[index];
    }

    private void Evict(int index, bool browsing)
    {
        var row = _rows[index];
        _strip.Children.Remove(row.Root);
        _rows.Remove(index);
        row.Detach();
        _recent.AddFirst(row);
        _sparePixels += row.Pixels;
        // Retire the larger gesture cache gradually after returning to playback.
        int retirementBudget = browsing ? int.MaxValue : 2;
        while (_sparePixels > BrowsePixels || _recent.Count > 32 ||
               (!browsing && (_sparePixels > FollowPixels || _recent.Count > 8) && retirementBudget-- > 0))
        {
            var oldest = _recent.Last!.Value;
            _recent.RemoveLast();
            _sparePixels -= oldest.Pixels;
            oldest.Dispose();
        }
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
            while (_first < anchor && _rows[_first].Bottom < keepTop) Evict(_first++, browsing);
            while (_last > anchor && _rows[_last].Top > keepBottom) Evict(_last--, browsing);
            double available = anchor < last ? _lyrics.Lines[anchor + 1].StartMs - positionMs : 1000;
            bool follow = !browsing && !_browsing && Math.Abs(active - _active) == 1;
            _travel.Move(_rows, anchor, y, _height, now, available, instant, browsing, follow);
            AnimateVertical(_strip, 0, y, _travel.Slide);
        }
        if (move || instant || stateChanged || resync)
        {
            if (active != _active) _outgoing = _active;
            foreach (var row in _rows.Values)
            {
                bool current = row.Index == active, hovered = row.Index == hover;
                int distance = Math.Abs(row.Index - Math.Max(0, active));
                float opacity = current ? 1f : hovered ? 0.92f : browsing ? 0.58f : distance switch
                {
                    1 => 0.62f,
                    2 => 0.42f,
                    3 => 0.28f,
                    4 => 0.20f,
                    _ => 0.15f
                };
                float edge = Math.Min(row.Bottom + y, _height - row.Top - y) / Math.Min(88, _height * 0.24f);
                float alpha = opacity * Math.Clamp(edge, 0, 1);
                row.Style(alpha, RowScale(distance, current, hovered, browsing), hovered, instant);
                row.SetGlow(current && alpha > 0, !instant && row.Index == _outgoing, instant, motion);
                if (current && alpha > 0 && motion)
                {
                    if (resync || !row.Sweeping) row.Highlight(positionMs, playing);
                }
                else if (row.Sweeping) row.EndHighlight();
            }
        }
        _active = active;
        _hover = hover;
        _browsing = browsing;
    }

    // Sample in spring time, densely near the initial acceleration and sparsely in
    // the tail. The compositor interpolates these points without a UI frame loop.
    private void AnimateVertical(Visual visual, float left, float top, LyricLift lift)
    {
        if (lift.Duration == 0)
        {
            visual.StopAnimation("Offset.Y");
            visual.Offset = new(left, top, 0);
            return;
        }
        double wait = lift.Delay;
        double span = wait + lift.Duration;
        using var slide = _compositor.CreateScalarKeyFrameAnimation();
        slide.Duration = TimeSpan.FromSeconds(span);
        slide.InsertKeyFrame(0, top + lift.From);
        if (wait > 0) slide.InsertKeyFrame((float)(wait / span), top + lift.From, _linear);
        ReadOnlySpan<double> samples = [0.09, 0.19, 0.31, 0.45, 0.62, 0.84, 1.12, 1.4,
            1.66, 1.92, 2.18, 2.46, 2.76, 3.08, 3.45, 3.86, 4.35, 4.94, 5.69, 6.65, 8];
        foreach (double t in samples)
        {
            double seconds = t / lift.Rate;
            slide.InsertKeyFrame((float)((wait + seconds) / span), top + lift.At(lift.Start + seconds), _linear);
        }
        slide.InsertKeyFrame(1, top, _linear);
        visual.StartAnimation("Offset.Y", slide);
    }

    private void ClearRows()
    {
        _strip.Children.RemoveAll();
        foreach (var row in _rows.Values) row.Dispose();
        _rows.Clear();
        foreach (var row in _recent) row.Dispose();
        _recent.Clear();
        _sparePixels = 0;
    }

    public void Dispose()
    {
        ElementCompositionPreview.SetElementChildVisual(_host, null);
        ClearRows();
        _strip.Dispose();
        _viewport.Dispose();
        _ease.Dispose();
        _linear.Dispose();
        _main.Dispose();
        _sub.Dispose();
        _graphics.Dispose();
    }

    private sealed class Row : ILyricRow, IDisposable
    {
        private readonly LyricSurface _owner;
        private readonly CompositionDrawingSurface _surface;
        private readonly CompositionSurfaceBrush _brush;
        private readonly SpriteVisual _text;
        private readonly SpriteVisual? _subtitle;
        private readonly LyricGlow _glowBounds;
        private GlowVisual? _glow;
        private CompositionScopedBatch? _fadeOut;
        private bool _glowFailed;
        private readonly List<LyricSweep>? _bands;
        private readonly List<(SpriteVisual Lit, InsetClip Clip)> _highlights = [];
        private SpriteVisual? _hover;
        private float _scale = -1, _opacity = -1;
        public readonly int Index;
        public readonly long Pixels;
        public readonly float Height;
        public readonly ContainerVisual Root;
        public LyricLift Lift { get; private set; }
        public float Top { get; private set; }
        public float Center => Top + Height * 0.5f;
        public float Bottom => Top + Height;
        public bool Sweeping => _highlights.Count > 0;

        public Row(LyricSurface owner, int index, CompositionDrawingSurface surface, Vector2 size,
            float height, float mainHeight, LyricGlow glowBounds, List<LyricSweep>? bands)
        {
            _owner = owner;
            Index = index;
            Height = height;
            Pixels = (long)surface.Size.Width * (long)surface.Size.Height;
            _bands = bands;
            _glowBounds = glowBounds;
            _surface = surface;
            var c = owner._compositor;
            Root = c.CreateContainerVisual();
            Root.CenterPoint = new(0, height / 2, 0);
            _brush = c.CreateSurfaceBrush(surface);
            _brush.Stretch = CompositionStretch.Fill;
            _text = MakeSprite(size);
            if (bands is { Count: > 0 } && height > mainHeight)
            {
                // The subtitle shares the bitmap, but never participates in the word sweep.
                _text.Clip = c.CreateInsetClip(0, 0, 0, size.Y - mainHeight - 6);
                _subtitle = MakeSprite(size);
                _subtitle.Clip = c.CreateInsetClip(0, mainHeight + 6, 0, 0);
            }
        }

        private SpriteVisual MakeSprite(Vector2 size)
        {
            var visual = _owner._compositor.CreateSpriteVisual();
            visual.Size = size;
            visual.Offset = new(-4, -4, 0);
            visual.Brush = _brush;
            Root.Children.InsertAtTop(visual);
            return visual;
        }

        public void Place(float top)
        {
            Top = top;
            Root.Offset = new(_owner._inset, top, 0);
        }

        public void Move(LyricLift lift)
        {
            if (Lift == lift) return;
            Lift = lift;
            _owner.AnimateVertical(Root, _owner._inset, Top, lift);
        }

        public void Style(float opacity, float scale, bool hover, bool snap)
        {
            var c = _owner._compositor;
            if (_scale != scale || snap)
            {
                var end = new Vector3(scale, scale, 1);
                if (_scale < 0 || snap) Root.Scale = end;
                else
                {
                    using var zoom = c.CreateVector3KeyFrameAnimation();
                    zoom.Duration = TimeSpan.FromSeconds(0.44);
                    zoom.InsertKeyFrame(1, end, _owner._ease);
                    Root.StartAnimation("Scale", zoom);
                }
                _scale = scale;
            }
            if (snap || Math.Abs(_opacity - opacity) > 0.001f)
            {
                if (_opacity < 0 || snap) Root.Opacity = opacity;
                else
                {
                    using var fade = c.CreateScalarKeyFrameAnimation();
                    fade.Duration = TimeSpan.FromMilliseconds(320);
                    fade.InsertKeyFrame(1, opacity, _owner._ease);
                    Root.StartAnimation("Opacity", fade);
                }
                _opacity = opacity;
            }
            if (hover && _hover is null)
            {
                var size = new Vector2(Math.Max(1, _owner._width - 2 * _owner._inset + 20), Height + 12);
                var geometry = c.CreateRoundedRectangleGeometry();
                geometry.Size = size;
                geometry.CornerRadius = new(9);
                _hover = c.CreateSpriteVisual();
                _hover.Size = size;
                _hover.Offset = new(-10, -6, 0);
                _hover.Clip = c.CreateGeometricClip(geometry);
                _hover.Brush = c.CreateColorBrush(Color.FromArgb(23, 255, 255, 255));
                Root.Children.InsertAtBottom(_hover);
            }
            if (_hover != null) _hover.IsVisible = hover;
        }

        public void SetGlow(bool lit, bool outgoing, bool snap, bool motion)
        {
            if (!lit && !outgoing)
            {
                DropGlow();
                return;
            }
            var bands = motion ? _bands : null;
            if (lit && _glow is not null && (_glow.Sweeps.Count > 0) != (bands is { Count: > 0 }))
                DropGlow();
            if (lit && _glow is null && !_glowFailed && _glowBounds.CanDraw(bands))
            {
                try
                {
                    _glow = new GlowVisual(_owner, _glowBounds, Index, bands);
                    Root.Children.InsertAtBottom(_glow.Root);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // A failed optional effect must not switch the whole page to plain text.
                    _glowFailed = true;
                    DropGlow();
                    System.Diagnostics.Debug.WriteLine(ex);
                }
            }
            if (_glow is null) return;
            if (lit)
            {
                _fadeOut = null;
                _glow.SetVisible(true, snap);
            }
            else if (_fadeOut is null)
            {
                // Release the outgoing texture even if playback pauses on the next line.
                var batch = _owner._compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                _fadeOut = batch;
                batch.Completed += (_, _) =>
                {
                    // A reverse seek may have relit this row in the meantime.
                    if (_fadeOut == batch) DropGlow();
                    batch.Dispose();
                };
                try { _glow.SetVisible(false, false); }
                finally { batch.End(); }
            }
        }

        private void DropGlow()
        {
            if (_glow is null) return;
            _fadeOut = null;
            if (_glow.Root.Parent is not null) Root.Children.Remove(_glow.Root);
            _glow.Dispose();
            _glow = null;
        }

        public void Highlight(double ms, bool playing)
        {
            if (_bands is not { Count: > 0 }) return;
            _text.Opacity = 0.5f;
            var size = _text.Size;
            var c = _owner._compositor;
            for (int i = 0; i < _bands.Count; i++)
            {
                var band = _bands[i];
                if (i >= _highlights.Count)
                {
                    var lit = MakeSprite(size);
                    var clip = c.CreateInsetClip(0, band.Top + 4, size.X, Math.Max(0, size.Y - band.Top - band.Height - 4));
                    lit.Clip = clip;
                    _highlights.Add((lit, clip));
                }
                AnimateSweep(_highlights[i].Clip, band, ms, playing, size.X - 4);
                if (_glow is { } glow)
                    AnimateSweep(glow.Sweeps[i], band, ms, playing);
            }
        }

        private void AnimateSweep(CompositionObject target, LyricSweep band, double ms, bool playing, float right = 0)
        {
            // Keep the ink sharp. Only the halo follows a moving gradient.
            var gradient = target as CompositionLinearGradientBrush;
            string property = gradient is null ? "RightInset" : "Offset.X";
            float Value(float x) => gradient is null ? Math.Max(0, right - x)
                : _glowBounds.SweepCenter(x, band.Points[^1].X);
            target.StopAnimation(property);
            float lastX = band.Position(ms);
            float initial = Value(lastX);
            if (gradient is not null) gradient.Offset = new(initial, 0);
            else ((InsetClip)target).RightInset = initial;
            double duration = band.Points[^1].Time - ms;
            if (!playing || duration < 1) return;
            using var sweep = _owner._compositor.CreateScalarKeyFrameAnimation();
            sweep.StopBehavior = AnimationStopBehavior.LeaveCurrentValue;
            sweep.Duration = TimeSpan.FromMilliseconds(Math.Min(duration, 86400000));
            sweep.InsertKeyFrame(0, initial);
            double lastTime = ms;
            float end = band.Points[^1].X;
            float edge = _glowBounds.EdgeSpan(end);
            foreach (var point in band.Points)
            {
                if (point.Time <= ms) continue;
                // Preserve both bends of SweepCenter inside a long syllable, so
                // pausing or seeking samples the same centre as the compositor.
                if (gradient is not null)
                {
                    void AddCrossing(float x)
                    {
                        if (x <= lastX || x >= point.X) return;
                        double time = lastTime + (point.Time - lastTime) * (x - lastX) / (point.X - lastX);
                        sweep.InsertKeyFrame((float)((time - ms) / duration), Value(x), _owner._linear);
                    }
                    AddCrossing(edge);
                    if (end - edge > edge) AddCrossing(end - edge);
                }
                float t = (float)((point.Time - ms) / duration);
                sweep.InsertKeyFrame(t, Value(point.X), _owner._linear);
                lastX = point.X;
                lastTime = point.Time;
            }
            target.StartAnimation(property, sweep);
        }

        public void EndHighlight()
        {
            foreach (var (layer, mask) in _highlights)
            {
                Root.Children.Remove(layer);
                layer.Clip = null;
                layer.Dispose();
                mask.Dispose();
            }
            _highlights.Clear();
            _text.Opacity = 1;
        }

        public void Detach()
        {
            DropGlow();
            EndHighlight();
            Root.StopAnimation("Offset.Y");
            Lift = default;
            Root.StopAnimation("Scale");
            Root.StopAnimation("Opacity");
            _scale = _opacity = -1;
        }

        public void Dispose()
        {
            DropGlow();
            EndHighlight();
            Root.Children.RemoveAll();
            Root.Dispose();
            _text.Dispose();
            _subtitle?.Dispose();
            _hover?.Dispose();
            _brush.Dispose();
            _surface.Dispose();
        }
    }

    // A single pre-blurred texture is shared by the faint base and the karaoke masks.
    // No glow is stored in the scrolling cache.
    private sealed class GlowVisual : IDisposable
    {
        public readonly ContainerVisual Root;
        public readonly List<CompositionLinearGradientBrush> Sweeps = [];
        private readonly List<IDisposable> _resources = [];
        private readonly CompositionDrawingSurface _surface;
        private readonly CompositionSurfaceBrush _brush;
        private readonly LyricSurface _owner;
        private bool _visible;

        public GlowVisual(LyricSurface owner, LyricGlow bounds, int index, List<LyricSweep>? bands)
        {
            _owner = owner;
            var compositor = owner._compositor;
            float height = bounds.TextureHeight(bands);
            _surface = owner._graphics.CreateDrawingSurface(new Size(bounds.Width, height),
                DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXAlphaMode.Premultiplied);
            try
            {
                _brush = compositor.CreateSurfaceBrush(_surface);
                Root = compositor.CreateContainerVisual();
                using var layout = new CanvasTextLayout(owner._device, owner._lyrics.Lines[index].Text,
                    owner._main, MaxTextWidth(owner._width, owner._inset), 4096);
                using var glyphs = new CanvasCommandList(owner._device);
                using (var ds = glyphs.CreateDrawingSession())
                    ds.DrawTextLayout(layout, bounds.Pad, bounds.Pad, Colors.White);
                using (var ds = CanvasComposition.CreateDrawingSession(_surface))
                    bounds.Draw(ds, glyphs, bands, hdr: false);

                _brush.Stretch = CompositionStretch.Fill;
                Root.Opacity = 0;
                SpriteVisual AddLayer(CompositionBrush brush, Rect source, Rect dest)
                {
                    var layer = Keep(compositor.CreateSpriteVisual());
                    layer.Size = new(bounds.Width, height);
                    layer.Offset = new((float)dest.X, (float)(dest.Y - source.Y), 0);
                    // Only crop in the transparent gutters between padded tiles.
                    if (source.Height < height)
                        layer.Clip = Keep(compositor.CreateInsetClip(0, (float)source.Y, 0, height - (float)source.Bottom));
                    layer.Brush = brush;
                    Root.Children.InsertAtTop(layer);
                    return layer;
                }
                for (int i = 0; i < Math.Max(1, bands?.Count ?? 0); i++)
                {
                    var (source, dest) = bounds.Tile(bands, i);
                    var backdrop = AddLayer(_brush, source, dest);
                    if (bands is not { Count: > 0 }) continue;
                    backdrop.Opacity = LyricGlow.Unplayed;
                    var gradient = Keep(compositor.CreateLinearGradientBrush());
                    gradient.MappingMode = CompositionMappingMode.Absolute;
                    gradient.ExtendMode = CompositionGradientExtendMode.Clamp;
                    gradient.StartPoint = new(-bounds.Feather, 0);
                    gradient.EndPoint = new(bounds.Feather, 0);
                    foreach (var stop in LyricGlow.FadeStops)
                        gradient.ColorStops.Add(Keep(compositor.CreateColorGradientStop(stop.Position, stop.Color)));
                    Sweeps.Add(gradient);
                    var mask = Keep(compositor.CreateMaskBrush());
                    mask.Mask = _brush;
                    mask.Source = gradient;
                    AddLayer(mask, source, dest);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private T Keep<T>(T resource) where T : IDisposable
        {
            _resources.Add(resource);
            return resource;
        }

        public void SetVisible(bool visible, bool snap)
        {
            if (_visible == visible && !snap) return;
            _visible = visible;
            if (!visible)
                foreach (var gradient in Sweeps) gradient.StopAnimation("Offset.X");
            if (snap)
            {
                Root.StopAnimation("Opacity");
                Root.Opacity = visible ? 1 : 0;
                return;
            }
            using var fade = _owner._compositor.CreateScalarKeyFrameAnimation();
            fade.Duration = TimeSpan.FromSeconds(visible ? LyricGlow.FadeIn : LyricGlow.FadeOut);
            fade.InsertKeyFrame(1, visible ? 1 : 0, _owner._ease);
            Root.StartAnimation("Opacity", fade);
        }

        public void Dispose()
        {
            Root?.Children.RemoveAll();
            for (int i = _resources.Count - 1; i >= 0; i--) _resources[i].Dispose();
            Root?.Dispose();
            _brush?.Dispose();
            _surface.Dispose();
        }
    }
}
