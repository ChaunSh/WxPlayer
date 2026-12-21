using System.Buffers;
using System.Runtime.InteropServices;

namespace NewPlayer.Services;

/// <summary>
/// Native Windows Media Foundation (IMFSourceReader) + WASAPI (IAudioClient) playback engine.
/// Supports native-rate exclusive output and shared output with fixed per-stream gain.
/// </summary>
internal sealed unsafe class WasapiAudioEngine : IDisposable
{
    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const int AUDCLNT_SHAREMODE_EXCLUSIVE = 1;
    private const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    private const int AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED = unchecked((int)0x88890019);
    private const int AUDCLNT_E_BUFFER_TOO_LARGE = unchecked((int)0x88890006);
    private const int AUDCLNT_E_DEVICE_INVALIDATED = unchecked((int)0x88890004);
    private const int AUDCLNT_E_BUFFER_ERROR = unchecked((int)0x88890018);
    private const uint WAIT_OBJECT_0 = 0;
    private const uint WAIT_TIMEOUT = 258;
    private const int DecodeStallTimeoutMs = 15_000;
    private const uint MF_SOURCE_READER_FIRST_AUDIO_STREAM = 0xFFFFFFFD;
    private const uint MF_SOURCE_READER_ALL_STREAMS = 0xFFFFFFFE;
    private const uint MF_SOURCE_READER_MEDIASOURCE = 0xFFFFFFFF;
    private const uint MF_SOURCE_READERF_ERROR = 0x01;
    private const uint MF_SOURCE_READERF_ENDOFSTREAM = 0x02;
    private const uint MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED = 0x20;
    private const uint MF_VERSION = 0x00020070;
    private const uint CLSCTX_ALL = 23;
    private const ushort WAVE_FORMAT_PCM = 1;
    private const ushort WAVE_FORMAT_IEEE_FLOAT = 3;
    private const ushort WAVE_FORMAT_EXTENSIBLE = 0xFFFE;

    private static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IMMDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IID_IAudioClient2 = new("726778CD-F60A-4eda-82DE-E47610CD78AA");
    private static readonly Guid IID_IAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

    private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    private static readonly Guid MF_MT_AUDIO_CHANNEL_MASK = new("55fb5765-644a-4caf-8479-938983bb1588");
    private static readonly Guid MF_PD_DURATION = new("6c990d33-bb8e-477a-8598-0d5d96fcd88a");
    private static readonly Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFAudioFormat_Float = new("00000003-0000-0010-8000-00aa00389b71");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_PCM = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00aa00389b71");

    private enum OutputEncoding { Float32, Pcm32, Pcm24In32, Pcm24, Pcm16 }

    private readonly struct PcmChunk(float[] buffer, int length)
    {
        public readonly float[]? Buffer = buffer;
        public readonly int Length = length;

        public void Return()
        {
            if (Buffer is not null)
                ArrayPool<float>.Shared.Return(Buffer);
        }
    }

    private static void ReturnAll(Queue<PcmChunk> queue)
    {
        while (queue.Count > 0)
            queue.Dequeue().Return();
    }

    private static int _mfRefCount;
    private static readonly object _mfGate = new();

    private readonly object _queueGate = new();
    private int _seekVersion;
    private bool _holdingOutput;
    private nint _activeWasapiEvent;
    private volatile bool _stopRequested;
    private volatile bool _playing;
    private volatile bool _buffering;
    private volatile float _volume = 0.75f;
    private long _durationTicks;
    private long _positionTicks;
    private long _pendingSeekTicks = -1;
    // Decoder-thread state. One source frame spans dstRate phase units.
    private long _nextFramePhase;
    private float[]? _previousFrame;
    private volatile bool _disposed;

    public bool IsPlaying => IsReady && _playing;
    public bool IsBuffering => _buffering && !_disposed;
    public bool IsExclusive { get; private set; }
    public int OutputSampleRate { get; private set; }
    public int OutputChannels { get; private set; }
    public bool IsReady => _ready && !_disposed;
    private volatile bool _ready;
    public int OutputBitsPerSample { get; private set; }
    public TimeSpan Duration => TimeSpan.FromTicks(Interlocked.Read(ref _durationTicks));
    public TimeSpan Position => TimeSpan.FromTicks(Interlocked.Read(ref _positionTicks));

    public float Volume
    {
        get => _volume;
        set => _volume = Math.Clamp(value, 0f, 1f);
    }

    public event Action? Ended;
    public event Action<string>? Failed;
    public event Action<bool>? StateChanged;
    public event Action<bool>? BufferingChanged;
    public event Action? SeekCompleted;

    public void Start(string uriOrPath, string? deviceId, bool exclusive, float trackGain,
        float volume, TimeSpan? resumePosition, int bufferSeconds, bool startPlaying)
    {
        IsExclusive = exclusive;
        _volume = Math.Clamp(volume, 0f, 1f);
        if (resumePosition is { Ticks: > 0 } pos)
        {
            Interlocked.Exchange(ref _positionTicks, pos.Ticks);
            _pendingSeekTicks = pos.Ticks;
        }
        _playing = startPlaying;
        _buffering = startPlaying;
        if (_buffering) BufferingChanged?.Invoke(true);

        var thread = new Thread(() => RunLoop(uriOrPath, deviceId, exclusive, trackGain, bufferSeconds))
        {
            IsBackground = true,
            Name = exclusive ? "WxPlayer-WASAPI-Exclusive" : "WxPlayer-WASAPI-Shared",
            Priority = exclusive ? ThreadPriority.Highest : ThreadPriority.AboveNormal
        };
        thread.Start();
    }

