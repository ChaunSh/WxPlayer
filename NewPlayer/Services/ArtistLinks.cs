using System.Runtime.CompilerServices;
using NewPlayer.Models;

namespace NewPlayer.Services;

/// <summary>Resolve missing credits only for a displayed song the listener is interested in.</summary>
internal sealed class ArtistLinks(Func<string, Task<TrackItem?>> songById, Func<string, Task<string?>> cloudArtist,
    Func<string, Task<bool>> profileAvailable, Func<long> now)
{
    private const long RetryMs = 120_000;
    private sealed class Attempt { public long RetryAt; public bool Busy; }
    private readonly ConditionalWeakTable<TrackItem, Attempt> _attempts = new();
    private readonly Dictionary<string, long> _missing = new();
    public event Action<string>? AvailabilityChanged;

    public void ClearCache()
    {
        _missing.Clear();
    }

    public bool CanOpen(ArtistCredit artist)
    {
        if (!artist.HasName || !ArtistCredit.HasId(artist.Id)) return false;
        return !_missing.ContainsKey(artist.Id);
    }

    public void Report(string id, bool available)
    {
        if (available)
        {
            if (!_missing.Remove(id)) return;
        }
        else
        {
            if (_missing.Count >= 256)
            {
                foreach (var key in _missing.Where(x => x.Value <= now()).Select(x => x.Key).ToArray())
                    _missing.Remove(key);
                if (_missing.Count >= 256) _missing.Remove(_missing.Keys.First());
            }
            _missing[id] = now() + RetryMs;
        }
        AvailabilityChanged?.Invoke(id);
    }

    public async Task RefreshAsync(TrackItem track)
    {
        var credits = track.GetCredits();
        // A timeout allows a new lookup, not a hyperlink to an unconfirmed profile.
        if (_missing.Count != 0)
        {
            foreach (var credit in credits)
            {
                if (!ArtistCredit.HasId(credit.Id) || !_missing.TryGetValue(credit.Id, out long retryAt) ||
                    now() < retryAt) continue;
                _missing[credit.Id] = now() + RetryMs;
                try
                {
                    if (await profileAvailable(credit.Id)) Report(credit.Id, true);
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            }
        }
        if (!credits.Any(a => a.HasName && !ArtistCredit.HasId(a.Id))) return;
        var attempt = _attempts.GetOrCreateValue(track);
        if (attempt.Busy || now() < attempt.RetryAt) return;
        attempt.Busy = true;
        var original = track.Credits;
        try
        {
            var song = ArtistCredit.HasId(track.Id) ? await songById(track.Id) : null;
            var updated = (ArtistCredit[])credits.Clone();
            bool changed = false;
            for (int i = 0; i < updated.Length; i++)
            {
                var credit = updated[i];
                if (ArtistCredit.HasId(credit.Id) || !credit.HasName) continue;
                var matches = song?.Credits.Where(a => ArtistCredit.HasId(a.Id)
                    && string.Equals(a.Name.Trim(), credit.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                    .Select(a => a.Id).Distinct().Take(2).ToArray();
                if (matches is { Length: > 1 }) continue;
                string? id = matches?.FirstOrDefault();
                if (id is null && track.IsCloudTrack) id = await cloudArtist(credit.Name.Trim());
                if (!ArtistCredit.HasId(id)) continue;
                updated[i] = credit with { Id = id! };
                changed = true;
            }
            if (changed && ReferenceEquals(original, track.Credits)) track.Credits = updated;
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        finally
        {
            attempt.RetryAt = now() + RetryMs;
            attempt.Busy = false;
        }
    }
}
