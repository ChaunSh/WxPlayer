using System.ComponentModel;

namespace NewPlayer.Models;

// A row identifies a position, even if the same TrackItem occurs more than once.
public sealed class QueueRow : INotifyPropertyChanged
{
    private static readonly PropertyChangedEventArgs TrackChanged = new(nameof(Track));

    public int Index { get; }
    public TrackItem Track { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    private QueueRow(int index, TrackItem track) => (Index, Track) = (index, track);

    internal bool Matches(IReadOnlyList<TrackItem> tracks) =>
        Index < tracks.Count && ReferenceEquals(Track, tracks[Index]);

    internal static List<QueueRow> Sync(List<QueueRow>? rows, IReadOnlyList<TrackItem> tracks)
    {
        // Reordering must not tear down the ListView and recreate its item templates.
        if (rows is null || rows.Count != tracks.Count)
        {
            rows = new List<QueueRow>(tracks.Count);
            for (int i = 0; i < tracks.Count; i++) rows.Add(new QueueRow(i, tracks[i]));
            return rows;
        }

        foreach (var row in rows)
        {
            if (row.Matches(tracks)) continue;
            row.Track = tracks[row.Index];
            row.PropertyChanged?.Invoke(row, TrackChanged);
        }
        return rows;
    }
}
