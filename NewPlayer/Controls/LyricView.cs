using Microsoft.Graphics.Canvas;

namespace NewPlayer.Controls;

/// <summary>Presents the immersive lyric list. Win2DLyricCanvas owns scheduling and input.</summary>
internal interface ILyricView : IDisposable
{
    int HitTest(double y, double now);

    void Update(double line, int active, bool browsing, int hover, double positionMs,
        bool playing, bool resync, bool snap, bool motion, double now);
}

/// <summary>Supplies the blurred album cover when an HDR swap chain owns the page backdrop.</summary>
internal interface ILyricBackdrop
{
    CanvasBitmap? BlurredBitmap { get; }
    event Action? BackdropChanged;
    void SetExternalRender(bool external);
}
