using System.Text;
using System.Text.RegularExpressions;
using NewPlayer.Models;

namespace NewPlayer.Services;

/// <summary>
/// Streaming song download manager with customizable filename templates, independent Chinese audio quality,
/// and optional synchronized .lrc lyric export. Uses streaming I/O for minimal memory footprint.
/// </summary>
public sealed class DownloadService
{
    private readonly NeteaseService _netease;
    private readonly SettingsService _settings;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly SemaphoreSlim _concurrency = new(2, 2);

    private int _activeCount;
    private int _completedCount;

    public int ActiveCount => _activeCount;
    public int CompletedCount => _completedCount;
    public event Action<string, bool>? DownloadProgressChanged;

    public DownloadService(NeteaseService netease, SettingsService settings)
    {
        _netease = netease;
        _settings = settings;
    }

    public string GetResolvedDownloadFolder()
    {
        var configured = _settings.Settings.DownloadFolder;
        var dir = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "NewPlayer")
            : configured.Trim();
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string BuildFileName(TrackItem track, string? pattern, string extension)
    {
        var tpl = string.IsNullOrWhiteSpace(pattern) ? "{artist} - {title}" : pattern.Trim();
        string indexStr = track.DisplayIndex > 0 ? track.DisplayIndex.ToString("D2") : "01";
        string raw = tpl
            .Replace("{title}", track.Name ?? "未知歌曲", StringComparison.OrdinalIgnoreCase)
            .Replace("{artist}", string.IsNullOrWhiteSpace(track.Artists) ? "未知歌手" : track.Artists, StringComparison.OrdinalIgnoreCase)
            .Replace("{album}", string.IsNullOrWhiteSpace(track.AlbumName) ? "未知专辑" : track.AlbumName, StringComparison.OrdinalIgnoreCase)
            .Replace("{index}", indexStr, StringComparison.OrdinalIgnoreCase);

        raw = SanitizeFileName(raw);
        if (string.IsNullOrWhiteSpace(raw))
            raw = SanitizeFileName($"{track.Artists} - {track.Name}");
        if (string.IsNullOrWhiteSpace(raw))
            raw = track.Id;

        var ext = extension.TrimStart('.');
        if (string.IsNullOrWhiteSpace(ext)) ext = "mp3";
        return $"{raw}.{ext}";
    }

    public static string PreviewFileName(string? pattern, string? qualityKey)
    {
        var sample = new TrackItem
        {
            DisplayIndex = 1,
            Name = "平庸者的自白",
            Artists = "洛天依",
            AlbumName = "平庸者的自白"
        };
        var ext = GuessExtensionForQuality(qualityKey);
        return BuildFileName(sample, pattern, ext);
    }

    public async Task<(bool Ok, string Message)> DownloadTrackAsync(TrackItem track, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _activeCount);
        DownloadProgressChanged?.Invoke($"开始下载《{track.Name}》...", false);
        await _concurrency.WaitAsync(ct);
        try
        {
            var desiredQuality = string.IsNullOrWhiteSpace(_settings.Settings.DownloadQuality)
                ? "lossless"
                : _settings.Settings.DownloadQuality;

            var (url, actualLevel, isTrial, err) = await _netease.GetSongUrlAsync(track.Id, desiredQuality);
            if (string.IsNullOrWhiteSpace(url))
            {
                var failMsg = $"下载失败《{track.Name}》：{err ?? "无法获取音频链接"}";
                DownloadProgressChanged?.Invoke(failMsg, true);
                return (false, failMsg);
            }

            string ext = ExtractExtensionFromUrl(url, actualLevel ?? desiredQuality);
            string dir = GetResolvedDownloadFolder();
            string fileName = BuildFileName(track, _settings.Settings.DownloadFileNamePattern, ext);
            string targetPath = Path.Combine(dir, fileName);
            string tempPath = targetPath + ".downloading";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            await using (var remoteStream = await resp.Content.ReadAsStreamAsync(ct))
            await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await remoteStream.CopyToAsync(fileStream, 81920, ct);
            }

            if (File.Exists(targetPath)) File.Delete(targetPath);
            File.Move(tempPath, targetPath);

            if (_settings.Settings.DownloadLyricsWithSong)
            {
                try
                {
                    var lyrics = await _netease.GetLyricsAsync(track.Id);
                    if (lyrics.Lines.Count > 0)
                    {
                        var lrcPath = Path.ChangeExtension(targetPath, ".lrc");
                        await File.WriteAllTextAsync(lrcPath, FormatLrc(lyrics), Encoding.UTF8, ct);
                    }
                }
                catch { }
            }

            Interlocked.Increment(ref _completedCount);
            var qName = AudioQualityHelper.ToChineseName(actualLevel ?? desiredQuality);
            var trialSuffix = isTrial ? "（试听片段）" : string.Empty;
            var okMsg = $"已下载《{fileName}》（{qName}{trialSuffix}）";
            DownloadProgressChanged?.Invoke(okMsg, true);
            return (true, okMsg);
        }
        catch (Exception ex)
        {
            var failMsg = $"下载失败《{track.Name}》：{ex.Message}";
            DownloadProgressChanged?.Invoke(failMsg, true);
            return (false, failMsg);
        }
        finally
        {
            _concurrency.Release();
            Interlocked.Decrement(ref _activeCount);
        }
    }

    public async Task<(int Success, int Failed)> DownloadBatchAsync(IReadOnlyList<TrackItem> tracks, CancellationToken ct = default)
    {
        int ok = 0, fail = 0;
        foreach (var track in tracks)
        {
            if (ct.IsCancellationRequested) break;
            var (res, _) = await DownloadTrackAsync(track, ct);
            if (res) ok++;
            else fail++;
        }
        return (ok, fail);
    }

    private static string FormatLrc(ParsedLyrics lyrics)
    {
        var sb = new StringBuilder();
        foreach (var line in lyrics.Lines)
        {
            var ts = TimeSpan.FromMilliseconds(Math.Max(0, line.StartMs));
            sb.AppendFormat("[{0:00}:{1:00}.{2:00}]", (int)ts.TotalMinutes, ts.Seconds, ts.Milliseconds / 10);
            sb.AppendLine(line.Text);
            if (!string.IsNullOrWhiteSpace(line.Translation))
            {
                sb.AppendFormat("[{0:00}:{1:00}.{2:00}]", (int)ts.TotalMinutes, ts.Seconds, ts.Milliseconds / 10);
                sb.AppendLine(line.Translation);
            }
        }
        return sb.ToString();
    }

    private static string ExtractExtensionFromUrl(string url, string? qualityKey)
    {
        try
        {
            var uri = new Uri(url);
            var ext = Path.GetExtension(uri.AbsolutePath).TrimStart('.').ToLowerInvariant();
            if (ext is "flac" or "mp3" or "m4a" or "aac" or "wav" or "ogg" or "opus")
                return ext;
        }
        catch { }
        return GuessExtensionForQuality(qualityKey);
    }

    private static string GuessExtensionForQuality(string? qualityKey) => qualityKey?.ToLowerInvariant() switch
    {
        "lossless" or "hires" or "jyeffect" or "sky" or "jymaster" => "flac",
        _ => "mp3"
    };

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(invalid.Contains(c) ? '_' : c);
        var cleaned = Regex.Replace(sb.ToString(), @"\s+", " ").Trim().TrimEnd('.');
        return cleaned.Length > 140 ? cleaned[..140].Trim() : cleaned;
    }
}
