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
    }
}
