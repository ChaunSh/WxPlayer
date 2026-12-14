using Microsoft.UI.Dispatching;
using System.Runtime.InteropServices;
using Windows.Devices.Enumeration;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Devices;
using Windows.Media.Playback;
using Windows.Storage.Streams;
using NewPlayer.Models;

namespace NewPlayer.Services;

/// <summary>
/// Lightweight audio playback engine backed by Windows native MediaPlayer (MediaFoundation)
/// with built-in SMTC integration, audio device switching, lazy URL fetching, and Personal FM support.
/// </summary>
public sealed class AudioPlaybackService : IDisposable
{
    private readonly NeteaseService _netease;
    private readonly SettingsService _settings;
    private readonly DiskCacheService _cache;
    private readonly MediaPlayer _player;
    private WasapiAudioEngine? _wasapi;
    private bool _exclusiveFallbackToShared;
    private readonly DispatcherQueue _ui = DispatcherQueue.GetForCurrentThread();
    private volatile bool _disposed;
    private readonly List<TrackItem> _queue = [];
    private int _currentIndex = -1;
    private bool _isPersonalFm;
    private string _fmMode = "DEFAULT";
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _qualitySwitchCts;
    private CancellationTokenSource? _preloadCts;
    private CancellationTokenSource? _stallCts;
    private TimeSpan? _previewPosition;
    private TimeSpan? _pendingPlayerSeek;
    private string? _currentPlayUri;
    private string? _currentPlayTrackId;
    private string? _currentPlayQuality;
    private bool _currentIsLocalPreload;
    private int _plannedNextIndex = -1;
    private int _streamRetryCount;
    private bool _wantPlay;
    private PreloadedTrack? _preloaded;

    private sealed record PreloadedTrack(
        string TrackId,
        string RequestedQuality,
        string? ResolvedLevel,
        bool IsTrial,
        string Url,
        string? LocalAudioPath);

    private static readonly int[] ResourceRetryDelaysMs = [2000, 5000, 10000, 20000];
    private static readonly int[] StreamRetryDelaysMs = [1500, 3000, 6000];

    public IReadOnlyList<TrackItem> Queue => _queue;
    public int CurrentIndex => _currentIndex;
    public TrackItem? CurrentTrack => (_currentIndex >= 0 && _currentIndex < _queue.Count) ? _queue[_currentIndex] : null;
    public ParsedLyrics CurrentLyrics { get; private set; } = ParsedLyrics.Empty;
    public string? CurrentCoverLocalPath { get; private set; }
    public string? CurrentQualityLabel { get; private set; }
    public string? CurrentQualityFullName { get; private set; }
    public string? CurrentActualLevel { get; private set; }
    public bool IsPersonalFmMode => _isPersonalFm;
    internal bool IsPreview => _previewPosition.HasValue;
    public bool IsExclusiveAudioActive => _settings.Settings.EnableExclusiveAudio && !_exclusiveFallbackToShared;
    private bool UseWasapiEngine =>
        IsExclusiveAudioActive || _settings.Settings.EnableLoudnessNormalization;
    public bool IsPlaying => !_disposed && (_wasapi is not null ? _wasapi.IsPlaying : _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing);
    public bool IsBuffering => _wasapi is not null ? _wasapi.IsBuffering : _player.PlaybackSession.PlaybackState is MediaPlaybackState.Buffering or MediaPlaybackState.Opening;
    public TimeSpan Position
    {
        get
        {
            if (_disposed) return TimeSpan.Zero;
            if (_previewPosition is { } preview) return preview;
            if (_wasapi is { } w) return w.Position;
            if (_pendingPlayerSeek is { } pendingSeek) return pendingSeek;
            try { return _player.PlaybackSession.Position; }
            catch (COMException) { return TimeSpan.Zero; } // Media Foundation can abort reads during a source change.
            catch (ObjectDisposedException) { return TimeSpan.Zero; }
        }
    }
    public TimeSpan Duration
    {
        get
        {
            if (_disposed) return TimeSpan.Zero;
            if (_wasapi is { } w && w.Duration > TimeSpan.Zero) return w.Duration;
            try
            {
                var d = _player.PlaybackSession.NaturalDuration;
                if (d > TimeSpan.Zero && d != TimeSpan.MaxValue) return d;
            }
            catch (COMException) { } // E_ABORT while opening or replacing a stream.
            catch (ObjectDisposedException) { return TimeSpan.Zero; }
            return TimeSpan.FromMilliseconds(Math.Max(0, CurrentTrack?.DurationMs ?? 0));
        }
    }

    public double Volume
    {
        get => _player.Volume;
        set
        {
            var clamped = Math.Clamp(value, 0, 1);
            _player.Volume = clamped;
            if (_wasapi is { IsExclusive: false } w) w.Volume = (float)clamped;
            _settings.Settings.Volume = clamped;
            VolumeChanged?.Invoke(clamped);
        }
    }

    public PlaybackMode Mode
    {
        get => _settings.Settings.PlaybackMode;
        set
        {
            _settings.Settings.PlaybackMode = value;
            _settings.SaveSettings();
            _plannedNextIndex = -1;
            PlaybackModeChanged?.Invoke(value);
            if (_wantPlay) SchedulePreloadNext();
        }
    }

    public event Action<TrackItem?>? CurrentTrackChanged;
    public event Action<bool>? PlaybackStateChanged;
    public event Action<bool>? BufferingStateChanged;
    public event Action? SeekCompleted;
    public event Action? QualityChanged;
    public event Action<ParsedLyrics>? LyricsChanged;
    public event Action<string?>? CoverReady;
    public event Action? QueueChanged;
    public event Action<PlaybackMode>? PlaybackModeChanged;
    public event Action<double>? VolumeChanged;
    public event Action<bool>? ExclusiveAudioStateChanged;
    public event Action<string>? PlaybackStatusMessage;