    public void Play()
    {
        if (_disposed || _playing) return;
        _playing = true;
        lock (_queueGate) Monitor.PulseAll(_queueGate);
        StateChanged?.Invoke(true);
    }

    public void Pause()
    {
        if (_disposed || !_playing) return;
        _playing = false;
        lock (_queueGate) Monitor.PulseAll(_queueGate);
        StateChanged?.Invoke(false);
    }

    public void Seek(TimeSpan position)
    {
        if (_disposed) return;
        long target = Math.Max(0, position.Ticks);
        long dur = Interlocked.Read(ref _durationTicks);
        if (dur > 0 && target > dur) target = dur;
        lock (_queueGate)
        {
            _pendingSeekTicks = target;
            _seekVersion++;
            Interlocked.Exchange(ref _positionTicks, target);
            Monitor.PulseAll(_queueGate);
        }
    }

    private void RunLoop(string uriOrPath, string? deviceId, bool exclusive, float trackGain, int bufferSeconds)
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
        bool decoderStop = false;
        bool started = false;
        var queueGate = _queueGate;
        var pcmQueue = new Queue<PcmChunk>();
        PcmChunk currentChunk = default;

        try
        {
            int hr = CoInitializeEx(0, 0); // COINIT_MULTITHREADED
            comInit = hr is 0 or 1;
            EnsureMfStarted();
            mfInit = true;
            if (_stopRequested) return;

            // 1. Open a local preload or HTTP/HTTPS stream via Media Foundation.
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

            var (readerRate, readerChannels, channelMask) = ReadDecodedFormat(reader);

            // 2. Open WASAPI output device
            var clsid = CLSID_MMDeviceEnumerator;
            var iidEnum = IID_IMMDeviceEnumerator;
            ThrowIfFailed(CoCreateInstance(ref clsid, 0, CLSCTX_ALL, ref iidEnum, out enumerator), "无法初始化音频设备枚举器");

            string? mmId = ExtractMmDeviceId(deviceId);
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                if (string.IsNullOrWhiteSpace(mmId)) throw new InvalidOperationException("无法识别所选音频设备");
                ThrowIfFailed(EnumGetDevice(enumerator, mmId, out device), "所选音频设备不可用");
            }
            else
                ThrowIfFailed(EnumGetDefaultAudioEndpoint(enumerator, 0, 1, out device), "无法获取默认音频输出设备");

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
                // Request RAW stream mode via IAudioClient2 (bypasses system/driver APO effects when supported)
                TryEnableRawStreamProperties(audioClient);
                (negotiatedFormatPtr, sampleRate, channels, encoding, bytesPerSample) =
                    NegotiateExclusiveFormat(audioClient, readerRate, readerChannels, channelMask);
            }
            else
            {
                ThrowIfFailed(AudioClientGetMixFormat(audioClient, out negotiatedFormatPtr), "无法读取设备混音格式");
                (sampleRate, channels, encoding, bytesPerSample) = ParseWaveFormat(negotiatedFormatPtr);
            }

            OutputSampleRate = sampleRate;
            OutputBitsPerSample = encoding == OutputEncoding.Pcm24In32 ? 24 : bytesPerSample * 8;
            OutputChannels = channels;

            // Finish network reads before taking exclusive ownership of the device.
            long skipUntilTicks = ApplyPendingSeek(reader, isInitial: true, out int renderVersion);
            int readyVersion = renderVersion;
            if (renderVersion != 0) SeekCompleted?.Invoke();
            if (skipUntilTicks < 0) skipUntilTicks = 0;
            int queuedSamples = 0;
            bool isRemote = uriOrPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                            uriOrPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            int targetPrebufferSamples = isRemote && bufferSeconds > 0
                ? sampleRate * channels * Math.Clamp(bufferSeconds, 0, 10)
                : sampleRate * channels / 4; // 250ms local pre-fill
            // Limit the PCM queue target for high-rate multichannel outputs.
            // A complete decoder packet can extend beyond the target.
            const int pcmBudget = 32 * 1024 * 1024 / sizeof(float);
            targetPrebufferSamples = Math.Min(targetPrebufferSamples, pcmBudget);
            int maxBufferedSamples = Math.Min(pcmBudget,
                Math.Max(targetPrebufferSamples, sampleRate * channels * (isRemote ? 3 : 1)));
            int refillAt = maxBufferedSamples - sampleRate * channels / 4;
            bool endOfStream = false;
            string? decodeError = null;

            while (!_stopRequested && !endOfStream && queuedSamples < targetPrebufferSamples &&
                   Volatile.Read(ref _seekVersion) == renderVersion)
            {
                if (!ReadNextPcmChunk(reader, readerRate, readerChannels, channelMask, sampleRate, channels, pcmQueue, ref queuedSamples, ref skipUntilTicks, out endOfStream))
                    break;
            }

            lock (queueGate)
            {
                if (_stopRequested) return;
                if (endOfStream && queuedSamples == 0 && renderVersion == _seekVersion && _positionTicks == 0)
                    throw new InvalidOperationException("音频流未包含可播放的采样数据");
                _holdingOutput = true;
            }
            if (exclusive)
            {
                InitializeExclusiveClient(device, ref audioClient, negotiatedFormatPtr);
                uint taskIndex = 0;
                mmcssHandle = AvSetMmThreadCharacteristicsW("Pro Audio", ref taskIndex);
            }
            else
            {
                var session = Guid.Empty;
                ThrowIfFailed(AudioClientInitialize(audioClient, AUDCLNT_SHAREMODE_SHARED,
                    AUDCLNT_STREAMFLAGS_EVENTCALLBACK, 1_000_000, 0, negotiatedFormatPtr, ref session),
                    "无法初始化共享音频模式");
            }

            wasapiEvent = CreateEventW(0, 0, 0, 0);
            if (wasapiEvent == 0) throw new InvalidOperationException("无法创建音频输出事件");
            lock (queueGate) _activeWasapiEvent = wasapiEvent;
            ThrowIfFailed(AudioClientSetEventHandle(audioClient, wasapiEvent), "无法绑定音频事件句柄");
            ThrowIfFailed(AudioClientGetBufferSize(audioClient, out uint bufferFrames), "无法读取音频缓冲区大小");
            if (bufferFrames == 0 || bufferFrames > sampleRate * 2)
                throw new InvalidOperationException("设备缓冲区大小无效");
            var iidRender = IID_IAudioRenderClient;
            ThrowIfFailed(AudioClientGetService(audioClient, ref iidRender, out renderClient), "无法获取音频渲染接口");

            if (_stopRequested) return;

            // Dedicated background decoder thread so real-time WASAPI Exclusive DMA writes NEVER block on MF/HTTP/disk I/O.
            nint readerForDecoder = reader;
            long decoderSkipUntil = skipUntilTicks;
            var decoderThread = new Thread(() =>
            {
                bool dCom = CoInitializeEx(0, 0) is 0 or 1;
                var localQ = new Queue<PcmChunk>(2);
                try
                {
                    while (!Volatile.Read(ref decoderStop) && !_stopRequested)
                    {
                        long seekTarget = ApplyPendingSeek(readerForDecoder, isInitial: false, out int decodedVersion);
                        lock (queueGate)
                        {
                            if (decoderStop || _stopRequested) break;
                            if (seekTarget >= 0)
                            {
                                decoderSkipUntil = seekTarget;
                                ReturnAll(pcmQueue);
                                queuedSamples = 0;
                                endOfStream = false;
                                readyVersion = decodedVersion;
                                Monitor.PulseAll(queueGate);
                            }
                            if (_pendingSeekTicks >= 0) continue;
                            if (endOfStream || queuedSamples >= maxBufferedSamples)
                            {
                                Monitor.Wait(queueGate);
                                continue;
                            }
                        }
                        if (seekTarget >= 0) SeekCompleted?.Invoke();

                        localQ.Clear();
                        int localCount = 0;
                        bool localEos;
                        if (!ReadNextPcmChunk(readerForDecoder, readerRate, readerChannels, channelMask, sampleRate, channels, localQ, ref localCount, ref decoderSkipUntil, out localEos))
                        {
                            ReturnAll(localQ);
                            lock (queueGate) endOfStream = true;
                            continue;
                        }
                        lock (queueGate)
                        {
                            if (Volatile.Read(ref decoderStop) || _stopRequested) break;
                            while (localQ.Count > 0) pcmQueue.Enqueue(localQ.Dequeue());
                            queuedSamples += localCount;
                            if (localEos) endOfStream = true;
                        }
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    if (!_stopRequested && !Volatile.Read(ref decoderStop))
                    {
                        Volatile.Write(ref decodeError, ex.Message);
                        lock (queueGate) Monitor.PulseAll(queueGate);
                    }
                }
                finally
                {
                    ReturnAll(localQ);
                    Marshal.Release(readerForDecoder);
                    ReleaseMf();
                    if (dCom) CoUninitialize();
                }
            })
            {
                IsBackground = true,
                Name = "WxPlayer-MF-Decoder",
                Priority = ThreadPriority.Normal
            };
            decoderThread.Start();
            // The decoder is the sole remaining user of the reader. A slow ReadSample
            // can finish safely after output has been released, without holding up the render thread.
            reader = 0;
            mfInit = false;

            PrimeOutput(renderClient, bufferFrames);
            if (_stopRequested) return;
            if (_playing)
            {
                ThrowIfFailed(AudioClientStart(audioClient), "无法启动音频输出");
                started = true;
            }
            _ready = true;
            if (_buffering)
            {
                _buffering = false;
                BufferingChanged?.Invoke(false);
            }
            StateChanged?.Invoke(_playing);

            float[] mixBuf = new float[Math.Max(1024, (int)bufferFrames * channels)];
            int currentOffset = 0;
            int timeouts = 0, transientErrors = 0;
            long tickRemainder = 0;
            long? starvedSince = null;
            bool draining = false;

            // 7. Main real-time event-driven render loop (zero I/O on this thread)
            while (!_stopRequested)
            {
                if (Volatile.Read(ref decodeError) is { } error)
                    throw new InvalidOperationException(error);

                // A decoder may finish seeking before the render thread even wakes up.
                // Match generations, not a transient flag, to flush both buffers exactly once.
                int requested = Volatile.Read(ref _seekVersion);
                if (requested != renderVersion)
                {
                    if (started) ThrowIfFailed(AudioClientStop(audioClient), "无法暂停音频输出");
                    started = false;
                    ThrowIfFailed(AudioClientReset(audioClient), "无法清空音频输出缓存");
                    currentChunk.Return();
                    currentChunk = default;
                    currentOffset = 0;
                    tickRemainder = 0;
                    starvedSince = null;
                    draining = false;
                    lock (queueGate)
                    {
                        while (!_stopRequested && decodeError is null && readyVersion != _seekVersion)
                        {
                            if (!Monitor.Wait(queueGate, DecodeStallTimeoutMs) && readyVersion != _seekVersion)
                                throw new TimeoutException("跳转时音频流长时间无响应");
                        }
                        renderVersion = readyVersion;
                    }
                    if (!_stopRequested && decodeError is null) PrimeOutput(renderClient, bufferFrames);
                    continue;
                }

                if (!_playing)
                {
                    starvedSince = null;
                    if (started) ThrowIfFailed(AudioClientStop(audioClient), "无法暂停音频输出");
                    started = false;
                    lock (queueGate)
                    {
                        while (!_stopRequested && !_playing && decodeError is null && renderVersion == _seekVersion)
                            Monitor.Wait(queueGate);
                    }
                    continue;
                }

                if (!started)
                {
                    ThrowIfFailed(AudioClientStart(audioClient), "无法恢复音频输出");
                    started = true;
                    timeouts = 0;
                }

                uint waitRes = WaitForSingleObject(wasapiEvent, 100);
                if (_stopRequested || !_playing || renderVersion != Volatile.Read(ref _seekVersion)) continue;
                if (waitRes != WAIT_OBJECT_0)
                {
                    if (waitRes == WAIT_TIMEOUT && ++timeouts < 20) continue;
                    throw new InvalidOperationException("音频设备长时间无响应或已断开");
                }
                timeouts = 0;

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
                    ThrowIfFailed(padHr, "无法查询音频缓冲区");
                    framesToWrite = bufferFrames > padding ? bufferFrames - padding : 0;
                }
                if (framesToWrite == 0) continue;

                bool exhausted;
                lock (queueGate)
                {
                    if (renderVersion != _seekVersion) continue;
                    exhausted = endOfStream && pcmQueue.Count == 0 && currentOffset >= currentChunk.Length;
                }
                if (exhausted)
                {
                    // The exclusive event hands us the other buffer. The last one
                    // is still audible until the next event. Shared mode exposes padding.
                    if (!exclusive && framesToWrite != bufferFrames) continue;
                    if (!exclusive || draining)
                    {
                        _playing = false;
                        _ready = false;
                        Ended?.Invoke();
                        return;
                    }
                }

                // Reserve space first. If a driver rejects this packet, none of
                // the decoded samples or the media clock have been consumed.
                hr = RenderClientGetBuffer(renderClient, framesToWrite, out nint outPtr);
                if ((hr is AUDCLNT_E_BUFFER_TOO_LARGE or AUDCLNT_E_BUFFER_ERROR) && ++transientErrors < 5) continue;
                ThrowIfFailed(hr, "无法取得音频输出缓冲区");
                transientErrors = 0;
                int samplesNeeded = (int)framesToWrite * channels;
                int filled = 0;
                bool silent = true;
                try
                {
                    while (filled < samplesNeeded && !exhausted)
                    {
                        if (currentChunk.Buffer is null || currentOffset >= currentChunk.Length)
                        {
                            currentChunk.Return();
                            currentChunk = default;
                            currentOffset = 0;
                            lock (queueGate)
                            {
                                if (pcmQueue.Count == 0 || renderVersion != _seekVersion) break;
                                currentChunk = pcmQueue.Dequeue();
                                int before = queuedSamples;
                                queuedSamples -= currentChunk.Length;
                                if (before > refillAt && queuedSamples <= refillAt)
                                    Monitor.PulseAll(queueGate);
                            }
                        }
                        int take = Math.Min(samplesNeeded - filled, currentChunk.Length - currentOffset);
                        Array.Copy(currentChunk.Buffer!, currentOffset, mixBuf, filled, take);
                        filled += take;
                        currentOffset += take;
                    }
                    if (filled > 0 && renderVersion == Volatile.Read(ref _seekVersion) && !_stopRequested)
                    {
                        var span = mixBuf.AsSpan(0, samplesNeeded);
                        span[filled..].Clear();
                        if (!exclusive)
                        {
                            float scale = _volume * trackGain;
                            if (scale != 1f)
                                for (int i = 0; i < filled; i++) span[i] *= scale;
                        }
                        PackOutputSamples(span, outPtr, encoding);
                        silent = false;
                    }
                }
                finally
                {
                    ThrowIfFailed(RenderClientReleaseBuffer(renderClient, framesToWrite, silent ? 2u : 0u),
                        "无法提交音频输出缓冲区");
                }
                draining = exhausted;
                if (silent)
                {
                    if (!exhausted && _playing && renderVersion == Volatile.Read(ref _seekVersion))
                    {
                        // Hardware events still arrive when the HTTP decoder is blocked.
                        // Do not keep sending silence to an exclusive device indefinitely.
                        long now = Environment.TickCount64;
                        starvedSince ??= now;
                        long elapsed = now - starvedSince.Value;
                        if (elapsed >= DecodeStallTimeoutMs)
                            throw new TimeoutException("音频流缓冲超时");
                        if (!_buffering && elapsed >= 300)
                        {
                            _buffering = true;
                            BufferingChanged?.Invoke(true);
                        }
                    }
                    continue;
                }
                starvedSince = null;
                if (_buffering)
                {
                    _buffering = false;
                    BufferingChanged?.Invoke(false);
                }
                lock (queueGate)
                {
                    if (renderVersion != _seekVersion) continue;
                    long ticks = tickRemainder + (long)(filled / channels) * TimeSpan.TicksPerSecond;
                    Interlocked.Add(ref _positionTicks, ticks / sampleRate);
                    tickRemainder = ticks % sampleRate;
                }
            }

        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _ready = false;
            _buffering = false;
            _playing = false;
            if (!_stopRequested)
                Failed?.Invoke(ex.Message);
        }
        finally
        {
            // Release the device before tearing down a potentially slow network reader.
            _stopRequested = true;
            _buffering = false;
            _ready = false;
            lock (queueGate) _activeWasapiEvent = 0;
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
            lock (queueGate)
            {
                _holdingOutput = false;
                Monitor.PulseAll(queueGate);
            }

            // Wake a parked decoder and prevent any in-flight read from refilling the queue.
            currentChunk.Return();
            currentChunk = default;
            lock (queueGate)
            {
                Volatile.Write(ref decoderStop, true);
                ReturnAll(pcmQueue);
                Monitor.Pulse(queueGate);
            }

            if (reader != 0) Marshal.Release(reader);
            if (mfInit) ReleaseMf();
            if (comInit) CoUninitialize();
        }
    }

    private static void PrimeOutput(nint renderClient, uint frames)
    {
        ThrowIfFailed(RenderClientGetBuffer(renderClient, frames, out _), "无法预填音频输出缓冲区");
        ThrowIfFailed(RenderClientReleaseBuffer(renderClient, frames, 2), "无法提交音频预填缓冲区");
    }

    private long ApplyPendingSeek(nint reader, bool isInitial, out int version)
    {
        long seekTicks;
        lock (_queueGate)
        {
            version = _seekVersion;
            seekTicks = _pendingSeekTicks;
            _pendingSeekTicks = -1;
        }
        if (seekTicks < 0) return -1;
        if (!isInitial)
            ThrowIfFailed(ReaderFlush(reader, MF_SOURCE_READER_FIRST_AUDIO_STREAM), "无法清空解码缓存");

        var pv = new PROPVARIANT { vt = 20 /* VT_I8 */, hVal = seekTicks };
        var guid = Guid.Empty;
        int hr = ReaderSetCurrentPosition(reader, ref guid, ref pv);
        if (hr < 0 && isInitial)
        {
            // Some MF HTTP/FLAC sources require priming one sample before SetCurrentPosition succeeds.
            if (ReaderReadSample(reader, MF_SOURCE_READER_FIRST_AUDIO_STREAM, 0, out _, out _, out _, out nint prime) == 0 && prime != 0)
                Marshal.Release(prime);
            ReaderFlush(reader, MF_SOURCE_READER_FIRST_AUDIO_STREAM);
            hr = ReaderSetCurrentPosition(reader, ref guid, ref pv);
        }
        ThrowIfFailed(hr, "音频流无法跳转到指定位置");
        _nextFramePhase = 0;
        return seekTicks;
    }

    private static void CheckDecodedSample(nint reader, int hr, uint flags, int rate, int channels, uint mask)
    {
        ThrowIfFailed(hr, "音频解码失败");
        if ((flags & MF_SOURCE_READERF_ERROR) != 0)
            throw new InvalidOperationException("音频解码器报告错误");
        if ((flags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED) != 0 &&
            ReadDecodedFormat(reader) != (rate, channels, mask))
            throw new InvalidOperationException("解码时音频格式发生变化，需要重新打开输出");
    }

    // On success the caller owns the lock and must unlock it before releasing the COM buffer.
    private static ReadOnlySpan<float> LockFloatSamples(nint buffer, int channels)
    {
        ThrowIfFailed(BufferLock(buffer, out nint data, out uint capacity, out uint length), "无法锁定解码样本");
        if (length == 0) return default;
        if (data == 0 || length > capacity || length > int.MaxValue || length % (4 * channels) != 0)
        {
            BufferUnlock(buffer);
            throw new InvalidOperationException("解码样本长度无效");
        }
        return new ReadOnlySpan<float>((void*)data, (int)length / 4);
    }

    private bool ReadNextPcmChunk(nint reader, int srcRate, int srcChannels, uint srcMask, int dstRate, int dstChannels,
        Queue<PcmChunk> queue, ref int queuedSamples, ref long skipUntilTicks, out bool endOfStream)
    {
        endOfStream = false;
        while (!_stopRequested)
        {
            int hr = ReaderReadSample(reader, MF_SOURCE_READER_FIRST_AUDIO_STREAM, 0, out _, out uint flags, out long sampleTs, out nint sample);
            try
            {
                CheckDecodedSample(reader, hr, flags, srcRate, srcChannels, srcMask);
                endOfStream = (flags & MF_SOURCE_READERF_ENDOFSTREAM) != 0;
                if (sample == 0)
                {
                    if (endOfStream) return false;
                    continue;
                }
                ThrowIfFailed(SampleConvertToContiguousBuffer(sample, out nint buffer), "无法读取解码样本");
                try
                {
                    var samples = LockFloatSamples(buffer, srcChannels);
                    try
                    {
                        if (samples.IsEmpty) return true;
                        // Trim to the requested frame, not a quarter second before it.
                        if (skipUntilTicks > 0 && sampleTs < skipUntilTicks)
                        {
                            double skipFrames = Math.Ceiling((skipUntilTicks - (double)sampleTs) * srcRate / TimeSpan.TicksPerSecond);
                            if (skipFrames >= samples.Length / srcChannels) return true;
                            samples = samples[((int)skipFrames * srcChannels)..];
                        }
                        skipUntilTicks = 0;
                        var chunk = ConvertAudioFormat(samples, srcRate, srcChannels, dstRate, dstChannels);
                        if (chunk.Length > 0)
                        {
                            queue.Enqueue(chunk);
                            queuedSamples += chunk.Length;
                        }
                    }
                    finally { BufferUnlock(buffer); }
                }
                finally { Marshal.Release(buffer); }
            }
            finally { if (sample != 0) Marshal.Release(sample); }
            return true;
        }
        return false;
    }

    private PcmChunk ConvertAudioFormat(ReadOnlySpan<float> src, int srcRate, int srcCh, int dstRate, int dstCh)
    {
        int srcFrames = src.Length / Math.Max(1, srcCh);
        if (srcFrames <= 0) return default;

        if (srcRate == dstRate && srcCh == dstCh)
        {
            var copy = ArrayPool<float>.Shared.Rent(src.Length);
            src.CopyTo(copy);
            return new PcmChunk(copy, src.Length);
        }

        // Rounding each MF sample independently causes clock drift. Keep an exact
        // fractional position and interpolate across packet boundaries. A negative
        // phase refers to the final frame retained from the preceding packet.
        long phase = _nextFramePhase;
        long last = (long)(srcFrames - 1) * dstRate;
        int dstFrames = phase > last ? 0 : checked((int)((last - phase) / srcRate + 1));
        int dstLength = checked(dstFrames * dstCh);
        float[] dst = dstLength == 0 ? [] : ArrayPool<float>.Shared.Rent(dstLength);
        int mapped = Math.Min(srcCh, dstCh);
        if (dstCh > Math.Max(srcCh, 2)) dst.AsSpan(0, dstLength).Clear();

        for (int d = 0; d < dstLength; d += dstCh, phase += srcRate)
        {
            int i = phase < 0 ? -1 : (int)(phase / dstRate);
            float frac = (phase - (long)i * dstRate) / (float)dstRate;
            ReadOnlySpan<float> a = i < 0 ? _previousFrame! : src.Slice(i * srcCh, srcCh);
            var b = src.Slice(Math.Min(i + 1, srcFrames - 1) * srcCh, srcCh);
            for (int c = 0; c < mapped; c++)
                dst[d + c] = a[c] + (b[c] - a[c]) * frac;
            if (srcCh == 1 && dstCh > 1) dst[d + 1] = dst[d];
            if (srcCh > 1 && dstCh == 1)
                dst[d] = (dst[d] + a[1] + (b[1] - a[1]) * frac) * 0.5f;
        }
        _nextFramePhase = phase - (long)srcFrames * dstRate;
        if (_nextFramePhase < 0)
        {
            _previousFrame ??= new float[srcCh];
            src[^srcCh..].CopyTo(_previousFrame);
        }
        return dstLength == 0 ? default : new PcmChunk(dst, dstLength);
    }

    private static (nint FormatPtr, int SampleRate, int Channels, OutputEncoding Encoding, int BytesPerSample)
        NegotiateExclusiveFormat(nint audioClient, int nativeRate, int nativeChannels, uint channelMask)
    {
        if (channelMask == 0)
            channelMask = nativeChannels switch { 1 => 0x4u, 2 => 0x3u, _ => 0u };
        if (System.Numerics.BitOperations.PopCount(channelMask) != nativeChannels)
            throw new InvalidOperationException("无法确定音源的声道布局");

        // Try native sample rate with highest fidelity first:
        // PCM 32-bit -> PCM 24-in-32 -> PCM 24-bit -> Float32 -> PCM 16-bit
        (OutputEncoding Enc, int ContainerBits, int ValidBits)[] candidates =
        [
            (OutputEncoding.Pcm32, 32, 32),
            (OutputEncoding.Pcm24In32, 32, 24),
            (OutputEncoding.Pcm24, 24, 24),
            (OutputEncoding.Float32, 32, 32),
            (OutputEncoding.Pcm16, 16, 16)
        ];

        // Some stereo drivers accept only the basic descriptor. Try both before
        // reducing precision. Never silently resample or drop channels in exclusive mode.
        foreach (var (enc, containerBits, validBits) in candidates)
        {
            int descriptors = nativeChannels <= 2 && validBits == containerBits ? 2 : 1;
            for (int i = 0; i < descriptors; i++)
            {
                nint ptr = AllocWaveFormat(nativeRate, nativeChannels, containerBits, validBits,
                    enc == OutputEncoding.Float32, channelMask, basic: i == 1);
                int hr = IsExclusiveFormatSupported(audioClient, ptr);
                if (hr == 0)
                    return (ptr, nativeRate, nativeChannels, enc, containerBits / 8);
                CoTaskMemFree(ptr);
                if (hr == AUDCLNT_E_DEVICE_INVALIDATED)
                    throw new COMException("音频设备已断开", hr);
            }
        }
        throw new InvalidOperationException($"设备不支持 {nativeRate} Hz、{nativeChannels} 声道的独占输出");
    }

    private static void InitializeExclusiveClient(nint device, ref nint audioClient, nint formatPtr)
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
            hnsDuration = ((long)alignedFrames * TimeSpan.TicksPerSecond + wf.nSamplesPerSec / 2) / wf.nSamplesPerSec;
            // IAudioClient.Initialize may only be attempted once per client, even on failure.
            Marshal.Release(audioClient);
            audioClient = 0;
            var iid = IID_IAudioClient;
            ThrowIfFailed(DeviceActivate(device, ref iid, CLSCTX_ALL, 0, out audioClient), "无法重新激活音频设备");
            TryEnableRawStreamProperties(audioClient);
            hr = AudioClientInitialize(audioClient, AUDCLNT_SHAREMODE_EXCLUSIVE,
                AUDCLNT_STREAMFLAGS_EVENTCALLBACK, hnsDuration, hnsDuration, formatPtr, ref session);
        }
        ThrowIfFailed(hr, "独占直通模式初始化失败（设备可能正被其他应用占用）");
    }

    private static void TryEnableRawStreamProperties(nint audioClient)
    {
        nint client2 = 0;
        try
        {
            var iid2 = IID_IAudioClient2;
            if (Marshal.QueryInterface(audioClient, in iid2, out client2) == 0 && client2 != 0)
            {
                var props = new AudioClientProperties
                {
                    cbSize = (uint)sizeof(AudioClientProperties),
                    bIsOffload = 0,
                    eCategory = 11, // AudioCategory_Media
                    Options = 1     // AUDCLNT_STREAMOPTIONS_RAW
                };
                int hr = AudioClient2SetClientProperties(client2, ref props);
                if (hr != 0)
                {
                    props.Options = 0; // AUDCLNT_STREAMOPTIONS_NONE
                    AudioClient2SetClientProperties(client2, ref props);
                }
            }
        }
        catch { }
        finally
        {
            if (client2 != 0) Marshal.Release(client2);
        }
    }

    private static (int Rate, int Channels, uint Mask) ReadDecodedFormat(nint reader)
    {
        ThrowIfFailed(ReaderGetCurrentMediaType(reader, MF_SOURCE_READER_FIRST_AUDIO_STREAM, out var type),
            "无法读取音频解码格式");
        try
        {
            ThrowIfFailed(AttrGetUInt32(type, MF_MT_AUDIO_SAMPLES_PER_SECOND, out uint rate), "缺少音频采样率");
            ThrowIfFailed(AttrGetUInt32(type, MF_MT_AUDIO_NUM_CHANNELS, out uint count), "缺少音频声道数");
            ThrowIfFailed(AttrGetUInt32(type, MF_MT_AUDIO_BITS_PER_SAMPLE, out uint bits), "缺少解码位深");
            ThrowIfFailed(AttrGetGuid(type, MF_MT_SUBTYPE, out var subtype), "缺少音频解码类型");
            if (subtype != MFAudioFormat_Float || rate is 0 or > 768000 || count is 0 or > 32 || bits != 32)
                throw new InvalidOperationException("音频解码格式无效");
            uint mask = 0;
            if (AttrGetUInt32(type, MF_MT_AUDIO_CHANNEL_MASK, out uint channelMask) == 0)
                mask = channelMask;
            return ((int)rate, (int)count, mask);
        }
        finally { Marshal.Release(type); }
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
                    dst[i] = (int)Math.Clamp(Math.Round(src[i] * 2147483648.0), int.MinValue, int.MaxValue);
                break;
            }
            case OutputEncoding.Pcm24In32:
            {
                int* dst = (int*)dstPtr;
                for (int i = 0; i < src.Length; i++)
                {
                    int v24 = (int)Math.Clamp(Math.Round(src[i] * 8388608.0), -8388608, 8388607);
                    dst[i] = v24 << 8;
                }
                break;
            }
            case OutputEncoding.Pcm24:
            {
                byte* dst = (byte*)dstPtr;
                for (int i = 0; i < src.Length; i++)
                {
                    int v = (int)Math.Clamp(Math.Round(src[i] * 8388608.0), -8388608, 8388607);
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
                    dst[i] = (short)Math.Clamp(Math.Round(src[i] * 32768.0), short.MinValue, short.MaxValue);
                break;
            }
        }
    }

    private static (int SampleRate, int Channels, OutputEncoding Encoding, int BytesPerSample) ParseWaveFormat(nint ptr)
    {
        var wf = *(WAVEFORMATEX*)ptr;
        bool pcm = wf.wFormatTag == WAVE_FORMAT_PCM;
        bool ieee = wf.wFormatTag == WAVE_FORMAT_IEEE_FLOAT;
        int validBits = wf.wBitsPerSample;
        if (wf.wFormatTag == WAVE_FORMAT_EXTENSIBLE && wf.cbSize >= 22)
        {
            var ext = *(WAVEFORMATEXTENSIBLE*)ptr;
            ieee = ext.SubFormat == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
            pcm = ext.SubFormat == KSDATAFORMAT_SUBTYPE_PCM;
            if (ext.wValidBitsPerSample != 0) validBits = ext.wValidBitsPerSample;
        }

        // The writer below uses native pointers. Reject unknown layouts rather
        // than defaulting to a four-byte write into a smaller device buffer.
        if (wf.nChannels is 0 or > 32 || wf.nSamplesPerSec is 0 or > 768000 ||
            wf.nBlockAlign != wf.nChannels * (wf.wBitsPerSample / 8))
            throw new InvalidOperationException("音频设备返回了无效的混音格式");
        var encoding = (ieee, pcm, wf.wBitsPerSample, validBits) switch
        {
            (true, _, 32, 32) => OutputEncoding.Float32,
            (_, true, 32, 32) => OutputEncoding.Pcm32,
            (_, true, 32, 24) => OutputEncoding.Pcm24In32,
            (_, true, 24, 24) => OutputEncoding.Pcm24,
            (_, true, 16, 16) => OutputEncoding.Pcm16,
            _ => throw new InvalidOperationException("设备混音格式不受支持")
        };
        return ((int)wf.nSamplesPerSec, wf.nChannels, encoding, wf.wBitsPerSample / 8);
    }

    private static nint AllocWaveFormat(int sampleRate, int channels, int bitsPerSample,
        int validBitsPerSample, bool isFloat, uint channelMask, bool basic)
    {
        int size = sizeof(WAVEFORMATEXTENSIBLE);
        nint ptr = CoTaskMemAlloc((nuint)size);
        if (ptr == 0) throw new OutOfMemoryException();
        ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
        *(WAVEFORMATEXTENSIBLE*)ptr = new WAVEFORMATEXTENSIBLE
        {
            Format = new WAVEFORMATEX
            {
                wFormatTag = basic ? (isFloat ? WAVE_FORMAT_IEEE_FLOAT : WAVE_FORMAT_PCM) : WAVE_FORMAT_EXTENSIBLE,
                nChannels = (ushort)channels,
                nSamplesPerSec = (uint)sampleRate,
                nAvgBytesPerSec = (uint)(sampleRate * blockAlign),
                nBlockAlign = blockAlign,
                wBitsPerSample = (ushort)bitsPerSample,
                cbSize = basic ? (ushort)0 : (ushort)22
            },
            wValidBitsPerSample = (ushort)validBitsPerSample,
            dwChannelMask = channelMask,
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
        lock (_queueGate)
        {
            if (_activeWasapiEvent != 0) SetEvent(_activeWasapiEvent);
            Monitor.PulseAll(_queueGate);
            // A network read may outlive the UI request. Only wait for the device.
            long deadline = Environment.TickCount64 + 1500;
            while (_holdingOutput)
            {
                long remaining = deadline - Environment.TickCount64;
                if (remaining <= 0) break;
                Monitor.Wait(_queueGate, (int)remaining);
            }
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

    private static int IsExclusiveFormatSupported(nint client, nint format) =>
        ((delegate* unmanaged[Stdcall]<nint, int, nint, nint*, int>)Vtbl(client)[7])(
            client, AUDCLNT_SHAREMODE_EXCLUSIVE, format, null);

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

    private static int AttrGetGuid(nint a, Guid key, out Guid value)
    {
        Guid result = default;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Vtbl(a)[10])(a, &key, &result);
        value = result;
        return hr;
    }

    private static int AttrSetGuid(nint a, Guid key, ref Guid val)
    {
        fixed (Guid* g = &val)
            return ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)Vtbl(a)[24])(a, &key, g);
    }

    private static int AudioClient2SetClientProperties(nint c2, ref AudioClientProperties props)
    {
        fixed (AudioClientProperties* p = &props)
            return ((delegate* unmanaged[Stdcall]<nint, AudioClientProperties*, int>)Vtbl(c2)[16])(c2, p);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientProperties
    {
        public uint cbSize;
        public int bIsOffload;
        public int eCategory;
        public int Options;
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
