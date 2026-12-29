using NewPlayer.Models;

namespace NewPlayer.Services;

// One instance per signed-in session. All calls and continuations run on the UI
// context, so readers never see a partially populated set.
internal sealed class LikedSongsState(Func<Task<string[]?>> read, Action changed, Func<long> now)
{
    private readonly SemaphoreSlim _editGate = new(1, 1);
    private HashSet<string>? _ids;
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _confirmed = new(StringComparer.Ordinal);
    private bool _needsRefresh;
    private Task<bool>? _refresh;
    private long? _lastRead;
    private int _revision;
    private bool _closed;

    public IReadOnlySet<string>? Ids => _ids;
    public bool IsPending(string id) => _pending.Contains(id);

    // HyPlayer's provider prefixes single-song IDs with "sg". The NetEase
    // endpoints and WxPlayer's queue normally already use the bare ID.
    public static string? SongId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var id = value.Trim();
        if (id.StartsWith("sg", StringComparison.Ordinal)) id = id[2..];
        return id.Length > 0 && id != "0" && !id.AsSpan().ContainsAnyExceptInRange('0', '9') ? id : null;
    }

    public static PlaylistSummary? MarkUserPlaylists(List<PlaylistSummary> playlists, string userId)
    {
        // HyPlayer takes the first playlist in the created group, not necessarily
        // the first result when subscriptions and owned playlists are interleaved.
        PlaylistSummary? liked = null;
        foreach (var item in playlists)
        {
            item.IsOwned = !string.IsNullOrEmpty(userId) && item.CreatorId == userId;
            item.IsLikedSongs = item.IsOwned && liked is null;
            if (item.IsLikedSongs) liked = item;
        }
        return liked;
    }

    // Use the playlist for ordering and the like list for membership. The
    // playlist can lag after a new favorite, which belongs at the front.
    public List<string> OrderFavorites(List<string> playlist)
    {
        if (_ids is null || _closed) return playlist;
        if (_ids.Count == playlist.Count && _ids.SetEquals(playlist)) return playlist;
        var missing = new HashSet<string>(_ids, StringComparer.Ordinal);
        var ordered = new List<string>(_ids.Count);
        foreach (var raw in playlist)
            if (SongId(raw) is { } id && missing.Remove(id)) ordered.Add(id);
        if (missing.Count != 0) ordered.InsertRange(0, missing);
        return ordered;
    }

    public void Close()
    {
        _closed = true;
        _revision++;
    }

    public Task<bool> RefreshAsync(bool force = false)
    {
        if (_closed || _pending.Count != 0) return Task.FromResult(false);
        if (_refresh is { IsCompleted: false }) return _refresh;
        if (!force && _lastRead is long last && now() - last < (_ids is null ? 5_000 : 30_000))
            return Task.FromResult(_ids is not null);
        return _refresh = FetchAsync(_revision);
    }

    private async Task<bool> FetchAsync(int revision)
    {
        long started = now();
        _lastRead = started;
        string[]? ids;
        try { ids = await read(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
        // A request issued before a write, even one for this same user, is stale.
        if (_closed || revision != _revision || ids is null) return false;
        var snapshot = new HashSet<string>(ids.Length, StringComparer.Ordinal);
        foreach (string raw in ids)
            if (SongId(raw) is { } id) snapshot.Add(id);
        if (ids.Length > 0 && snapshot.Count == 0) return false;

        // A forced refresh (opening Favorites) can hit a replica that hasn't
        // seen an acknowledged write yet. Keep only those songs protected.
        foreach (var (id, timestamp) in _confirmed)
        {
            bool liked = _ids!.Contains(id);
            if (started - timestamp >= 10_000 || snapshot.Contains(id) == liked)
                _confirmed.Remove(id);
            else if (liked) snapshot.Add(id);
            else snapshot.Remove(id);
        }
        _lastRead = now();
        _needsRefresh = false;
        if (_ids is not null && _ids.SetEquals(snapshot)) return true;
        _ids = snapshot;
        changed();
        return true;
    }

    public async Task<bool> EditAsync(IReadOnlyList<string> ids, bool like, Func<Task<bool>> send,
        bool retryTransient = false)
    {
        if (_closed || ids.Count == 0 || ids.Any(_pending.Contains)) return false;
        _pending.UnionWith(ids);
        _revision++;
        _refresh = null;
        bool success = false;
        try
        {
            changed();
            await _editGate.WaitAsync();
            try
            {
                if (_closed) return false;
                success = await SendAsync(send, retryTransient);
                if (_closed || !success) return false;
                if (_ids is not null)
                {
                    if (like) _ids.UnionWith(ids);
                    else _ids.ExceptWith(ids);
                    long timestamp = now();
                    foreach (var id in ids) _confirmed[id] = timestamp;
                }
                return true;
            }
            finally { _editGate.Release(); }
        }
        finally
        {
            _pending.ExceptWith(ids);
            if (!_closed)
            {
                // A successful like/unlike already established the new state.
                // Re-read only after an ambiguous failure or an edit before login sync.
                _needsRefresh |= !success || _ids is null;
                if (_pending.Count == 0 && _needsRefresh)
                    _refresh = ReconcileAsync(_revision);
                changed();
            }
        }
    }

    private async Task<bool> SendAsync(Func<Task<bool>> send, bool retryTransient)
    {
        // Only an explicit like=true/false can be replayed. A playlist batch
        // may already have committed some chunks when the connection failed.
        for (int attempt = 0; !_closed; attempt++)
        {
            try { return await send(); }
            catch (Exception ex) when (retryTransient && attempt < 2 &&
                ex is HttpRequestException or TaskCanceledException or TimeoutException)
            {
                await Task.Delay(attempt == 0 ? 1500 : 2250);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
        }
        return false;
    }

    private async Task<bool> ReconcileAsync(int revision)
    {
        // Allow the server to publish the change and group rapid edits into one read.
        await Task.Delay(1500);
        return !_closed && revision == _revision && await FetchAsync(revision);
    }
}
