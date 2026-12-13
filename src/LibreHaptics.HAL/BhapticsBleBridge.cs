using System.Diagnostics;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.HAL;

public sealed record BhapticsBridgeOptions
{
    public double MinIntervalMs { get; init; } = 12.0;
    public double MinErmHoldMs { get; init; } = BleWriterSchedule.DefaultBhapticsMinErmHoldMs;
    public double ActiveBrakingMinErmHoldMs { get; init; } = BleWriterSchedule.DefaultBhapticsActiveBrakingMinErmHoldMs;
    public double KickstartColdIdleMs { get; init; } = ErmKickstartHelper.DefaultColdIdleMs;
    public double KickstartDurationMs { get; init; } = 25.0;
    public float KickstartMaxBoost { get; init; } = ErmKickstartHelper.DefaultMaxBoostFraction;
    public double KeepaliveIntervalMs { get; init; } = BleWriterSchedule.DefaultBhapticsKeepaliveIntervalMs;
    public double WriteTimeoutMs { get; init; } = BleWriterSchedule.DefaultBhapticsWriteTimeoutMs;
    public double NotifyBatteryPollIntervalMs { get; init; } = 60_000.0;
    public double FallbackBatteryPollIntervalMs { get; init; } = 15_000.0;
    public int EmergencyRetryDelayMs { get; init; } = 20;
    public int DisposeEmergencyWaitMs { get; init; } = 70;
    public int[] ReconnectDelaysMs { get; init; } = [3_000, 6_000, 12_000];
}

/// <summary>
/// Cross-platform BLE GATT bridge for bHaptics TactSuit X40 / X16 / Air, Tactal, and Tactosy L/R
/// built over <see cref="IBleGattTransport"/> and <see cref="IBleScanner"/>.
/// Implements ~83 Hz Peak-Hold latch, relaxed gamma (0.86), ERM cold-start kickstart, ActiveBraking
/// hold shortening, non-zero frame deduplication, 800 ms keepalive, battery notify-first polling,
/// EmergencyStop retry, and exponential reconnect backoff.
/// </summary>
public sealed class BhapticsBleBridge : IHardwareBridge
{
    public const int DefaultScanTimeoutMs = 12_000;

    private readonly IBleGattTransport _transport;
    private readonly IBleScanner _scanner;
    private readonly bool _ownsScanner;
    private readonly bool _ownsTransport;
    private readonly BhapticsBridgeOptions _options;
    private readonly BhapticsBlePacketEncoder _encoder;
    private readonly IReadOnlyList<ActuatorDefinition> _topology;
    private readonly PeakHoldFrameLatch _latch;

    private readonly object _lifecycleLock = new();
    private readonly object _txLock = new();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly ManualResetEventSlim _emergencyFlushedEvent = new(true);

    private readonly float[] _writerGainsScratch;
    private readonly long[] _motorStoppedSinceTicks;
    private readonly long[] _motorKickstartUntilTicks;
    private readonly byte[] _pendingPacketBuffer;
    private readonly byte[] _txSendBuffer;
    private readonly byte[] _lastSentPacketBuffer;
    private readonly byte[] _zeroPacketBuffer;

    private CancellationTokenSource? _writerCts;
    private Task? _writerTask;
    private CancellationTokenSource? _reconnectCts;
    private CancellationTokenSource? _connectCts;

    private Guid _batteryServiceUuid;
    private Guid _batteryCharacteristicUuid;
    private bool _hasBatteryCharacteristic;
    private bool _batteryNotifyEnabled;
    private long _lastBatteryPollTicks;

    private bool _hasPendingPacket;
    private bool _pendingPacketIsZero;
    private bool _pendingZeroFrame;
    private bool _pendingZeroAfterHold;
    private bool _hasActiveLastSentMotors;
    private bool _burstActiveBraking;
    private long _vibroBurstStartTicks;
    private long _lastSendTicks;

    private volatile bool _isConnected;
    private volatile bool _pendingEmergencyZero;
    private volatile bool _manualShutdown;
    private volatile bool _isConnecting;
    private int _intensityPct;
    private int _reconnectAttempts;
    private bool _disposed;

    public BhapticsDeviceModel DeviceModel { get; }
    public BhapticsGattProfile Profile { get; }
    public string? TargetDeviceAddress { get; set; }
    public float VibroGamma { get; set; } = BhapticsBlePacketEncoder.DefaultVibroGamma;

    public string BridgeId { get; }
    public string DeviceName { get; }
    public SupportedModalities Modalities => SupportedModalities.Vibration;
    public bool IsConnected => _isConnected && _transport.IsConnected;
    public bool IsScanning => _scanner.IsScanning;
    public byte BatteryLevelPct { get; private set; }
    public bool HasBatteryReading { get; private set; }
    public string? LastError { get; private set; }

