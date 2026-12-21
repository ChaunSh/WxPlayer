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

// A displaced row converges to its layout position. Reuse the same analytic
// critically damped spring as wheel input so retargets can carry velocity forward.
internal readonly record struct LyricLift(float From, float Velocity, double Start, double Rate, double Delay)
{
    public double Duration => Rate > 0 ? 10 / Rate : 0;
    public bool Moving(double now) => Rate > 0 && now < Start + Duration;
    public float At(double now) => Sample(now).Offset;

    public (float Offset, float Speed) Sample(double now)
    {
        if (!Moving(now)) return default;
        if (now <= Start) return (From, Velocity);
        double offset = From, speed = Velocity;
        LyricFrameClock.Advance(ref offset, ref speed, 0, now - Start, Rate);
        return ((float)offset, (float)speed);
    }

    public static LyricLift Begin(float offset, float speed, double now, double rate, double delay = 0)
    {
        if (Math.Abs(offset) < 0.05f) return default;
        // Don't coast away from a reversed target or overshoot a nearby stop.
        float limit = (float)(-rate * offset);
        speed = Math.Clamp(speed, Math.Min(0, limit), Math.Max(0, limit));
        return new(offset, speed, now + delay, rate, delay);
    }
}

internal interface ILyricRow
{
    float Top { get; }
    float Bottom { get; }
    LyricLift Lift { get; }
    void Move(LyricLift lift);
}

// Plan one change for both renderers. During browsing the strip moves as a unit.
// During playback it moves to the destination immediately and the rows catch up.
internal struct LyricTravel
{
    private bool _staggered;
    public float Target { get; private set; }
    public LyricLift Slide { get; private set; }
    public readonly float At(double now) => Target + Slide.At(now);

    public void Move<T>(Dictionary<int, T> rows, int anchor, float to, float height, double now,
        double remainingMs, bool instant, bool browsing, bool follow) where T : ILyricRow
    {
        var (residual, speed) = Slide.Sample(now);
        float shift = Target - to + residual;
        Target = to;
        if (instant)
        {
            Slide = default;
            _staggered = false;
            foreach (var row in rows.Values) row.Move(default);
            return;
        }
        if (!follow || Math.Abs(shift) > height * 0.65f)
        {
            // On the first wheel tick or seek, take over at the visible position.
            // Close the gaps between rows promptly instead of leaving queued delays.
            if (_staggered)
            {
                _staggered = false;
                var pivot = rows[anchor].Lift.Sample(now);
                shift += pivot.Offset;
                speed += pivot.Speed;
                foreach (var row in rows.Values)
                {
                    var pose = row.Lift.Sample(now);
                    row.Move(LyricLift.Begin(pose.Offset - pivot.Offset, pose.Speed - pivot.Speed, now, 26));
                }
            }
            Slide = LyricLift.Begin(shift, speed, now, browsing ? 26 : 16);
            return;
        }

        Slide = default;
        _staggered = true;
        int direction = shift >= 0 ? 1 : -1;
        int leading = anchor;
        bool inFlight = Math.Abs(residual) > 0.5f;
        foreach (var (index, row) in rows)
        {
            float lift = row.Lift.At(now);
            float y = to + shift + lift;
            if (row.Bottom + y < 0 || row.Top + y > height) continue;
            leading = direction > 0 ? Math.Min(leading, index) : Math.Max(leading, index);
            inFlight |= Math.Abs(lift) > 0.5f;
        }

        // Let the visible edge lead, with a limited wait for the singing line.
        // Compress the trailing delays on tall screens and during rapid verses.
        double pace = Math.Clamp((remainingMs - 150) / 850, 0, 1);
        double rate = 12.5 + 11 * (1 - pace) * (1 - pace);
        double step = (direction > 0 ? 0.048 : 0.028) * (0.35 + 0.65 * pace);
        int ahead = Math.Abs(anchor - leading);
        double focusDelay = Math.Min(2, ahead) * step;
        foreach (var (index, row) in rows)
        {
            var (offset, velocity) = row.Lift.Sample(now);
            float distance = shift + offset;
            if (row.Bottom + to + Math.Max(0, distance) < -32 ||
                row.Top + to + Math.Min(0, distance) > height + 32)
            {
                row.Move(default);
                continue;
            }

            int behind = (index - anchor) * direction;
            double delay = behind < 0
                ? focusDelay * Math.Max(0, ahead + behind) / Math.Max(1, ahead)
                : focusDelay + step * (1 - Math.Pow(0.8, behind)) / 0.2;
            // A second cue arriving mid-scroll must not stop a moving row to
            // restart its delay. A waiting row can keep the rest of its wait.
            if (inFlight) delay = Math.Clamp(row.Lift.Start - now, 0, delay);
            row.Move(LyricLift.Begin(distance, speed + velocity, now, rate, delay));
        }
    }
}
