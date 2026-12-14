using System.Runtime.InteropServices;

namespace NewPlayer.Services;

/// <summary>
/// Native Windows Media Foundation (IMFSourceReader) + WASAPI (IAudioClient) playback engine.
/// Supports true WASAPI Exclusive Mode (bit-perfect direct hardware output) and Shared Mode
/// with real-time Loudness Normalization DSP.
/// </summary>
internal sealed unsafe class WasapiAudioEngine : IDisposable
{
    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const int AUDCLNT_SHAREMODE_EXCLUSIVE = 1;
    private const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    private const int AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED = unchecked((int)0x88890019);
    private const int AUDCLNT_E_BUFFER_TOO_LARGE = unchecked((int)0x88890006);
    private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
    private const uint WAIT_OBJECT_0 = 0;
    private const uint MF_SOURCE_READER_FIRST_AUDIO_STREAM = 0xFFFFFFFD;
    private const uint MF_SOURCE_READER_ALL_STREAMS = 0xFFFFFFFE;
    private const uint MF_SOURCE_READER_MEDIASOURCE = 0xFFFFFFFF;
    private const uint MF_SOURCE_READERF_ENDOFSTREAM = 0x00000002;
    private const uint MF_VERSION = 0x00020070;
    private const uint CLSCTX_ALL = 23;
    private const ushort WAVE_FORMAT_PCM = 1;
    private const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
    private const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

    private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    private static readonly Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    private static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    private static readonly Guid MF_PD_DURATION = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    private static readonly Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFAudioFormat_Float = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");

    private enum OutputEncoding { Float32, Pcm32, Pcm24, Pcm16 }

    private static int _mfRefCount;
    private static readonly object _mfGate = new();

    private readonly LoudnessNormalizer _normalizer = new();
    private readonly ManualResetEventSlim _wakeEvent = new(false);
    private readonly ManualResetEventSlim _audioReleased = new(false);
    private readonly object _seekGate = new();
    private Thread? _thread;
    private volatile nint _activeWasapiEvent;
    private volatile bool _stopRequested;
    private volatile bool _playing;
    private volatile bool _buffering;
    private volatile bool _normalize;
    private volatile float _volume = 0.75f;
    private long _durationTicks;
    private long _positionTicks;
    private long _pendingSeekTicks = -1;
    private bool _disposed;

    public bool IsPlaying => _playing && !_disposed;
    public bool IsBuffering => _buffering && !_disposed;
    public bool IsExclusive { get; private set; }
    public int OutputSampleRate { get; private set; }
    public int OutputBitsPerSample { get; private set; }
    public TimeSpan Duration => TimeSpan.FromTicks(Interlocked.Read(ref _durationTicks));
    public TimeSpan Position => TimeSpan.FromTicks(Interlocked.Read(ref _positionTicks));

