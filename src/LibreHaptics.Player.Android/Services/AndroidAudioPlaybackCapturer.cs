using Android.Media;
using Android.Media.Projection;
using LibreHaptics.Common.ABI;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Player.Android.Services;

/// <summary>
/// Przechwytuje wyłącznie wewnętrzny dźwięk systemowy Androida (USAGE_GAME / USAGE_MEDIA)
/// poprzez <see cref="AudioPlaybackCaptureConfiguration"/> oraz <see cref="MediaProjection"/> w procesie :loom_service.
/// Pętla robocza nie alokuje obiektów na stercie.
/// </summary>
public sealed class AndroidAudioPlaybackCapturer : IDisposable
{
    private const int StereoPcmShortCount = AudioToHapticsProcessor.HopFrames * 2 * 2; // 512 ramek stereo = 1024 shorty

    private readonly LoomLiteEngine _engine;
    private readonly MediaProjection _mediaProjection;
    private readonly AudioToHapticsProcessor _processor;
    private readonly AudioRecord _audioRecord;
    private readonly Thread _captureThread;
    private volatile bool _running;
    private volatile bool _loopExited;
    private bool _disposed;
    private int _emittedTotalWindow;
    private int _emittedFrontWindow;
    private int _emittedBackWindow;

    public bool IsCapturing => _running && !_disposed;
    public float CurrentPeakLevel => _processor.CurrentPeakLevel;
    public float CurrentFrontLevel => _processor.CurrentFrontLevel;
    public float CurrentBackLevel => _processor.CurrentBackLevel;
    public float CurrentSubLevel => _processor.CurrentSubLevel;
    public float CurrentBassLevel => _processor.CurrentBassLevel;
    public float CurrentMidLevel => _processor.CurrentMidLevel;
    public float CurrentHiLevel => _processor.CurrentHiLevel;
    public float CurrentEffectiveGain => _processor.CurrentEffectiveGain;
    public float LastRmsLeft => _processor.LastRmsLeft;
    public float LastRmsRight => _processor.LastRmsRight;
    public bool IsAutoPausedByMod => _processor.IsAutoPausedByMod;

    public (int Total, int Front, int Back) ConsumeTelemetryCounters()
    {
        int total = Interlocked.Exchange(ref _emittedTotalWindow, 0);
        int front = Interlocked.Exchange(ref _emittedFrontWindow, 0);
        int back = Interlocked.Exchange(ref _emittedBackWindow, 0);
        return (total, front, back);
    }

    public AndroidAudioPlaybackCapturer(
        LoomLiteEngine engine,
        MediaProjection mediaProjection,
        in AudioToHapticsSettings initialSettings)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _mediaProjection = mediaProjection ?? throw new ArgumentNullException(nameof(mediaProjection));

        var captureConfig = new AudioPlaybackCaptureConfiguration.Builder(_mediaProjection)
            .AddMatchingUsage(AudioUsageKind.Game)
            .AddMatchingUsage(AudioUsageKind.Media)
            .AddMatchingUsage(AudioUsageKind.Unknown)
            .Build();

        (_audioRecord, int sampleRate) = CreateInitializedAudioRecord(captureConfig);

        _processor = new AudioToHapticsProcessor(sampleRate);
        _processor.UpdateSettings(in initialSettings);

