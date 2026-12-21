namespace NewPlayer.Services;

/// <summary>One resolved audio source, including the metadata of the actual returned tier.</summary>
internal sealed record SongStream(
    string Location, string? ActualLevel, bool IsTrial, float? GainDb, float? Peak, bool IsLocal = false)
{
    public bool IsAvailable => !IsLocal || File.Exists(Location);

    // NetEase supplies a correction in dB and a linear peak for this encode.
    // Follow HyPlayer's stereo tier list and -1 dB peak headroom.
    public float GetAudioGain()
    {
        if (GainDb is not { } db || !float.IsFinite(db) ||
            ActualLevel?.ToLowerInvariant() is not ("standard" or "higher" or "exhigh" or "lossless" or "hires" or "jymaster"))
            return 1f;

        double gain = Math.Pow(10, Math.Clamp(db, -24f, 12f) / 20d);
        if (Peak is > 0f and <= 4f)
            gain = Math.Min(gain, Math.Pow(10, -1d / 20d) / Peak.Value);
        else if (db > 0f)
            return 1f; // Never boost without a trustworthy peak.

        return (float)gain;
    }
}
