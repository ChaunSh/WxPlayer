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

        try
        {
            var bytes = await _http.GetByteArrayAsync(sizedUrl, ct).ConfigureAwait(false);
            if (bytes.Length == 0) return null;
            await File.WriteAllBytesAsync(filePath, bytes, ct).ConfigureAwait(false);
            _ = Task.Run(EnforceSizeLimit);
            return filePath;
        }
        catch
        {
            return null;
        }
    }

    public string? TryReadCachedLyricJson(string songId)
    {
        var path = Path.Combine(LyricsDir, $"{Sanitize(songId)}.json");
        if (!File.Exists(path)) return null;
        try
        {
            // Expire lyric cache after 14 days
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromDays(14))
                return null;
            return File.ReadAllText(path, Encoding.UTF8);
        }
        catch
        {
            return null;
        }
    }

    public void SaveCachedLyricJson(string songId, string json)
    {
        try
        {
            var path = Path.Combine(LyricsDir, $"{Sanitize(songId)}.json");
            File.WriteAllText(path, json, Encoding.UTF8);
        }
        catch { }
    }

    public long GetTotalCacheBytes()
    {
        long total = 0;
        foreach (var dir in new[] { CoversDir, LyricsDir })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                try { total += new FileInfo(f).Length; } catch { }
            }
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

    private void EnforceSizeLimit()
    {
        try
        {
            long limitBytes = Math.Max(32, _settings.Settings.DiskCacheLimitMb) * 1024L * 1024L;
            var files = new List<FileInfo>();
            foreach (var dir in new[] { CoversDir, LyricsDir })
            {
                if (Directory.Exists(dir))
                    files.AddRange(Directory.EnumerateFiles(dir).Select(p => new FileInfo(p)));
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
