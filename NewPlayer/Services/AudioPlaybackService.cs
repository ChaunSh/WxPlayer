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
    private volatile MediaSource? _sharedSource;
    private bool _waitingInitialBuffer;
    private bool _exclusiveFallbackToShared;
    private int _deviceRevision;
    private Task _sharedDeviceTask = Task.CompletedTask;
    private bool _sharedDeviceUnavailable;
    private TimeSpan? _openingPosition;
    private bool _resumeSource;
    private readonly DispatcherQueue _ui = DispatcherQueue.GetForCurrentThread();
    private volatile bool _disposed;
    private readonly List<TrackItem> _queue = [];
    private int _currentIndex = -1;
    private bool _isPersonalFm;
    private string _fmMode = "DEFAULT";
    private CancellationTokenSource? _fmRequestCts;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _metadataCts;
    private CancellationTokenSource? _qualitySwitchCts;
    private CancellationTokenSource? _preloadCts;
    private (string Id, AudioQualityPreference Quality)? _preloadTarget;
    private Task? _preloadTask;
    private CancellationTokenSource? _stallCts;
    private TimeSpan? _previewPosition;
    private TimeSpan? _pendingPlayerSeek;
    private (string Id, AudioQualityPreference Quality, SongStream Stream)? _currentPlayback;
    private int _plannedNextIndex = -1;
    private int _streamRetryCount;
    private long _lastStreamFailure;
    private bool _playRequested;
    private SongStream? _preloaded;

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
    public string PersonalFmMode => _fmMode;
    public TrackItem? CurrentFmTrack => _isPersonalFm && CurrentTrack?.Source?.Kind == "fm" ? CurrentTrack : null;
    internal bool IsPreview => _previewPosition.HasValue;
    private bool RequestExclusive => _settings.Settings.EnableExclusiveAudio && !_exclusiveFallbackToShared;
    public bool IsExclusiveAudioActive => _wasapi is { IsExclusive: true, IsReady: true };
    public bool CanRetryAudioDevice => _sharedDeviceUnavailable || _exclusiveFallbackToShared;
    public string AudioOutputStatus => _wasapi switch
    {
        { IsReady: true } w => $"{(w.IsExclusive ? "WASAPI 独占" : "WASAPI 共享")} · {w.OutputSampleRate / 1000d:0.###} kHz · {w.OutputBitsPerSample} 位 · {w.OutputChannels} 声道",
        { IsExclusive: true } => "正在准备独占输出…",
        not null => "正在准备共享输出…",
        _ when _sharedDeviceUnavailable && _exclusiveFallbackToShared => "所选设备不可用，本曲已回退到系统默认设备共享播放",
        _ when _sharedDeviceUnavailable && !UseWasapiEngine => "所选设备不可用，共享播放使用系统默认设备",
        _ when _exclusiveFallbackToShared => "本曲已回退到共享模式，下一首将重试直通",
        _ when RequestExclusive => "播放时启用独占，暂停时释放设备",
        _ when _settings.Settings.EnableLoudnessNormalization => "共享模式 · 响度均衡",
        _ => "系统共享模式"
    };

    private void NotifyAudioOutput()
    {
        if (!_disposed) ExclusiveAudioStateChanged?.Invoke(IsExclusiveAudioActive);
    }
    private bool UseWasapiEngine =>
        RequestExclusive || (!_settings.Settings.EnableExclusiveAudio && _settings.Settings.EnableLoudnessNormalization);
    // The button follows the latest request, including while opening or buffering.
    // Progress timers and lyric animation follow actual output.
    public bool PlayRequested
    {
        get => _playRequested;
        private set
        {
            if (_playRequested == value) return;
            _playRequested = value;
            if (!_disposed) PlaybackRequestChanged?.Invoke();
        }
    }
    public bool IsPlaying => !_disposed && PlayRequested && (_wasapi is { } engine
        ? engine.IsPlaying && !engine.IsBuffering
        : _sharedSource is not null && _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing);
    public bool IsBuffering => !_disposed && PlayRequested &&
        (_openingPosition.HasValue || _waitingInitialBuffer || _wasapi?.IsBuffering == true ||
         (_sharedSource is not null && _player.PlaybackSession.PlaybackState is MediaPlaybackState.Buffering or MediaPlaybackState.Opening));
    public TimeSpan Position
    {
        get
        {
            if (_disposed) return TimeSpan.Zero;
            if (_previewPosition is { } preview) return preview;
            if (_wasapi is { } w) return w.Position;
            if (_openingPosition is { } opening) return opening;
            if (_pendingPlayerSeek is { } pendingSeek) return pendingSeek;
            if (_sharedSource is null) return TimeSpan.Zero;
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
                var d = _sharedSource is null ? TimeSpan.Zero : _player.PlaybackSession.NaturalDuration;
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
            if (PlayRequested) SchedulePreloadNext();
            else CancelPreload();
        }
    }

    public event Action<TrackItem?>? CurrentTrackChanged;
    public event Action? PlaybackRequestChanged;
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
            AutoPlay = false,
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

        _player.MediaOpened += (_, _) => EnqueueSharedEvent(HandleMediaOpened);
        _player.MediaEnded += (_, _) => EnqueueSharedEvent(() =>
        {
            if (PlayRequested) _ = NextAsync(autoAdvance: true);
        });
        _player.PlaybackSession.SeekCompleted += (_, _) => EnqueueSharedEvent(() => SeekCompleted?.Invoke());
        _player.MediaFailed += (_, args) =>
        {
            var msg = args.ErrorMessage;
            EnqueueSharedEvent(() => HandleMediaFailed(msg));
        };
        _player.PlaybackSession.PlaybackStateChanged += (_, _) => EnqueueSharedEvent(() =>
        {
            UpdateSmtcState();
            HandlePlaybackStateChanged(_player.PlaybackSession.PlaybackState);
            PlaybackStateChanged?.Invoke(IsPlaying);
        });

        // Restore previous queue snapshot (without auto-playing)
        var saved = _settings.LoadQueue();
        if (saved.Tracks.Count > 0)
        {
            _queue.AddRange(saved.Tracks);
            _currentIndex = Math.Clamp(saved.CurrentIndex, 0, _queue.Count - 1);
            _previewPosition = TimeSpan.Zero;
        }

        MediaDevice.DefaultAudioRenderDeviceChanged += DefaultAudioDeviceChanged;
        _sharedDeviceTask = SetSharedDeviceAsync(_settings.Settings.AudioDeviceId, _deviceRevision);
    }

    private void EnqueueSharedEvent(Action action)
    {
        // A callback can sit in the UI queue while the user changes tracks or output modes.
        var source = _sharedSource;
        if (source is null || _disposed) return;
        _ui.TryEnqueue(() =>
        {
            if (!_disposed && ReferenceEquals(source, _sharedSource)) action();
        });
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
            foreach (var d in devices.Where(d => d.IsEnabled))
                list.Add(new AudioDeviceOption { Id = d.Id, Name = d.Name });
        }
        catch { }
        return list;
    }

    private void DefaultAudioDeviceChanged(object sender, DefaultAudioRenderDeviceChangedEventArgs args)
    {
        if (args.Role != AudioDeviceRole.Default) return;
        _ui.TryEnqueue(() =>
        {
            if (!_disposed && string.IsNullOrWhiteSpace(_settings.Settings.AudioDeviceId) &&
                (_wasapi is not null || _exclusiveFallbackToShared))
                _ = ApplyAudioDeviceAsync(null);
        });
    }

    private async Task SetSharedDeviceAsync(string? deviceId, int revision)
    {
        DeviceInformation? info = null;
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            try
            {
                info = await DeviceInformation.CreateFromIdAsync(deviceId);
                if (info is { IsEnabled: false }) info = null;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
        // A slow device lookup must not undo a more recent selection.
        if (_disposed || revision != _deviceRevision) return;
        try { _player.AudioDevice = info; }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException)
        {
            info = null;
            try { _player.AudioDevice = null; }
            catch (Exception fallback) when (fallback is COMException or ArgumentException or InvalidOperationException)
            {
                PlaybackStatusMessage?.Invoke("无法切换共享输出设备，请检查设备连接。");
                return;
            }
        }
        bool unavailable = info is null && !string.IsNullOrWhiteSpace(deviceId);
        if (unavailable && !_sharedDeviceUnavailable)
            PlaybackStatusMessage?.Invoke("所选设备不可用，共享播放将使用系统默认设备。");
        _sharedDeviceUnavailable = unavailable;
        NotifyAudioOutput();
    }

    public async Task ApplyAudioDeviceAsync(string? deviceId)
    {
        if (_disposed) return;
        int revision = ++_deviceRevision;
        _sharedDeviceTask = SetSharedDeviceAsync(deviceId, revision);
        // WASAPI consumes the ID directly. Release the old device now, before its
        // pending failure or track-end event can undo a newer device selection.
        bool reopen = _wasapi is not null ||
            (_exclusiveFallbackToShared && (_sharedSource is not null || _openingPosition.HasValue));
        _exclusiveFallbackToShared = false;
        if (reopen && CurrentTrack is not null)
            await LoadAndPlayCurrentAsync(Position, isRetry: true, isModeSwitch: true, startPlaying: PlayRequested);
        else await _sharedDeviceTask;
        if (revision == _deviceRevision) NotifyAudioOutput();
    }

    public async Task ApplyAudioProcessingSettingsAsync()
    {
        _exclusiveFallbackToShared = false;
        if (_settings.Settings.EnableExclusiveAudio && _settings.Settings.EnableLoudnessNormalization)
            _settings.Settings.EnableLoudnessNormalization = false;
        NotifyAudioOutput();
        if (CurrentTrack is not null && (_wasapi is not null || _sharedSource is not null || _openingPosition.HasValue))
        {
            var pos = Position;
            bool wasPlaying = PlayRequested;
            await LoadAndPlayCurrentAsync(resumePosition: pos, isRetry: true, isModeSwitch: true, startPlaying: wasPlaying);
        }
        RefreshPreloadTarget();
    }

    public async Task PlayQueueAsync(IEnumerable<TrackItem> tracks, int startIndex = 0, bool isPersonalFm = false)
    {
        if (_disposed) return;
        CancelFmRequest();
        // The caller may be replaying the current queue or a projection of it.
        if (!ReferenceEquals(tracks, _queue))
        {
            var source = tracks as ICollection<TrackItem> ?? tracks.ToList();
            _queue.Clear();
            _queue.AddRange(source);
        }
        _isPersonalFm = isPersonalFm;
        if (_queue.Count == 0)
        {
            ClearQueue();
            return;
        }

        _currentIndex = Math.Clamp(startIndex, 0, _queue.Count - 1);
        QueueChanged?.Invoke();
        await LoadAndPlayCurrentAsync();
    }

    private void CancelFmRequest()
    {
        var request = _fmRequestCts;
        _fmRequestCts = null;
        request?.Cancel();
    }

    private async Task<List<TrackItem>?> FetchFmBatchAsync(string mode)
    {
        CancelFmRequest();
        using var request = new CancellationTokenSource();
        _fmRequestCts = request;
        try
        {
            var items = await _netease.GetPersonalFmAsync(mode, request.Token);
            if (_disposed || request.IsCancellationRequested) return null;
            var source = new PlaybackSourceInfo { Kind = "fm", Title = "私人 FM" };
            foreach (var item in items) item.Source = source;
            return items;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return request.IsCancellationRequested ? null : [];
        }
        finally
        {
            if (_fmRequestCts == request) _fmRequestCts = null;
        }
    }

    public async Task StartPersonalFmAsync(string mode = "DEFAULT")
    {
        if (_disposed) return;
        var items = await FetchFmBatchAsync(mode);
        if (items is null || _disposed) return;
        if (items.Count == 0)
        {
            PlaybackStatusMessage?.Invoke("未能获取私人 FM 歌曲，请确认已登录或网络正常。");
            return;
        }
        _fmMode = mode;
        await PlayQueueAsync(items, 0, isPersonalFm: true);
    }

    public async Task TrashCurrentFmTrackAsync()
    {
        if (_disposed || CurrentFmTrack is not { } cur) return;
        bool removed;
        try { removed = await _netease.TrashPersonalFmAsync(cur.Id); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { removed = false; }
        if (_disposed) return;
        if (!removed)
        {
            PlaybackStatusMessage?.Invoke("未能提交私人 FM 反馈，请稍后重试。");
            return;
        }
        if (CurrentFmTrack == cur && PlayRequested)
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
        if (PlayRequested) SchedulePreloadNext();
        else CancelPreload();
    }

    public async Task PlayIndexAsync(int index)
    {
        if (index < 0 || index >= _queue.Count || _disposed) return;
        CancelFmRequest();
        _currentIndex = index;
        await LoadAndPlayCurrentAsync();
    }

    public void RemoveFromQueue(int index)
    {
        if (index < 0 || index >= _queue.Count || _disposed) return;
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
            CancelFmRequest();
            _currentIndex = Math.Min(_currentIndex, _queue.Count - 1);
            _ = LoadAndPlayCurrentAsync(startPlaying: PlayRequested);
            QueueChanged?.Invoke();
            return;
        }
        _settings.SaveQueue(_queue, _currentIndex);
        QueueChanged?.Invoke();
        if (PlayRequested) SchedulePreloadNext();
        else CancelPreload();
    }

    public void ClearQueue()
    {
        CancelFmRequest();
        _queue.Clear();
        _currentIndex = -1;
        _plannedNextIndex = -1;
        _previewPosition = null;
        _resumeSource = false;
        _exclusiveFallbackToShared = false;
        CancelMetadata();
        _isPersonalFm = false;
        PlayRequested = false;
        CancelLoad();
        CancelPreload();
        CancelStallWatch();
        _currentPlayback = null;
        ReleaseSource();
        UpdateSmtcState();
        PlaybackStateChanged?.Invoke(false);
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
        if (_disposed || CurrentTrack is null) return;
        if (PlayRequested)
        {
            PausePlayback();
            return;
        }
        PlayRequested = true;
        if (_wasapi is { IsReady: true } w) w.Play();
        else if (_sharedSource is not null) _player.Play();
        else
        {
            bool resume = _resumeSource || _wasapi is not null;
            _ = LoadAndPlayCurrentAsync(_previewPosition ?? _wasapi?.Position, isRetry: resume, isModeSwitch: resume);
        }
    }

    private void PausePlayback()
    {
        CancelFmRequest();
        PlayRequested = false;
        _waitingInitialBuffer = false;
        CancelStallWatch();
        if (_wasapi is { IsExclusive: true } or { IsReady: false } || _openingPosition.HasValue)
        {
            // Stop alone keeps an exclusive IAudioClient locked. Retain the URI
            // and seek position, then reacquire the selected device on resume.
            var position = Position;
            CancelLoad();
            ReleaseSource();
            _previewPosition = position;
            _resumeSource = true;
            UpdateSmtcState();
            BufferingStateChanged?.Invoke(false);
            PlaybackStateChanged?.Invoke(false);
        }
        else if (_wasapi is { } w) w.Pause();
        else _player.Pause();
    }

    public void Seek(TimeSpan position)
    {
        if (_disposed || (!IsPreview && !_openingPosition.HasValue && _wasapi is null && _sharedSource is null)) return;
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
        if (_openingPosition.HasValue)
        {
            // The user can still seek while fetching a URL.
            _openingPosition = target;
            SeekCompleted?.Invoke();
            return;
        }
        if (_wasapi is { } w)
        {
            w.Seek(target);
            return;
        }
        if (_pendingPlayerSeek.HasValue)
        {
            _pendingPlayerSeek = target;
            return;
        }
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
        if (IsPlaying) SchedulePreloadNext();
        else CancelPreload();
    }

    public async Task NextAsync(bool autoAdvance = false)
    {
        if (_disposed || _queue.Count == 0) return;
        if (!autoAdvance) CancelFmRequest();

        bool skipVip = autoAdvance && _settings.Settings.SkipVipTracks;

        if (autoAdvance && Mode == PlaybackMode.RepeatOne && !_isPersonalFm)
        {
            // Ended terminates the WASAPI render thread. Restart with the same
            // source, without adding a history item or reloading the lyrics.
            if (_wasapi is not null)
                await LoadAndPlayCurrentAsync(TimeSpan.Zero, isRetry: true, isModeSwitch: true);
            else
            {
                Seek(TimeSpan.Zero);
                _player.Play();
            }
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
                if (_fmRequestCts is not null) return;
                var previous = CurrentTrack;
                var more = await FetchFmBatchAsync(_fmMode);
                if (more is null || _disposed || !_isPersonalFm || CurrentTrack != previous) return;
                if (more.Count > 0)
                {
                    _queue.AddRange(more);
                    QueueChanged?.Invoke();
                    int candidate = FindNextIndex(skipVip, allowWrap: false);
                    if (candidate < 0)
                    {
                        _settings.SaveQueue(_queue, _currentIndex);
                        StopAutoAdvance("本批私人 FM 歌曲均为 VIP，已停止自动播放。");
                        return;
                    }
                    _currentIndex = candidate;
                    await LoadAndPlayCurrentAsync();
                }
                else StopAutoAdvance("暂时没有更多私人 FM 歌曲。");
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
        PlayRequested = false;
        CancelStallWatch();
        if (_wasapi is not null)
        {
            ReleaseSource();
            _previewPosition = TimeSpan.Zero;
            _resumeSource = true;
            UpdateSmtcState();
            PlaybackStateChanged?.Invoke(false);
        }
        else _player.Pause();
        if (!string.IsNullOrWhiteSpace(message))
            PlaybackStatusMessage?.Invoke(message);
    }

    public async Task PreviousAsync()
    {
        if (_disposed || _queue.Count == 0) return;
        CancelFmRequest();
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
            SongStream? selectedStream = null;
            if (!track.IsCloudTrack)
            {
                var (check, stream) = await _netease.RequestQualitySwitchAsync(track.Id, track.DurationMs,
                    quality, switching.Token);
                if (_disposed || switching.IsCancellationRequested || track != CurrentTrack) return;
                if (!check.CanSwitch || stream is null)
                {
                    PlaybackStatusMessage?.Invoke($"{AudioQualityHelper.ToChineseName(quality)} · {check.Description}，已保留当前音质");
                    return;
                }
                selectedStream = stream;
            }

            _settings.Settings.PreferredQuality = quality;
            _settings.SaveSettings();
            _qualitySwitchCts = null;
            if (IsPreview && !_resumeSource) return; // No active source or history entry to replace.
            _exclusiveFallbackToShared = false;
            _streamRetryCount = 0;
            await LoadAndPlayCurrentAsync(resumePosition: Position, isRetry: true,
                startPlaying: PlayRequested, selectedStream: selectedStream);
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
        _waitingInitialBuffer = false;
        _openingPosition = null;
    }

    private void CancelPreload()
    {
        _preloaded = null;
        _preloadTarget = null;
        _preloadTask = null;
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
        // Select uniformly without allocating an index list for large queues.
        int count = 0;
        for (int i = 0; i < _queue.Count; i++)
            if (i != _currentIndex && !_queue[i].IsVip) count++;
        if (count == 0) return -1;
        int pick = Random.Shared.Next(count);
        for (int i = 0; i < _queue.Count; i++)
            if (i != _currentIndex && !_queue[i].IsVip && pick-- == 0) return i;
        return -1;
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
            BufferingStateChanged?.Invoke(false);
        }
        NotifyAudioOutput();
        if (_sharedSource is not { } source) return;
        _sharedSource = null;
        _player.Pause();
        _player.Source = null;
        source.Dispose();
    }

    private void HandleMediaOpened()
    {
        if (_disposed || _wasapi is not null || _sharedSource is null) return;
        if (_pendingPlayerSeek is { } seekPos)
        {
            _pendingPlayerSeek = null;
            try
            {
                if (seekPos > TimeSpan.Zero)
                    _player.PlaybackSession.Position = seekPos;
            }
            catch { }
            SeekCompleted?.Invoke();
        }
        if (PlayRequested && !_waitingInitialBuffer)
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
        if (CurrentTrack is not { } track || _loadCts is not null || _metadataCts is not null) return;
        StartMetadata(track, cachedOnly: true);
    }

    private void CancelMetadata()
    {
        _metadataCts?.Cancel();
        _metadataCts?.Dispose();
        _metadataCts = null;
    }

    private void StartMetadata(TrackItem track, bool cachedOnly)
    {
        CancelMetadata();
        _metadataCts = new CancellationTokenSource();
        _ = LoadCoverAsync(track, _metadataCts.Token);
        _ = LoadLyricsAsync(track, _metadataCts.Token, cachedOnly);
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
                if (_sharedSource is not null || _wasapi is not null) UpdateSmtcMetadata(track, path);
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

    private async Task<(SongStream? Stream, string? Error)> FetchSongUrlWithRetryAsync(
        string songId, AudioQualityPreference quality, CancellationToken token)
    {
        (SongStream? Stream, string? Error) last = default;
        for (int attempt = 0; attempt <= StreamRetryDelaysMs.Length; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                last = await _netease.GetSongUrlAsync(songId, quality, token);
                if (last.Stream is not null) return last;
                // Do not rescan the same exhausted ladder on each network retry.
                if (last.Error is NeteaseService.NoAllowedQuality or NeteaseService.NoPlayableQuality) return last;
                if (last.Error is { Length: > 0 } err &&
                    (err.Contains("VIP", StringComparison.OrdinalIgnoreCase) || err.Contains("版权", StringComparison.OrdinalIgnoreCase)))
                    return last;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { last = (null, ex.Message); }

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
        var lead = TimeSpan.FromSeconds(bufferSeconds);
        long start = Environment.TickCount64;
        bool notified = false;
        // Prefer actual buffered audio. Some sources never report ranges, so
        // cap the extra wait and let MediaPlayer handle subsequent buffering.
        while (!token.IsCancellationRequested && PlayRequested && !_disposed && _waitingInitialBuffer)
        {
            var elapsed = Environment.TickCount64 - start;
            if (elapsed >= bufferSeconds * 1000) return;
            try
            {
                var session = _player.PlaybackSession;
                var position = _pendingPlayerSeek ?? session.Position;
                var duration = session.NaturalDuration;
                var until = position + lead;
                if (duration > position && duration < until) until = duration;
                foreach (var range in session.GetBufferedRanges())
                    if (range.Start <= position && range.End >= until) return;
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or NotSupportedException or NotImplementedException) { }
            if (!notified && elapsed >= 600)
            {
                notified = true;
                PlaybackStatusMessage?.Invoke($"正在缓冲音频（{bufferSeconds} 秒）…");
            }
            try { await Task.Delay(120, token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task LoadAndPlayCurrentAsync(TimeSpan? resumePosition = null, bool isRetry = false,
        bool isModeSwitch = false, bool startPlaying = true, SongStream? selectedStream = null)
    {
        var track = CurrentTrack;
        if (_disposed || track is null) return;

        _previewPosition = null;
        _resumeSource = false;
        PlayRequested = startPlaying;
        if (!isRetry)
        {
            _exclusiveFallbackToShared = false;
            _streamRetryCount = 0;
            _plannedNextIndex = -1;
            _currentPlayback = null;
        }
        var preference = _settings.Settings.PlaybackQualityPreference;
        // Keep the URL or preloaded file and its own gain together across mode and device changes.
        SongStream? stream = selectedStream;
        if (isModeSwitch && _currentPlayback is { } current &&
            current.Id == track.Id && current.Quality == preference && current.Stream.IsAvailable)
            stream ??= current.Stream;
        if (!isRetry && startPlaying && _preloadTarget == (track.Id, preference) && _preloaded is { IsAvailable: true })
            stream ??= _preloaded;

        CancelLoad();
        // A retry or device change can reuse a completed preload for the same queue.
        if (!isRetry || _preloadTask is not { IsCompletedSuccessfully: true } ||
            _preloadTarget is not { } target || target.Quality != preference)
            CancelPreload();
        CancelStallWatch();
        ReleaseSource();
        _loadCts = new CancellationTokenSource();
        var token = _loadCts.Token;
        _openingPosition = resumePosition ?? TimeSpan.Zero;
        if (PlayRequested)
        {
            UpdateSmtcState();
            BufferingStateChanged?.Invoke(true);
        }

        if (!isRetry)
        {
            _settings.SaveQueue(_queue, _currentIndex);
            if (startPlaying) _settings.RecordHistory(track);

            CurrentLyrics = ParsedLyrics.Empty;
            CurrentCoverLocalPath = null;
            CurrentQualityLabel = null;
            CurrentQualityFullName = null;
            CurrentActualLevel = null;
            CurrentTrackChanged?.Invoke(track);
            LyricsChanged?.Invoke(ParsedLyrics.Empty);
            UpdateSmtcMetadata(track, null);

            StartMetadata(track, cachedOnly: !startPlaying);
            if (!startPlaying)
            {
                // Removing a paused item selects its neighbor without opening the output or
                // recording a play. The next explicit Play loads the new track normally.
                _openingPosition = null;
                _previewPosition = TimeSpan.Zero;
                UpdateSmtcState();
                BufferingStateChanged?.Invoke(false);
                PlaybackStateChanged?.Invoke(false);
                return;
            }
        }

        if (stream is null && !isRetry && !preference.IsIgnored(preference.Preferred))
            stream = _cache.GetPreloadedAudio(track.Id, preference.Preferred);

        if (stream is null)
        {
            (SongStream? Stream, string? Error) result;
            try { result = await FetchSongUrlWithRetryAsync(track.Id, preference, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            if (token.IsCancellationRequested || track != CurrentTrack) return;

            if (result.Stream is null)
            {
                PlayRequested = false;
                _openingPosition = null;
                UpdateSmtcState();
                BufferingStateChanged?.Invoke(false);
                PlaybackStateChanged?.Invoke(false);
                PlaybackStatusMessage?.Invoke(result.Error ?? $"《{track.Name}》无法播放（可能需要 VIP 或无版权）");
                return;
            }
            stream = result.Stream;
        }

        string playUri = stream.Location;
        string? resolvedLevel = stream.ActualLevel;
        bool isTrial = stream.IsTrial;
        bool qualityChanged = CurrentQualityLabel is null || CurrentActualLevel != resolvedLevel ||
                              _currentPlayback?.Stream.IsTrial != isTrial;
        _currentPlayback = (track.Id, preference, stream);

        if (!isModeSwitch || qualityChanged)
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
        if (!PlayRequested && RequestExclusive)
        {
            _previewPosition = _openingPosition ?? TimeSpan.Zero;
            _openingPosition = null;
            _resumeSource = true;
            UpdateSmtcState();
            PlaybackStateChanged?.Invoke(false);
            return;
        }
        try
        {
            if (UseWasapiEngine)
            {
                bool exclusive = RequestExclusive;
                float trackGain = exclusive ? 1f : stream.GetAudioGain();
                int wasapiBufferSeconds = (stream.IsLocal || isModeSwitch)
                    ? 0
                    : Math.Clamp(_settings.Settings.AudioBufferSeconds, 0, 10);
                var engine = new WasapiAudioEngine();
                engine.Ended += () => _ui.TryEnqueue(() =>
                {
                    if (_disposed || _wasapi != engine || !PlayRequested) return;
                    NotifyAudioOutput();
                    _ = NextAsync(autoAdvance: true);
                });
                engine.SeekCompleted += () => _ui.TryEnqueue(() =>
                {
                    if (!_disposed && _wasapi == engine) SeekCompleted?.Invoke();
                });
                engine.StateChanged += playing => _ui.TryEnqueue(() =>
                {
                    if (_disposed || _wasapi != engine) return;
                    NotifyAudioOutput();
                    if (playing != engine.IsPlaying) return;
                    if (engine.IsReady) CancelStallWatch();
                    UpdateSmtcState();
                    PlaybackStateChanged?.Invoke(IsPlaying);
                    if (playing) SchedulePreloadNext();
                });
                engine.BufferingChanged += buffering => _ui.TryEnqueue(() =>
                {
                    if (_disposed || _wasapi != engine) return;
                    UpdateSmtcState();
                    BufferingStateChanged?.Invoke(buffering);
                });
                engine.Failed += msg => _ui.TryEnqueue(() => HandleEngineFailure(engine, msg));
                resumePosition = _openingPosition;
                _openingPosition = null;
                _wasapi = engine;
                UpdateSmtcMetadata(track, CurrentCoverLocalPath);
                engine.Start(playUri, _settings.Settings.AudioDeviceId, exclusive, trackGain,
                    exclusive ? 1.0f : (float)_player.Volume, resumePosition, wasapiBufferSeconds, PlayRequested);
                // MF can block in Open or ReadSample before the render loop has a device.
                if (PlayRequested && !engine.IsReady) StartStallWatch();
                NotifyAudioOutput();
                return;
            }

            if (PlayRequested) StartStallWatch();
            // An unplugged exclusive endpoint may still be cached by MediaPlayer.
            if (_exclusiveFallbackToShared && !string.IsNullOrWhiteSpace(_settings.Settings.AudioDeviceId))
                _sharedDeviceTask = SetSharedDeviceAsync(_settings.Settings.AudioDeviceId, ++_deviceRevision);
            int bufferSeconds = (stream.IsLocal || isModeSwitch) ? 0 : Math.Clamp(_settings.Settings.AudioBufferSeconds, 0, 10);

            var source = MediaSource.CreateFromUri(new Uri(playUri));
            try
            {
                if (bufferSeconds > 0 || _openingPosition is { Ticks: > 0 })
                    await source.OpenAsync().AsTask(token);
                // Never submit the first packet to the previous output while the saved
                // device or a newer selection is still being resolved.
                while (!_sharedDeviceTask.IsCompletedSuccessfully)
                    await _sharedDeviceTask.WaitAsync(token);
                if (token.IsCancellationRequested || track != CurrentTrack) return;
                if (_openingPosition is { Ticks: > 0 } pos)
                    _pendingPlayerSeek = pos;
                _openingPosition = null;
                _waitingInitialBuffer = bufferSeconds > 0 && PlayRequested;
                _sharedSource = source;
                try { _player.Source = source; }
                catch
                {
                    _sharedSource = null;
                    throw;
                }
                source = null; // ReleaseSource owns it from here.
            }
            finally { source?.Dispose(); }
            UpdateSmtcMetadata(track, CurrentCoverLocalPath);
            if (_waitingInitialBuffer)
            {
                await WaitForInitialBufferAsync(bufferSeconds, token);
                if (token.IsCancellationRequested || track != CurrentTrack || !PlayRequested) return;
                _waitingInitialBuffer = false;
            }
            if (PlayRequested)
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
        finally
        {
            if (!token.IsCancellationRequested) _openingPosition = null;
        }
    }

    private void HandleEngineFailure(WasapiAudioEngine engine, string reason)
    {
        if (_disposed || engine != _wasapi) return;
        if (!engine.IsExclusive)
        {
            HandleMediaFailed(reason);
            return;
        }
        _exclusiveFallbackToShared = true;
        PlaybackStatusMessage?.Invoke($"直通不可用（{reason}），本曲改用共享模式。");
        _ = LoadAndPlayCurrentAsync(Position, isRetry: true, isModeSwitch: true, startPlaying: PlayRequested);
    }

    private void HandleMediaFailed(string? errorMessage)
    {
        if (_disposed) return;
        CancelStallWatch();
        var track = CurrentTrack;
        var resumePos = Position;
        CancelLoad();
        ReleaseSource();
        // A driver that accepts Start and immediately fails must not cause endless retries.
        long now = Environment.TickCount64;
        if (now - _lastStreamFailure > 45_000) _streamRetryCount = 0;
        _lastStreamFailure = now;
        if (PlayRequested && track is not null && _streamRetryCount < StreamRetryDelaysMs.Length)
        {
            int delayMs = StreamRetryDelaysMs[_streamRetryCount++];
            PlaybackStatusMessage?.Invoke($"播放中断，{delayMs / 1000.0:0.#} 秒后自动重载《{track.Name}》…");
            _ = RetryCurrentStreamAsync(track, resumePos, delayMs);
            return;
        }
        PlayRequested = false;
        _previewPosition = resumePos;
        UpdateSmtcState();
        BufferingStateChanged?.Invoke(false);
        PlaybackStatusMessage?.Invoke($"播放失败，{errorMessage}");
        PlaybackStateChanged?.Invoke(false);
    }

    private async Task RetryCurrentStreamAsync(TrackItem track, TimeSpan resumePos, int delayMs)
    {
        _loadCts = new CancellationTokenSource();
        var token = _loadCts.Token;
        _openingPosition = resumePos;
        UpdateSmtcState();
        BufferingStateChanged?.Invoke(true);
        try { await Task.Delay(delayMs, token); }
        catch (OperationCanceledException) { return; }
        if (_disposed || token.IsCancellationRequested || track != CurrentTrack || !PlayRequested) return;
        await LoadAndPlayCurrentAsync(resumePosition: _openingPosition ?? resumePos, isRetry: true);
    }

    private void HandlePlaybackStateChanged(MediaPlaybackState state)
    {
        if (_disposed) return;
        if (state == MediaPlaybackState.Playing)
        {
            CancelStallWatch();
            BufferingStateChanged?.Invoke(false);
            SchedulePreloadNext();
            return;
        }
        if (PlayRequested && (_waitingInitialBuffer || state is MediaPlaybackState.Buffering or MediaPlaybackState.Opening))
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
        if (_disposed || token.IsCancellationRequested || !PlayRequested || track != CurrentTrack) return;
        CancelStallWatch();
        if (_wasapi is { IsReady: false } engine)
            HandleEngineFailure(engine, "音频初始化超时");
        else if (_wasapi is null && IsBuffering)
            HandleMediaFailed("音频缓冲超时");
    }

    private void SchedulePreloadNext()
    {
        int nextIndex = !_disposed && _settings.Settings.PreloadNextTrack
            ? PeekNextIndex() : -1;
        if (nextIndex < 0 || nextIndex >= _queue.Count || nextIndex == _currentIndex)
        {
            CancelPreload();
            return;
        }
        var nextTrack = _queue[nextIndex];
        var preference = _settings.Settings.PlaybackQualityPreference;
        var target = (nextTrack.Id, preference);
        // MediaOpened, Playing and resume can all request the same download.
        if (_preloadTarget == target)
        {
            if (_preloadTask is { IsCompleted: false }) return;
            if (_preloaded is { IsAvailable: true } existing &&
                (existing.IsLocal || !SongQualityCheck.CanPersist(preference.Preferred, existing.ActualLevel, existing.IsTrial)))
                return;
        }

        CancelPreload();
        _preloadCts = new CancellationTokenSource();
        _preloadTarget = target;
        _preloadTask = PreloadTrackAsync(nextTrack, preference, _preloadCts.Token);
    }

    private async Task PreloadTrackAsync(TrackItem nextTrack, AudioQualityPreference preference, CancellationToken token)
    {
        // Delay slightly so preloading never competes with the current track's initial buffering.
        try { await Task.Delay(2500, token); }
        catch (OperationCanceledException) { return; }
        if (_disposed || token.IsCancellationRequested || nextTrack == CurrentTrack) return;

        // Preload cover and lyrics in the background
        _ = _cache.GetOrFetchCoverPathAsync(nextTrack.CoverUrl, 400, token);
        _ = Task.Run(async () =>
        {
            try { await _netease.PrefetchLyricsAsync(nextTrack.Id, token); }
            catch { }
        }, token);

        if (!preference.IsIgnored(preference.Preferred) &&
            _cache.GetPreloadedAudio(nextTrack.Id, preference.Preferred) is { } existing)
        {
            _preloaded = existing;
            return;
        }

        SongStream? stream;
        try { (stream, _) = await _netease.GetSongUrlAsync(nextTrack.Id, preference, token); }
        catch { return; }
        if (_disposed || token.IsCancellationRequested || stream is null) return;

        // The resolved URL is usable even before the optional disk preload finishes.
        _preloaded = stream;
        var local = await _cache.PreloadAudioAsync(nextTrack.Id, preference.Preferred, stream, token);
        if (!_disposed && !token.IsCancellationRequested && local is not null)
            _preloaded = local;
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
                if (!PlayRequested) TogglePlayPause();
                break;
            case SystemMediaTransportControlsButton.Pause:
                PausePlayback();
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
            if (_previewPosition.HasValue && CurrentTrack is not null)
            {
                _player.SystemMediaTransportControls.PlaybackStatus = MediaPlaybackStatus.Paused;
                return;
            }
            if (IsBuffering)
            {
                _player.SystemMediaTransportControls.PlaybackStatus = MediaPlaybackStatus.Changing;
                return;
            }
            if (_wasapi is { } w)
            {
                _player.SystemMediaTransportControls.PlaybackStatus = w.IsPlaying
                    ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;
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
        CancelFmRequest();
        PlayRequested = false;
        CancelLoad();
        CancelPreload();
        CancelStallWatch();
        CancelMetadata();
        MediaDevice.DefaultAudioRenderDeviceChanged -= DefaultAudioDeviceChanged;
        _player.SystemMediaTransportControls.ButtonPressed -= Smtc_ButtonPressed;
        ReleaseSource();
        _player.Dispose();
    }
}
