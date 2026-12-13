using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Windows.Graphics.DirectX;

namespace NewPlayer.Controls;

// Present linear scRGB directly to the window compositor. No 8-bit brush or
// XAML bitmap lies between this target and the swap chain panel.
internal sealed class LyricSwapChain : IDisposable
{
    private readonly CanvasSwapChain _chain;
    private bool _disposed;
    public CanvasSwapChainPanel Panel { get; }

    public LyricSwapChain(float width, float height, float dpi)
    {
        Panel = new CanvasSwapChainPanel { Width = width, Height = height, IsHitTestVisible = false };
        _chain = new CanvasSwapChain(CanvasDevice.GetSharedDevice(), width, height, dpi,
            DirectXPixelFormat.R16G16B16A16Float, 2, CanvasAlphaMode.Premultiplied);
        try { Panel.SwapChain = _chain; }
        catch { _chain.Dispose(); throw; }
    }

    public void ResizePanel(float width, float height)
    {
        if (_disposed) return;
        Panel.Width = width;
        Panel.Height = height;
    }

    public void ResizeBuffers(float width, float height, float dpi)
    {
        if (_disposed) return;
        _chain.ResizeBuffers(width, height, dpi);
    }

    public CanvasDrawingSession Begin() => _chain.CreateDrawingSession(default(Windows.UI.Color));
    public void Present() => _chain.Present(0);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Panel.SwapChain = null;
        Panel.RemoveFromVisualTree();
        _chain.Dispose();
    }
}
