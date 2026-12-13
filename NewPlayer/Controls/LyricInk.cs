using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;

namespace NewPlayer.Controls;

internal static class LyricInk
{
    public static void DrawHdr(CanvasDrawingSession ds, CanvasGeometry glyphs, float x, float y, Vector4 color)
    {
        // DrawTextLayout's text contrast correction can produce negative edge
        // alpha for scRGB above 1. Geometry coverage is independent of brightness.
        using var ink = CanvasSolidColorBrush.CreateHdr(ds, color);
        ds.FillGeometry(glyphs, x, y, ink);
    }
}