        _running = true;
        try
        {
            _audioRecord.StartRecording();

            _captureThread = new Thread(CaptureLoop)
            {
                Name = "LH-ATH-Capture",
                IsBackground = true,
                Priority = System.Threading.ThreadPriority.AboveNormal
            };
            _captureThread.Start();
        }
        catch
        {
            _running = false;
            _loopExited = true;
            try
            {
                _audioRecord.Release();
                _audioRecord.Dispose();
            }
            catch
            {
            }
            throw;
        }
    }

    public void UpdateSettings(in AudioToHapticsSettings settings)
    {
        _processor.UpdateSettings(in settings);
    }

    public void NotifyExternalTelemetry()
    {
        _processor.NotifyExternalTelemetry(System.Environment.TickCount64);
    }

    private static (AudioRecord Record, int SampleRate) CreateInitializedAudioRecord(AudioPlaybackCaptureConfiguration captureConfig)
    {
        ReadOnlySpan<int> preferredRates = [48000, 44100];
        Exception? lastException = null;

        foreach (int rate in preferredRates)
        {
            AudioRecord? candidate = null;
            try
            {
                int minBufferBytes = AudioRecord.GetMinBufferSize(
                    rate,
                    ChannelIn.Stereo,
                    global::Android.Media.Encoding.Pcm16bit);

                int bufferBytes = Math.Max(minBufferBytes > 0 ? minBufferBytes * 2 : 8192, 4096);

                var format = new AudioFormat.Builder()
                    .SetEncoding(global::Android.Media.Encoding.Pcm16bit)!
                    .SetSampleRate(rate)!
                    .SetChannelMask(ChannelOut.Stereo)!
                    .Build()!;

                candidate = new AudioRecord.Builder()
                    .SetAudioPlaybackCaptureConfig(captureConfig)!
                    .SetAudioFormat(format)!
                    .SetBufferSizeInBytes(bufferBytes)!
                    .Build()!;

                if (candidate.State == State.Initialized)
                {
                    return (candidate, rate);
                }

                candidate.Release();
                candidate.Dispose();
            }
            catch (Exception ex)
            {
                lastException = ex;
                try
                {
                    candidate?.Release();
                    candidate?.Dispose();
                }
                catch
                {
                }
            }
        }

        throw new InvalidOperationException(
            "Failed to initialize AudioPlaybackCapture (verify RECORD_AUDIO permission and MediaProjection consent).",
            lastException);
    }

    private void CaptureLoop()
    {
        var pcmBuffer = new short[StereoPcmShortCount];
        var packetBuffer = new LH_EventPacket[16];

        try
        {
            while (_running && !_disposed)
            {
                int readShorts = _audioRecord.Read(pcmBuffer, 0, pcmBuffer.Length);
                if (readShorts < 2)
                {
                    if (readShorts == (int)TrackStatus.ErrorInvalidOperation ||
                        readShorts == (int)TrackStatus.ErrorDeadObject ||
                        readShorts == (int)TrackStatus.ErrorBadValue)
                    {
                        break;
                    }
                    if (readShorts < 0)
                    {
                        Thread.Sleep(5);
                    }
                    continue;
                }

                long nowTickMs = System.Environment.TickCount64;
                int emitted = _processor.ProcessPcm16Stereo(pcmBuffer.AsSpan(0, readShorts), nowTickMs, packetBuffer);

                for (int i = 0; i < emitted; i++)
                {
                    _engine.EnqueuePacket(in packetBuffer[i], sourceKey: AudioToHapticsProcessor.AudioSourceKey);
                    Interlocked.Increment(ref _emittedTotalWindow);
                    if (packetBuffer[i].entry_pos_z >= 0f)
                        Interlocked.Increment(ref _emittedFrontWindow);
                    else
                        Interlocked.Increment(ref _emittedBackWindow);
                }
            }
        }
        catch
        {
            // Bezpieczne zakończenie pętli podczas wyłączania lub cofnięcia zgody MediaProjection
        }
        finally
        {
            _running = false;
            _loopExited = true;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;

        try
        {
            if (_audioRecord.RecordingState == RecordState.Recording)
            {
                _audioRecord.Stop();
            }
        }
        catch
        {
        }

        try
        {
            _captureThread.Join(500);
        }
        catch
        {
        }

        if (_loopExited || !_captureThread.IsAlive)
        {
            try
            {
                _audioRecord.Release();
                _audioRecord.Dispose();
            }
            catch
            {
            }
        }

        _processor.Reset();
    }
}