    public byte IntensityPct
    {
        get => (byte)Math.Clamp(Volatile.Read(ref _intensityPct), 0, 100);
        set
        {
            byte clamped = (byte)Math.Clamp((int)value, 0, 100);
            int prev = Interlocked.Exchange(ref _intensityPct, clamped);
            if (clamped == 0 && prev > 0)
            {
                EnqueueImmediateZeroLocked();
            }
        }
    }

    public event Action<DiscoveredBleDevice>? DeviceDiscovered;
    public event Action<bool>? ConnectionStateChanged;
    public event Action<byte>? BatteryLevelChanged;
    public event Action<bool>? ScanningStateChanged;
    public event Action<string>? BridgeError;

    public BhapticsBleBridge(
        IBleGattTransport transport,
        IBleScanner scanner,
        BhapticsDeviceModel model = BhapticsDeviceModel.TactSuitX40,
        string? targetDeviceAddress = null,
        byte initialIntensityPct = 80,
        BhapticsGattProfile? profile = null,
        bool ownsScanner = false,
        bool ownsTransport = true,
        BhapticsBridgeOptions? options = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _ownsScanner = ownsScanner;
        _ownsTransport = ownsTransport;
        _options = options ?? new BhapticsBridgeOptions();

        DeviceModel = model;
        Profile = profile ?? BhapticsGattProfile.DefaultNordicUart;
        TargetDeviceAddress = NormalizeAddressOrNull(targetDeviceAddress);
        _intensityPct = Math.Clamp((int)initialIntensityPct, 0, 100);

        _encoder = new BhapticsBlePacketEncoder(model, Profile);
        _topology = CreateTopologyForModel(model);
        _latch = new PeakHoldFrameLatch(_topology.Count, _options.MinIntervalMs);

        _writerGainsScratch = new float[_topology.Count];
        _motorStoppedSinceTicks = new long[_topology.Count];
        _motorKickstartUntilTicks = new long[_topology.Count];
        int pktLen = _encoder.PacketByteLength;
        _pendingPacketBuffer = new byte[pktLen];
        _txSendBuffer = new byte[pktLen];
        _lastSentPacketBuffer = new byte[pktLen];
        _zeroPacketBuffer = new byte[pktLen];

        BridgeId = $"lh.bridge.bhaptics.ble.{model.ToString().ToLowerInvariant()}";
        DeviceName = $"bHaptics BLE ({model})";

        _transport.ConnectionStateChanged += OnTransportConnectionStateChanged;
        _transport.CharacteristicNotificationReceived += OnCharacteristicNotification;
        _transport.TransportError += OnTransportError;

        _scanner.DeviceDiscovered += OnScannerDeviceDiscovered;
        _scanner.ScanningStateChanged += OnScannerStateChanged;
    }

    public ActuatorLatencyProfile GetLatencyProfile() => ActuatorLatencyProfile.Erm;
    public float MaxTextureModulationHz => 14f;
    public IReadOnlyList<ActuatorDefinition> GetActuatorTopology() => _topology;

    public bool Initialize()
    {
        if (_disposed)
            return false;

        _manualShutdown = false;
        EnsureWriterLoopStarted();

        if (!string.IsNullOrWhiteSpace(TargetDeviceAddress) && !IsConnected && !_isConnecting)
        {
            _ = ConnectAsync(TargetDeviceAddress);
        }

        return true;
    }