    public AudioPlaybackService(NeteaseService netease, SettingsService settings, DiskCacheService cache)
    {
        _netease = netease;
        _settings = settings;
        _cache = cache;

        _player = new MediaPlayer
        {
            AudioCategory = MediaPlayerAudioCategory.Media,
            Volume = Math.Clamp(_settings.Settings.Volume, 0, 1)
        };

        // Configure native SMTC (Windows hardware media keys & lockscreen/flyout display)
        _player.CommandManager.IsEnabled = false;
        var smtc = _player.SystemMediaTransportControls;
        smtc.IsEnabled = true;
        smtc.IsPlayEnabled = true;
        smtc.IsPauseEnabled = true;
        smtc.IsNextEnabled = true;
        smtc.IsPreviousEnabled = true;
        smtc.ButtonPressed += Smtc_ButtonPressed;

        _player.MediaOpened += (_, _) => _ui.TryEnqueue(HandleMediaOpened);
        _player.MediaEnded += (_, _) => _ui.TryEnqueue(() =>
        {
            if (!_disposed && _player.Source is not null) _ = NextAsync(autoAdvance: true);
        });
        _player.PlaybackSession.SeekCompleted += (_, _) => _ui.TryEnqueue(() =>
        {
            if (!_disposed) SeekCompleted?.Invoke();
        });
        _player.MediaFailed += (_, args) =>
        {
            var msg = args.ErrorMessage;
            _ui.TryEnqueue(() => HandleMediaFailed(msg));
        };
        _player.PlaybackSession.PlaybackStateChanged += (_, _) =>
        {
            if (_disposed) return;
            UpdateSmtcState();
            var state = _player.PlaybackSession.PlaybackState;
            _ui.TryEnqueue(() =>
            {
                if (_disposed) return;
                HandlePlaybackStateChanged(state);
                PlaybackStateChanged?.Invoke(IsPlaying);
            });
        };

        // Restore previous queue snapshot (without auto-playing)
        var saved = _settings.LoadQueue();
        if (saved.Tracks.Count > 0)
        {
            _queue.AddRange(saved.Tracks);
            _currentIndex = Math.Clamp(saved.CurrentIndex, 0, _queue.Count - 1);
            _previewPosition = TimeSpan.Zero;
        }

        _ = ApplyAudioDeviceAsync(_settings.Settings.AudioDeviceId);
    }

    public static async Task<List<AudioDeviceOption>> GetOutputDevicesAsync()
    {
        var list = new List<AudioDeviceOption>
        {
            new() { Id = string.Empty, Name = "系统默认音频设备", IsDefault = true }
        };
        try
        {
            var devices = await DeviceInformation.FindAllAsync(MediaDevice.GetAudioRenderSelector());
            foreach (var d in devices)
                list.Add(new AudioDeviceOption { Id = d.Id, Name = d.Name });
        }
        catch { }
        return list;
    }

