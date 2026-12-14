using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using NewPlayer.Controls;
using Windows.Graphics.DirectX;

namespace LyricBench;

// LyricBench.exe --check-hdr reads the real FP16 buffer without opening a window.
internal static class HdrInkChecks
{
    public static void Run()
    {
        var device = CanvasDevice.GetSharedDevice();
        using var target = new CanvasRenderTarget(device, 240, 72, 120,
            DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
        using var format = new CanvasTextFormat
        {
            FontFamily = "Microsoft YaHei UI", FontSize = 29, FontWeight = Microsoft.UI.Text.FontWeights.Bold
        };
        using var layout = new CanvasTextLayout(device, "HDR 歌词", format, 220, 64);
        using var glyphs = CanvasGeometry.CreateText(layout);
        Half[]? coverage = null;
        foreach (int nits in new[] { 100, 600, 1000, 2000 })
        {
            var color = LyricLuminance.Resolve(true, nits, 80, 2000).HighlightColor!.Value;
            using (var ds = target.CreateDrawingSession())
            {
                ds.Clear(default(Windows.UI.Color));
                LyricInk.DrawHdr(ds, glyphs, 4, 4, color);
            }
            var pixels = MemoryMarshal.Cast<byte, Half>(target.GetPixelBytes());
            bool first = coverage == null;
            coverage ??= new Half[pixels.Length / 4];
            int clear = 0, solid = 0, edge = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                float a = (float)pixels[i + 3];
                if (!(a >= 0 && a <= 1) || (!first && coverage[i / 4] != pixels[i + 3]))
                    throw new InvalidOperationException($"Glyph coverage changed at {nits} nits, pixel {i / 4}");
                coverage[i / 4] = pixels[i + 3];
                if (a == 0) clear++;
                else if (a == 1) solid++;
                else edge++;
                for (int channel = 0; channel < 3; channel++)
                {
                    float component = (float)pixels[i + channel];
                    float tolerance = a == 0 ? 0 : 0.025f;
                    if (!float.IsFinite(component) || Math.Abs(component - a * (nits / 80f)) > tolerance)
                        throw new InvalidOperationException($"Invalid premultiplied color at {nits} nits, pixel {i / 4}");
                }
            }
            if (clear == 0 || solid == 0 || edge == 0)
                throw new InvalidOperationException("Expected a transparent background and antialiased text");
        }

        CheckSeekGlowFp16(device);
    }

    private static void CheckSeekGlowFp16(CanvasDevice device)
    {
        // Verify on real Direct2D FP16 buffer that RenderSeekGlow emits un-clamped scRGB up to 25.0 (2000 nits),
        // matching HDR lyric text brightness, and is brighter on played progress than on unplayed progress.
        const int w = 240, h = 40;
        using var target = new CanvasRenderTarget(device, w, h, 96,
            DirectXPixelFormat.R16G16B16A16Float, CanvasAlphaMode.Premultiplied);
        using var ink = Microsoft.Graphics.Canvas.Brushes.CanvasSolidColorBrush.CreateHdr(device, System.Numerics.Vector4.One);
        var rail = new Windows.Foundation.Rect(20, 10, 200, 20);
        float paperWhite = 3.0f; // 240 nits SDR white

        foreach (int nits in new[] { 600, 1200, 2000 })
        {
            float expectedPeak = nits / 80f;
            using (var ds = target.CreateDrawingSession())
            {
                ds.Clear(default(Windows.UI.Color));
                LyricHdrView.RenderSeekGlow(ds, ink, rail, cursorX: 80f, ratio: 0.5f, onPlayed: true,
                    paperWhite, expectedPeak);
            }
            var playedPixels = MemoryMarshal.Cast<byte, Half>(target.GetPixelBytes());
            int centerIdx = (20 * w + 80) * 4;
            float playedCenterR = (float)playedPixels[centerIdx];
            if (MathF.Abs(playedCenterR - expectedPeak) > 0.05f)
                throw new InvalidOperationException($"Seek glow on played clamped! Expected {expectedPeak} scRGB ({nits} nits), got {playedCenterR}");

            // Far outside the focused vertical glow bar (x=40 is 40px away from cursorX=80, on played side): should be pure paperWhite
            int basePlayedIdx = (20 * w + 40) * 4;
            float basePlayedR = (float)playedPixels[basePlayedIdx];
            if (MathF.Abs(basePlayedR - paperWhite) > 0.05f)
                throw new InvalidOperationException($"Played base bar mismatch: expected {paperWhite}, got {basePlayedR}");

            using (var ds = target.CreateDrawingSession())
            {
                ds.Clear(default(Windows.UI.Color));
                LyricHdrView.RenderSeekGlow(ds, ink, rail, cursorX: 160f, ratio: 0.5f, onPlayed: false,
                    paperWhite, expectedPeak);
            }
            var unplayedPixels = MemoryMarshal.Cast<byte, Half>(target.GetPixelBytes());
            int unplayedCenterIdx = (20 * w + 160) * 4;
            float unplayedCenterR = (float)unplayedPixels[unplayedCenterIdx];
            if (!(unplayedCenterR > paperWhite + 1.0f && unplayedCenterR < playedCenterR - 0.5f))
                throw new InvalidOperationException($"Unplayed seek glow luminance out of range at {nits} nits: unplayed={unplayedCenterR}, played={playedCenterR}");
        }
    }
}