    public async Task<bool> StartScanAsync(int timeoutMs = DefaultScanTimeoutMs, CancellationToken ct = default)
    {
        if (_disposed)
            return false;

        int clampedTimeout = Math.Clamp(timeoutMs, 2_000, 25_000);
        try
        {
            await _scanner.StartScanAsync(BleDeviceNameFilters.IsBhapticsName, clampedTimeout, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            ReportError($"BLE scan failed: {ex.Message}");
            return false;
        }
    }

    public Task StopScanAsync() => _scanner.StopScanAsync();

    public bool TryConnectFromSystemBluetooth()
    {
        if (_disposed || IsConnected || _isConnecting)
            return IsConnected;

        IReadOnlyList<DiscoveredBleDevice> known = _scanner.GetKnownSystemDevices(BleDeviceNameFilters.IsBhapticsName);
        if (known.Count == 0)
            return false;

        DiscoveredBleDevice? match = !string.IsNullOrWhiteSpace(TargetDeviceAddress)
            ? known.FirstOrDefault(d => string.Equals(d.Address.Trim(), TargetDeviceAddress, StringComparison.OrdinalIgnoreCase))
            : known[0];

        if (match == null)
            return false;

        TargetDeviceAddress ??= NormalizeAddressOrNull(match.Address);
        _ = ConnectAsync(match.Address);
        return true;
    }

    public async Task<bool> ConnectAsync(string address, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(address))
            return false;

        string normalized = address.Trim();
        TargetDeviceAddress = normalized;
        _manualShutdown = false;
        CancelReconnectLoop();
        EnsureWriterLoopStarted();

        CancellationTokenSource linkedCts;
        lock (_lifecycleLock)
        {
            if (_disposed)
                return false;

            _connectCts?.Cancel();
            _connectCts?.Dispose();
            _connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linkedCts = _connectCts;
            _isConnecting = true;
        }

        try
        {
            await _scanner.StopScanAsync().ConfigureAwait(false);
            bool ok = await _transport.ConnectAsync(normalized, linkedCts.Token).ConfigureAwait(false);
            if (!ok)
            {
                _isConnecting = false;
                return false;
            }

            if (!_transport.HasCharacteristic(Profile.ServiceUuid, Profile.TxCharacteristicUuid))
            {
                ReportError($"Connected to {normalized}, but bHaptics NUS TX characteristic was not found.");
                await _transport.DisconnectAsync().ConfigureAwait(false);
                _isConnecting = false;
                return false;
            }

            await SetupBatteryAsync(linkedCts.Token).ConfigureAwait(false);

            _reconnectAttempts = 0;
            _isConnecting = false;
            _isConnected = true;
            ConnectionStateChanged?.Invoke(true);
            SignalWriter();
            return true;
        }
        catch (OperationCanceledException)
        {
            _isConnecting = false;
            return false;
        }
        catch (Exception ex)
        {
            _isConnecting = false;
            ReportError($"BLE connection to {normalized} failed: {ex.Message}");
            return false;
        }
    }