    public async Task ApplyAudioDeviceAsync(string? deviceId)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(deviceId))
            {
                _player.AudioDevice = null;
                return;
            }
            var info = await DeviceInformation.CreateFromIdAsync(deviceId);
            _player.AudioDevice = info;
        }
        catch
        {
            _player.AudioDevice = null;
        }
        if (_wasapi is not null && CurrentTrack is not null)
        {
            _exclusiveFallbackToShared = false;
            var pos = Position;
            bool wasPlaying = IsPlaying;
            await LoadAndPlayCurrentAsync(resumePosition: pos, isRetry: true, isModeSwitch: true, startPlaying: wasPlaying);
        }
    }

    public async Task ApplyAudioProcessingSettingsAsync()
    {
        _exclusiveFallbackToShared = false;
        if (_settings.Settings.EnableExclusiveAudio && _settings.Settings.EnableLoudnessNormalization)
            _settings.Settings.EnableLoudnessNormalization = false;
        ExclusiveAudioStateChanged?.Invoke(IsExclusiveAudioActive);
        bool needWasapi = UseWasapiEngine;
        bool wantExclusive = _settings.Settings.EnableExclusiveAudio;
        bool wantNormalize = !wantExclusive && _settings.Settings.EnableLoudnessNormalization;
        float targetDb = (float)_settings.Settings.LoudnessTargetDb;

        if (_wasapi is { } w && needWasapi && w.IsExclusive == wantExclusive)
        {
            w.NormalizeLoudness = wantNormalize;
            w.LoudnessTargetDb = targetDb;
            return;
        }
        if (CurrentTrack is not null && (_wasapi is not null || _player.Source is not null))
        {
            var pos = Position;
            bool wasPlaying = IsPlaying;
            await LoadAndPlayCurrentAsync(resumePosition: pos, isRetry: true, isModeSwitch: true, startPlaying: wasPlaying);
        }
    }

    public async Task PlayQueueAsync(IEnumerable<TrackItem> tracks, int startIndex = 0, bool isPersonalFm = false)
    {
        _isPersonalFm = isPersonalFm;
        _queue.Clear();
        _queue.AddRange(tracks);
        QueueChanged?.Invoke();

        if (_queue.Count == 0)
        {
            ClearQueue();
            return;
        }

        _currentIndex = Math.Clamp(startIndex, 0, _queue.Count - 1);
        await LoadAndPlayCurrentAsync();
    }

    public async Task StartPersonalFmAsync(string mode = "DEFAULT")
    {
        _fmMode = mode;
        var items = await _netease.GetPersonalFmAsync(mode);
        if (items.Count > 0)
        {
            var fmSrc = new PlaybackSourceInfo { Kind = "fm", Title = "私人 FM" };
            foreach (var item in items) item.Source = fmSrc;
            await PlayQueueAsync(items, 0, isPersonalFm: true);
        }
        else
            PlaybackStatusMessage?.Invoke("未能获取私人 FM 歌曲，请确认已登录或网络正常。");
    }

    public async Task TrashCurrentFmTrackAsync()
    {
        var cur = CurrentTrack;
        if (cur is not null)
            _ = _netease.TrashPersonalFmAsync(cur.Id);
        await NextAsync();
    }

    public void EnqueueNext(TrackItem track)
    {
        if (_queue.Count == 0)
        {
            _ = PlayQueueAsync([track], 0);
            return;
        }
        int insertAt = Math.Clamp(_currentIndex + 1, 0, _queue.Count);
        _queue.Insert(insertAt, track);
        _plannedNextIndex = -1;
        _settings.SaveQueue(_queue, _currentIndex);
        QueueChanged?.Invoke();
        if (_wantPlay) SchedulePreloadNext();
    }

    public async Task PlayIndexAsync(int index)
    {
        if (index < 0 || index >= _queue.Count) return;
        _currentIndex = index;
        await LoadAndPlayCurrentAsync();
    }

    public void RemoveFromQueue(int index)
    {
        if (index < 0 || index >= _queue.Count) return;
        _queue.RemoveAt(index);
        _plannedNextIndex = -1;
        if (_queue.Count == 0)
        {
            ClearQueue();
            return;
        }
        else if (index < _currentIndex)
        {
            _currentIndex--;
        }
        else if (index == _currentIndex)
        {
            _currentIndex = Math.Min(_currentIndex, _queue.Count - 1);
            _ = LoadAndPlayCurrentAsync();
        }
        _settings.SaveQueue(_queue, _currentIndex);
        QueueChanged?.Invoke();
    }

    public void ClearQueue()
    {
        _queue.Clear();
        _currentIndex = -1;
        _plannedNextIndex = -1;
        _previewPosition = null;
        _isPersonalFm = false;
        _wantPlay = false;
        CancelLoad();
        CancelPreload();
        CancelStallWatch();
        ReleaseSource();
        CurrentLyrics = ParsedLyrics.Empty;
        CurrentCoverLocalPath = CurrentQualityLabel = CurrentQualityFullName = CurrentActualLevel = null;
        LyricsChanged?.Invoke(CurrentLyrics);
        CoverReady?.Invoke(null);
        _player.SystemMediaTransportControls.DisplayUpdater.ClearAll();
        _player.SystemMediaTransportControls.DisplayUpdater.Update();
        _settings.SaveQueue(_queue, _currentIndex);
        QueueChanged?.Invoke();
        CurrentTrackChanged?.Invoke(null);
    }

    public void TogglePlayPause()
    {
        if (CurrentTrack is null) return;
        if (_wasapi is { } w)
        {
            if (w.IsPlaying)
            {
                _wantPlay = false;
                w.Pause();
            }
            else
            {
                _wantPlay = true;
                w.Play();
            }
            return;
        }
        if (_player.Source is null)
        {
            _ = LoadAndPlayCurrentAsync(_previewPosition);
            return;
        }
        if (IsPlaying || _wantPlay && IsBuffering)
        {
            _wantPlay = false;
            CancelStallWatch();
            _player.Pause();
        }
        else
        {
            _wantPlay = true;
            _player.Play();
        }
    }

    public void Seek(TimeSpan position)
    {
        if (_disposed || (!IsPreview && _wasapi is null && _player.Source is null)) return;
        var dur = Duration;
        if (dur <= TimeSpan.Zero) return;
        var target = position < TimeSpan.Zero ? TimeSpan.Zero : (position > dur ? dur : position);
        // A restored queue has a duration but no media source until the user presses Play.
        if (IsPreview)
        {
            _previewPosition = target;
            SeekCompleted?.Invoke();
            return;
        }
        if (_wasapi is { } w)
        {
            w.Seek(target);
            return;
        }
        if (_pendingPlayerSeek.HasValue)
            _pendingPlayerSeek = target;
        _player.PlaybackSession.Position = target;
    }

    public void SetPlaybackMode(PlaybackMode mode) => Mode = mode;

    public int IndexOf(TrackItem track) => _queue.IndexOf(track);

    public void RemoveFromQueue(string trackId) => RemoveFromQueue(_queue.FindIndex(t => t.Id == trackId));

    public void CyclePlaybackMode()
    {
        Mode = Mode switch
        {
            PlaybackMode.Sequence => PlaybackMode.RepeatAll,
            PlaybackMode.RepeatAll => PlaybackMode.RepeatOne,
            PlaybackMode.RepeatOne => PlaybackMode.Shuffle,
            _ => PlaybackMode.Sequence
        };
    }

    public void RefreshPreloadTarget()
    {
        _plannedNextIndex = -1;
        if (!_settings.Settings.PreloadNextTrack)
        {
            CancelPreload();
            return;
        }
        if (IsPlaying) SchedulePreloadNext();
    }

    public async Task NextAsync(bool autoAdvance = false)
    {
        if (_queue.Count == 0) return;

        bool skipVip = autoAdvance && _settings.Settings.SkipVipTracks;

        if (autoAdvance && Mode == PlaybackMode.RepeatOne && !_isPersonalFm)
        {
            Seek(TimeSpan.Zero);
            if (_wasapi is { } w) w.Play();
            else _player.Play();
            return;
        }

        if (_isPersonalFm)
        {
            int nextFm = FindNextIndex(skipVip, allowWrap: false);
            if (nextFm >= 0)
            {
                _currentIndex = nextFm;
                await LoadAndPlayCurrentAsync();
            }
            else
            {
                var previous = CurrentTrack;
                var more = await _netease.GetPersonalFmAsync(_fmMode);
                if (_disposed || !_isPersonalFm || CurrentTrack != previous) return;
                if (more.Count > 0)
                {
                    int oldCount = _queue.Count;
                    _queue.AddRange(more);
                    QueueChanged?.Invoke();
                    int candidate = FindNextIndex(skipVip, allowWrap: false);
                    _currentIndex = candidate >= 0 ? candidate : oldCount;
                    await LoadAndPlayCurrentAsync();
                }
            }
            return;
        }

        if (Mode == PlaybackMode.Shuffle && _queue.Count > 1)
        {
            bool plannedValid = _plannedNextIndex >= 0 && _plannedNextIndex < _queue.Count &&
                                _plannedNextIndex != _currentIndex &&
                                !(skipVip && _queue[_plannedNextIndex].IsVip);
            int next = plannedValid ? _plannedNextIndex : PickRandomIndex(skipVip);
            _plannedNextIndex = -1;
            if (next < 0)
            {
                StopAutoAdvance(skipVip ? "队列中已无其他非 VIP 歌曲可自动播放。" : null);
                return;
            }
            _currentIndex = next;
        }
        else
        {
            bool allowWrap = Mode == PlaybackMode.RepeatAll || !autoAdvance;
            int next = FindNextIndex(skipVip, allowWrap);
            _plannedNextIndex = -1;
            if (next < 0)
            {
                StopAutoAdvance(skipVip ? "队列中已无非 VIP 歌曲可自动播放。" : null);
                return;
            }
            _currentIndex = next;
        }

        await LoadAndPlayCurrentAsync();
    }

    private void StopAutoAdvance(string? message)
    {
        _wantPlay = false;
        CancelStallWatch();
        if (_wasapi is { } w) w.Pause();
        else _player.Pause();
        if (!string.IsNullOrWhiteSpace(message))
            PlaybackStatusMessage?.Invoke(message);
    }

    public async Task PreviousAsync()
    {
        if (_queue.Count == 0) return;
        if (Position.TotalSeconds > 4)
        {
            Seek(TimeSpan.Zero);
            return;
        }
        _currentIndex = _currentIndex > 0 ? _currentIndex - 1 : _queue.Count - 1;
        await LoadAndPlayCurrentAsync();
    }

    public async Task ReloadCurrentWithQualityAsync(string quality)
    {
        var track = CurrentTrack;
        if (track is null || _disposed) return;
        _qualitySwitchCts?.Cancel();
        using var switching = new CancellationTokenSource();
        _qualitySwitchCts = switching;
        try
        {
            string? selectedUrl = null;
            if (!track.IsCloudTrack)
            {
                var (check, url) = await _netease.RequestQualitySwitchAsync(track.Id, track.DurationMs,
                    quality, switching.Token);
                if (_disposed || switching.IsCancellationRequested || track != CurrentTrack) return;
                if (!check.CanSwitch || string.IsNullOrWhiteSpace(url))
                {
                    PlaybackStatusMessage?.Invoke($"{AudioQualityHelper.ToChineseName(quality)} · {check.Description}，已保留当前音质");
                    return;
                }
                selectedUrl = url;
            }

            _settings.Settings.PreferredQuality = quality;
            _settings.SaveSettings();
            _qualitySwitchCts = null;
            await LoadAndPlayCurrentAsync(resumePosition: Position, startPlaying: _wantPlay, selectedUrl: selectedUrl);
        }
        catch (OperationCanceledException) when (switching.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_qualitySwitchCts, switching)) _qualitySwitchCts = null;
        }
    }

    private void CancelLoad()
    {
        _qualitySwitchCts?.Cancel();
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
    }

    private void CancelPreload()
    {
        _preloadCts?.Cancel();
        _preloadCts?.Dispose();
        _preloadCts = null;
    }

    private void CancelStallWatch()
    {
        _stallCts?.Cancel();
        _stallCts?.Dispose();
        _stallCts = null;
    }

    private int FindNextIndex(bool skipVip, bool allowWrap)
    {
        if (_queue.Count == 0) return -1;
        for (int i = _currentIndex + 1; i < _queue.Count; i++)
        {
            if (!skipVip || !_queue[i].IsVip) return i;
        }
        if (allowWrap)
        {
            int limit = Math.Min(_currentIndex + 1, _queue.Count);
            for (int i = 0; i < limit; i++)
            {
                if (!skipVip || !_queue[i].IsVip) return i;
            }
        }
        return -1;
    }

    private int PickRandomIndex(bool skipVip = false)
    {
        if (_queue.Count <= 1) return skipVip ? -1 : _currentIndex;
        if (!skipVip)
        {
            int next;
            do { next = Random.Shared.Next(_queue.Count); } while (next == _currentIndex);
            return next;
        }
        var candidates = new List<int>(_queue.Count);
        for (int i = 0; i < _queue.Count; i++)
        {
            if (i != _currentIndex && !_queue[i].IsVip)
                candidates.Add(i);
        }
        if (candidates.Count == 0) return -1;
        return candidates[Random.Shared.Next(candidates.Count)];
    }

    private int PeekNextIndex()
    {
        if (_queue.Count == 0 || _currentIndex < 0) return -1;
        bool skipVip = _settings.Settings.SkipVipTracks;
        if (_isPersonalFm) return FindNextIndex(skipVip, allowWrap: false);
        if (Mode == PlaybackMode.RepeatOne) return -1;
        if (Mode == PlaybackMode.Shuffle)
        {
            if (_queue.Count <= 1) return -1;
            bool plannedValid = _plannedNextIndex >= 0 && _plannedNextIndex < _queue.Count &&
                                _plannedNextIndex != _currentIndex &&
                                !(skipVip && _queue[_plannedNextIndex].IsVip);
            if (!plannedValid)
                _plannedNextIndex = PickRandomIndex(skipVip);
            return _plannedNextIndex;
        }
        return FindNextIndex(skipVip, allowWrap: Mode == PlaybackMode.RepeatAll);
    }

    private void ReleaseSource()
    {
        _pendingPlayerSeek = null;
        if (_wasapi is { } w)
        {
            _wasapi = null;
            w.Dispose();
        }
        if (_player.Source is not { } source) return;
        _player.Pause();
        _player.Source = null;
        (source as IDisposable)?.Dispose();
    }

    private void HandleMediaOpened()
    {
        if (_disposed || _wasapi is not null) return;
        if (_pendingPlayerSeek is { } seekPos)
        {
            _pendingPlayerSeek = null;
            try
            {
                if (seekPos.TotalMilliseconds > 500)
                    _player.PlaybackSession.Position = seekPos;
            }
            catch { }
            SeekCompleted?.Invoke();
        }
        if (_wantPlay)
        {
            try { _player.Play(); } catch { }
            SchedulePreloadNext();
        }
        UpdateSmtcState();
        PlaybackStateChanged?.Invoke(IsPlaying);
    }

    // Restore artwork and lyrics without starting playback or recording a history entry.
    public void RestorePreview()
    {
        if (CurrentTrack is not { } track || _loadCts is not null) return;
        _loadCts = new CancellationTokenSource();
        _ = LoadCoverAsync(track, _loadCts.Token);
        _ = LoadLyricsAsync(track, _loadCts.Token, cachedOnly: true);
    }

    private async Task LoadCoverAsync(TrackItem track, CancellationToken token)
    {
        for (int attempt = 0; attempt <= ResourceRetryDelaysMs.Length; attempt++)
        {
            if (token.IsCancellationRequested || track != CurrentTrack) return;
            var path = await _cache.GetOrFetchCoverPathAsync(track.CoverUrl, 400, token);
            if (token.IsCancellationRequested || track != CurrentTrack) return;
            if (path is not null || string.IsNullOrWhiteSpace(track.CoverUrl))
            {
                CurrentCoverLocalPath = path;
                CoverReady?.Invoke(path);
                if (_player.Source is not null) UpdateSmtcMetadata(track, path);
                return;
            }
            if (attempt < ResourceRetryDelaysMs.Length)
            {
                try { await Task.Delay(ResourceRetryDelaysMs[attempt], token); }
                catch (OperationCanceledException) { return; }
            }
        }
        if (!token.IsCancellationRequested && track == CurrentTrack)
            CoverReady?.Invoke(null);
    }

    private async Task LoadLyricsAsync(TrackItem track, CancellationToken token, bool cachedOnly)
    {
        for (int attempt = 0; attempt <= (cachedOnly ? 0 : ResourceRetryDelaysMs.Length); attempt++)
        {
            if (token.IsCancellationRequested || track != CurrentTrack) return;
            ParsedLyrics lyrics;
            bool success;
            try
            {
                (lyrics, success) = await Task.Run(() => _netease.TryGetLyricsAsync(track.Id, cachedOnly, token), token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception) { lyrics = ParsedLyrics.Empty; success = false; }
            if (token.IsCancellationRequested || track != CurrentTrack) return;
            if (success || cachedOnly)
            {
                CurrentLyrics = lyrics;
                LyricsChanged?.Invoke(lyrics);
                return;
            }
            if (attempt < ResourceRetryDelaysMs.Length)
            {
                try { await Task.Delay(ResourceRetryDelaysMs[attempt], token); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task<(string? Url, string? ActualLevel, bool IsTrial, string? Error)> FetchSongUrlWithRetryAsync(
        string songId, CancellationToken token)
    {
        (string? Url, string? ActualLevel, bool IsTrial, string? Error) last = (null, null, false, null);
        for (int attempt = 0; attempt <= StreamRetryDelaysMs.Length; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                last = await _netease.GetSongUrlAsync(songId, ct: token);
                if (!string.IsNullOrWhiteSpace(last.Url)) return last;
                // Do not retry explicit VIP / copyright rejections
                if (last.Error is { Length: > 0 } err &&
                    (err.Contains("VIP", StringComparison.OrdinalIgnoreCase) || err.Contains("版权", StringComparison.OrdinalIgnoreCase)))
                    return last;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { last = (null, null, false, ex.Message); }

            if (attempt < StreamRetryDelaysMs.Length)
            {
                try { await Task.Delay(StreamRetryDelaysMs[attempt], token); }
                catch (OperationCanceledException) { throw; }
            }
        }
        return last;
    }

    private async Task WaitForInitialBufferAsync(int bufferSeconds, CancellationToken token)
    {
        if (bufferSeconds <= 0) return;
        var deadline = DateTime.UtcNow.AddSeconds(bufferSeconds);
        bool notified = false;
        var start = DateTime.UtcNow;
        while (!token.IsCancellationRequested && _wantPlay && !_disposed)
        {
            var now = DateTime.UtcNow;
            if (!notified && (now - start).TotalMilliseconds >= 600)
            {
                notified = true;
                PlaybackStatusMessage?.Invoke($"正在缓冲音频（{bufferSeconds} 秒）…");
            }
            double progress = 1.0;
            try { progress = _player.PlaybackSession.BufferingProgress; }
            catch { }
            // Keep buffering until the configured lead time elapses (and MF reports buffer ready)
            if (now >= deadline && progress >= 0.99) break;
            if (now >= deadline.AddSeconds(Math.Min(10, bufferSeconds + 4))) break;
            try { await Task.Delay(120, token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task LoadAndPlayCurrentAsync(TimeSpan? resumePosition = null, bool isRetry = false,
        bool isModeSwitch = false, bool startPlaying = true, string? selectedUrl = null)
    {
        var track = CurrentTrack;
        if (track is null) return;

        _previewPosition = null;
        _wantPlay = startPlaying;
        if (!isRetry)
        {
            _streamRetryCount = 0;
            _plannedNextIndex = -1;
            _currentPlayUri = null;
            _currentPlayTrackId = null;
            _currentPlayQuality = null;
            _currentIsLocalPreload = false;
        }
        CancelLoad();
        CancelPreload();
        CancelStallWatch();
        ReleaseSource();
        _loadCts = new CancellationTokenSource();
        var token = _loadCts.Token;

        if (!isRetry)
        {
            _settings.SaveQueue(_queue, _currentIndex);
            _settings.RecordHistory(track);

            CurrentLyrics = ParsedLyrics.Empty;
            CurrentCoverLocalPath = null;
            CurrentQualityLabel = null;
            CurrentQualityFullName = null;
            CurrentTrackChanged?.Invoke(track);
            LyricsChanged?.Invoke(ParsedLyrics.Empty);
            UpdateSmtcMetadata(track, null);

            _ = LoadLyricsAsync(track, token, cachedOnly: false);
            _ = LoadCoverAsync(track, token);
        }

        string preferredQuality = _settings.Settings.PreferredQuality;
        string? playUri = null;
        string? resolvedLevel = null;
        bool isTrial = false;
        bool isLocalPreload = false;

        if (selectedUrl is not null)
        {
            // The fresh switch request already verified this exact level. Reuse its URL once.
            playUri = selectedUrl;
            resolvedLevel = preferredQuality;
        }
        else if (isModeSwitch && !string.IsNullOrWhiteSpace(_currentPlayUri) &&
            _currentPlayTrackId == track.Id &&
            string.Equals(_currentPlayQuality, preferredQuality, StringComparison.OrdinalIgnoreCase))
        {
            playUri = _currentPlayUri;
            resolvedLevel = CurrentActualLevel;
            isLocalPreload = _currentIsLocalPreload;
        }
        else if (!isRetry)
        {
            var pre = _preloaded;
            if (pre is not null && pre.TrackId == track.Id &&
                string.Equals(pre.RequestedQuality, preferredQuality, StringComparison.OrdinalIgnoreCase))
            {
                _preloaded = null;
                resolvedLevel = pre.ResolvedLevel;
                isTrial = pre.IsTrial;
                if (!string.IsNullOrWhiteSpace(pre.LocalAudioPath) && File.Exists(pre.LocalAudioPath))
                {
                    playUri = pre.LocalAudioPath;
                    isLocalPreload = true;
                }
                else if (!string.IsNullOrWhiteSpace(pre.Url))
                {
                    playUri = pre.Url;
                }
            }
            else if (_cache.GetPreloadedAudioPath(track.Id, preferredQuality) is { } cachedAudio)
            {
                playUri = cachedAudio;
                resolvedLevel = preferredQuality;
                isLocalPreload = true;
            }
        }

        if (string.IsNullOrWhiteSpace(playUri))
        {
            (string? url, string? actualLevel, bool trial, string? err) result;
            try { result = await FetchSongUrlWithRetryAsync(track.Id, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            if (token.IsCancellationRequested || track != CurrentTrack) return;

            if (string.IsNullOrWhiteSpace(result.url))
            {
                _wantPlay = false;
                PlaybackStatusMessage?.Invoke(result.err ?? $"《{track.Name}》无法播放（可能需要 VIP 或无版权）");
                return;
            }
            playUri = result.url;
            resolvedLevel = result.actualLevel;
            isTrial = result.trial;
        }

        _currentPlayUri = playUri;
        _currentPlayTrackId = track.Id;
        _currentPlayQuality = preferredQuality;
        _currentIsLocalPreload = isLocalPreload;

        if (!isModeSwitch || string.IsNullOrWhiteSpace(CurrentQualityLabel))
        {
            CurrentActualLevel = resolvedLevel;
            CurrentQualityLabel = string.IsNullOrWhiteSpace(resolvedLevel)
                ? (isTrial ? "试听" : "未知")
                : AudioQualityHelper.ToShortBadge(resolvedLevel, isTrial);
            CurrentQualityFullName = string.IsNullOrWhiteSpace(resolvedLevel)
                ? (isTrial ? "未知音质 (试听)" : "未知音质")
                : (isTrial
                    ? $"{AudioQualityHelper.ToChineseName(resolvedLevel)} (试听)"
                    : AudioQualityHelper.ToChineseName(resolvedLevel));
            QualityChanged?.Invoke();
        }
        if (!isModeSwitch)
            _netease.PrefetchSongQualityReport(track.Id, track.DurationMs);

        try
        {
            int bufferSeconds = (isLocalPreload || isModeSwitch) ? 0 : Math.Clamp(_settings.Settings.AudioBufferSeconds, 0, 10);
            if (UseWasapiEngine)
            {
                bool exclusive = _settings.Settings.EnableExclusiveAudio && !_exclusiveFallbackToShared;
                bool normalize = !exclusive && _settings.Settings.EnableLoudnessNormalization;
                float targetDb = (float)_settings.Settings.LoudnessTargetDb;
                var engine = new WasapiAudioEngine();
                engine.Ended += () => _ui.TryEnqueue(() =>
                {
                    if (!_disposed && _wasapi == engine) _ = NextAsync(autoAdvance: true);
                });
                engine.SeekCompleted += () => _ui.TryEnqueue(() =>
                {
                    if (!_disposed && _wasapi == engine) SeekCompleted?.Invoke();
                });
                engine.StateChanged += playing => _ui.TryEnqueue(() =>
                {
                    if (_disposed || _wasapi != engine) return;
                    if (playing) _streamRetryCount = 0;
                    UpdateSmtcState();
                    PlaybackStateChanged?.Invoke(playing);
                    if (playing) SchedulePreloadNext();
                });
                engine.BufferingChanged += buffering => _ui.TryEnqueue(() =>
                {
                    if (_disposed || _wasapi != engine) return;
                    UpdateSmtcState();
                    BufferingStateChanged?.Invoke(buffering);
                });
                engine.Failed += msg => _ui.TryEnqueue(() =>
                {
                    if (_disposed || _wasapi != engine) return;
                    if (exclusive)
                    {
                        _exclusiveFallbackToShared = true;
                        ExclusiveAudioStateChanged?.Invoke(false);
                        PlaybackStatusMessage?.Invoke($"音频独占模式启动失败（{msg}），已自动回退到共享模式。");
                        _ = LoadAndPlayCurrentAsync(resumePosition: Position, isRetry: true, isModeSwitch: true, startPlaying: _wantPlay);
                    }
                    else
                    {
                        HandleMediaFailed(msg);
                    }
                });
                _wasapi = engine;
                UpdateSmtcMetadata(track, CurrentCoverLocalPath);
                engine.Start(playUri, _settings.Settings.AudioDeviceId, exclusive, normalize,
                    exclusive ? 1.0f : (float)_player.Volume, resumePosition, bufferSeconds, targetDb, startPlaying);
                return;
            }

            var source = MediaSource.CreateFromUri(new Uri(playUri));
            if (bufferSeconds > 0 || resumePosition is { TotalMilliseconds: > 500 })
            {
                await source.OpenAsync().AsTask(token);
                if (token.IsCancellationRequested || track != CurrentTrack)
                {
                    source.Dispose();
                    return;
                }
            }
            if (resumePosition is { TotalMilliseconds: > 500 } pos)
                _pendingPlayerSeek = pos;
            _player.Source = source;
            UpdateSmtcMetadata(track, CurrentCoverLocalPath);
            if (bufferSeconds > 0)
            {
                _player.Pause();
                await WaitForInitialBufferAsync(bufferSeconds, token);
                if (token.IsCancellationRequested || track != CurrentTrack || !_wantPlay) return;
            }
            if (startPlaying)
            {
                if (!_pendingPlayerSeek.HasValue)
                {
                    _player.Play();
                    SchedulePreloadNext();
                }
            }
            else
            {
                _player.Pause();
                PlaybackStateChanged?.Invoke(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && track == CurrentTrack)
                HandleMediaFailed(ex.Message);
        }
    }

    private void HandleMediaFailed(string? errorMessage)
    {
        if (_disposed) return;
        CancelStallWatch();
        var track = CurrentTrack;
        if (_wantPlay && track is not null && _streamRetryCount < StreamRetryDelaysMs.Length)
        {
            int delayMs = StreamRetryDelaysMs[_streamRetryCount++];
            var resumePos = Position;
            PlaybackStatusMessage?.Invoke($"网络波动，{delayMs / 1000.0:0.#} 秒后自动重载《{track.Name}》…");
            _ = RetryCurrentStreamAsync(track, resumePos, delayMs);
            return;
        }
        _wantPlay = false;
        PlaybackStatusMessage?.Invoke($"播放失败: {errorMessage}");
        PlaybackStateChanged?.Invoke(false);
    }

    private async Task RetryCurrentStreamAsync(TrackItem track, TimeSpan resumePos, int delayMs)
    {
        CancelLoad();
        _loadCts = new CancellationTokenSource();
        var token = _loadCts.Token;
        try { await Task.Delay(delayMs, token); }
        catch (OperationCanceledException) { return; }
        if (_disposed || token.IsCancellationRequested || track != CurrentTrack || !_wantPlay) return;
        await LoadAndPlayCurrentAsync(resumePosition: resumePos, isRetry: true);
    }

    private void HandlePlaybackStateChanged(MediaPlaybackState state)
    {
        if (_disposed) return;
        if (state == MediaPlaybackState.Playing)
        {
            _streamRetryCount = 0;
            CancelStallWatch();
            BufferingStateChanged?.Invoke(false);
            SchedulePreloadNext();
            return;
        }
        if (state is MediaPlaybackState.Buffering or MediaPlaybackState.Opening && _wantPlay)
        {
            BufferingStateChanged?.Invoke(true);
            StartStallWatch();
        }
        else
        {
            BufferingStateChanged?.Invoke(false);
            CancelStallWatch();
        }
    }

    private void StartStallWatch()
    {
        if (_stallCts is not null || _disposed) return;
        var track = CurrentTrack;
        if (track is null) return;
        var cts = new CancellationTokenSource();
        _stallCts = cts;
        int timeoutSeconds = Math.Max(14, Math.Clamp(_settings.Settings.AudioBufferSeconds, 0, 10) * 3);
        _ = WatchBufferingStallAsync(track, timeoutSeconds, cts.Token);
    }

    private async Task WatchBufferingStallAsync(TrackItem track, int timeoutSeconds, CancellationToken token)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(timeoutSeconds), token); }
        catch (OperationCanceledException) { return; }
        if (_disposed || token.IsCancellationRequested || !_wantPlay || track != CurrentTrack) return;
        if (IsBuffering)
            HandleMediaFailed("音频缓冲超时");
    }

    private void SchedulePreloadNext()
    {
        if (_disposed || !_settings.Settings.PreloadNextTrack) return;
        int nextIndex = PeekNextIndex();
        if (nextIndex < 0 || nextIndex >= _queue.Count || nextIndex == _currentIndex) return;
        var nextTrack = _queue[nextIndex];
        string preferredQuality = _settings.Settings.PreferredQuality;
        if (_preloaded is { } existing && existing.TrackId == nextTrack.Id &&
            string.Equals(existing.RequestedQuality, preferredQuality, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(existing.LocalAudioPath) && File.Exists(existing.LocalAudioPath))
        {
            return;
        }

        CancelPreload();
        _preloadCts = new CancellationTokenSource();
        var token = _preloadCts.Token;
        _ = PreloadTrackAsync(nextTrack, preferredQuality, token);
    }

    private async Task PreloadTrackAsync(TrackItem nextTrack, string preferredQuality, CancellationToken token)
    {
        // Delay slightly so preloading never competes with the current track's initial buffering.
        try { await Task.Delay(2500, token); }
        catch (OperationCanceledException) { return; }
        if (_disposed || token.IsCancellationRequested || nextTrack == CurrentTrack) return;

        // Preload cover and lyrics in the background
        _ = _cache.GetOrFetchCoverPathAsync(nextTrack.CoverUrl, 400, token);
        _ = Task.Run(async () =>
        {
            try { await _netease.TryGetLyricsAsync(nextTrack.Id, cachedOnly: false, token); }
            catch { }
        }, token);

        if (_cache.GetPreloadedAudioPath(nextTrack.Id, preferredQuality) is { } existingFile)
        {
            _preloaded = new PreloadedTrack(nextTrack.Id, preferredQuality, preferredQuality, false, string.Empty, existingFile);
            return;
        }

        (string? url, string? actualLevel, bool isTrial, string? _) result;
        try { result = await _netease.GetSongUrlAsync(nextTrack.Id, qualityOverride: preferredQuality, ct: token); }
        catch { return; }
        if (_disposed || token.IsCancellationRequested || string.IsNullOrWhiteSpace(result.url)) return;

        string? resolvedLevel = result.actualLevel;
        _preloaded = new PreloadedTrack(nextTrack.Id, preferredQuality, resolvedLevel, result.isTrial, result.url, null);

        // Never persist a fallback or preview under the name of a higher tier.
        if (!SongQualityCheck.CanPersist(preferredQuality, resolvedLevel, result.isTrial)) return;
        var localPath = await _cache.PreloadAudioAsync(nextTrack.Id, preferredQuality, result.url, token);
        if (_disposed || token.IsCancellationRequested || string.IsNullOrWhiteSpace(localPath)) return;
        _preloaded = new PreloadedTrack(nextTrack.Id, preferredQuality, resolvedLevel, result.isTrial, result.url, localPath);
    }

    private void Smtc_ButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        var button = args.Button;
        _ui.TryEnqueue(() => HandleMediaButton(button));
    }

    private void HandleMediaButton(SystemMediaTransportControlsButton button)
    {
        if (_disposed) return;
        switch (button)
        {
            case SystemMediaTransportControlsButton.Play:
                if (!IsPlaying) TogglePlayPause();
                break;
            case SystemMediaTransportControlsButton.Pause:
                _wantPlay = false;
                CancelStallWatch();
                if (_wasapi is { } w) w.Pause();
                else _player.Pause();
                break;
            case SystemMediaTransportControlsButton.Next:
                _ = NextAsync();
                break;
            case SystemMediaTransportControlsButton.Previous:
                _ = PreviousAsync();
                break;
        }
    }

    private void UpdateSmtcState()
    {
        try
        {
            if (_wasapi is { } w)
            {
                _player.SystemMediaTransportControls.PlaybackStatus = w.IsPlaying
                    ? MediaPlaybackStatus.Playing
                    : w.IsBuffering ? MediaPlaybackStatus.Changing : MediaPlaybackStatus.Paused;
                return;
            }
            _player.SystemMediaTransportControls.PlaybackStatus = _player.PlaybackSession.PlaybackState switch
            {
                MediaPlaybackState.Playing => MediaPlaybackStatus.Playing,
                MediaPlaybackState.Paused => MediaPlaybackStatus.Paused,
                MediaPlaybackState.Buffering or MediaPlaybackState.Opening => MediaPlaybackStatus.Changing,
                _ => MediaPlaybackStatus.Stopped
            };
        }
        catch { }
    }

    private void UpdateSmtcMetadata(TrackItem track, string? localCoverPath)
    {
        try
        {
            var updater = _player.SystemMediaTransportControls.DisplayUpdater;
            updater.Type = MediaPlaybackType.Music;
            updater.MusicProperties.Title = track.Name;
            updater.MusicProperties.Artist = track.Artists;
            updater.MusicProperties.AlbumTitle = track.AlbumName;
            if (!string.IsNullOrWhiteSpace(localCoverPath) && File.Exists(localCoverPath))
            {
                updater.Thumbnail = RandomAccessStreamReference.CreateFromUri(new Uri(localCoverPath));
            }
            else if (!string.IsNullOrWhiteSpace(track.CoverUrl))
            {
                updater.Thumbnail = RandomAccessStreamReference.CreateFromUri(new Uri(track.CoverUrl + "?param=300y300"));
            }
            updater.Update();
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _wantPlay = false;
        CancelLoad();
        CancelPreload();
        CancelStallWatch();
        _player.SystemMediaTransportControls.ButtonPressed -= Smtc_ButtonPressed;
        ReleaseSource();
        _player.Dispose();
    }
}
