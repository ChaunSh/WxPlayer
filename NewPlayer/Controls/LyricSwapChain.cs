using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Windows.Graphics.DirectX;

namespace NewPlayer.Controls;

// Present linear scRGB directly to the window compositor. No 8-bit brush or
// XAML bitmap lies between this target and the swap chain panel.
internal sealed class LyricSwapChain : IDisposable
{
    private readonly CanvasSwapChain _chain;
    private int _disposed;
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
        if (Volatile.Read(ref _disposed) != 0) return;
        Panel.Width = width;
        Panel.Height = height;
    }

    public void ResizeBuffers(float width, float height, float dpi)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _chain.ResizeBuffers(width, height, dpi);
    }

    public CanvasDrawingSession Begin() => _chain.CreateDrawingSession(default(Windows.UI.Color));
    public void Present() => _chain.Present(0);

    /// <summary>Must be called on UI thread to detach the panel from XAML without blocking on draw threads.</summary>
    public void DetachPanel()
    {
        try { Panel.SwapChain = null; } catch { }
    }

    /// <summary>Disposes the underlying DXGI swap chain; safe to call from any thread once detached and idle.</summary>
    public void DisposeChain()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _chain.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Panel.SwapChain = null; } catch { }
        var dq = Panel.DispatcherQueue;
        if (dq is not null)
        {
            dq.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                try { _chain.Dispose(); } catch { }
            });
        }
        else
        {
            try { _chain.Dispose(); } catch { }
        }
    }
}
