namespace NewPlayer.Models;

public sealed class LyricSyllable
{
    public long StartMs { get; init; }
    public long DurationMs { get; init; }
    public string Text { get; init; } = string.Empty;
    public long EndMs => StartMs + DurationMs;
}

public sealed class LyricLine
{
    public long StartMs { get; set; }
    public long DurationMs { get; set; }
    public long EndMs => StartMs + Math.Max(DurationMs, 100);
    public string Text { get; set; } = string.Empty;
    public string? Translation { get; set; }
    public string? Romaji { get; set; }
    public List<LyricSyllable> Syllables { get; set; } = [];
    public bool HasSyllables => Syllables.Count > 0;

    // A YRC provider may wrap an entire line in a single timing record.
    public bool HasTimedWords
    {
        get
        {
            if (Syllables.Count < 2) return false;
            long first = -1;
            foreach (var word in Syllables)
            {
                if (word.DurationMs <= 0 || string.IsNullOrWhiteSpace(word.Text)) continue;
                if (first < 0) first = word.StartMs;
                else if (word.StartMs > first) return true;
            }
            return false;
        }
    }

    public double HighlightProgress(long positionMs)
    {
        if (positionMs < StartMs) return 0;
        if (!HasTimedWords) return 1;
        int length = 0;
        double completed = 0;
        foreach (var word in Syllables)
        {
            int count = word.Text.Length;
            length += count;
            if (positionMs >= word.EndMs) completed += count;
            else if (positionMs > word.StartMs && word.DurationMs > 0)
                completed += count * ((positionMs - word.StartMs) / (double)word.DurationMs);
        }
        return length > 0 ? completed / length : 1;
    }
}

public sealed class ParsedLyrics
{
    public List<LyricLine> Lines { get; set; } = [];
    public bool HasTranslation { get; set; }
    public bool HasRomaji { get; set; }
    public bool HasWordByWord { get; set; }
    public bool IsInstrumental { get; set; }

    public static ParsedLyrics Empty { get; } = new();

    public int FindActiveLineIndex(long positionMs)
    {
        if (Lines.Count == 0) return -1;
        int lo = 0, hi = Lines.Count - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (Lines[mid].StartMs <= positionMs)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return ans;
    }
}
