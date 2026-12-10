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
            if (primaryLines.Count > 0)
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

        // Attach translation (prefer ytlrc when using yrc, fallback to tlyric)
        var transLines = ParseLrc(!string.IsNullOrWhiteSpace(ytlrc) ? ytlrc : tlyric);
        if (transLines.Count > 0)
        {
            MergeSecondary(primaryLines, transLines, (line, text) => line.Translation = text);
            result.HasTranslation = true;
        }

        // Attach romaji
        var romaLines = ParseLrc(!string.IsNullOrWhiteSpace(yromalrc) ? yromalrc : romalrc);
        if (romaLines.Count > 0)
        {
            MergeSecondary(primaryLines, romaLines, (line, text) => line.Romaji = text);
            result.HasRomaji = true;
        }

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

            // Skip JSON metadata header lines (e.g. {"t":0,"c":[...]})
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

    private static List<LyricLine> ParseLrc(string? lrcText)
    {
        var list = new List<LyricLine>();
        if (string.IsNullOrWhiteSpace(lrcText)) return list;

        foreach (var rawLine in lrcText.Split('\n'))
        {
            var trimmed = rawLine.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            if (trimmed.StartsWith('{'))
            {
                if (TryParseJsonMetaLine(trimmed, out var metaLine))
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

    private static void MergeSecondary(List<LyricLine> primary, List<LyricLine> secondary, Action<LyricLine, string> setter)
    {
        foreach (var sec in secondary)
        {
            LyricLine? best = null;
            long bestDiff = 650; // tolerance window in ms
            foreach (var p in primary)
            {
                long diff = Math.Abs(p.StartMs - sec.StartMs);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    best = p;
                }
            }
            if (best is not null && !string.IsNullOrWhiteSpace(sec.Text))
            {
                setter(best, sec.Text);
            }
        }
    }
}
