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
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private int _pendingChecks;

    public string CacheRoot { get; }
    public string CoversDir => Path.Combine(CacheRoot, "Covers");
    public string LyricsDir => Path.Combine(CacheRoot, "Lyrics");

    public DiskCacheService(SettingsService settings)
    {
        _settings = settings;
        CacheRoot = Path.Combine(settings.DataDirectory, "Cache");
        Directory.CreateDirectory(CoversDir);
        Directory.CreateDirectory(LyricsDir);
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

    public T? TryReadCachedLyrics<T>(string songId) where T : class
    {
        var path = Path.Combine(LyricsDir, $"{Sanitize(songId)}.json");
        if (!File.Exists(path)) return null;
        try
        {
            // Expire lyric cache after 14 days
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(14))
                return null;
            return JsonFile.Read<T>(path);
        }
        catch
        {
            return null;
        }
    }

    public void SaveCachedLyrics<T>(string songId, T lyrics)
    {
        try
        {
            var path = Path.Combine(LyricsDir, $"{Sanitize(songId)}.json");
            JsonFile.Write(path, lyrics);
            ScheduleSizeCheck();
        }
        catch { }
    }

    public long GetTotalCacheBytes()
    {
        long total = 0;
        foreach (var dir in new[] { CoversDir, LyricsDir })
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
        foreach (var dir in new[] { CoversDir, LyricsDir })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                try { File.Delete(f); } catch { }
            }
        }
    }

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
            foreach (var dir in new[] { CoversDir, LyricsDir })
            {
                if (Directory.Exists(dir))
                    files.AddRange(new DirectoryInfo(dir).EnumerateFiles()
                        .Where(f => f.Extension is ".img" or ".json"));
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
