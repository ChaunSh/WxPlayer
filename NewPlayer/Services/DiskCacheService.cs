using System.Globalization;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;

namespace NewPlayer.Services;

/// <summary>
/// Lightweight disk cache for album covers and raw lyric JSON with LRU size capping.
/// </summary>
public sealed class DiskCacheService
{
    private readonly SettingsService _settings;
    private readonly SocketsHttpHandler _httpHandler;
    private readonly HttpClient _http;
    private readonly HttpClient _preloadHttp;
    private int _pendingChecks;

    public string CacheRoot { get; }
    public string CoversDir => Path.Combine(CacheRoot, "Covers");
    public string LyricsDir => Path.Combine(CacheRoot, "Lyrics");
    public string PreloadDir => Path.Combine(CacheRoot, "Preload");

    public DiskCacheService(SettingsService settings)
    {
        _settings = settings;
        _httpHandler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
            MaxConnectionsPerServer = 6
        };
        _http = new HttpClient(_httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(15) };
        _preloadHttp = new HttpClient(_httpHandler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(3) };
        CacheRoot = Path.Combine(settings.DataDirectory, "Cache");
        Directory.CreateDirectory(CoversDir);
        Directory.CreateDirectory(LyricsDir);
        Directory.CreateDirectory(PreloadDir);
    }

    public async Task<string?> GetOrFetchCoverPathAsync(string? url, int paramSize = 400, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var sizedUrl = url.Contains("?param=", StringComparison.OrdinalIgnoreCase)
            ? url
            : $"{url}?param={paramSize}y{paramSize}";

        var key = HashKey(sizedUrl);
        var filePath = Path.Combine(CoversDir, key + ".img");

        if (File.Exists(filePath))
        {
            try { File.SetLastAccessTimeUtc(filePath, DateTime.UtcNow); } catch { }
            return filePath;
        }

        var temporary = Path.Combine(CoversDir, Path.GetRandomFileName());
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_http.Timeout);
            using var response = await _http.GetAsync(sizedUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 16384, FileOptions.Asynchronous))
            {
                await response.Content.CopyToAsync(output, timeout.Token).ConfigureAwait(false);
                if (output.Position == 0) throw new InvalidDataException("Empty cover");
            }
            ct.ThrowIfCancellationRequested();
            if (File.Exists(filePath)) File.Delete(temporary);
            else File.Move(temporary, filePath);
            ScheduleSizeCheck();
            return filePath;
        }
        catch
        {
            try { File.Delete(temporary); } catch { }
            return !ct.IsCancellationRequested && File.Exists(filePath) ? filePath : null;
        }
    }

    private string LyricPath(string songId) => Path.Combine(LyricsDir, $"{Sanitize(songId)}.json");

    internal string? GetFreshLyricPath(string songId)
    {
        try
        {
            var path = LyricPath(songId);
            var file = new FileInfo(path);
            return file.Exists && file.Length > 0 && DateTime.UtcNow - file.LastWriteTimeUtc <= TimeSpan.FromDays(14)
                ? path : null;
        }
        catch { return null; }
    }

    public T? TryReadCachedLyrics<T>(string songId) where T : class
    {
        if (GetFreshLyricPath(songId) is not { } path) return null;
        try { return JsonFile.Read<T>(path); }
        catch
        {
            return null;
        }
    }

    public void SaveCachedLyrics<T>(string songId, T lyrics)
    {
        try
        {
            JsonFile.Write(LyricPath(songId), lyrics);
            ScheduleSizeCheck();
        }
        catch { }
    }

    internal SongStream? GetPreloadedAudio(string songId, string quality)
    {
        var prefix = $"v3_{Sanitize(songId)}_{Sanitize(quality)}.";
        if (!Directory.Exists(PreloadDir)) return null;
        try
        {
            foreach (var file in Directory.EnumerateFiles(PreloadDir, prefix + "*"))
            {
                if (file.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;
                var info = new FileInfo(file);
                if (info.Exists && info.Length > 4096)
                {
                    try { File.SetLastAccessTimeUtc(file, DateTime.UtcNow); } catch { }
                    // Older files have only the extension after the prefix, with no gain metadata.
                    var name = Path.GetFileNameWithoutExtension(file);
                    float? gain = null, peak = null;
                    if (name.Length > prefix.Length)
                    {
                        var parts = name[prefix.Length..].Split('_');
                        if (parts.Length == 2)
                        {
                            if (float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var db)) gain = db;
                            if (float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)) peak = value;
                        }
                    }
                    return new SongStream(file, quality, false, gain, peak, IsLocal: true);
                }
            }
        }
        catch { }
        return null;
    }

    internal async Task<SongStream?> PreloadAudioAsync(string songId, string quality, SongStream stream, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(songId) || stream.IsLocal ||
            !SongQualityCheck.CanPersist(quality, stream.ActualLevel, stream.IsTrial)) return null;
        if (GetPreloadedAudio(songId, quality) is { } existing) return existing;

        // Bind the two response fields to the exact audio file so eviction and replacement are atomic.
        string ext = ExtractAudioExtension(stream.Location);
        string name = string.Create(CultureInfo.InvariantCulture,
            $"v3_{Sanitize(songId)}_{Sanitize(quality)}.{stream.GainDb:R}_{stream.Peak:R}{ext}");
        var target = Path.Combine(PreloadDir, name);
        var path = await DownloadAudioToTargetAsync(target, stream.Location, ct).ConfigureAwait(false);
        return path is null ? null : stream with { Location = path, IsLocal = true };
    }

    private static string ExtractAudioExtension(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var pathExt = Path.GetExtension(uri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(pathExt) && pathExt.Length <= 6) return pathExt.ToLowerInvariant();
        }
        return ".audio";
    }

    private async Task<string?> DownloadAudioToTargetAsync(string target, string url, CancellationToken ct)
    {
        var temporary = Path.Combine(PreloadDir, $"{Path.GetRandomFileName()}.part");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_preloadHttp.Timeout);
            ct = timeout.Token;
            using var response = await _preloadHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 65536, FileOptions.Asynchronous))
            {
                await response.Content.CopyToAsync(output, ct).ConfigureAwait(false);
                if (output.Position < 4096) throw new InvalidDataException("Audio stream too small");
            }
            ct.ThrowIfCancellationRequested();
            if (File.Exists(target)) File.Delete(temporary);
            else File.Move(temporary, target);
            TrimPreloadFiles(target);
            ScheduleSizeCheck();
            return target;
        }
        catch
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            return !ct.IsCancellationRequested && File.Exists(target) ? target : null;
        }
    }

    private void TrimPreloadFiles(string keepPath)
    {
        try
        {
            var files = new DirectoryInfo(PreloadDir)
                .EnumerateFiles()
                .Where(f => !f.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastAccessTimeUtc)
                .ToList();
            // Keep up to 3 recent preloaded tracks (current + next + spare)
            foreach (var old in files.Skip(3))
            {
                if (string.Equals(old.FullName, keepPath, StringComparison.OrdinalIgnoreCase)) continue;
                try { old.Delete(); } catch { }
            }
        }
        catch { }
    }

    public long GetTotalCacheBytes()
    {
        long total = 0;
        foreach (var dir in new[] { CoversDir, LyricsDir, PreloadDir })
        {
            if (!Directory.Exists(dir)) continue;
            // Read sizes directly from the directory entries without allocating a path per file.
            var sizes = new FileSystemEnumerable<long>(dir, static (ref FileSystemEntry e) => e.Length)
            {
                ShouldIncludePredicate = static (ref FileSystemEntry e) => !e.IsDirectory
            };
            foreach (long length in sizes) total += length;
        }
        return total;
    }

    public void ClearAll()
    {
        foreach (var dir in new[] { CoversDir, LyricsDir, PreloadDir })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                try { File.Delete(f); } catch { }
            }
        }
        // Also clear the retired analyzer's cache when the user clears all data.
        try { File.Delete(Path.Combine(CacheRoot, "loudness.json")); } catch { }
    }

    public void ApplySizeLimit() => ScheduleSizeCheck();

    private void ScheduleSizeCheck()
    {
        if (Interlocked.Increment(ref _pendingChecks) != 1) return;
        _ = Task.Run(async () =>
        {
            // A cover and its lyrics often finish together. Never sort the same cache concurrently.
            int pending;
            do
            {
                await Task.Delay(500).ConfigureAwait(false);
                pending = Volatile.Read(ref _pendingChecks);
                EnforceSizeLimit();
            } while (Interlocked.Add(ref _pendingChecks, -pending) != 0);
        });
    }

    private void EnforceSizeLimit()
    {
        try
        {
            long limitBytes = Math.Max(32, _settings.Settings.DiskCacheLimitMb) * 1024L * 1024L;
            if (GetTotalCacheBytes() <= limitBytes) return;
            var files = new List<FileInfo>();
            foreach (var dir in new[] { CoversDir, LyricsDir, PreloadDir })
            {
                if (Directory.Exists(dir))
                    files.AddRange(new DirectoryInfo(dir).EnumerateFiles()
                        .Where(f => !f.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)));
            }

            long total = files.Sum(f => f.Length);
            if (total <= limitBytes) return;

            foreach (var f in files.OrderBy(f => f.LastAccessTimeUtc))
            {
                try
                {
                    long len = f.Length;
                    f.Delete();
                    total -= len;
                    if (total <= limitBytes * 8 / 10) break;
                }
                catch { }
            }
        }
        catch { }
    }

    private static string HashKey(string input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..24].ToLowerInvariant();

    private static string Sanitize(string id) =>
        string.Concat(id.Where(c => char.IsLetterOrDigit(c) || c == '_' || c == '-'));
}
