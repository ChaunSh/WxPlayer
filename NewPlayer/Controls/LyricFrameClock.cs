namespace NewPlayer.Controls;

/// <summary>Use a monotonic clock between samples of the media session. All times except now are milliseconds.</summary>
internal sealed class LyricFrameClock
{
    private double _sampleTime = double.NegativeInfinity;
    private double _baseMs, _lastMs, _sourceTime, _sourceMs;
    private bool _playing;

    public void Sample(double now, TimeSpan position)
    {
        _sourceMs = position.TotalMilliseconds;
        _sourceTime = now;
    }

    public long Read(double now, bool playing, bool sync = false)
    {
        double measured = _sourceMs + (playing ? Math.Max(0, now - _sourceTime) * 1000 : 0);
        double elapsed = now - _sampleTime;
        if (sync || playing != _playing || elapsed > 0.25)
        {
            _baseMs = measured;
            _sampleTime = now;
            _playing = playing;
            elapsed = 0;
        }
        else if (playing && elapsed >= 0.080)
        {
            double predicted = _baseMs + elapsed * 1000;
            _baseMs = Math.Abs(measured - predicted) > 120
                ? measured : Math.Max(_lastMs, predicted + (measured - predicted) * 0.35);
            _sampleTime = now;
            elapsed = 0;
        }
        _lastMs = _baseMs + (playing ? elapsed * 1000 : 0);
        return (long)_lastMs;
    }

    // Analytic critically damped spring, independent of the monitor refresh rate.
    public static bool Advance(ref double scroll, ref double velocity, double target, double seconds, double rate = 13)
    {
        if (target == scroll && velocity == 0) return false;
        double delta = scroll - target;
        double k = velocity + rate * delta;
        double decay = Math.Exp(-rate * seconds);
        scroll = target + (delta + k * seconds) * decay;
        velocity = (velocity - rate * k * seconds) * decay;
        if (Math.Abs(target - scroll) > 0.0005 || Math.Abs(velocity) > 0.005) return true;
        scroll = target;
        velocity = 0;
        return false;
    }
}
