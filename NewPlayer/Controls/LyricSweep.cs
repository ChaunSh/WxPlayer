namespace NewPlayer.Controls;

// One envelope per wrapped baseline. X values are glyph positions in the cached row.
internal sealed class LyricSweep(float y, float height)
{
    internal readonly record struct Point(double Time, float X);
    private readonly List<Point> _points = [];
    public IReadOnlyList<Point> Points => _points;
    public float Top { get; } = y;
    public float Height { get; } = height;

    public void Append(double start, double end, float left, float right)
    {
        if (right <= left) return;
        if (_points.Count == 0) _points.Add(new(start, left));
        else if (start > _points[^1].Time)
            _points.Add(new(start, _points[^1].X)); // Preserve a pause between words.
        if (end > _points[^1].Time) _points.Add(new(end, right));
        else _points[^1] = new(_points[^1].Time, right);
    }

    public float Position(double time)
    {
        if (_points.Count == 0 || time < _points[0].Time) return 0;
        for (int i = 1; i < _points.Count; i++)
        {
            var to = _points[i];
            if (time >= to.Time) continue;
            var from = _points[i - 1];
            return from.X + (to.X - from.X) * (float)((time - from.Time) / (to.Time - from.Time));
        }
        return _points[^1].X;
    }
}
