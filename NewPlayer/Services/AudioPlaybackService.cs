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
    private readonly List<TrackItem> _queue = [];
    private int _currentIndex = -1;
    private bool _isPersonalFm;
    private string _fmMode = "DEFAULT";
    private CancellationTokenSource? _loadCts;

    public IReadOnlyList<TrackItem> Queue => _queue;
    public int CurrentIndex => _currentIndex;
    public TrackItem? CurrentTrack => (_currentIndex >= 0 && _currentIndex < _queue.Count) ? _queue[_currentIndex] : null;
    public ParsedLyrics CurrentLyrics { get; private set; } = ParsedLyrics.Empty;
    public string? CurrentCoverLocalPath { get; private set; }
    public string? CurrentQualityLabel { get; private set; }
    public string? CurrentQualityFullName { get; private set; }
    public bool IsPersonalFmMode => _isPersonalFm;
    public bool IsPlaying => _player.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
    public bool IsBuffering => _player.PlaybackSession.PlaybackState is MediaPlaybackState.Buffering or MediaPlaybackState.Opening;
    public TimeSpan Position => _player.PlaybackSession.Position;
    public TimeSpan Duration
    {
        get
        {
            var d = _player.PlaybackSession.NaturalDuration;
            if (d > TimeSpan.Zero && d != TimeSpan.MaxValue) return d;
            return CurrentTrack is not null ? TimeSpan.FromMilliseconds(CurrentTrack.DurationMs) : TimeSpan.Zero;
        }
    }

    public double Volume
    {
        get => _player.Volume;
        set
        {
            var clamped = Math.Clamp(value, 0, 1);
            _player.Volume = clamped;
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
            PlaybackModeChanged?.Invoke(value);
        }
    }

    public event Action<TrackItem?>? CurrentTrackChanged;
    public event Action<bool>? PlaybackStateChanged;
    public event Action<ParsedLyrics>? LyricsChanged;
    public event Action<string?>? CoverReady;
    public event Action? QueueChanged;
    public event Action<PlaybackMode>? PlaybackModeChanged;
    public event Action<double>? VolumeChanged;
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

        _player.MediaEnded += (_, _) => _ = NextAsync(autoAdvance: true);
        _player.MediaFailed += (_, args) =>
        {
            PlaybackStatusMessage?.Invoke($"播放失败: {args.ErrorMessage}");
            PlaybackStateChanged?.Invoke(false);
        };
        _player.PlaybackSession.PlaybackStateChanged += (_, _) =>
        {
            UpdateSmtcState();
            PlaybackStateChanged?.Invoke(IsPlaying);
        };

        // Restore previous queue snapshot (without auto-playing)
        var saved = _settings.LoadQueue();
        if (saved.Tracks.Count > 0)
        {
            _queue.AddRange(saved.Tracks);
            _currentIndex = Math.Clamp(saved.CurrentIndex, 0, _queue.Count - 1);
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
    }

    public async Task PlayQueueAsync(IEnumerable<TrackItem> tracks, int startIndex = 0, bool isPersonalFm = false)
    {
        _isPersonalFm = isPersonalFm;
        _queue.Clear();
        _queue.AddRange(tracks);
        QueueChanged?.Invoke();

        if (_queue.Count == 0)
        {
            _currentIndex = -1;
            _player.Pause();
            CurrentTrackChanged?.Invoke(null);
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
            await PlayQueueAsync(items, 0, isPersonalFm: true);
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
        _settings.SaveQueue(_queue, _currentIndex);
        QueueChanged?.Invoke();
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
        if (_queue.Count == 0)
        {
            _currentIndex = -1;
            _player.Pause();
            CurrentTrackChanged?.Invoke(null);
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
        _isPersonalFm = false;
        _player.Pause();
        _settings.SaveQueue(_queue, _currentIndex);
        QueueChanged?.Invoke();
        CurrentTrackChanged?.Invoke(null);
    }

    public void TogglePlayPause()
    {
        if (CurrentTrack is null) return;
        if (_player.Source is null)
        {
            _ = LoadAndPlayCurrentAsync();
            return;
        }
        if (IsPlaying) _player.Pause();
        else _player.Play();
    }

    public void Seek(TimeSpan position)
    {
        var dur = Duration;
        if (dur <= TimeSpan.Zero) return;
        var target = position < TimeSpan.Zero ? TimeSpan.Zero : (position > dur ? dur : position);
        _player.PlaybackSession.Position = target;
    }

    public void SetPlaybackMode(PlaybackMode mode) => Mode = mode;

    public void RemoveFromQueue(string trackId)
    {
        int idx = _queue.FindIndex(t => t.Id == trackId);
        if (idx < 0) return;
        bool removedCurrent = idx == _currentIndex;
        _queue.RemoveAt(idx);
        if (_queue.Count == 0)
        {
            _currentIndex = -1;
            _player.Pause();
            CurrentTrackChanged?.Invoke(null);
        }
        else if (idx < _currentIndex)
        {
            _currentIndex--;
        }
        else if (removedCurrent)
        {
            _currentIndex = Math.Min(_currentIndex, _queue.Count - 1);
            _ = LoadAndPlayCurrentAsync();
        }
        _settings.SaveQueue(_queue, _currentIndex);
        QueueChanged?.Invoke();
    }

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

    public async Task NextAsync(bool autoAdvance = false)
    {
        if (_queue.Count == 0) return;

        if (autoAdvance && Mode == PlaybackMode.RepeatOne && !_isPersonalFm)
        {
            Seek(TimeSpan.Zero);
            _player.Play();
            return;
        }

        if (_isPersonalFm)
        {
            if (_currentIndex + 1 < _queue.Count)
            {
                _currentIndex++;
                await LoadAndPlayCurrentAsync();
            }
            else
            {
                var more = await _netease.GetPersonalFmAsync(_fmMode);
                if (more.Count > 0)
                {
                    _queue.AddRange(more);
                    QueueChanged?.Invoke();
                    _currentIndex++;
                    await LoadAndPlayCurrentAsync();
                }
            }
            return;
        }

        if (Mode == PlaybackMode.Shuffle && _queue.Count > 1)
        {
            int next;
            do { next = Random.Shared.Next(_queue.Count); } while (next == _currentIndex);
            _currentIndex = next;
        }
        else if (_currentIndex + 1 < _queue.Count)
        {
            _currentIndex++;
        }
        else if (Mode == PlaybackMode.RepeatAll || !autoAdvance)
        {
            _currentIndex = 0;
        }
        else
        {
            _player.Pause();
            return;
        }

        await LoadAndPlayCurrentAsync();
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
        _settings.Settings.PreferredQuality = quality;
        _settings.SaveSettings();
        if (CurrentTrack is null) return;
        var pos = Position;
        await LoadAndPlayCurrentAsync(resumePosition: pos);
    }

    private async Task LoadAndPlayCurrentAsync(TimeSpan? resumePosition = null)
    {
        var track = CurrentTrack;
        if (track is null) return;

        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        _settings.SaveQueue(_queue, _currentIndex);
        _settings.RecordHistory(track);

        CurrentLyrics = ParsedLyrics.Empty;
        CurrentCoverLocalPath = null;
        CurrentQualityLabel = null;
        CurrentQualityFullName = null;
        CurrentTrackChanged?.Invoke(track);
        LyricsChanged?.Invoke(ParsedLyrics.Empty);
        UpdateSmtcMetadata(track, null);

        // Fetch stream URL, lyrics, and album cover concurrently
        var urlTask = _netease.GetSongUrlAsync(track.Id);
        var lyricTask = _netease.GetLyricsAsync(track.Id);
        var coverTask = _cache.GetOrFetchCoverPathAsync(track.CoverUrl, 400, cts.Token);

        _ = coverTask.ContinueWith(t =>
        {
            if (cts.IsCancellationRequested || t.IsFaulted) return;
            CurrentCoverLocalPath = t.Result;
            CoverReady?.Invoke(t.Result);
            UpdateSmtcMetadata(track, t.Result);
        });

        _ = lyricTask.ContinueWith(t =>
        {
            if (cts.IsCancellationRequested || t.IsFaulted) return;
            CurrentLyrics = t.Result;
            LyricsChanged?.Invoke(t.Result);
        });

        var (url, actualLevel, isTrial, err) = await urlTask;
        if (cts.IsCancellationRequested) return;

        if (string.IsNullOrWhiteSpace(url))
        {
            PlaybackStatusMessage?.Invoke(err ?? $"《{track.Name}》无法播放（可能需要 VIP 或无版权）");
            return;
        }

        var resolvedLevel = actualLevel ?? _settings.Settings.PreferredQuality;
        CurrentQualityLabel = AudioQualityHelper.ToShortBadge(resolvedLevel, isTrial);
        CurrentQualityFullName = isTrial
            ? $"{AudioQualityHelper.ToChineseName(resolvedLevel)} (试听)"
            : AudioQualityHelper.ToChineseName(resolvedLevel);
        CurrentTrackChanged?.Invoke(track);

        try
        {
            var oldSource = _player.Source as IDisposable;
            var source = MediaSource.CreateFromUri(new Uri(url));
            _player.Source = source;
            oldSource?.Dispose();
            if (resumePosition is { TotalMilliseconds: > 500 } pos)
                _player.PlaybackSession.Position = pos;
            _player.Play();
        }
        catch (Exception ex)
        {
            PlaybackStatusMessage?.Invoke($"加载音频流失败: {ex.Message}");
        }
    }

    private void Smtc_ButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        switch (args.Button)
        {
            case SystemMediaTransportControlsButton.Play:
                _player.Play();
                break;
            case SystemMediaTransportControlsButton.Pause:
                _player.Pause();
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
        _loadCts?.Cancel();
        _player.Dispose();
    }
}
