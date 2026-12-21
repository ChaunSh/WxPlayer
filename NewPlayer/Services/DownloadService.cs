using System.Buffers;
using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;
using NewPlayer.Models;

namespace NewPlayer.Services;

/// <summary>
/// Full-featured streaming download manager with:
/// - Real-time progress tracking (ObservableCollection for DownloadManagerPage)
/// - Queue + local disk duplicate detection & configurable duplicate policies (Skip / Overwrite / Rename / UpgradeQuality)
/// - Embedded audio metadata & album cover tagging (FLAC VorbisComment+Picture / MP3 ID3v2.3+APIC)
/// - Optional synchronized .lrc sidecar export
/// </summary>
public sealed class DownloadService
{
    private static readonly string[] AudioExtensions = [".flac", ".mp3", ".m4a", ".wav", ".aac", ".ogg", ".opus"];
    private static readonly JsonSerializerOptions JsonOptions = new() { IgnoreReadOnlyProperties = true, PropertyNameCaseInsensitive = true };

    private readonly NeteaseService _netease;
    private readonly SettingsService _settings;
    private readonly DiskCacheService _cache;
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
        MaxConnectionsPerServer = 4
    }) { Timeout = TimeSpan.FromMinutes(15) };
    private readonly SemaphoreSlim _concurrency = new(2, 2);
    private readonly object _listLock = new();
    private readonly string _historyPath;

    private DispatcherQueue? _uiDispatcher;
    private bool _historyPending;

    public ObservableCollection<DownloadTaskItem> Tasks { get; } = [];
    public event Action<int>? ActiveCountChanged;
    public event Action<string, bool>? DownloadProgressChanged;

    public int ActiveCount
    {
        get
        {
            lock (_listLock)
                return Tasks.Count(t => t.IsActive);
        }
    }

    public DownloadService(NeteaseService netease, SettingsService settings, DiskCacheService cache)
    {
        _netease = netease;
        _settings = settings;
        _cache = cache;
        _historyPath = Path.Combine(_settings.DataDirectory, "downloads.json");
        LoadSavedTasks();
    }

    public void AttachUiDispatcher(DispatcherQueue dispatcher) => _uiDispatcher = dispatcher;

    private void RunOnUi(Action action)
    {
        if (_uiDispatcher is not null && !_uiDispatcher.HasThreadAccess)
            _uiDispatcher.TryEnqueue(() => action());
        else
            action();
    }

    public string GetResolvedDownloadFolder()
    {
        var configured = _settings.Settings.DownloadFolder;
        var dir = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "WxPlayer")
            : configured.Trim();
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string BuildBaseName(TrackItem track, string? pattern)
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
        return raw;
    }

    public static string BuildFileName(TrackItem track, string? pattern, string extension)
    {
        var ext = extension.TrimStart('.');
        if (string.IsNullOrWhiteSpace(ext)) ext = "mp3";
        return $"{BuildBaseName(track, pattern)}.{ext}";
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
        return BuildFileName(sample, pattern, GuessExtensionForQuality(qualityKey));
    }

    public Task<(bool Ok, string Message)> DownloadTrackAsync(TrackItem track)
    {
        // In-flight queue deduplication
        lock (_listLock)
        {
            if (Tasks.Any(t => t.Track.Id == track.Id && t.IsActive))
                return Task.FromResult((false, $"《{track.Name}》已在下载队列中。"));
        }

        var desiredQuality = string.IsNullOrWhiteSpace(_settings.Settings.DownloadQuality)
            ? "lossless"
            : _settings.Settings.DownloadQuality;

        var item = new DownloadTaskItem
        {
            Track = CloneTrack(track),
            Status = DownloadTaskStatus.Queued,
            QualityLabel = AudioQualityHelper.ToChineseName(desiredQuality),
            StatusDetail = "等待下载...",
            Cts = new CancellationTokenSource()
        };

        RunOnUi(() =>
        {
            lock (_listLock) Tasks.Insert(0, item);
            NotifyActiveCount();
        });

        return ExecuteTaskAsync(item);
    }

    public async Task<(int Success, int Skipped, int Failed)> DownloadBatchAsync(IReadOnlyList<TrackItem> tracks)
    {
        var batch = new List<DownloadTaskItem>(tracks.Count);
        var quality = _settings.Settings.DownloadQuality;
        var label = AudioQualityHelper.ToChineseName(string.IsNullOrWhiteSpace(quality) ? "lossless" : quality);
        lock (_listLock)
        {
            var ids = Tasks.Where(t => t.IsActive).Select(t => t.Track.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var track in tracks)
            {
                if (!ids.Add(track.Id)) continue;
                batch.Add(new DownloadTaskItem { Track = CloneTrack(track), QualityLabel = label });
            }
        }
        if (batch.Count == 0) return (0, 0, 0);
        RunOnUi(() =>
        {
            lock (_listLock)
                foreach (var item in batch) Tasks.Insert(0, item);
            NotifyActiveCount();
        });

        // Only running downloads need a state machine, semaphore waiter and cancellation source.
        int next = -1, ok = 0, skipped = 0, failed = 0;
        async Task ProcessBatchAsync()
        {
            int index;
            while ((index = Interlocked.Increment(ref next)) < batch.Count)
            {
                if (index > 0 && index % 32 == 0) await Task.Yield(); // Long runs of local duplicates.
                var item = batch[index];
                if (item.Status != DownloadTaskStatus.Queued || item.Cts is not null)
                {
                    Interlocked.Increment(ref failed); // Canceled or already retried separately.
                    continue;
                }

                item.Cts = new CancellationTokenSource();
                await ExecuteTaskAsync(item);
                if (item.Status == DownloadTaskStatus.Completed) Interlocked.Increment(ref ok);
                else if (item.Status == DownloadTaskStatus.Skipped) Interlocked.Increment(ref skipped);
                else Interlocked.Increment(ref failed);
            }
        }

        await Task.WhenAll(ProcessBatchAsync(), ProcessBatchAsync());
        return (ok, skipped, failed);
    }

    public void CancelTask(DownloadTaskItem item)
    {
        if (item.Cts is null && item.Status == DownloadTaskStatus.Queued)
        {
            item.Status = DownloadTaskStatus.Canceled;
            item.StatusDetail = "已取消下载";
            ScheduleHistoryUpdate();
            return;
        }
        try { item.Cts?.Cancel(); } catch { }
    }

    public void CancelAllActive()
    {
        List<DownloadTaskItem> active;
        lock (_listLock) active = Tasks.Where(t => t.IsActive).ToList();
        foreach (var t in active) CancelTask(t);
    }

    public void RetryTask(DownloadTaskItem item)
    {
        if (item.IsActive) return;
        item.Cts?.Dispose();
        item.Cts = new CancellationTokenSource();
        RunOnUi(() =>
        {
            item.Status = DownloadTaskStatus.Queued;
            item.ProgressPercent = 0;
            item.BytesReceived = 0;
            item.TotalBytes = 0;
            item.StatusDetail = "等待重新下载...";
            NotifyActiveCount();
        });
        _ = ExecuteTaskAsync(item);
    }

    public void RemoveTask(DownloadTaskItem item)
    {
        CancelTask(item);
        RunOnUi(() =>
        {
            lock (_listLock) Tasks.Remove(item);
            ScheduleHistoryUpdate();
        });
    }

    public void ClearFinishedTasks()
    {
        RunOnUi(() =>
        {
            lock (_listLock)
            {
                for (int i = Tasks.Count - 1; i >= 0; i--)
                {
                    if (!Tasks[i].IsActive)
                        Tasks.RemoveAt(i);
                }
            }
            ScheduleHistoryUpdate();
        });
    }

    private async Task<(bool Ok, string Message)> ExecuteTaskAsync(DownloadTaskItem item)
    {
        var cancellation = item.Cts;
        var ct = cancellation?.Token ?? CancellationToken.None;
        string? tempPath = null;
        bool slotAcquired = false;

        try
        {
            await _concurrency.WaitAsync(ct);
            slotAcquired = true;

            var track = item.Track;
            var dir = GetResolvedDownloadFolder();
            var baseName = BuildBaseName(track, _settings.Settings.DownloadFileNamePattern);
            var policy = string.IsNullOrWhiteSpace(_settings.Settings.DownloadDuplicatePolicy)
                ? "Skip"
                : _settings.Settings.DownloadDuplicatePolicy;

            // Fast pre-download duplicate check for Skip policy (saves API call & bandwidth!)
            var existingPreCheck = FindExistingAudioFile(dir, baseName);
            if (existingPreCheck is not null && string.Equals(policy, "Skip", StringComparison.OrdinalIgnoreCase))
            {
                var skipMsg = $"已跳过《{track.Name}》（本地已存在：{Path.GetFileName(existingPreCheck)}）";
                RunOnUi(() =>
                {
                    item.FilePath = existingPreCheck;
                    item.ProgressPercent = 100;
                    item.Status = DownloadTaskStatus.Skipped;
                    item.StatusDetail = $"本地已存在（{Path.GetFileName(existingPreCheck)}）";
                });
                DownloadProgressChanged?.Invoke(skipMsg, true);
                return (true, skipMsg);
            }

            RunOnUi(() =>
            {
                item.Status = DownloadTaskStatus.Downloading;
                item.StatusDetail = "正在解析音源链接...";
            });

            var preference = _settings.Settings.DownloadQualityPreference;
            var desiredQuality = preference.Preferred;
            var (source, err) = await _netease.GetSongUrlAsync(track.Id, preference, ct);
            ct.ThrowIfCancellationRequested();

            if (source is null)
            {
                var failMsg = $"下载失败《{track.Name}》：{err ?? "无法获取音频链接"}";
                RunOnUi(() =>
                {
                    item.Status = DownloadTaskStatus.Failed;
                    item.StatusDetail = err ?? "无法获取音频链接";
                });
                DownloadProgressChanged?.Invoke(failMsg, true);
                return (false, failMsg);
            }

            var url = source.Location;
            var actualLevel = source.ActualLevel;
            bool isTrial = source.IsTrial;
            var desiredQualityName = AudioQualityHelper.ToChineseName(desiredQuality);
            var resolvedQualityName = string.IsNullOrWhiteSpace(actualLevel)
                ? "未知音质"
                : AudioQualityHelper.ToChineseName(actualLevel);
            bool downgraded = isTrial ||
                              (!string.IsNullOrWhiteSpace(actualLevel) &&
                               !string.Equals(actualLevel, desiredQuality, StringComparison.OrdinalIgnoreCase));
            string? downgradeNote = !downgraded
                ? null
                : isTrial
                    ? $"已降级：仅试听片段（目标 {desiredQualityName}）"
                    : $"已降级：{desiredQualityName} → {resolvedQualityName}";

            var ext = ExtractExtensionFromUrl(url, actualLevel ?? desiredQuality);
            var targetFileName = $"{baseName}.{ext}";
            var targetPath = Path.Combine(dir, targetFileName);

            RunOnUi(() =>
            {
                item.QualityLabel = isTrial
                    ? $"{resolvedQualityName} (试听)"
                    : downgraded ? $"{resolvedQualityName} (已降级)" : resolvedQualityName;
            });

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();

            long totalBytes = resp.Content.Headers.ContentLength ?? 0;

            // Evaluate duplicate policy with exact resolved extension & content length
            var existingFile = FindExistingAudioFile(dir, baseName, ext);
            if (existingFile is not null)
            {
                if (string.Equals(policy, "Skip", StringComparison.OrdinalIgnoreCase))
                {
                    var skipMsg = $"已跳过《{track.Name}》（本地已存在：{Path.GetFileName(existingFile)}）";
                    RunOnUi(() =>
                    {
                        item.FilePath = existingFile;
                        item.ProgressPercent = 100;
                        item.Status = DownloadTaskStatus.Skipped;
                        item.StatusDetail = $"本地已存在（{Path.GetFileName(existingFile)}）";
                    });
                    DownloadProgressChanged?.Invoke(skipMsg, true);
                    return (true, skipMsg);
                }
                else if (string.Equals(policy, "UpgradeQuality", StringComparison.OrdinalIgnoreCase))
                {
                    if (!ShouldUpgradeExistingFile(existingFile, ext, totalBytes))
                    {
                        var skipMsg = $"已跳过《{track.Name}》（现有文件音质不低于本次下载）";
                        RunOnUi(() =>
                        {
                            item.FilePath = existingFile;
                            item.ProgressPercent = 100;
                            item.Status = DownloadTaskStatus.Skipped;
                            item.StatusDetail = $"保留现有高音质文件（{Path.GetFileName(existingFile)}）";
                        });
                        DownloadProgressChanged?.Invoke(skipMsg, true);
                        return (true, skipMsg);
                    }
                }
                else if (string.Equals(policy, "Rename", StringComparison.OrdinalIgnoreCase))
                {
                    targetPath = MakeUniqueFilePath(dir, baseName, ext);
                    targetFileName = Path.GetFileName(targetPath);
                }
            }

            tempPath = targetPath + $".{item.TaskId[..6]}.downloading";
            RunOnUi(() =>
            {
                item.TotalBytes = totalBytes;
                item.BytesReceived = 0;
                item.ProgressPercent = 0;
                item.StatusDetail = "正在下载音频流...";
            });

            // Stream audio chunks to disk with throttled real-time UI progress updates
            long received = await CopyAudioAsync(resp.Content, tempPath, item, totalBytes, ct);
            ct.ThrowIfCancellationRequested();

            // Fetch lyrics once if needed for either .lrc export or embedded metadata
            string? lrcText = null;
            if (_settings.Settings.DownloadLyricsWithSong || _settings.Settings.EmbedMetadataAndCover)
            {
                try
                {
                    var parsedLyrics = await _netease.GetLyricsAsync(track.Id, ct: ct);
                    if (parsedLyrics.Lines.Count > 0)
                        lrcText = FormatLrc(parsedLyrics);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }

            // Write embedded audio metadata tags + album cover artwork
            bool tagWritten = false;
            bool coverEmbedded = false;
            string? tagError = null;
            if (_settings.Settings.EmbedMetadataAndCover)
            {
                RunOnUi(() =>
                {
                    item.Status = DownloadTaskStatus.Tagging;
                    item.ProgressPercent = 100;
                    item.StatusDetail = "正在写入元数据标签与专辑封面...";
                });

                byte[]? coverBytes = await FetchCoverBytesAsync(track.CoverUrl, ct);
                ct.ThrowIfCancellationRequested();
                coverEmbedded = AudioTagWriter.IsSupportedCoverImage(coverBytes);
                var tagMeta = new AudioTagMetadata(
                    Title: track.Name,
                    Artist: track.Artists,
                    Album: track.AlbumName,
                    TrackNumber: track.DisplayIndex,
                    Lyrics: lrcText,
                    CoverBytes: coverEmbedded ? coverBytes : null);

                try
                {
                    (tagWritten, tagError) = await AudioTagWriter.WriteTagsAsync(tempPath, tagMeta, ext, ct);
                }
                catch (Exception ex)
                {
                    tagWritten = false;
                    tagError = ex.Message;
                }
            }

            ct.ThrowIfCancellationRequested();
            // If overwriting/upgrading and existing file had a different extension, remove old file
            if (existingFile is not null &&
                !string.Equals(existingFile, targetPath, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(policy, "Overwrite", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(policy, "UpgradeQuality", StringComparison.OrdinalIgnoreCase)))
            {
                try { File.Delete(existingFile); } catch { }
            }

            File.Move(tempPath, targetPath, overwrite: true);
            tempPath = null;

            if (_settings.Settings.DownloadLyricsWithSong && !string.IsNullOrWhiteSpace(lrcText))
            {
                try
                {
                    var lrcPath = Path.ChangeExtension(targetPath, ".lrc");
                    await File.WriteAllTextAsync(lrcPath, lrcText, Encoding.UTF8, ct);
                }
                catch { }
            }

            var completedDetail = !_settings.Settings.EmbedMetadataAndCover
                ? "下载完成"
                : tagWritten
                    ? (coverEmbedded ? "下载完成（已写入标签与封面）" : "下载完成（已写入标签，无可用封面）")
                    : $"下载完成（标签跳过：{(string.IsNullOrWhiteSpace(tagError) ? "不支持格式" : tagError)}）";
            if (!string.IsNullOrWhiteSpace(downgradeNote))
                completedDetail = $"{completedDetail} · {downgradeNote}";

            var okMsg = !string.IsNullOrWhiteSpace(downgradeNote)
                ? $"已下载《{targetFileName}》（实际：{resolvedQualityName}，{downgradeNote}）"
                : $"已下载《{targetFileName}》（{item.QualityLabel}）";
            RunOnUi(() =>
            {
                item.FilePath = targetPath;
                item.BytesReceived = received;
                if (item.TotalBytes <= 0) item.TotalBytes = received;
                item.ProgressPercent = 100;
                item.Status = DownloadTaskStatus.Completed;
                item.StatusDetail = completedDetail;
            });
            DownloadProgressChanged?.Invoke(okMsg, true);
            return (true, okMsg);
        }
        catch (OperationCanceledException)
        {
            RunOnUi(() =>
            {
                item.Status = DownloadTaskStatus.Canceled;
                item.StatusDetail = "已取消下载";
            });
            return (false, $"已取消下载《{item.Title}》");
        }
        catch (Exception ex)
        {
            var failMsg = $"下载失败《{item.Title}》：{ex.Message}";
            RunOnUi(() =>
            {
                item.Status = DownloadTaskStatus.Failed;
                item.StatusDetail = $"失败：{ex.Message}";
            });
            DownloadProgressChanged?.Invoke(failMsg, true);
            return (false, failMsg);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(tempPath) && File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
            if (slotAcquired) _concurrency.Release();
            RunOnUi(() =>
            {
                if (ReferenceEquals(item.Cts, cancellation)) item.Cts = null;
                cancellation?.Dispose();
                ScheduleHistoryUpdate();
            });
        }
    }

    private async Task<long> CopyAudioAsync(HttpContent content, string path, DownloadTaskItem item,
        long totalBytes, CancellationToken ct)
    {
        await using var input = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None,
            16384, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long received = 0, lastUpdate = Environment.TickCount64;
            int n;
            while ((n = await input.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                received += n;
                long now = Environment.TickCount64;
                if (now - lastUpdate < 100) continue;
                lastUpdate = now;
                long snapshot = received;
                RunOnUi(() =>
                {
                    if (item.Status != DownloadTaskStatus.Downloading || ct.IsCancellationRequested) return;
                    double pct = totalBytes > 0 ? Math.Clamp(snapshot * 100.0 / totalBytes, 0, 100) : 0;
                    item.BytesReceived = snapshot;
                    item.ProgressPercent = pct;
                    item.StatusDetail = totalBytes > 0 ? $"下载中 {pct:F0}%" : "下载中...";
                });
            }
            return received;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private async Task<byte[]?> FetchCoverBytesAsync(string? coverUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(coverUrl)) return null;

        try
        {
            var cachedPath = await _cache.GetOrFetchCoverPathAsync(coverUrl, 800, ct);
            if (!string.IsNullOrWhiteSpace(cachedPath) && File.Exists(cachedPath))
            {
                var bytes = await File.ReadAllBytesAsync(cachedPath, ct);
                if (AudioTagWriter.IsSupportedCoverImage(bytes)) return bytes;
            }
        }
        catch { }

        foreach (var candidateUrl in new[] { ImageUrlHelper.Resize(coverUrl, 800), coverUrl })
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(candidateUrl) || !candidateUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, candidateUrl);
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
                using var resp = await _http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode) continue;
                var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                if (AudioTagWriter.IsSupportedCoverImage(bytes)) return bytes;
            }
            catch { }
        }

        return null;
    }

    private static string? FindExistingAudioFile(string dir, string baseName, string? preferredExt = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredExt))
        {
            var exact = Path.Combine(dir, $"{baseName}.{preferredExt.TrimStart('.')}");
            if (File.Exists(exact)) return exact;
        }

        foreach (var ext in AudioExtensions)
        {
            var candidate = Path.Combine(dir, baseName + ext);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static bool ShouldUpgradeExistingFile(string existingPath, string newExt, long newContentLength)
    {
        int oldTier = GetExtensionQualityTier(Path.GetExtension(existingPath));
        int newTier = GetExtensionQualityTier("." + newExt.TrimStart('.'));
        if (newTier > oldTier) return true;
        if (newTier < oldTier) return false;
        try
        {
            long oldLen = new FileInfo(existingPath).Length;
            return newContentLength > oldLen + 65536; // Significantly larger (higher bitrate/Hi-Res)
        }
        catch
        {
            return false;
        }
    }

    private static int GetExtensionQualityTier(string ext) => ext.ToLowerInvariant() switch
    {
        ".flac" or ".wav" or ".ape" => 3,
        ".m4a" or ".aac" => 2,
        _ => 1
    };

    private static string MakeUniqueFilePath(string dir, string baseName, string ext)
    {
        var cleanExt = ext.TrimStart('.');
        for (int i = 1; i <= 999; i++)
        {
            var candidate = Path.Combine(dir, $"{baseName} ({i}).{cleanExt}");
            if (!File.Exists(candidate)) return candidate;
        }
        return Path.Combine(dir, $"{baseName} ({Guid.NewGuid().ToString("N")[..6]}).{cleanExt}");
    }

    private void NotifyActiveCount() => ActiveCountChanged?.Invoke(ActiveCount);

    private void LoadSavedTasks()
    {
        try
        {
            if (!File.Exists(_historyPath)) return;
            var saved = JsonFile.Read<List<DownloadTaskItem>>(_historyPath, JsonOptions);
            if (saved is null) return;
            foreach (var t in saved.Take(200))
            {
                if (t.IsActive)
                {
                    t.Status = DownloadTaskStatus.Canceled;
                    t.StatusDetail = "上次退出时中断";
                }
                Tasks.Add(t);
            }
        }
        catch { }
    }

    private void ScheduleHistoryUpdate()
    {
        if (_historyPending) return;
        _historyPending = true;
        if (_uiDispatcher?.TryEnqueue(FlushHistory) != true) FlushHistory();
    }

    internal void FlushHistory()
    {
        if (!_historyPending) return;
        _historyPending = false;
        NotifyActiveCount();
        try
        {
            List<DownloadTaskItem> snapshot;
            lock (_listLock)
                snapshot = Tasks.Where(t => !t.IsActive).Take(200).ToList();
            Directory.CreateDirectory(_settings.DataDirectory);
            JsonFile.Write(_historyPath, snapshot, JsonOptions);
        }
        catch { }
    }

    private static TrackItem CloneTrack(TrackItem t) => new()
    {
        DisplayIndex = t.DisplayIndex,
        Id = t.Id,
        Name = t.Name,
        Artists = t.Artists,
        PrimaryArtistId = t.PrimaryArtistId,
        Credits = t.Credits,
        AlbumName = t.AlbumName,
        AlbumId = t.AlbumId,
        CoverUrl = t.CoverUrl,
        DurationMs = t.DurationMs,
        IsVip = t.IsVip,
        IsCloudTrack = t.IsCloudTrack
    };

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
