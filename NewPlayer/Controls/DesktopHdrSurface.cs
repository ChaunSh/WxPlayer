using Microsoft.Graphics.Canvas;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace NewPlayer.Controls;

// CanvasAnimatedControl supplies the existing frame clock but its back buffer is SDR.
// Attach one FP16 surface to the small lyric host only while this output is HDR.
// Uses lock-free reference counting so UI-thread Dispose() NEVER blocks waiting on
// a Win2D draw thread inside Present(), and Panel.SwapChain is detached only after any
// in-flight Present() completes.
internal sealed class DesktopHdrSurface : IDisposable
{
    private readonly Grid _host;
    private readonly DispatcherQueue? _dispatcher;
    private readonly object _stateGate = new();
    private LyricSwapChain? _output;
    private LyricLuminance _light;
    private (float Width, float Height, float Dpi)? _pendingResize;
    private (float Width, float Height, float Dpi) _currentSize;
    private int _closing;
    private int _activeDraws;
    private int _refs = 1;

    public DesktopHdrSurface(Grid host, LyricLuminance light)
    {
        _host = host;
        _dispatcher = host.DispatcherQueue;
        _light = light;
        float width = MathF.Max(1, (float)host.ActualWidth);
        float height = MathF.Max(1, (float)host.ActualHeight);
        float dpi = (float)(96 * host.XamlRoot.RasterizationScale);
        _currentSize = (width, height, dpi);
        try
        {
            _output = new(width, height, dpi);
            _host.Children.Add(_output.Panel);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void UpdateLight(LyricLuminance light)
    {
        lock (_stateGate) _light = light;
    }

    public void Resize(float width, float height, float dpi)
    {
        if (Volatile.Read(ref _closing) != 0 || width < 1 || height < 1 || dpi <= 0) return;
        LyricSwapChain? output;
        lock (_stateGate)
        {
            if (MathF.Abs(_currentSize.Width - width) < 0.5f &&
                MathF.Abs(_currentSize.Height - height) < 0.5f &&
                MathF.Abs(_currentSize.Dpi - dpi) < 0.5f)
            {
                return;
            }
            _currentSize = (width, height, dpi);
            _pendingResize = (width, height, dpi);
            output = _output;
        }
        output?.ResizePanel(width, height);
    }

    private bool TryAcquireRef()
    {
        while (true)
        {
            if (Volatile.Read(ref _closing) != 0) return false;
            int current = Volatile.Read(ref _refs);
            if (current <= 0) return false;
            if (Interlocked.CompareExchange(ref _refs, current + 1, current) == current)
                return true;
        }
    }

    private void ReleaseRef(bool onUiThread)
    {
        if (Interlocked.Decrement(ref _refs) != 0) return;
        LyricSwapChain? toDispose;
        lock (_stateGate)
        {
            toDispose = _output;
            _output = null;
        }
        if (toDispose is null) return;
        if (onUiThread || _dispatcher is null)
        {
            toDispose.DetachPanel();
            toDispose.DisposeChain();
        }
        else
        {
            if (!_dispatcher.TryEnqueue(DispatcherQueuePriority.Normal, () =>
                {
                    toDispose.DetachPanel();
                    toDispose.DisposeChain();
                }))
            {
                toDispose.DisposeChain();
            }
        }
    }

    public bool Draw(Action<CanvasDrawingSession, LyricLuminance> draw)
    {
        if (!TryAcquireRef()) return false;
        try
        {
            if (Interlocked.Increment(ref _activeDraws) > 1)
            {
                Interlocked.Decrement(ref _activeDraws);
                return false;
            }
            try
            {
                if (Volatile.Read(ref _closing) != 0) return false;
                LyricSwapChain? output;
                LyricLuminance light;
                (float Width, float Height, float Dpi)? resize;
                lock (_stateGate)
                {
                    output = _output;
                    if (output is null) return false;
                    light = _light;
                    resize = _pendingResize;
                    _pendingResize = null;
                }
                if (resize is { } r)
                    output.ResizeBuffers(r.Width, r.Height, r.Dpi);
                using (var ds = output.Begin()) draw(ds, light);
                if (Volatile.Read(ref _closing) == 0)
                    output.Present();
                return true;
            }
            finally
            {
                Interlocked.Decrement(ref _activeDraws);
            }
        }
        finally
        {
            ReleaseRef(onUiThread: false);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0) return;
        LyricSwapChain? output;
        lock (_stateGate)
        {
            output = _output;
            _pendingResize = null;
        }
        if (output is not null)
        {
            try { _host.Children.Remove(output.Panel); } catch { }
        }
        ReleaseRef(onUiThread: true);
    }
}
