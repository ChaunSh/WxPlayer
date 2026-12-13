using System.Text.Json;
using System.Text.RegularExpressions;
using NewPlayer.Models;

namespace NewPlayer.Services;

/// <summary>
/// Parses NetEase Cloud Music lyrics: YRC word-by-word karaoke, standard LRC, translation, and romaji.
/// </summary>
public static partial class LyricParser
{
    [GeneratedRegex(@"^\[(\d+),(\d+)\](.*)$")]
    private static partial Regex YrcLineRegex();

    [GeneratedRegex(@"\((\d+),(\d+),\d+\)([^\(]*)")]
    private static partial Regex YrcWordRegex();

    [GeneratedRegex(@"\[(\d{1,3}):(\d{1,2})(?:[\.:](\d{1,3}))?\]")]
    private static partial Regex LrcTimestampRegex();

    public static ParsedLyrics Parse(
        string? lrc,
        string? tlyric,
        string? romalrc,
        string? yrc,
        string? ytlrc,
        string? yromalrc)
    {
        var result = new ParsedLyrics();

        List<LyricLine> primaryLines;
        if (!string.IsNullOrWhiteSpace(yrc))
        {
            primaryLines = ParseYrc(yrc);
            if (primaryLines.Exists(line => line.HasSyllables))
            {
                result.HasWordByWord = true;
            }
            else
            {
                primaryLines = ParseLrc(lrc);
            }
        }
        else
        {
            primaryLines = ParseLrc(lrc);
        }

        if (primaryLines.Count == 0)
        {
            result.IsInstrumental = true;
            return result;
        }

        // Fill missing durations for LRC lines
        for (int i = 0; i < primaryLines.Count; i++)
        {
            if (primaryLines[i].DurationMs <= 0)
            {
                primaryLines[i].DurationMs = i + 1 < primaryLines.Count
                    ? Math.Max(500, primaryLines[i + 1].StartMs - primaryLines[i].StartMs)
                    : 5000;
            }
        }

        // A language is available only if a timed line can actually be displayed.
        bool Attach(string? regular, string? karaoke, Action<LyricLine, string> assign)
        {
            var (preferred, fallback) = result.HasWordByWord ? (karaoke, regular) : (regular, karaoke);
            return MergeSecondary(primaryLines, preferred, assign) ||
                (fallback != preferred && MergeSecondary(primaryLines, fallback, assign));
        }

        result.HasTranslation = Attach(tlyric, ytlrc, (line, text) => line.Translation = text);
        result.HasRomaji = Attach(romalrc, yromalrc, (line, text) => line.Romaji = text);

        result.Lines = primaryLines;
        return result;
    }

    private static List<LyricLine> ParseYrc(string yrcText)
    {
        var list = new List<LyricLine>();
        foreach (var rawLine in yrcText.Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            // Keep contributor lines in the primary lyrics.
            if (trimmed.StartsWith('{'))
            {
                if (TryParseJsonMetaLine(trimmed, out var metaLine))
                    list.Add(metaLine);
                continue;
            }

            var lineMatch = YrcLineRegex().Match(trimmed);
            if (!lineMatch.Success) continue;

            long startMs = long.Parse(lineMatch.Groups[1].Value);
            long durMs = long.Parse(lineMatch.Groups[2].Value);
            string body = lineMatch.Groups[3].Value;

            var syllables = new List<LyricSyllable>();
            var textBuilder = new System.Text.StringBuilder();

            foreach (Match wm in YrcWordRegex().Matches(body))
            {
                long wStart = long.Parse(wm.Groups[1].Value);
                long wDur = long.Parse(wm.Groups[2].Value);
                string wText = wm.Groups[3].Value;
                syllables.Add(new LyricSyllable { StartMs = wStart, DurationMs = wDur, Text = wText });
                textBuilder.Append(wText);
            }

            var fullText = textBuilder.ToString().Trim();
            if (string.IsNullOrEmpty(fullText)) continue;

            list.Add(new LyricLine
            {
                StartMs = startMs,
                DurationMs = durMs,
                Text = fullText,
                Syllables = syllables
            });
        }

        list.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        return list;
    }

    private static List<LyricLine> ParseLrc(string? lrcText, bool includeCredits = true)
    {
        var list = new List<LyricLine>();
        if (string.IsNullOrWhiteSpace(lrcText)) return list;

        foreach (var rawLine in lrcText.Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            if (trimmed.StartsWith('{'))
            {
                if (includeCredits && TryParseJsonMetaLine(trimmed, out var metaLine))
                    list.Add(metaLine);
                continue;
            }

            var matches = LrcTimestampRegex().Matches(trimmed);
            if (matches.Count == 0) continue;

            var lastMatch = matches[^1];
            string content = trimmed[(lastMatch.Index + lastMatch.Length)..].Trim();
            if (string.IsNullOrEmpty(content)) continue;

            foreach (Match m in matches)
            {
                long mins = long.Parse(m.Groups[1].Value);
                long secs = long.Parse(m.Groups[2].Value);
                long ms = 0;
                if (m.Groups[3].Success)
                {
                    var frac = m.Groups[3].Value;
                    ms = frac.Length switch
                    {
                        1 => long.Parse(frac) * 100,
                        2 => long.Parse(frac) * 10,
                        _ => long.Parse(frac[..3])
                    };
                }
                long totalMs = mins * 60_000 + secs * 1_000 + ms;
                list.Add(new LyricLine { StartMs = totalMs, Text = content });
            }
        }

        list.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
        return list;
    }

    private static bool TryParseJsonMetaLine(string json, out LyricLine line)
    {
        line = new LyricLine();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("t", out var tEl) ||
                !doc.RootElement.TryGetProperty("c", out var cEl) ||
                cEl.ValueKind != JsonValueKind.Array)
                return false;

            var parts = new List<string>();
            foreach (var item in cEl.EnumerateArray())
            {
                if (item.TryGetProperty("tx", out var tx))
                    parts.Add(tx.GetString() ?? string.Empty);
            }
            var text = string.Concat(parts).Trim();
            if (string.IsNullOrEmpty(text)) return false;

            line = new LyricLine
            {
                StartMs = tEl.GetInt64(),
                DurationMs = 2000,
                Text = text
            };
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool MergeSecondary(List<LyricLine> primary, string? source, Action<LyricLine, string> setter)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        // Both lists are time-ordered. Find the two surrounding timestamps in one pass.
        int next = 0;
        bool matched = false;
        foreach (var line in ParseLrc(source, includeCredits: false))
        {
            long time = line.StartMs;
            while (next < primary.Count && primary[next].StartMs < time) next++;
            int nearest = next;
            if (next == primary.Count || (next > 0 && time - primary[next - 1].StartMs <= primary[next].StartMs - time))
                nearest--;
            if (Math.Abs(primary[nearest].StartMs - time) >= 650) continue;
            setter(primary[nearest], line.Text);
            matched = true;
        }
        return matched;
    }
}
