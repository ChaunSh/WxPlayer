using System.Text.Json;
using NewPlayer.Models;

namespace NewPlayer.Services;

public sealed class SettingsService
{
    private readonly object _lock = new();

    public string DataDirectory { get; }
    public string SettingsPath => Path.Combine(DataDirectory, "settings.json");
    public string SessionPath => Path.Combine(DataDirectory, "session.json");
    public string HistoryPath => Path.Combine(DataDirectory, "history.json");
    private string SearchesPath => Path.Combine(DataDirectory, "searches.json");
    public List<string> LoadRecentSearches() => LoadJson<List<string>>(SearchesPath) ?? [];
    public void SaveRecentSearches(List<string> searches) => SaveJson(SearchesPath, searches);

    public string QueuePath => Path.Combine(DataDirectory, "queue.json");

    public AppSettings Settings { get; private set; }
    public List<TrackItem> PlayHistory { get; private set; }

    public event Action? SettingsChanged;
    public event Action? DesktopLyricSettingsChanged;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        IgnoreReadOnlyProperties = true,
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip
    };

    public SettingsService()
    {
        DataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WxPlayer");
        Directory.CreateDirectory(DataDirectory);

        Settings = LoadJson<AppSettings>(SettingsPath) ?? new AppSettings();
        Settings.DesktopLyric ??= new DesktopLyricSettings();
        if (!Settings.DesktopLyric.KeepLocked)
            Settings.DesktopLyric.IsLocked = false;
        PlayHistory = LoadJson<List<TrackItem>>(HistoryPath) ?? [];
    }

    public void SaveSettings()
    {
        SaveJson(SettingsPath, Settings);
        SettingsChanged?.Invoke();
    }

    // Playback changes have their own notifications. Avoid reapplying the theme,
    // HDR surfaces and hotkeys every time a playback flyout closes.
    internal void SavePlaybackSettings() => SaveJson(SettingsPath, Settings);

    internal void SavePlaybackMode(PlaybackMode mode)
    {
        Settings.PlaybackMode = mode;
        SavePlaybackSettings();
    }

    public void NotifyDesktopLyricChanged(bool save = true)
    {
        if (save) SaveJson(SettingsPath, Settings);
        DesktopLyricSettingsChanged?.Invoke();
    }

    public Dictionary<string, string> LoadSessionCookies() =>
        LoadJson<Dictionary<string, string>>(SessionPath) ?? new Dictionary<string, string>(StringComparer.Ordinal);

    public void SaveSessionCookies(IReadOnlyDictionary<string, string> cookies) =>
        SaveJson(SessionPath, cookies);

    public void RecordHistory(TrackItem track)
    {
        lock (_lock)
        {
            PlayHistory.RemoveAll(t => t.Id == track.Id);
            PlayHistory.Insert(0, track);
            if (PlayHistory.Count > 200)
                PlayHistory.RemoveRange(200, PlayHistory.Count - 200);
            SaveJson(HistoryPath, PlayHistory);
        }
    }

    public void ClearHistory()
    {
        lock (_lock)
        {
            PlayHistory.Clear();
            SaveJson(HistoryPath, PlayHistory);
        }
    }

    public QueueSnapshot LoadQueue() =>
        LoadJson<QueueSnapshot>(QueuePath) ?? new QueueSnapshot();

    internal void SaveQueue(PlaybackQueue queue) => SaveJson(QueuePath, queue.Snapshot());

    private T? LoadJson<T>(string path)
    {
        try
        {
            if (!File.Exists(path)) return default;
            return JsonFile.Read<T>(path, JsonOptions);
        }
        catch
        {
            return default;
        }
    }

    private void SaveJson<T>(string path, T value)
    {
        try
        {
            lock (_lock)
            {
                Directory.CreateDirectory(DataDirectory);
                JsonFile.Write(path, value, JsonOptions);
            }
        }
        catch
        {
            // ignore non-fatal persistence errors
        }
    }
}
