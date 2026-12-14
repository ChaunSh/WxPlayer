namespace NewPlayer.Services;

/// <summary>
/// Real-time RMS loudness normalizer with noise-floor gating and soft peak limiting.
/// Levels tracks toward -14 dBFS RMS (~ -14 LUFS) without pumping or clipping.
/// </summary>
public sealed class LoudnessNormalizer
{
    public const float DefaultTargetRmsDb = -14.0f;
    public const float MinTargetRmsDb = -24.0f;
    public const float MaxTargetRmsDb = -6.0f;
    private const float GateRmsDb = -55.0f;
    private const float MinGainDb = -12.0f;
    private const float MaxGainDb = 10.0f;
    private const float LimiterKnee = 0.92f;
    private const float LimiterCeiling = 0.985f;

    private volatile float _targetRmsDb = DefaultTargetRmsDb;
    private float _smoothedRms = 0.1995f; // -14 dBFS
    private float _currentGain = 1.0f;

    public float TargetRmsDb
    {
        get => _targetRmsDb;
        set => _targetRmsDb = Math.Clamp(value, MinTargetRmsDb, MaxTargetRmsDb);
    }

    public float CurrentGain => _currentGain;

    public void Reset()
    {
        _smoothedRms = MathF.Pow(10f, _targetRmsDb / 20f);
        _currentGain = 1.0f;
    }

    public void Process(Span<float> interleavedSamples, int channels, int sampleRate, bool normalize, float volume)
    {
        if (interleavedSamples.IsEmpty) return;
        volume = Math.Clamp(volume, 0f, 1f);
        if (!normalize)
        {
            if (MathF.Abs(volume - 1f) > 0.0001f)
            {
                for (int i = 0; i < interleavedSamples.Length; i++)
                    interleavedSamples[i] *= volume;
            }
            return;
        }

        double sumSq = 0;
        for (int i = 0; i < interleavedSamples.Length; i++)
        {
            float s = interleavedSamples[i];
            sumSq += s * s;
        }
        float blockRms = MathF.Sqrt((float)(sumSq / interleavedSamples.Length));
        float blockDb = blockRms > 1e-6f ? 20f * MathF.Log10(blockRms) : -120f;

        float frames = interleavedSamples.Length / (float)Math.Max(1, channels);
        float dt = frames / Math.Max(8000, sampleRate);

        float targetDb = _targetRmsDb;
        float targetGain = _currentGain;
        if (blockDb > GateRmsDb)
        {
            float rmsTau = blockRms > _smoothedRms ? 0.25f : 1.4f;
            float rmsAlpha = 1f - MathF.Exp(-dt / rmsTau);
            _smoothedRms += (blockRms - _smoothedRms) * rmsAlpha;

            float smoothedDb = _smoothedRms > 1e-6f ? 20f * MathF.Log10(_smoothedRms) : targetDb;
            float desiredDb = Math.Clamp(targetDb - smoothedDb, MinGainDb, MaxGainDb);
            targetGain = MathF.Pow(10f, desiredDb / 20f);
        }

        float gainTau = targetGain < _currentGain ? 0.18f : 0.90f;
        float gainAlpha = 1f - MathF.Exp(-dt / gainTau);
        float startGain = _currentGain;
        float endGain = startGain + (targetGain - startGain) * gainAlpha;
        _currentGain = endGain;

        float invLen = 1f / interleavedSamples.Length;
        for (int i = 0; i < interleavedSamples.Length; i++)
        {
            float g = startGain + (endGain - startGain) * (i * invLen);
            float sample = SoftLimit(interleavedSamples[i] * g) * volume;
            interleavedSamples[i] = Math.Clamp(sample, -1f, 1f);
        }
    }

    private static float SoftLimit(float x)
    {
        float abs = MathF.Abs(x);
        if (abs <= LimiterKnee) return x;
        float range = LimiterCeiling - LimiterKnee;
        float limited = LimiterKnee + range * MathF.Tanh((abs - LimiterKnee) / range);
        return x < 0 ? -limited : limited;
    }
}
