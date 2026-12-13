namespace NewPlayer.Controls;

/// <summary>Position in lyric lines. Wheel browsing runs independently of the media clock.</summary>
internal sealed class LyricScroll
{
    private const double FollowDelay = 3.5;
    private double _position, _velocity, _target, _followAt;
    public double Position => _position;
    public double Target => _target;
    public bool Browsing => _followAt > 0;
    public bool Moving => _target != _position || _velocity != 0;
    public double Remaining(double now) => Math.Max(0, _followAt - now);

    public void Wheel(int delta, int count, double now)
    {
        if (count < 1 || delta == 0) return;
        double lines = -delta / 100d;
        // Start at the visible line when changing direction, discarding pending travel.
        if (!Browsing || (_target - _position) * lines < 0)
        {
            _target = _position;
            _velocity = 0;
        }
        _target = Math.Clamp(_target + lines, 0, count - 1);
        _followAt = now + FollowDelay;
    }

    public void Follow()
    {
        if (Browsing) _velocity = 0;
        _followAt = 0;
    }

    public void Track(int active, bool snap)
    {
        if (!Browsing) _target = Math.Max(0, active);
        if (snap || (!Browsing && Math.Abs(_target - _position) > 8))
        {
            _position = _target;
            _velocity = 0;
        }
    }

    // Preserve velocity across successive wheel ticks instead of introducing a new
    // high-speed first frame on every tick. Reversing still stops the previous spring.
    public bool Advance(double seconds) =>
        LyricFrameClock.Advance(ref _position, ref _velocity, _target, seconds, Browsing ? 26 : 13);
}