    public float Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0f, 1f);
    }

    public bool NormalizeLoudness
    {
        get => _normalize;
        set => _normalize = value;
    }

    public float LoudnessTargetDb
    {
        get => _normalizer.TargetRmsDb;
        set => _normalizer.TargetRmsDb = value;
    }

    public event Action? Ended;
    public event Action<string>? Failed;
    public event Action<bool>? StateChanged;
    public event Action<bool>? BufferingChanged;
    public event Action? SeekCompleted;

    public void Start(string uriOrPath, string? deviceId, bool exclusive, bool normalizeLoudness,
        float volume, TimeSpan? resumePosition, int bufferSeconds,
        float loudnessTargetDb = LoudnessNormalizer.DefaultTargetRmsDb, bool startPlaying = true)
    {
        _normalize = normalizeLoudness;
        _normalizer.TargetRmsDb = loudnessTargetDb;
        _volume = Math.Clamp(volume, 0f, 1f);
        _normalizer.Reset();
        if (resumePosition is { TotalMilliseconds: > 500 } pos)
        {
            Interlocked.Exchange(ref _positionTicks, pos.Ticks);
            _pendingSeekTicks = pos.Ticks;
        }
        _playing = startPlaying;
        _buffering = bufferSeconds > 0;
        if (_buffering) BufferingChanged?.Invoke(true);

        _thread = new Thread(() => RunLoop(uriOrPath, deviceId, exclusive, bufferSeconds))
        {
            IsBackground = true,
            Name = exclusive ? "WxPlayer-WASAPI-Exclusive" : "WxPlayer-WASAPI-Shared",
            Priority = exclusive ? ThreadPriority.Highest : ThreadPriority.AboveNormal
        };
        _thread.Start();
    }

    public void Play()
    {
        if (_disposed || _playing) return;
        _playing = true;
        _wakeEvent.Set();
        StateChanged?.Invoke(true);
    }

    public void Pause()
    {
        if (_disposed || !_playing) return;
        _playing = false;
        _wakeEvent.Set();
        StateChanged?.Invoke(false);
    }

    public void Seek(TimeSpan position)
    {
        if (_disposed) return;
        long target = Math.Max(0, position.Ticks);
        long dur = Interlocked.Read(ref _durationTicks);
        if (dur > 0 && target > dur) target = dur;
        lock (_seekGate) _pendingSeekTicks = target;
        Interlocked.Exchange(ref _positionTicks, target);
        _wakeEvent.Set();
    }

    private void RunLoop(string uriOrPath, string? deviceId, bool exclusive, int bufferSeconds)
    {
        bool comInit = false;
        bool mfInit = false;
        nint reader = 0;
        nint enumerator = 0;
        nint device = 0;
        nint audioClient = 0;
        nint renderClient = 0;
        nint wasapiEvent = 0;
        nint negotiatedFormatPtr = 0;
        nint mmcssHandle = 0;
        Thread? decoderThread = null;
        ManualResetEventSlim? decoderWake = null;
        bool decoderStop = false;
        bool started = false;

        try
        {
            int hr = CoInitializeEx(0, 0); // COINIT_MULTITHREADED
            comInit = hr is 0 or 1;
            if (exclusive)
            {
                uint taskIndex = 0;
                mmcssHandle = AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex);
            }
            EnsureMfStarted();
            mfInit = true;
            if (_stopRequested) return;

            // 1. Open source via Media Foundation (supports local files & HTTP/HTTPS URLs)
            hr = MFCreateSourceReaderFromURL(uriOrPath, 0, out reader);
            ThrowIfFailed(hr, "无法打开音频流");
            if (_stopRequested) return;

            // Select only the first audio stream
            ThrowIfFailed(ReaderSetStreamSelection(reader, MF_SOURCE_READER_ALL_STREAMS, 0), "无法配置音频流");
            ThrowIfFailed(ReaderSetStreamSelection(reader, MF_SOURCE_READER_FIRST_AUDIO_STREAM, 1), "未找到音频流");

            // Query duration
            if (ReaderGetPresentationAttribute(reader, MF_SOURCE_READER_MEDIASOURCE, MF_PD_DURATION, out var durVar) == 0)
            {
                if (durVar.vt == 21 /* VT_UI8 */ && durVar.uhVal > 0)
                    Interlocked.Exchange(ref _durationTicks, (long)durVar.uhVal);
                PropVariantClear(ref durVar);
            }

            // Configure decoder output to uncompressed 32-bit IEEE Float at the source's native rate & channels
            ConfigureReaderFloatOutput(reader);

            // Read back the ACTUAL decoded sample rate & channel count from IMFSourceReader
            int readerRate = 44100;
            int readerChannels = 2;
            if (ReaderGetCurrentMediaType(reader, MF_SOURCE_READER_FIRST_AUDIO_STREAM, out var currentType) == 0 && currentType != 0)
            {
                try
                {
                    if (AttrGetUInt32(currentType, MF_MT_AUDIO_SAMPLES_PER_SECOND, out uint r) == 0 && r > 0)
                        readerRate = (int)r;
                    if (AttrGetUInt32(currentType, MF_MT_AUDIO_NUM_CHANNELS, out uint ch) == 0 && ch > 0)
                        readerChannels = (int)ch;
                }
                finally { Marshal.Release(currentType); }
            }

            // 2. Open WASAPI output device
            var clsid = CLSID_MMDeviceEnumerator;
            var iidEnum = IID_IMMDeviceEnumerator;
            ThrowIfFailed(CoCreateInstance(ref clsid, 0, CLSCTX_ALL, ref iidEnum, out enumerator), "无法初始化音频设备枚举器");

            string? mmId = ExtractMmDeviceId(deviceId);
            if (!string.IsNullOrWhiteSpace(mmId))
                hr = EnumGetDevice(enumerator, mmId, out device);
            else
                hr = -1;
            if (hr != 0 || device == 0)
                ThrowIfFailed(EnumGetDefaultAudioEndpoint(enumerator, 0 /* eRender */, 1 /* eMultimedia */, out device), "无法获取默认音频输出设备");

            var iidClient = IID_IAudioClient;
            if (_stopRequested) return;
            ThrowIfFailed(DeviceActivate(device, ref iidClient, CLSCTX_ALL, 0, out audioClient), "无法激活音频设备");
            if (_stopRequested) return;

            // 3. Negotiate format & initialize IAudioClient
            int sampleRate;
            int channels;
            OutputEncoding encoding;
            int bytesPerSample;
            if (exclusive)
            {
                int targetExclusiveChannels = Math.Max(2, Math.Min(readerChannels, 2));
                (negotiatedFormatPtr, sampleRate, channels, encoding, bytesPerSample) =
                    NegotiateExclusiveFormat(audioClient, readerRate, targetExclusiveChannels);
                InitializeExclusiveClient(audioClient, negotiatedFormatPtr);
                IsExclusive = true;
            }
            else
            {
                ThrowIfFailed(AudioClientGetMixFormat(audioClient, out negotiatedFormatPtr), "无法读取设备混音格式");
                (sampleRate, channels, encoding, bytesPerSample) = ParseWaveFormat(negotiatedFormatPtr);
                long bufferDuration = 1_000_000; // 100 ms
                var session = Guid.Empty;
                ThrowIfFailed(AudioClientInitialize(audioClient, AUDCLNT_SHAREMODE_SHARED,
                    AUDCLNT_STREAMFLAGS_EVENTCALLBACK, bufferDuration, 0, negotiatedFormatPtr, ref session),
                    "无法初始化共享音频模式");
                IsExclusive = false;
            }

            OutputSampleRate = sampleRate;
            OutputBitsPerSample = bytesPerSample * 8;

            // 5. Setup WASAPI event & render client
            wasapiEvent = CreateEventW(0, 0, 0, 0);
            if (wasapiEvent == 0) throw new InvalidOperationException("CreateEventW failed");
            _activeWasapiEvent = wasapiEvent;
            ThrowIfFailed(AudioClientSetEventHandle(audioClient, wasapiEvent), "无法绑定音频事件句柄");
            ThrowIfFailed(AudioClientGetBufferSize(audioClient, out uint bufferFrames), "无法读取音频缓冲区大小");
            var iidRender = IID_IAudioRenderClient;
            ThrowIfFailed(AudioClientGetService(audioClient, ref iidRender, out renderClient), "无法获取音频渲染接口");

            // Apply initial seek if requested
            var (initialSeekApplied, initialSeekTarget) = ApplyPendingSeek(reader, isInitial: true);
            long skipUntilTicks = initialSeekApplied && initialSeekTarget > 2_000_000 ? initialSeekTarget : 0;

            // 6. Optional pre-buffering for remote HTTP streams
            var queueGate = new object();
            var pcmQueue = new Queue<float[]>();
            int queuedSamples = 0;
            bool isRemote = uriOrPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            uriOrPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            int targetPrebufferSamples = isRemote && bufferSeconds > 0
                ? sampleRate * channels * Math.Clamp(bufferSeconds, 0, 10)
                : sampleRate * channels / 4; // 250ms local pre-fill
            int maxBufferedSamples = Math.Max(targetPrebufferSamples, sampleRate * channels * 3);
            bool endOfStream = false;
            string? decodeError = null;

            while (!_stopRequested && !endOfStream && queuedSamples < targetPrebufferSamples)
            {
                if (!ReadNextPcmChunk(reader, readerRate, readerChannels, sampleRate, channels, pcmQueue, ref queuedSamples, ref skipUntilTicks, out endOfStream))
                    break;
            }

            if (_buffering)
            {
                _buffering = false;
                BufferingChanged?.Invoke(false);
            }
            if (_stopRequested) return;

            // Dedicated background decoder thread so real-time WASAPI Exclusive DMA writes NEVER block on MF/HTTP/disk I/O.
            decoderWake = new ManualResetEventSlim(true);
            nint readerForDecoder = reader;
            long decoderSkipUntil = skipUntilTicks;
            decoderThread = new Thread(() =>
            {
                bool dCom = CoInitializeEx(0, 0) is 0 or 1;
                try
                {
                    while (!Volatile.Read(ref decoderStop) && !_stopRequested)
                    {
                        var (needSeek, seekTarget) = ApplyPendingSeek(readerForDecoder, isInitial: false);
                        if (needSeek)
                        {
                            decoderSkipUntil = seekTarget > 2_000_000 ? seekTarget : 0;
                            lock (queueGate)
                            {
                                pcmQueue.Clear();
                                queuedSamples = 0;
                                endOfStream = false;
                            }
                            _normalizer.Reset();
                            SeekCompleted?.Invoke();
                        }

                        int currentQueued;
                        bool eos;
                        lock (queueGate)
                        {
                            currentQueued = queuedSamples;
                            eos = endOfStream;
                        }

                        if (eos || currentQueued >= maxBufferedSamples)
                        {
                            decoderWake.Reset();
                            decoderWake.Wait(40);
                            continue;
                        }

                        var localQ = new Queue<float[]>(2);
                        int localCount = 0;
                        bool localEos;
                        if (!ReadNextPcmChunk(readerForDecoder, readerRate, readerChannels, sampleRate, channels, localQ, ref localCount, ref decoderSkipUntil, out localEos))
                        {
                            lock (queueGate) endOfStream = true;
                            continue;
                        }
                        lock (queueGate)
                        {
                            while (localQ.Count > 0) pcmQueue.Enqueue(localQ.Dequeue());
                            queuedSamples += localCount;
                            if (localEos) endOfStream = true;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!_stopRequested && !decoderStop)
                        decodeError = ex.Message;
                }
                finally
                {
                    if (dCom) CoUninitialize();
                }
            })
            {
                IsBackground = true,
                Name = "WxPlayer-MF-Decoder",
                Priority = ThreadPriority.Normal
            };
            decoderThread.Start();

            // Pre-fill one silent buffer before Start() so event-driven Exclusive drivers always fire immediately
            if (RenderClientGetBuffer(renderClient, bufferFrames, out nint initPtr) == 0)
                RenderClientReleaseBuffer(renderClient, bufferFrames, 2 /* AUDCLNT_BUFFERFLAGS_SILENT */);

            if (_playing)
            {
                ThrowIfFailed(AudioClientStart(audioClient), "无法启动音频输出");
                started = true;
                StateChanged?.Invoke(true);
            }
            else
            {
                StateChanged?.Invoke(false);
            }

            float[] mixBuf = new float[Math.Max(1024, (int)bufferFrames * channels)];
            int currentOffset = 0;
            float[]? currentChunk = null;

            // 7. Main real-time event-driven render loop (zero I/O on this thread)
            while (!_stopRequested)
            {
                if (decodeError is not null)
                    throw new InvalidOperationException(decodeError);

                bool hasSeek;
                lock (_seekGate) hasSeek = _pendingSeekTicks >= 0;
                if (hasSeek)
                {
                    currentChunk = null;
                    currentOffset = 0;
                    decoderWake.Set();
                    if (started)
                    {
                        AudioClientStop(audioClient);
                        AudioClientReset(audioClient);
                        if (RenderClientGetBuffer(renderClient, bufferFrames, out _) == 0)
                            RenderClientReleaseBuffer(renderClient, bufferFrames, 2);
                        AudioClientStart(audioClient);
                    }
                    Thread.Sleep(10);
                    continue;
                }

                if (!_playing)
                {
                    if (started)
                    {
                        AudioClientStop(audioClient);
                        started = false;
                    }
                    _wakeEvent.Wait(50);
                    _wakeEvent.Reset();
                    continue;
                }

                if (!started)
                {
                    ThrowIfFailed(AudioClientStart(audioClient), "无法恢复音频输出");
                    started = true;
                }

                // Wait for WASAPI to signal buffer space; NEVER write on WAIT_TIMEOUT (prevents HDMI DMA stall/crash).
                uint waitRes = WaitForSingleObject(wasapiEvent, 100);
                if (_stopRequested || !_playing) continue;
                if (waitRes != WAIT_OBJECT_0) continue;

                uint framesToWrite;
                if (exclusive)
                {
                    framesToWrite = bufferFrames;
                }
                else
                {
                    int padHr = AudioClientGetCurrentPadding(audioClient, out uint padding);
                    if (padHr == AUDCLNT_E_DEVICE_INVALIDATED)
                        throw new COMException("音频输出设备已断开或重新配置", padHr);
                    if (padHr != 0) continue;
                    framesToWrite = bufferFrames > padding ? bufferFrames - padding : 0;
                }
                if (framesToWrite == 0) continue;

                int samplesNeeded = (int)framesToWrite * channels;
                if (mixBuf.Length < samplesNeeded) mixBuf = new float[samplesNeeded];

                int filled = 0;
                bool eosNow;
                while (filled < samplesNeeded)
                {
                    if (currentChunk is null || currentOffset >= currentChunk.Length)
                    {
                        lock (queueGate)
                        {
                            if (pcmQueue.Count == 0) break;
                            currentChunk = pcmQueue.Dequeue();
                            queuedSamples -= currentChunk.Length;
                        }
                        currentOffset = 0;
                        decoderWake.Set();
                    }
                    int take = Math.Min(samplesNeeded - filled, currentChunk.Length - currentOffset);
                    Array.Copy(currentChunk, currentOffset, mixBuf, filled, take);
                    filled += take;
                    currentOffset += take;
                }

                lock (queueGate) eosNow = endOfStream && pcmQueue.Count == 0;
                if (filled == 0 && eosNow)
                {
                    _playing = false;
                    AudioClientStop(audioClient);
                    started = false;
                    Ended?.Invoke();
                    return;
                }

                if (filled < samplesNeeded)
                {
                    Array.Clear(mixBuf, filled, samplesNeeded - filled);
                    decoderWake.Set();
                }

                // Exclusive mode: strict bit-perfect passthrough (no software volume or DSP).
                // Shared mode: apply loudness normalization + software volume.
                var span = mixBuf.AsSpan(0, samplesNeeded);
                if (!exclusive)
                    _normalizer.Process(span, channels, sampleRate, _normalize, _volume);

                // Write to WASAPI buffer
                hr = RenderClientGetBuffer(renderClient, framesToWrite, out nint outPtr);
                if (hr == AUDCLNT_E_BUFFER_TOO_LARGE) continue;
                if (hr != 0) throw new COMException($"IAudioRenderClient.GetBuffer failed (0x{hr:X8})", hr);

                PackOutputSamples(span, outPtr, encoding);
                hr = RenderClientReleaseBuffer(renderClient, framesToWrite, 0);
                if (hr != 0) throw new COMException($"IAudioRenderClient.ReleaseBuffer failed (0x{hr:X8})", hr);

                long advanceTicks = (long)framesToWrite * TimeSpan.TicksPerSecond / sampleRate;
                Interlocked.Add(ref _positionTicks, advanceTicks);
            }

            if (started && audioClient != 0) AudioClientStop(audioClient);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _buffering = false;
            _playing = false;
            if (!_stopRequested)
                Failed?.Invoke(ex.Message);
        }
        finally
        {
            // 1. Release WASAPI Exclusive hardware lock IMMEDIATELY before waiting on MF/network decoder teardown.
            _buffering = false;
            _activeWasapiEvent = 0;
            if (started && audioClient != 0)
            {
                try { AudioClientStop(audioClient); } catch { }
                started = false;
            }
            if (mmcssHandle != 0) { AvRevertMmThreadCharacteristics(mmcssHandle); mmcssHandle = 0; }
            if (renderClient != 0) { Marshal.Release(renderClient); renderClient = 0; }
            if (audioClient != 0) { Marshal.Release(audioClient); audioClient = 0; }
            if (device != 0) { Marshal.Release(device); device = 0; }
            if (enumerator != 0) { Marshal.Release(enumerator); enumerator = 0; }
            if (negotiatedFormatPtr != 0) { CoTaskMemFree(negotiatedFormatPtr); negotiatedFormatPtr = 0; }
            if (wasapiEvent != 0) { CloseHandle(wasapiEvent); wasapiEvent = 0; }
            try { _audioReleased.Set(); } catch { }

            // 2. Now safely stop & release the Media Foundation decoder thread.
            Volatile.Write(ref decoderStop, true);
            decoderWake?.Set();
            if (decoderThread is { IsAlive: true })
                decoderThread.Join(500);
            decoderWake?.Dispose();

            if (reader != 0) Marshal.Release(reader);
            if (mfInit) ReleaseMf();
            if (comInit) CoUninitialize();
        }
    }

    private (bool Applied, long TargetTicks) ApplyPendingSeek(nint reader, bool isInitial)
    {
        long seekTicks;
        lock (_seekGate)
        {
            seekTicks = _pendingSeekTicks;
            _pendingSeekTicks = -1;
        }
        if (seekTicks < 0) return (false, -1);

        if (!isInitial)
            ReaderFlush(reader, MF_SOURCE_READER_FIRST_AUDIO_STREAM);

        var pv = new PROPVARIANT { vt = 20 /* VT_I8 */, hVal = seekTicks };
        var guid = Guid.Empty;
        int hr = ReaderSetCurrentPosition(reader, ref guid, ref pv);
        if (hr < 0 && isInitial)
        {
            // Some MF HTTP/FLAC sources require priming one sample before SetCurrentPosition succeeds.
            if (ReaderReadSample(reader, MF_SOURCE_READER_FIRST_AUDIO_STREAM, 0, out _, out _, out _, out nint prime) == 0 && prime != 0)
                Marshal.Release(prime);
            ReaderFlush(reader, MF_SOURCE_READER_FIRST_AUDIO_STREAM);
            ReaderSetCurrentPosition(reader, ref guid, ref pv);
        }
        return (true, seekTicks);
    }

    private bool ReadNextPcmChunk(nint reader, int srcRate, int srcChannels, int dstRate, int dstChannels,
        Queue<float[]> queue, ref int queuedSamples, ref long skipUntilTicks, out bool endOfStream)
    {
        endOfStream = false;
        while (!_stopRequested)
        {
            int hr = ReaderReadSample(reader, MF_SOURCE_READER_FIRST_AUDIO_STREAM, 0, out _, out uint flags, out long sampleTs, out nint sample);
            if (hr != 0) throw new COMException($"音频解码失败 (0x{hr:X8})", hr);
            if ((flags & MF_SOURCE_READERF_ENDOFSTREAM) != 0)
            {
                if (sample != 0) Marshal.Release(sample);
                endOfStream = true;
                skipUntilTicks = 0;
                return false;
            }
            if (sample == 0) continue;

            // Fast-skip samples before the seek target (handles keyframe overshoot & non-seekable HTTP streams).
            if (skipUntilTicks > 0)
            {
                if (sampleTs >= 0 && sampleTs < skipUntilTicks - 2_500_000)
                {
                    Marshal.Release(sample);
                    continue;
                }
                skipUntilTicks = 0;
                if (sampleTs >= 0)
                    Interlocked.Exchange(ref _positionTicks, sampleTs);
            }

            try
            {
                hr = SampleConvertToContiguousBuffer(sample, out nint buffer);
                if (hr != 0 || buffer == 0) return true;
                try
                {
                    hr = BufferLock(buffer, out nint dataPtr, out _, out uint currentLen);
                    if (hr == 0 && dataPtr != 0 && currentLen >= 4)
                    {
                        int srcFloatCount = (int)(currentLen / 4);
                        var srcSpan = new ReadOnlySpan<float>((void*)dataPtr, srcFloatCount);
                        var chunk = ConvertAudioFormat(srcSpan, srcRate, srcChannels, dstRate, dstChannels);
                        if (chunk.Length > 0)
                        {
                            queue.Enqueue(chunk);
                            queuedSamples += chunk.Length;
                        }
                    }
                    if (hr == 0) BufferUnlock(buffer);
                }
                finally { Marshal.Release(buffer); }
            }
            finally { Marshal.Release(sample); }
            return true;
        }
        return false;
    }

    private static float[] ConvertAudioFormat(ReadOnlySpan<float> src, int srcRate, int srcCh, int dstRate, int dstCh)
    {
        int srcFrames = src.Length / Math.Max(1, srcCh);
        if (srcFrames <= 0) return [];

        if (srcRate == dstRate && srcCh == dstCh)
            return src.ToArray();

        int dstFrames = srcRate == dstRate
            ? srcFrames
            : Math.Max(1, (int)Math.Round(srcFrames * (double)dstRate / srcRate));
        var dst = new float[dstFrames * dstCh];
        double ratio = (double)srcFrames / dstFrames;

        for (int f = 0; f < dstFrames; f++)
        {
            double pos = srcRate == dstRate ? f : f * ratio;
            int i0 = Math.Min((int)pos, srcFrames - 1);
            int i1 = Math.Min(i0 + 1, srcFrames - 1);
            float frac = (float)(pos - i0);

            int s0 = i0 * srcCh;
            int s1 = i1 * srcCh;
            int d = f * dstCh;

            if (srcCh == 1)
            {
                float mono = src[s0] + (src[s1] - src[s0]) * frac;
                dst[d] = mono;
                if (dstCh >= 2) dst[d + 1] = mono;
            }
            else
            {
                // Preserve clean stereo L/R mapping (also maps stereo cleanly onto 5.1/7.1 Front L/R)
                float left = src[s0] + (src[s1] - src[s0]) * frac;
                float right = src[s0 + 1] + (src[s1 + 1] - src[s0 + 1]) * frac;
                dst[d] = left;
                if (dstCh >= 2) dst[d + 1] = right;
                int copyExtra = Math.Min(srcCh, dstCh);
                for (int c = 2; c < copyExtra; c++)
                    dst[d + c] = src[s0 + c] + (src[s1 + c] - src[s0 + c]) * frac;
            }
        }
        return dst;
    }

    private static (nint FormatPtr, int SampleRate, int Channels, OutputEncoding Encoding, int BytesPerSample)
        NegotiateExclusiveFormat(nint audioClient, int nativeRate, int nativeChannels)
    {
        // Try native sample rate with highest fidelity first:
        // PCM 32-bit -> PCM 24-in-32 -> PCM 24-bit -> Float32 -> PCM 16-bit
        (OutputEncoding Enc, int ContainerBits, int ValidBits)[] candidates =
        [
            (OutputEncoding.Pcm32, 32, 32),
            (OutputEncoding.Pcm32, 32, 24),
            (OutputEncoding.Pcm24, 24, 24),
            (OutputEncoding.Float32, 32, 32),
            (OutputEncoding.Pcm16, 16, 16)
        ];

        foreach (var (enc, containerBits, validBits) in candidates)
        {
            nint ptr = AllocWaveFormatExtensible(nativeRate, nativeChannels, containerBits, validBits, enc == OutputEncoding.Float32);
            int hr = AudioClientIsFormatSupported(audioClient, AUDCLNT_SHAREMODE_EXCLUSIVE, ptr, out nint closest);
            if (closest != 0) CoTaskMemFree(closest);
            if (hr == 0)
                return (ptr, nativeRate, nativeChannels, enc, containerBits / 8);
            CoTaskMemFree(ptr);
        }

        // Fallback: try device's default sample rate in Exclusive mode (e.g. DAC locked to 48kHz)
        int fallbackRate = 48000;
        if (AudioClientGetMixFormat(audioClient, out nint mixPtr) == 0 && mixPtr != 0)
        {
            var mix = ParseWaveFormat(mixPtr);
            fallbackRate = mix.SampleRate;
            CoTaskMemFree(mixPtr);
        }
        if (fallbackRate != nativeRate)
        {
            foreach (var (enc, containerBits, validBits) in candidates)
            {
                nint ptr = AllocWaveFormatExtensible(fallbackRate, nativeChannels, containerBits, validBits, enc == OutputEncoding.Float32);
                int hr = AudioClientIsFormatSupported(audioClient, AUDCLNT_SHAREMODE_EXCLUSIVE, ptr, out nint closest);
                if (closest != 0) CoTaskMemFree(closest);
                if (hr == 0)
                    return (ptr, fallbackRate, nativeChannels, enc, containerBits / 8);
                CoTaskMemFree(ptr);
            }
        }

        throw new InvalidOperationException("当前音频设备不支持独占直通模式");
    }

    private static void InitializeExclusiveClient(nint audioClient, nint formatPtr)
    {
        ThrowIfFailed(AudioClientGetDevicePeriod(audioClient, out long defaultPeriod, out _), "无法查询设备周期");
        long hnsDuration = Math.Max(defaultPeriod * 4, 400_000);
        var session = Guid.Empty;
        int hr = AudioClientInitialize(audioClient, AUDCLNT_SHAREMODE_EXCLUSIVE,
            AUDCLNT_STREAMFLAGS_EVENTCALLBACK, hnsDuration, hnsDuration, formatPtr, ref session);
        if (hr == AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED)
        {
            ThrowIfFailed(AudioClientGetBufferSize(audioClient, out uint alignedFrames), "无法获取对齐缓冲区大小");
            var wf = *(WAVEFORMATEX*)formatPtr;
            hnsDuration = (long)Math.Ceiling(10_000_000.0 * alignedFrames / wf.nSamplesPerSec);
            hr = AudioClientInitialize(audioClient, AUDCLNT_SHAREMODE_EXCLUSIVE,
                AUDCLNT_STREAMFLAGS_EVENTCALLBACK, hnsDuration, hnsDuration, formatPtr, ref session);
        }
        ThrowIfFailed(hr, "独占直通模式初始化失败（设备可能正被其他应用占用）");
    }

    private static void ConfigureReaderFloatOutput(nint reader)
    {
        ThrowIfFailed(MFCreateMediaType(out nint mediaType), "无法创建音频媒体类型");
        try
        {
            var major = MFMediaType_Audio;
            var sub = MFAudioFormat_Float;
            ThrowIfFailed(AttrSetGuid(mediaType, MF_MT_MAJOR_TYPE, ref major), "Set major type");
            ThrowIfFailed(AttrSetGuid(mediaType, MF_MT_SUBTYPE, ref sub), "Set float subtype");
            ThrowIfFailed(ReaderSetCurrentMediaType(reader, MF_SOURCE_READER_FIRST_AUDIO_STREAM, 0, mediaType),
                "无法配置 PCM 浮点解码输出");
        }
        finally { Marshal.Release(mediaType); }
    }

    private static void PackOutputSamples(ReadOnlySpan<float> src, nint dstPtr, OutputEncoding encoding)
    {
        switch (encoding)
        {
            case OutputEncoding.Float32:
                src.CopyTo(new Span<float>((void*)dstPtr, src.Length));
                break;
            case OutputEncoding.Pcm32:
            {
                int* dst = (int*)dstPtr;
                for (int i = 0; i < src.Length; i++)
                    dst[i] = (int)Math.Clamp(Math.Round(src[i] * 2147483647.0), int.MinValue, int.MaxValue);
                break;
            }
            case OutputEncoding.Pcm24:
            {
                byte* dst = (byte*)dstPtr;
                for (int i = 0; i < src.Length; i++)
                {
                    int v = (int)Math.Clamp(Math.Round(src[i] * 8388607.0), -8388608, 8388607);
                    dst[0] = (byte)(v & 0xFF);
                    dst[1] = (byte)((v >> 8) & 0xFF);
                    dst[2] = (byte)((v >> 16) & 0xFF);
                    dst += 3;
                }
                break;
            }
            case OutputEncoding.Pcm16:
            {
                short* dst = (short*)dstPtr;
                for (int i = 0; i < src.Length; i++)
                    dst[i] = (short)Math.Clamp(Math.Round(src[i] * 32767.0), short.MinValue, short.MaxValue);
                break;
            }
        }
    }

    private static (int SampleRate, int Channels, OutputEncoding Encoding, int BytesPerSample) ParseWaveFormat(nint ptr)
    {
        var wf = *(WAVEFORMATEX*)ptr;
        OutputEncoding enc = OutputEncoding.Float32;
        if (wf.wFormatTag == WAVE_FORMAT_IEEE_FLOAT)
            enc = OutputEncoding.Float32;
        else if (wf.wFormatTag == WAVE_FORMAT_PCM)
            enc = wf.wBitsPerSample == 16 ? OutputEncoding.Pcm16 : wf.wBitsPerSample == 24 ? OutputEncoding.Pcm24 : OutputEncoding.Pcm32;
        else if (wf.wFormatTag == WAVE_FORMAT_EXTENSIBLE && wf.cbSize >= 22)
        {
            var ext = *(WAVEFORMATEXTENSIBLE*)ptr;
            if (ext.SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT) enc = OutputEncoding.Float32;
            else enc = wf.wBitsPerSample == 16 ? OutputEncoding.Pcm16 : wf.wBitsPerSample == 24 ? OutputEncoding.Pcm24 : OutputEncoding.Pcm32;
        }
        return ((int)wf.nSamplesPerSec, wf.nChannels, enc, Math.Max(2, wf.wBitsPerSample / 8));
    }

    private static nint AllocWaveFormatExtensible(int sampleRate, int channels, int bitsPerSample, int validBitsPerSample, bool isFloat)
    {
        int size = sizeof(WAVEFORMATEXTENSIBLE);
        nint ptr = CoTaskMemAlloc((nuint)size);
        ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
        *(WAVEFORMATEXTENSIBLE*)ptr = new WAVEFORMATEXTENSIBLE
        {
            Format = new WAVEFORMATEX
            {
                wFormatTag = WAVE_FORMAT_EXTENSIBLE,
                nChannels = (ushort)channels,
                nSamplesPerSec = (uint)sampleRate,
                nAvgBytesPerSec = (uint)(sampleRate * blockAlign),
                nBlockAlign = blockAlign,
                wBitsPerSample = (ushort)bitsPerSample,
                cbSize = 22
            },
            wValidBitsPerSample = (ushort)validBitsPerSample,
            dwChannelMask = channels == 1 ? 0x4u : 0x3u,
            SubFormat = isFloat ? KSDATAFORMAT_SUBTYPE_IEEE_FLOAT : KSDATAFORMAT_SUBTYPE_PCM
        };
        return ptr;
    }

    internal static string? ExtractMmDeviceId(string? winrtDeviceId)
    {
        if (string.IsNullOrWhiteSpace(winrtDeviceId)) return null;
        if (winrtDeviceId.StartsWith("{", StringComparison.Ordinal)) return winrtDeviceId;
        const string marker = "MMDEVAPI#";
        int idx = winrtDeviceId.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        int start = idx + marker.Length;
        int end = winrtDeviceId.IndexOf('#', start);
        return end > start ? winrtDeviceId[start..end] : winrtDeviceId[start..];
    }

    private static void EnsureMfStarted()
    {
        lock (_mfGate)
        {
            if (_mfRefCount == 0)
                ThrowIfFailed(MFStartup(MF_VERSION, 0), "MFStartup 失败");
            _mfRefCount++;
        }
    }

    private static void ReleaseMf()
    {
        lock (_mfGate)
        {
            if (_mfRefCount <= 0) return;
            _mfRefCount--;
            if (_mfRefCount == 0) MFShutdown();
        }
    }

    private static void ThrowIfFailed(int hr, string message)
    {
        if (hr < 0) throw new COMException($"{message} (0x{hr:X8})", hr);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stopRequested = true;
        _playing = false;
        nint ev = _activeWasapiEvent;
        if (ev != 0) SetEvent(ev);
        try { _wakeEvent.Set(); } catch { }
        if (_thread is { IsAlive: true } t && t != Thread.CurrentThread)
        {
            // Wait for WASAPI hardware (IAudioClient) to be stopped & COM-released (usually < 5ms).
            try { _audioReleased.Wait(1500); } catch { }
            if (t.Join(150))
            {
                try { _wakeEvent.Dispose(); } catch { }
                try { _audioReleased.Dispose(); } catch { }
            }
        }
        else
        {
            try { _wakeEvent.Dispose(); } catch { }
            try { _audioReleased.Dispose(); } catch { }
        }
    }

    // --- COM VTable Helpers ---
    private static nint* Vtbl(nint obj) => *(nint**)obj;

    private static int EnumGetDefaultAudioEndpoint(nint e, int dataFlow, int role, out nint device)
    {
        nint d = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int, int, nint*, int>)Vtbl(e)[4])(e, dataFlow, role, &d);
        device = d;
        return hr;
    }

    private static int EnumGetDevice(nint e, string id, out nint device)
    {
        nint d = 0;
        fixed (char* pId = id)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, char*, nint*, int>)Vtbl(e)[5])(e, pId, &d);
            device = d;
            return hr;
        }
    }

    private static int DeviceActivate(nint dev, ref Guid iid, uint clsCtx, nint pParams, out nint iface)
    {
        nint p = 0;
        fixed (Guid* g = &iid)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, nint*, int>)Vtbl(dev)[3])(dev, g, clsCtx, pParams, &p);
            iface = p;
            return hr;
        }
    }

    private static int AudioClientInitialize(nint c, int shareMode, uint flags, long dur, long period, nint fmt, ref Guid session)
    {
        fixed (Guid* g = &session)
            return ((delegate* unmanaged[Stdcall]<nint, int, uint, long, long, nint, Guid*, int>)Vtbl(c)[3])(c, shareMode, flags, dur, period, fmt, g);
    }

    private static int AudioClientGetBufferSize(nint c, out uint frames)
    {
        uint f = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Vtbl(c)[4])(c, &f);
        frames = f;
        return hr;
    }

    private static int AudioClientGetCurrentPadding(nint c, out uint padding)
    {
        uint p = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Vtbl(c)[6])(c, &p);
        padding = p;
        return hr;
    }

    private static int AudioClientIsFormatSupported(nint c, int shareMode, nint fmt, out nint closest)
    {
        nint p = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int, nint, nint*, int>)Vtbl(c)[7])(c, shareMode, fmt, &p);
        closest = p;
        return hr;
    }

    private static int AudioClientGetMixFormat(nint c, out nint fmt)
    {
        nint p = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(c)[8])(c, &p);
        fmt = p;
        return hr;
    }

    private static int AudioClientGetDevicePeriod(nint c, out long defPeriod, out long minPeriod)
    {
        long d = 0, m = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, long*, long*, int>)Vtbl(c)[9])(c, &d, &m);
        defPeriod = d;
        minPeriod = m;
        return hr;
    }

    private static int AudioClientStart(nint c) => ((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(c)[10])(c);
    private static int AudioClientStop(nint c) => ((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(c)[11])(c);
    private static int AudioClientReset(nint c) => ((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(c)[12])(c);
    private static int AudioClientSetEventHandle(nint c, nint h) => ((delegate* unmanaged[Stdcall]<nint, nint, int>)Vtbl(c)[13])(c, h);

    private static int AudioClientGetService(nint c, ref Guid iid, out nint ppv)
    {
        nint p = 0;
        fixed (Guid* g = &iid)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Vtbl(c)[14])(c, g, &p);
            ppv = p;
            return hr;
        }
    }

    private static int RenderClientGetBuffer(nint r, uint frames, out nint data)
    {
        nint p = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtbl(r)[3])(r, frames, &p);
        data = p;
        return hr;
    }

    private static int RenderClientReleaseBuffer(nint r, uint frames, uint flags) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Vtbl(r)[4])(r, frames, flags);

    private static int ReaderSetStreamSelection(nint r, uint idx, int selected) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, int, int>)Vtbl(r)[4])(r, idx, selected);

    private static int ReaderGetNativeMediaType(nint r, uint idx, uint typeIdx, out nint mediaType)
    {
        nint p = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, int>)Vtbl(r)[5])(r, idx, typeIdx, &p);
        mediaType = p;
        return hr;
    }

    private static int ReaderGetCurrentMediaType(nint r, uint idx, out nint mediaType)
    {
        nint p = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtbl(r)[6])(r, idx, &p);
        mediaType = p;
        return hr;
    }

    private static int ReaderSetCurrentMediaType(nint r, uint idx, nint reserved, nint mediaType) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, nint, nint, int>)Vtbl(r)[7])(r, idx, reserved, mediaType);

    private static int ReaderSetCurrentPosition(nint r, ref Guid fmt, ref PROPVARIANT pos)
    {
        fixed (Guid* g = &fmt)
        fixed (PROPVARIANT* p = &pos)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, PROPVARIANT*, int>)Vtbl(r)[8])(r, g, p);
    }

    private static int ReaderReadSample(nint r, uint idx, uint ctrl, out uint actualIdx, out uint flags, out long ts, out nint sample)
    {
        uint ai = 0, fl = 0;
        long t = 0;
        nint s = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint*, uint*, long*, nint*, int>)Vtbl(r)[9])(r, idx, ctrl, &ai, &fl, &t, &s);
        actualIdx = ai;
        flags = fl;
        ts = t;
        sample = s;
        return hr;
    }

    private static int ReaderFlush(nint r, uint idx) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, int>)Vtbl(r)[10])(r, idx);

    private static int ReaderGetPresentationAttribute(nint r, uint idx, Guid attr, out PROPVARIANT val)
    {
        PROPVARIANT pv = default;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, Guid*, PROPVARIANT*, int>)Vtbl(r)[12])(r, idx, &attr, &pv);
        val = pv;
        return hr;
    }

    private static int AttrGetUInt32(nint a, Guid key, out uint val)
    {
        uint v = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, uint*, int>)Vtbl(a)[7])(a, &key, &v);
        val = v;
        return hr;
    }

    private static int AttrSetUInt32(nint a, Guid key, uint val) =>
        ((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int>)Vtbl(a)[21])(a, &key, val);

    private static int AttrSetGuid(nint a, Guid key, ref Guid val)
    {
        fixed (Guid* g = &val)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Vtbl(a)[24])(a, &key, g);
    }

    private static int SampleConvertToContiguousBuffer(nint s, out nint buf)
    {
        nint b = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtbl(s)[41])(s, &b);
        buf = b;
        return hr;
    }

    private static int BufferLock(nint b, out nint data, out uint maxLen, out uint curLen)
    {
        nint p = 0;
        uint mx = 0, cu = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, int>)Vtbl(b)[3])(b, &p, &mx, &cu);
        data = p;
        maxLen = mx;
        curLen = cu;
        return hr;
    }

    private static int BufferUnlock(nint b) => ((delegate* unmanaged[Stdcall]<nint, int>)Vtbl(b)[4])(b);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEXTENSIBLE
    {
        public WAVEFORMATEX Format;
        public ushort wValidBitsPerSample;
        public uint dwChannelMask;
        public Guid SubFormat;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PROPVARIANT
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public long hVal;
        [FieldOffset(8)] public ulong uhVal;
    }

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(ref Guid rclsid, nint pUnkOuter, uint dwClsContext, ref Guid riid, out nint ppv);
    [DllImport("ole32.dll")] private static extern nint CoTaskMemAlloc(nuint cb);
    [DllImport("ole32.dll")] private static extern void CoTaskMemFree(nint pv);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PROPVARIANT pvar);
    [DllImport("mfplat.dll")] private static extern int MFStartup(uint version, uint dwFlags);
    [DllImport("mfplat.dll")] private static extern int MFShutdown();
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out nint ppMFType);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] private static extern int MFCreateSourceReaderFromURL(string pwszURL, nint pAttributes, out nint ppSourceReader);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateEventW(nint lpEventAttributes, int bManualReset, int bInitialState, nint lpName);
    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetEvent(nint hEvent);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);
    [DllImport("kernel32.dll")] private static extern int CloseHandle(nint hObject);
    [DllImport("avrt.dll", CharSet = CharSet.Unicode)] private static extern nint AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);
    [DllImport("avrt.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AvRevertMmThreadCharacteristics(nint avrtHandle);
}