    public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems = null)
        => SubmitFrame(actuatorGains, ems, VibroFrameHints.Default);

    public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems, in VibroFrameHints hints)
    {
        if (_disposed || !IsConnected)
            return;

        _latch.Latch(actuatorGains, ems, in hints);
        SignalWriter();
    }

    public void EmergencyStop()
    {
        if (_transport.IsConnected)
        {
            _emergencyFlushedEvent.Reset();
            _pendingEmergencyZero = true;
        }

        _latch.Reset();
        ClearTxStateLocked();
        SignalWriter();
    }

    public void Shutdown()
    {
        _manualShutdown = true;
        CancelReconnectLoop();
        CancelConnectAttempt();

        if (_isConnected || _transport.IsConnected)
        {
            EmergencyStop();
            try
            {
                _emergencyFlushedEvent.Wait(Math.Max(0, _options.DisposeEmergencyWaitMs));
            }
            catch
            {
            }
        }

        _isConnected = false;
        _isConnecting = false;
        StopWriterLoop();

        try
        {
            _transport.DisconnectAsync().Wait(400);
        }
        catch
        {
        }

        BatteryLevelPct = 0;
        HasBatteryReading = false;
        _hasBatteryCharacteristic = false;
        _batteryNotifyEnabled = false;
    }

    private async Task SetupBatteryAsync(CancellationToken ct)
    {
        _hasBatteryCharacteristic = false;
        _batteryNotifyEnabled = false;

        if (_transport.HasCharacteristic(Profile.ServiceUuid, BhapticsGattProfile.BhapticsBatteryCharacteristicUuid))
        {
            _batteryServiceUuid = Profile.ServiceUuid;
            _batteryCharacteristicUuid = BhapticsGattProfile.BhapticsBatteryCharacteristicUuid;
            _hasBatteryCharacteristic = true;
        }
        else if (_transport.HasCharacteristic(
                     BhapticsGattProfile.StandardBatteryServiceUuid,
                     BhapticsGattProfile.StandardBatteryLevelCharacteristicUuid))
        {
            _batteryServiceUuid = BhapticsGattProfile.StandardBatteryServiceUuid;
            _batteryCharacteristicUuid = BhapticsGattProfile.StandardBatteryLevelCharacteristicUuid;
            _hasBatteryCharacteristic = true;
        }

        if (!_hasBatteryCharacteristic)
            return;

        bool notifyOk = false;
        try
        {
            notifyOk = await _transport
                .EnableNotificationsAsync(_batteryServiceUuid, _batteryCharacteristicUuid, ct)
                .ConfigureAwait(false);
        }
        catch
        {
            notifyOk = false;
        }

        // Only enable 60s slow poll when CCCD notification subscription actually succeeded
        _batteryNotifyEnabled = notifyOk;

        try
        {
            byte[]? initialPayload = await _transport
                .ReadCharacteristicAsync(_batteryServiceUuid, _batteryCharacteristicUuid, ct)
                .ConfigureAwait(false);
            _lastBatteryPollTicks = Stopwatch.GetTimestamp();
            ApplyBatteryPayload(initialPayload);
        }
        catch
        {
        }
    }

    private void EnsureWriterLoopStarted()
    {
        lock (_lifecycleLock)
        {
            if (_disposed || _writerTask != null)
                return;

            _writerCts = new CancellationTokenSource();
            CancellationToken ct = _writerCts.Token;
            _writerTask = Task.Run(() => WriterLoopAsync(ct), ct);
        }
    }

    private void StopWriterLoop()
    {
        CancellationTokenSource? cts;
        Task? writerTask;

        lock (_lifecycleLock)
        {
            cts = _writerCts;
            writerTask = _writerTask;
            _writerCts = null;
            _writerTask = null;
        }

        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            SignalWriter();
        }

        if (writerTask != null)
        {
            try { writerTask.Wait(350); } catch { }
        }

        cts?.Dispose();
    }

    private async Task WriterLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                bool readyToTx = _isConnected && _transport.IsConnected;

                // 1. Highest priority: EmergencyStop zeroing (bypasses latch and 75 ms ERM hold, up to 3 retries)
                if (_pendingEmergencyZero)
                {
                    if (!readyToTx)
                    {
                        _pendingEmergencyZero = false;
                        _emergencyFlushedEvent.Set();
                    }
                    else
                    {
                        bool sentEmergency = false;
                        for (int attempt = 0; attempt < 3 && _pendingEmergencyZero && _transport.IsConnected; attempt++)
                        {
                            if (attempt > 0)
                            {
                                try
                                {
                                    await Task.Delay(Math.Max(1, _options.EmergencyRetryDelayMs), ct).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) when (_disposed)
                                {
                                    // Finish zero attempt during shutdown grace period
                                }
                            }

                            sentEmergency = await WritePayloadWithTimeoutAsync(
                                Profile.ServiceUuid,
                                Profile.TxCharacteristicUuid,
                                _zeroPacketBuffer,
                                ct: CancellationToken.None).ConfigureAwait(false);
                            if (sentEmergency)
                            {
                                lock (_txLock)
                                {
                                    Array.Clear(_lastSentPacketBuffer);
                                    _hasActiveLastSentMotors = false;
                                    _vibroBurstStartTicks = 0;
                                    _lastSendTicks = Stopwatch.GetTimestamp();
                                }
                                _pendingEmergencyZero = false;
                                break;
                            }
                        }

                        _pendingEmergencyZero = false;
                        _emergencyFlushedEvent.Set();
                        if (sentEmergency)
                            continue;
                    }
                }

                long nowTicks = Stopwatch.GetTimestamp();

                // 2. Consume Peak-Hold latch (~12 ms), apply ERM cold-start kickstart, and encode zero-alloc packet
                if (readyToTx && !_pendingEmergencyZero &&
                    _latch.TryConsumeReadyFrame(nowTicks, _writerGainsScratch, out _, out VibroFrameHints hints, out bool latchAllZero))
                {
                    byte intensityPct = IntensityPct;
                    float gamma = VibroGamma;

                    lock (_txLock)
                    {
                        if (latchAllZero || intensityPct == 0)
                        {
                            HandleIncomingZeroFrameLocked(nowTicks);
                        }
                        else
                        {
                            ApplyColdStartKickstartLocked(nowTicks, hints.PeakSharpness);
                            int len = _encoder.EncodeFrameTo(_writerGainsScratch, _txSendBuffer, intensityPct, gamma);
                            if (IsAllZero(_txSendBuffer.AsSpan(0, len)))
                            {
                                HandleIncomingZeroFrameLocked(nowTicks);
                            }
                            else
                            {
                                double sinceSendMs = _lastSendTicks == 0
                                    ? _options.KeepaliveIntervalMs
                                    : (nowTicks - _lastSendTicks) * 1000.0 / Stopwatch.Frequency;
                                bool isDuplicateOfActive = _hasActiveLastSentMotors &&
                                    !(_hasPendingPacket && !_pendingPacketIsZero) &&
                                    !_pendingZeroFrame &&
                                    sinceSendMs < _options.KeepaliveIntervalMs &&
                                    _txSendBuffer.AsSpan(0, len).SequenceEqual(_lastSentPacketBuffer.AsSpan(0, len));

                                if (isDuplicateOfActive)
                                {
                                    _pendingZeroAfterHold = false;
                                }
                                else
                                {
                                    if (!_hasActiveLastSentMotors && !(_hasPendingPacket && !_pendingPacketIsZero))
                                        _burstActiveBraking = hints.ActiveBraking;
                                    else
                                        _burstActiveBraking |= hints.ActiveBraking;

                                    Buffer.BlockCopy(_txSendBuffer, 0, _pendingPacketBuffer, 0, len);
                                    _hasPendingPacket = true;
                                    _pendingPacketIsZero = false;
                                    _pendingZeroFrame = false;
                                    _pendingZeroAfterHold = false;
                                }
                            }
                        }
                    }
                }

                // 3. Handle ERM spin-up hold and 800 ms active keepalive
                double remainingErmHoldMs = 0.0;
                double nextKeepaliveRemMs = double.PositiveInfinity;
                bool hasQueuedPacket = false;

                if (readyToTx)
                {
                    lock (_txLock)
                    {
                        double effectiveMinErmHoldMs = GetEffectiveMinErmHoldMsLocked();
                        if (_pendingZeroAfterHold && _hasActiveLastSentMotors &&
                            !(_hasPendingPacket && !_pendingPacketIsZero))
                        {
                            double burstElapsedMs = _vibroBurstStartTicks == 0
                                ? effectiveMinErmHoldMs
                                : (nowTicks - _vibroBurstStartTicks) * 1000.0 / Stopwatch.Frequency;
                            if (burstElapsedMs >= effectiveMinErmHoldMs)
                            {
                                _encoder.EncodeZeroFrameTo(_pendingPacketBuffer);
                                _hasPendingPacket = true;
                                _pendingPacketIsZero = true;
                                _pendingZeroFrame = true;
                                _pendingZeroAfterHold = false;
                            }
                            else
                            {
                                remainingErmHoldMs = effectiveMinErmHoldMs - burstElapsedMs;
                            }
                        }

                        if (_hasActiveLastSentMotors &&
                            !_hasPendingPacket &&
                            !_pendingZeroFrame &&
                            !_pendingZeroAfterHold)
                        {
                            double sinceSendMs = _lastSendTicks == 0
                                ? _options.KeepaliveIntervalMs
                                : (nowTicks - _lastSendTicks) * 1000.0 / Stopwatch.Frequency;
                            nextKeepaliveRemMs = _options.KeepaliveIntervalMs - sinceSendMs;

                            if (nextKeepaliveRemMs <= 0.0)
                            {
                                Buffer.BlockCopy(_lastSentPacketBuffer, 0, _pendingPacketBuffer, 0, _pendingPacketBuffer.Length);
                                _hasPendingPacket = true;
                                _pendingPacketIsZero = false;
                                nextKeepaliveRemMs = _options.KeepaliveIntervalMs;
                            }
                        }

                        hasQueuedPacket = _hasPendingPacket || _pendingZeroFrame || _pendingEmergencyZero;
                    }
                }

                // 4. Send latest queued frame
                if (readyToTx && hasQueuedPacket && !_pendingEmergencyZero)
                {
                    bool haveFrame = false;
                    bool sendIsZero = false;
                    lock (_txLock)
                    {
                        if (_hasPendingPacket || _pendingZeroFrame)
                        {
                            sendIsZero = _pendingPacketIsZero || (!_hasPendingPacket && _pendingZeroFrame);
                            if (sendIsZero)
                            {
                                Array.Clear(_txSendBuffer);
                                _pendingZeroFrame = false;
                            }
                            else
                            {
                                Buffer.BlockCopy(_pendingPacketBuffer, 0, _txSendBuffer, 0, _txSendBuffer.Length);
                            }

                            _hasPendingPacket = false;
                            _pendingPacketIsZero = false;
                            haveFrame = true;
                        }
                    }

                    if (haveFrame)
                    {
                        bool written = await WritePayloadWithTimeoutAsync(
                            Profile.ServiceUuid,
                            Profile.TxCharacteristicUuid,
                            _txSendBuffer,
                            ct).ConfigureAwait(false);

                        if (written)
                        {
                            long sentAt = Stopwatch.GetTimestamp();
                            lock (_txLock)
                            {
                                _lastSendTicks = sentAt;
                                if (sendIsZero)
                                {
                                    Array.Clear(_lastSentPacketBuffer);
                                    _hasActiveLastSentMotors = false;
                                    _vibroBurstStartTicks = 0;
                                    _burstActiveBraking = false;
                                    MarkAllMotorsStoppedLocked(sentAt);
                                }
                                else
                                {
                                    Buffer.BlockCopy(_txSendBuffer, 0, _lastSentPacketBuffer, 0, _txSendBuffer.Length);
                                    if (!_hasActiveLastSentMotors || _vibroBurstStartTicks == 0)
                                        _vibroBurstStartTicks = sentAt;
                                    _hasActiveLastSentMotors = true;
                                }
                            }
                            continue;
                        }
                        else if (sendIsZero && _isConnected && _transport.IsConnected)
                        {
                            lock (_txLock)
                            {
                                if (!_hasPendingPacket)
                                    _pendingZeroFrame = true;
                            }
                            await Task.Delay(10, ct).ConfigureAwait(false);
                            continue;
                        }
                    }
                }

                // 5. Battery poll fallback (60s when notify enabled, 15s when read-only)
                double batteryPollIntervalMs = _batteryNotifyEnabled
                    ? _options.NotifyBatteryPollIntervalMs
                    : _options.FallbackBatteryPollIntervalMs;
                double nextBatteryPollRemMs = double.PositiveInfinity;

                if (readyToTx && _hasBatteryCharacteristic && !_pendingEmergencyZero)
                {
                    long pollNowTicks = Stopwatch.GetTimestamp();
                    double sincePollMs = _lastBatteryPollTicks == 0
                        ? batteryPollIntervalMs
                        : (pollNowTicks - _lastBatteryPollTicks) * 1000.0 / Stopwatch.Frequency;
                    nextBatteryPollRemMs = batteryPollIntervalMs - sincePollMs;

                    if (nextBatteryPollRemMs <= 0.0)
                    {
                        _lastBatteryPollTicks = pollNowTicks;
                        byte[]? payload = await ReadBatteryWithTimeoutAsync(ct).ConfigureAwait(false);
                        ApplyBatteryPayload(payload);
                        nextBatteryPollRemMs = batteryPollIntervalMs;
                    }
                }

                // 6. Compute exact sleep interval (Timeout.Infinite when fully idle)
                long sleepNowTicks = Stopwatch.GetTimestamp();
                bool hasMoreQueued;
                double afterHoldMs = 0.0;
                double afterKeepaliveMs = double.PositiveInfinity;

                lock (_txLock)
                {
                    hasMoreQueued = _hasPendingPacket || _pendingZeroFrame || _pendingEmergencyZero;
                    if (_pendingZeroAfterHold && _hasActiveLastSentMotors && _vibroBurstStartTicks != 0)
                    {
                        double effectiveMinErmHoldMs = GetEffectiveMinErmHoldMsLocked();
                        double elapsedHold = (sleepNowTicks - _vibroBurstStartTicks) * 1000.0 / Stopwatch.Frequency;
                        afterHoldMs = Math.Max(0.0, effectiveMinErmHoldMs - elapsedHold);
                    }
                    if (_hasActiveLastSentMotors && !_hasPendingPacket && !_pendingZeroFrame && !_pendingZeroAfterHold)
                    {
                        double sinceSend = _lastSendTicks == 0
                            ? _options.KeepaliveIntervalMs
                            : (sleepNowTicks - _lastSendTicks) * 1000.0 / Stopwatch.Frequency;
                        afterKeepaliveMs = Math.Max(0.0, _options.KeepaliveIntervalMs - sinceSend);
                    }
                }

                int latchWaitMs = _latch.GetRemainingWaitMs(sleepNowTicks);
                int waitMs = BleWriterSchedule.ComputeBhapticsWaitMs(
                    isConnected: _isConnected && _transport.IsConnected,
                    isWriting: false,
                    writeElapsedMs: 0.0,
                    hasQueuedPacket: hasMoreQueued,
                    latchRemainingWaitMs: latchWaitMs,
                    hasBatteryCharacteristic: _hasBatteryCharacteristic,
                    nextBatteryPollRemainingMs: nextBatteryPollRemMs,
                    writeTimeoutMs: _options.WriteTimeoutMs,
                    remainingErmHoldMs: afterHoldMs,
                    nextKeepaliveRemainingMs: afterKeepaliveMs);

                await _wakeSignal.WaitAsync(waitMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task<bool> WritePayloadWithTimeoutAsync(
        Guid serviceUuid,
        Guid charUuid,
        byte[] buffer,
        CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter((int)Math.Ceiling(Math.Max(20.0, _options.WriteTimeoutMs)));
            return await _transport
                .WriteWithoutResponseAsync(serviceUuid, charUuid, buffer.AsMemory(), timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    private async Task<byte[]?> ReadBatteryWithTimeoutAsync(CancellationToken ct)
    {
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(1500);
            return await _transport
                .ReadCharacteristicAsync(_batteryServiceUuid, _batteryCharacteristicUuid, timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private void EnqueueImmediateZeroLocked()
    {
        lock (_txLock)
        {
            if (_hasActiveLastSentMotors)
            {
                _encoder.EncodeZeroFrameTo(_pendingPacketBuffer);
                _hasPendingPacket = true;
                _pendingPacketIsZero = true;
                _pendingZeroFrame = true;
                _pendingZeroAfterHold = false;
            }
        }
        SignalWriter();
    }

    private void HandleIncomingZeroFrameLocked(long nowTicks)
    {
        if (_hasPendingPacket && !_pendingPacketIsZero)
        {
            _pendingZeroAfterHold = true;
            return;
        }

        if (_hasActiveLastSentMotors)
        {
            double effectiveMinErmHoldMs = GetEffectiveMinErmHoldMsLocked();
            double burstElapsedMs = _vibroBurstStartTicks == 0
                ? effectiveMinErmHoldMs
                : (nowTicks - _vibroBurstStartTicks) * 1000.0 / Stopwatch.Frequency;
            if (burstElapsedMs < effectiveMinErmHoldMs)
            {
                _pendingZeroAfterHold = true;
                return;
            }

            _encoder.EncodeZeroFrameTo(_pendingPacketBuffer);
            _hasPendingPacket = true;
            _pendingPacketIsZero = true;
            _pendingZeroFrame = true;
            _pendingZeroAfterHold = false;
        }
    }

    private double GetEffectiveMinErmHoldMsLocked()
        => _burstActiveBraking
            ? Math.Min(_options.MinErmHoldMs, _options.ActiveBrakingMinErmHoldMs)
            : _options.MinErmHoldMs;

    private bool IsMotorColdLocked(int motorIndex, long nowTicks)
    {
        long stoppedTicks = _motorStoppedSinceTicks[motorIndex];
        if (stoppedTicks == 0)
            return true;
        if (stoppedTicks < 0)
            return false;

        double idleMs = (nowTicks - stoppedTicks) * 1000.0 / Stopwatch.Frequency;
        return idleMs >= _options.KickstartColdIdleMs;
    }

    private void ApplyColdStartKickstartLocked(long nowTicks, float peakSharpness)
    {
        long kickstartDurationTicks = (long)Math.Round(Math.Max(0.0, _options.KickstartDurationMs) * Stopwatch.Frequency / 1000.0);
        for (int i = 0; i < _writerGainsScratch.Length; i++)
        {
            float g = _writerGainsScratch[i];
            if (g > 0.02f)
            {
                bool isCold = IsMotorColdLocked(i, nowTicks);
                bool inKickWindow = !isCold && _motorKickstartUntilTicks[i] > nowTicks;
                if (isCold)
                {
                    _motorStoppedSinceTicks[i] = -1;
                    if (g >= ErmKickstartHelper.DefaultMinGainForKickstart)
                        _motorKickstartUntilTicks[i] = nowTicks + kickstartDurationTicks;
                }
                if ((isCold || inKickWindow) && g >= ErmKickstartHelper.DefaultMinGainForKickstart)
                {
                    _writerGainsScratch[i] = ErmKickstartHelper.ApplyColdStartBoost(
                        g,
                        isColdStart: true,
                        peakSharpness,
                        _options.KickstartMaxBoost);
                }
            }
            else
            {
                if (_motorStoppedSinceTicks[i] == -1)
                    _motorStoppedSinceTicks[i] = nowTicks;
                _motorKickstartUntilTicks[i] = 0;
            }
        }
    }

    private void MarkAllMotorsStoppedLocked(long nowTicks)
    {
        for (int i = 0; i < _motorStoppedSinceTicks.Length; i++)
        {
            if (_motorStoppedSinceTicks[i] == -1)
                _motorStoppedSinceTicks[i] = nowTicks;
            _motorKickstartUntilTicks[i] = 0;
        }
    }

    private void ClearTxStateLocked()
    {
        lock (_txLock)
        {
            Array.Clear(_pendingPacketBuffer);
            Array.Clear(_txSendBuffer);
            Array.Clear(_lastSentPacketBuffer);
            Array.Clear(_motorStoppedSinceTicks);
            Array.Clear(_motorKickstartUntilTicks);
            _hasPendingPacket = false;
            _pendingPacketIsZero = false;
            _pendingZeroFrame = false;
            _pendingZeroAfterHold = false;
            _hasActiveLastSentMotors = false;
            _burstActiveBraking = false;
            _vibroBurstStartTicks = 0;
        }
    }

    private void OnTransportConnectionStateChanged(bool connected)
    {
        if (connected)
            return;

        bool wasConnected = _isConnected;
        _isConnected = false;
        _isConnecting = false;
        _hasBatteryCharacteristic = false;
        _batteryNotifyEnabled = false;
        _pendingEmergencyZero = false;
        _emergencyFlushedEvent.Set();
        _latch.Reset();
        ClearTxStateLocked();

        if (wasConnected)
        {
            ConnectionStateChanged?.Invoke(false);
        }

        if (!_manualShutdown && !_disposed && !string.IsNullOrWhiteSpace(TargetDeviceAddress))
        {
            ScheduleReconnect();
        }
    }

    private void ScheduleReconnect()
    {
        int[] delays = _options.ReconnectDelaysMs;
        if (delays == null || delays.Length == 0)
            return;

        int attemptIndex = Interlocked.Increment(ref _reconnectAttempts) - 1;
        if (attemptIndex < 0 || attemptIndex >= delays.Length)
            return;

        int delayMs = Math.Max(1, delays[attemptIndex]);
        string? target = TargetDeviceAddress;
        if (string.IsNullOrWhiteSpace(target))
            return;

        CancelReconnectLoop();
        var cts = new CancellationTokenSource();
        _reconnectCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, cts.Token).ConfigureAwait(false);
                if (!_manualShutdown && !_disposed && !IsConnected)
                {
                    await ConnectAsync(target, cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private void CancelReconnectLoop()
    {
        var cts = Interlocked.Exchange(ref _reconnectCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void CancelConnectAttempt()
    {
        var cts = Interlocked.Exchange(ref _connectCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
    }

    private void OnCharacteristicNotification(Guid charUuid, byte[] payload)
    {
        if (_hasBatteryCharacteristic && charUuid == _batteryCharacteristicUuid)
        {
            ApplyBatteryPayload(payload);
        }
    }

    private void ApplyBatteryPayload(byte[]? data)
    {
        if (data == null || data.Length == 0)
            return;

        int rawPct = data.Length >= 2
            ? (data[0] | (data[1] << 8))
            : data[0];
        if (rawPct < 0 || rawPct > 100)
        {
            // Some bHaptics firmware appends a non-zero second byte alongside percentage in byte[0]
            rawPct = data[0];
        }

        byte clamped = (byte)Math.Clamp(rawPct, 0, 100);
        bool changed = !HasBatteryReading || BatteryLevelPct != clamped;
        BatteryLevelPct = clamped;
        HasBatteryReading = true;
        if (changed)
        {
            BatteryLevelChanged?.Invoke(clamped);
        }
    }

    private void OnScannerDeviceDiscovered(DiscoveredBleDevice device)
    {
        if (BleDeviceNameFilters.IsBhapticsName(device.Name))
        {
            DeviceDiscovered?.Invoke(device);
        }
    }

    private void OnScannerStateChanged(bool scanning) => ScanningStateChanged?.Invoke(scanning);

    private void OnTransportError(string error) => ReportError(error);

    private void ReportError(string message)
    {
        LastError = message;
        BridgeError?.Invoke(message);
    }

    private void SignalWriter()
    {
        try
        {
            if (_wakeSignal.CurrentCount == 0)
                _wakeSignal.Release();
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static bool IsAllZero(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] != 0)
                return false;
        }
        return true;
    }

    private static string? NormalizeAddressOrNull(string? address)
        => string.IsNullOrWhiteSpace(address) ? null : address.Trim();

    private static IReadOnlyList<ActuatorDefinition> CreateTopologyForModel(BhapticsDeviceModel model) => model switch
    {
        BhapticsDeviceModel.TactSuitX16 => DeviceTopologies.CreateBhapticsX16(),
        BhapticsDeviceModel.TactalHead => DeviceTopologies.CreateBhapticsTactal(),
        BhapticsDeviceModel.TactosyArmLeft => DeviceTopologies.CreateBhapticsTactosyArm(isLeft: true),
        BhapticsDeviceModel.TactosyArmRight => DeviceTopologies.CreateBhapticsTactosyArm(isLeft: false),
        BhapticsDeviceModel.TactosyArm => DeviceTopologies.CreateBhapticsTactosyArm(isLeft: true),
        BhapticsDeviceModel.Tactosy2ArmLeft => DeviceTopologies.CreateBhapticsTactosy2Arm(isLeft: true),
        BhapticsDeviceModel.Tactosy2ArmRight => DeviceTopologies.CreateBhapticsTactosy2Arm(isLeft: false),
        _ => DeviceTopologies.CreateBhapticsX40()
    };

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        Shutdown();

        _transport.ConnectionStateChanged -= OnTransportConnectionStateChanged;
        _transport.CharacteristicNotificationReceived -= OnCharacteristicNotification;
        _transport.TransportError -= OnTransportError;
        _scanner.DeviceDiscovered -= OnScannerDeviceDiscovered;
        _scanner.ScanningStateChanged -= OnScannerStateChanged;

        if (_ownsTransport)
            _transport.Dispose();
        if (_ownsScanner)
            _scanner.Dispose();

        _wakeSignal.Dispose();
        _emergencyFlushedEvent.Dispose();
    }
}
