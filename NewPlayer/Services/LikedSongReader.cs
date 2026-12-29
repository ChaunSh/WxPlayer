using HyPlayer.NeteaseApi;
using HyPlayer.NeteaseApi.ApiContracts;
using HyPlayer.NeteaseApi.ApiContracts.Playlist;
using Playlist = HyPlayer.NeteaseApi.ApiContracts.Playlist.PlaylistTracksGetResponse.PlaylistWithTracksInfoDto;

namespace NewPlayer.Services;

// Per-account reader. The like list and playlist detail use different API routes.
internal sealed class LikedSongReader(NeteaseCloudMusicApiHandler api, string userId,
    Func<Task<string?>> resolvePlaylistId)
{
    public async Task<string[]?> ReadAsync()
    {
        try
        {
            var result = await api.RequestAsync(NeteaseApis.LikelistApi, new LikelistRequest { Uid = userId });
            if (result.IsSuccess && result.Value is { Code: 200, TrackIds: { } ids } &&
                ids.All(id => !string.IsNullOrWhiteSpace(id)))
                return ids;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Debug.WriteLine($"Like list unavailable ({ex.GetType().Name}), trying favorites.");
        }

        var playlistId = await resolvePlaylistId();
        if (string.IsNullOrWhiteSpace(playlistId)) return null;
        var playlist = await GetPlaylistAsync(playlistId);
        if (playlist?.Id != playlistId || (playlist.Creator?.UserId ?? playlist.UserId) != userId ||
            playlist.TrackIds is not { } tracks || tracks.Length != playlist.TrackCount)
            return null;

        // Use the original ID list, not the playable subset returned by song/detail.
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var track in tracks)
        {
            if (track is null || string.IsNullOrWhiteSpace(track.Id) || track.Id == "0" || !unique.Add(track.Id))
                return null;
        }
        return unique.ToArray();
    }

    private Task<Playlist?>? _detail;
    private string? _detailId;

    // Share the in-flight request with the favorites page without retaining the
    // potentially large response after both consumers have finished.
    public async Task<Playlist?> GetPlaylistAsync(string id)
    {
        if (_detail is not null && id == _detailId) return await _detail;
        _detailId = id;
        var request = _detail = FetchPlaylistAsync(api, id, default);
        try { return await request; }
        finally { if (request == _detail) _detail = null; }
    }

    public static async Task<Playlist?> FetchPlaylistAsync(NeteaseCloudMusicApiHandler api, string id, CancellationToken ct)
    {
        var result = await api.RequestAsync(NeteaseApis.PlaylistTracksGetApi,
            new PlaylistTracksGetRequest { Id = id }, ct).ConfigureAwait(false);
        return result.IsSuccess && result.Value?.Code == 200 ? result.Value.Playlist : null;
    }
}
