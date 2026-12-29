using System.Runtime.InteropServices;
using NewPlayer.Models;

namespace NewPlayer.Services;

// Tracks is always the order displayed and played. Keep the source positions only
// while shuffled so that even two occurrences of the same song can be restored.
internal sealed class PlaybackQueue
{
    private List<int>? _originalPositions;
    public List<TrackItem> Tracks { get; private set; } = [];
    public int CurrentIndex { get; set; } = -1;
    public int PreviousIndex => CurrentIndex > 0 ? CurrentIndex - 1 : Tracks.Count - 1;

    public void Replace(IEnumerable<TrackItem> tracks, int? startIndex, bool shuffle)
    {
        Tracks = tracks.ToList();
        _originalPositions = null;
        CurrentIndex = Tracks.Count == 0 ? -1 : Math.Clamp(startIndex ?? 0, 0, Tracks.Count - 1);
        if (shuffle && Tracks.Count > 0) Shuffle(keepCurrent: startIndex.HasValue);
    }

    public void Clear()
    {
        Tracks.Clear();
        CurrentIndex = -1;
        _originalPositions = null;
    }

    public bool SetShuffle(bool enabled)
    {
        if (Tracks.Count == 0 || enabled == (_originalPositions is not null)) return false;
        if (enabled)
        {
            Shuffle(keepCurrent: true);
        }
        else
        {
            var positions = _originalPositions!;
            int current = positions[CurrentIndex];
            CollectionsMarshal.AsSpan(positions).Sort(CollectionsMarshal.AsSpan(Tracks));
            CurrentIndex = positions.IndexOf(current);
            _originalPositions = null;
        }
        return true;
    }

    private void Shuffle(bool keepCurrent)
    {
        var positions = Enumerable.Range(0, Tracks.Count).ToList();
        // Fisher-Yates, optionally fixing the playing or explicitly requested item at the front.
        for (int i = 0; i < Tracks.Count - 1; i++)
        {
            int j = i == 0 && keepCurrent ? CurrentIndex : Random.Shared.Next(i, Tracks.Count);
            (Tracks[i], Tracks[j]) = (Tracks[j], Tracks[i]);
            (positions[i], positions[j]) = (positions[j], positions[i]);
        }
        _originalPositions = positions;
        CurrentIndex = 0;
    }

    public void InsertNext(TrackItem track)
    {
        int index = CurrentIndex + 1;
        if (_originalPositions is { } positions)
        {
            int original = positions[CurrentIndex] + 1;
            for (int i = 0; i < positions.Count; i++)
                if (positions[i] >= original) positions[i]++;
            positions.Insert(index, original);
        }
        Tracks.Insert(index, track);
    }

    public void RemoveAt(int index)
    {
        Tracks.RemoveAt(index);
        _originalPositions?.RemoveAt(index);
        if (index < CurrentIndex) CurrentIndex--;
        else if (CurrentIndex == Tracks.Count)
            CurrentIndex = _originalPositions is not null && Tracks.Count > 0 ? 0 : Tracks.Count - 1;
        if (Tracks.Count == 0) _originalPositions = null;
    }

    // Preloading and actual advancement must see the same successor without changing the order.
    public int NextIndex(PlaybackMode mode, bool autoAdvance, bool skipVip, bool personalFm = false)
    {
        if (CurrentIndex < 0) return -1;
        if (!personalFm && autoAdvance && mode == PlaybackMode.RepeatOne) return CurrentIndex;
        bool wrap = !personalFm && (!autoAdvance || mode is PlaybackMode.RepeatAll or PlaybackMode.Shuffle);
        int candidates = wrap ? Tracks.Count : Tracks.Count - CurrentIndex - 1;
        // Do not select the current track again when every other entry is excluded.
        if (!personalFm && autoAdvance && mode == PlaybackMode.Shuffle) candidates--;
        for (int offset = 1; offset <= candidates; offset++)
        {
            int index = (CurrentIndex + offset) % Tracks.Count;
            if (!autoAdvance || !skipVip || !Tracks[index].IsVip) return index;
        }
        return -1;
    }

    public QueueSnapshot Snapshot()
    {
        const int limit = 500;
        int count = Math.Min(Tracks.Count, limit);
        int start = Math.Max(0, CurrentIndex - limit + 1);
        if (_originalPositions is not null && Tracks.Count > limit)
            start = Math.Clamp(CurrentIndex - limit / 2, 0, Tracks.Count - limit);
        return new QueueSnapshot
        {
            Tracks = Tracks.GetRange(start, count),
            OriginalPositions = _originalPositions?.GetRange(start, count),
            CurrentIndex = CurrentIndex - start
        };
    }

    public bool Restore(QueueSnapshot saved, bool shuffle)
    {
        Tracks = saved.Tracks;
        CurrentIndex = Tracks.Count == 0 ? -1 : Math.Clamp(saved.CurrentIndex, 0, Tracks.Count - 1);
        // A truncated snapshot can contain non-contiguous positions. Their relative order is enough.
        var positions = saved.OriginalPositions;
        _originalPositions = positions is { Count: > 0 } && positions.Count == Tracks.Count &&
            positions.Distinct().Count() == positions.Count ? positions : null;
        return SetShuffle(shuffle);
    }
}
