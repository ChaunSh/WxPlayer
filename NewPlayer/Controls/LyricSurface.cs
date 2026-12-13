using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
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

// Rasterize each nearby row once. Scroll a single container and animate the masks
// on the compositor, without an application render loop or a full-window texture.
internal sealed class LyricSurface : IDisposable
{
    private readonly Grid _host;
    private readonly Compositor _compositor;
    private readonly CanvasDevice _device;
    private readonly CompositionGraphicsDevice _graphics;
    private readonly ContainerVisual _viewport, _strip;
    private readonly CanvasTextFormat _main, _sub;
    private readonly ParsedLyrics _lyrics;
    private readonly bool _translation, _romaji;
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
    private int _first, _last, _active = -1, _hover = -1;
    private float _destination, _from;
    private double _started, _duration;
    private bool _browsing;
    private float _hdrWhite;

    public LyricSurface(Grid host, ParsedLyrics lyrics, bool translation, bool romaji, float font, float hdrWhite)
    {
        _host = host;
        _lyrics = lyrics;
        _translation = translation;
        _romaji = romaji;
        _hdrWhite = hdrWhite;
        _width = (float)host.ActualWidth;
        _height = (float)host.ActualHeight;
        _density = (float)host.XamlRoot.RasterizationScale * 1.04f;
        _gap = Math.Clamp(font * 0.86f, 16, 30);
        _inset = Math.Clamp(_width * 0.055f, 14, 34);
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

    private static CanvasTextFormat Format(float size) => new()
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
        float maxWidth = Math.Max(1, (_width - _inset * 2) / 1.045f);
        using var main = new CanvasTextLayout(_device, line.Text, _main, maxWidth, 4096);
        CanvasTextLayout? Sub(string? str) => string.IsNullOrWhiteSpace(str)
            ? null : new CanvasTextLayout(_device, str, _sub, maxWidth, 4096);
        using var translation = Sub(_translation ? line.Translation : null);
        using var romaji = Sub(_romaji ? line.Romaji : null);
        float h = (float)main.LayoutBounds.Height;
        float mainHeight = h;
        float w = (float)main.LayoutBounds.Width;
        if (translation != null) { h += 5 + (float)translation.LayoutBounds.Height; w = Math.Max(w, (float)translation.LayoutBounds.Width); }
        if (romaji != null) { h += 5 + (float)romaji.LayoutBounds.Height; w = Math.Max(w, (float)romaji.LayoutBounds.Width); }

        // A little padding protects overhanging glyphs at non-integer display scales.
        var pixels = new Size(Math.Ceiling((w + 8) * _density), Math.Ceiling((h + 8) * _density));
        var surface = _graphics.CreateDrawingSurface(pixels,
            DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXAlphaMode.Premultiplied);
        using (var ds = CanvasComposition.CreateDrawingSession(surface,
            new Rect(0, 0, pixels.Width, pixels.Height), 96 * _density))
        {
            ds.Clear(Color.FromArgb(0, 0, 0, 0));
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
        var row = new Row(this, index, surface, new((float)pixels.Width / _density, (float)pixels.Height / _density),
            h, mainHeight, line.HasTimedWords ? MeasureWords(main, line) : null);
        _rows.Add(index, row);
        _strip.Children.InsertAtTop(row.Root);
        return row;
    }

    private static List<LyricSweep> MeasureWords(CanvasTextLayout layout, LyricLine line)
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

    private float OffsetAt(double now)
    {
        if (_duration == 0 || now >= _started + _duration) return _destination;
        // Mirrors the compositor's cubic easing, only sampled for pointer hit tests.
        float remain = (float)Math.Clamp(1 - (now - _started) / _duration, 0, 1);
        return _destination + (_from - _destination) * remain * remain * remain;
    }

    public int HitTest(double y, double now)
    {
        y -= OffsetAt(now);
        foreach (var row in _rows.Values)
            if (y >= row.Top - 6 && y <= row.Top + row.Height + 6) return row.Index;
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
        bool move = Math.Abs(y - _destination) > 0.01f;
        bool instant = jump || snap || !motion;
        bool stateChanged = active != _active || browsing != _browsing || hover != _hover;
        if (move || instant)
        {
            _from = OffsetAt(now);
            _destination = y;
            _started = now;
            _duration = instant ? 0 : browsing ? 0.265 : 0.55;
            var end = new Vector3(0, y, 0);
            if (instant)
            {
                _strip.StopAnimation("Offset");
                _strip.Offset = end;
            }
            else Animate(_strip, "Offset", end, _duration);

            // Keep an overscan margin on both sides, including the departure viewport.
            float top = -y - 180, bottom = -y + _height + 180;
            while (_first > 0 && _rows[_first].Top > top) Get(_first - 1);
            while (_last < last && _rows[_last].Bottom < bottom) Get(_last + 1);
            float keepTop = Math.Min(top, -_from - 80) - 180;
            float keepBottom = Math.Max(bottom, _height - _from + 80) + 180;
            while (_first < anchor && _rows[_first].Bottom < keepTop) Evict(_first++, browsing);
            while (_last > anchor && _rows[_last].Top > keepBottom) Evict(_last--, browsing);
        }
        if (move || instant || stateChanged || resync)
        {
            foreach (var row in _rows.Values)
            {
                bool current = row.Index == active, hovered = row.Index == hover;
                float distance = Math.Abs(row.Index - Math.Max(0, active));
                float opacity = current ? 1 : hovered ? 0.91f : browsing ? 0.65f : Math.Max(0.26f, 0.66f - distance * 0.078f);
                float edge = Math.Min(row.Bottom + y, _height - row.Top - y) / Math.Min(88, _height * 0.24f);
                float alpha = opacity * Math.Clamp(edge, 0, 1);
                row.Style(alpha, current ? 1.04f : hovered ? 0.99f : 0.93f, hovered, instant);
                if (current && alpha > 0 && (motion || _hdrWhite > 0))
                {
                    if (resync || !row.Sweeping) row.Highlight(positionMs, playing, motion);
                }
                else if (row.Sweeping) row.EndHighlight();
            }
        }
        _active = active;
        _hover = hover;
        _browsing = browsing;
    }

    private void Animate(Visual visual, string property, Vector3 target, double seconds)
    {
        using var animation = _compositor.CreateVector3KeyFrameAnimation();
        animation.Duration = TimeSpan.FromSeconds(seconds);
        animation.InsertKeyFrame(1, target, _ease);
        visual.StartAnimation(property, animation);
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

    private sealed class Row : IDisposable
    {
        private readonly LyricSurface _owner;
        private readonly CompositionDrawingSurface _surface;
        private readonly CompositionSurfaceBrush _brush;
        private CompositionDrawingSurface? _hdrSurface;
        private CompositionSurfaceBrush? _hdrBrush;
        private readonly SpriteVisual _text;
        private readonly SpriteVisual? _subtitle;
        private readonly List<LyricSweep>? _bands;
        private readonly List<(SpriteVisual Visual, InsetClip Clip)> _highlights = [];
        private SpriteVisual? _hover;
        private float _scale = -1, _opacity = -1;
        public readonly int Index;
        public readonly long Pixels;
        public readonly float Height;
        public readonly ContainerVisual Root;
        public float Top { get; private set; }
        public float Center => Top + Height * 0.5f;
        public float Bottom => Top + Height;
        public bool Sweeping => _highlights.Count > 0 || _hdrBrush != null;

        public Row(LyricSurface owner, int index, CompositionDrawingSurface surface, Vector2 size,
            float height, float mainHeight, List<LyricSweep>? bands)
        {
            _owner = owner;
            Index = index;
            Height = height;
            Pixels = (long)surface.Size.Width * (long)surface.Size.Height;
            _bands = bands;
            _surface = surface;
            var c = owner._compositor;
            Root = c.CreateContainerVisual();
            Root.CenterPoint = new(0, height / 2, 0);
            _brush = c.CreateSurfaceBrush(surface);
            _brush.Stretch = CompositionStretch.Fill;
            _text = MakeSprite(size);
            if ((bands is { Count: > 0 } || owner._hdrWhite > 0) && height > mainHeight)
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

        public void Style(float opacity, float scale, bool hover, bool snap)
        {
            var c = _owner._compositor;
            if (_scale != scale)
            {
                var end = new Vector3(scale, scale, 1);
                if (_scale < 0 || snap) Root.Scale = end;
                else _owner.Animate(Root, "Scale", end, 0.36);
                _scale = scale;
            }
            if (Math.Abs(_opacity - opacity) > 0.001f)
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

        // Only the current line gets an FP16 copy. Its clips are animated by Composition
        // and share this surface, including after a pause, seek or media clock correction.
        private void PrepareHdr()
        {
            float white = _owner._hdrWhite;
            if (white <= 0 || _hdrBrush != null) return;
            try
            {
                var pixels = _surface.Size;
                _hdrSurface = _owner._graphics.CreateDrawingSurface(pixels,
                    DirectXPixelFormat.R16G16B16A16Float, DirectXAlphaMode.Premultiplied);
                using (var ds = CanvasComposition.CreateDrawingSession(_hdrSurface,
                           new Rect(0, 0, pixels.Width, pixels.Height), 96 * _owner._density))
                {
                    ds.Clear(Colors.Transparent);
                    float width = Math.Max(1, (_owner._width - _owner._inset * 2) / 1.045f);
                    using var layout = new CanvasTextLayout(_owner._device, _owner._lyrics.Lines[Index].Text,
                        _owner._main, width, 4096);
                    using var ink = CanvasSolidColorBrush.CreateHdr(ds, new Vector4(white, white, white, 1));
                    ds.DrawTextLayout(layout, 4, 4, ink);
                }
                _hdrBrush = _owner._compositor.CreateSurfaceBrush(_hdrSurface);
                _hdrBrush.Stretch = CompositionStretch.Fill;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // An HDR display does not guarantee that this device supports FP16 drawing.
                _owner._hdrWhite = 0;
                ReleaseHdr();
            }
        }

        private void ReleaseHdr()
        {
            if (_hdrBrush is not null) _text.Brush = _brush;
            _hdrBrush?.Dispose();
            _hdrSurface?.Dispose();
            _hdrBrush = null;
            _hdrSurface = null;
        }

        public void Highlight(double ms, bool playing, bool motion)
        {
            if (!motion && _highlights.Count > 0) EndHighlight();
            PrepareHdr();
            if (!motion || _bands is not { Count: > 0 })
            {
                if (_hdrBrush != null) _text.Brush = _hdrBrush;
                return;
            }
            if (_hdrBrush != null) _text.Brush = _brush;
            _text.Opacity = 0.5f;
            var size = _text.Size;
            var c = _owner._compositor;
            for (int i = 0; i < _bands.Count; i++)
            {
                var band = _bands[i];
                if (i >= _highlights.Count)
                {
                    var layer = MakeSprite(size);
                    if (_hdrBrush != null) layer.Brush = _hdrBrush;
                    var clip = c.CreateInsetClip(0, band.Top + 4, size.X, Math.Max(0, size.Y - band.Top - band.Height - 4));
                    layer.Clip = clip;
                    _highlights.Add((layer, clip));
                }
                var mask = _highlights[i].Clip;
                mask.StopAnimation("RightInset");
                float Inset(float x) => Math.Max(0, size.X - x - 4);
                mask.RightInset = Inset(band.Position(ms));
                double duration = band.Points[^1].Time - ms;
                if (!playing || duration < 1) continue;
                using var sweep = c.CreateScalarKeyFrameAnimation();
                sweep.Duration = TimeSpan.FromMilliseconds(Math.Min(duration, 86400000));
                sweep.InsertKeyFrame(0, mask.RightInset);
                foreach (var point in band.Points)
                {
                    if (point.Time <= ms) continue;
                    float t = (float)((point.Time - ms) / duration);
                    sweep.InsertKeyFrame(t, Inset(point.X), _owner._linear);
                }
                mask.StartAnimation("RightInset", sweep);
            }
        }

        public void EndHighlight()
        {
            foreach (var (layer, mask) in _highlights)
            {
                Root.Children.Remove(layer);
                layer.Dispose();
                mask.Dispose();
            }
            _highlights.Clear();
            ReleaseHdr();
            _text.Opacity = 1;
        }

        public void Detach()
        {
            EndHighlight();
            Root.StopAnimation("Scale");
            Root.StopAnimation("Opacity");
            _scale = _opacity = -1;
        }

        public void Dispose()
        {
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
}
