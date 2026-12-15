using System.Diagnostics;
using Android.Bluetooth;
using Android.Bluetooth.LE;
using Android.Content;
using Android.OS;
using Java.Util;
using LibreHaptics.HAL;
using LibreHaptics.Loom.HVBAP;

namespace LibreHaptics.HAL.Android;

/// <summary>
/// Natywny sterownik Bluetooth Low Energy dla Meta Horizon OS (Android 12–14 ARM64),
/// obsługujący kamizelki bHaptics TactSuit X40/X16 (oraz Air), maskę Tactal i opaski Tactosy.
/// Wymusza GattConnectionPriority.High (~11–15 ms), pojedynczy slot latest-frame (zero-alloc),
/// niezawodny EmergencyStop z retry, ERM hold (75 ms), keepalive (800 ms) oraz łagodny auto-reconnect.
/// </summary>
public sealed class AndroidBhapticsBleBridge : IHardwareBridge
{
    public const int DefaultScanTimeoutMs = 12_000; // Poniżej progu Androida 30 s dla "Unoptimized Bluetooth Scan"
    private const double MinBleFrameIntervalMs = 12.0; // ~83 Hz dopasowane do interwału BLE High (~11.25–15 ms)
    private const double BatteryPollFallbackIntervalMs = 15_000.0; // Odczyt baterii BLE co 15 s gdy brak CCCD Notify
    private const double BatteryPollNotifyFallbackIntervalMs = 60_000.0; // Rzadki zapasowy odczyt co 60 s gdy działa Notify
    private const int EmergencyRetryDelayMs = 20;
    private const int EmergencyMaxRetries = 3;
    private const double ConnectAttemptStaleMs = 30_000.0;
    private static readonly int[] ReconnectBackoffMs = [3_000, 6_000, 12_000];

    private readonly Context _context;
    private readonly BhapticsBlePacketEncoder _encoder;
    private readonly IReadOnlyList<ActuatorDefinition> _topology;
    private readonly PeakHoldFrameLatch _latch;
    private readonly float[] _writerGainsScratch;
    private readonly long[] _motorStoppedSinceTicks;
    private readonly long[] _motorKickstartUntilTicks;
    private readonly byte[] _pendingPacketBuffer;
    private readonly byte[] _txSendBuffer;
    private readonly byte[] _lastSentPacketBuffer;
    private readonly byte[] _zeroPacketBuffer;
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly object _gattLock = new();
    private readonly object _txLock = new();
    private readonly object _scanLock = new();
    private readonly object _writerLifecycleLock = new();
    private readonly object _reconnectLock = new();

    private BluetoothManager? _bluetoothManager;
    private BluetoothAdapter? _adapter;
    private BluetoothLeScanner? _scanner;
    private BluetoothGatt? _gatt;
    private BluetoothGattCharacteristic? _txCharacteristic;
    private BluetoothGattCharacteristic? _batteryCharacteristic;
    private BleGattCallback? _gattCallback;
    private BleScanCallback? _scanCallback;
    private CancellationTokenSource? _scanTimeoutCts;
    private CancellationTokenSource? _writerCts;
    private Task? _writerTask;
    private CancellationTokenSource? _reconnectCts;

    private int _intensityPct = 80;
    private float _vibroGamma = BhapticsBlePacketEncoder.DefaultVibroGamma;
    private int _reconnectAttempt;
    private long _connectStartTicks;

    private bool _hasPendingPacket;
    private bool _pendingPacketIsZero;
    private bool _pendingZeroFrame;
    private bool _hasActiveLastSentMotors;
    private bool _burstActiveBraking;
    private bool _pendingZeroAfterHold;
    private long _lastSendTicks;
    private long _vibroBurstStartTicks;

    private volatile bool _pendingEmergencyZero;
    private volatile bool _isScanning;
    private volatile bool _isWriting;
    private volatile bool _isConnecting;
    private volatile bool _manualShutdown;
    private volatile bool _batteryNotifyEnabled;
    private long _lastWriteStartTicks;
    private long _lastBatteryPollTicks;
    private bool _disposed;

    public double MinErmHoldMs { get; set; } = BleWriterSchedule.DefaultBhapticsMinErmHoldMs;
    public double ActiveBrakingMinErmHoldMs { get; set; } = BleWriterSchedule.DefaultBhapticsActiveBrakingMinErmHoldMs;
    public double KickstartColdIdleMs { get; set; } = ErmKickstartHelper.DefaultColdIdleMs;
    public double KickstartDurationMs { get; set; } = 25.0;
    public float KickstartMaxBoost { get; set; } = ErmKickstartHelper.DefaultMaxBoostFraction;

    public string TargetDeviceAddress { get; set; }
    public BhapticsDeviceModel DeviceModel => _encoder.Model;

    /// <summary>Global vibration intensity scaling for this bHaptics device (0-100%, default 80%).</summary>
    public byte IntensityPct
    {
        get => (byte)Volatile.Read(ref _intensityPct);
        set
        {
            int clamped = Math.Clamp((int)value, 0, 100);
            int prev = Interlocked.Exchange(ref _intensityPct, clamped);
            if (clamped == 0 && prev != 0 && IsConnected && !_disposed)
            {
                bool wake = false;
                lock (_txLock)
                {
                    if (_hasActiveLastSentMotors || _hasPendingPacket)
                    {
                        _encoder.EncodeZeroFrameTo(_pendingPacketBuffer);
                        _hasPendingPacket = true;
                        _pendingPacketIsZero = true;
                        _pendingZeroFrame = true;
                        _pendingZeroAfterHold = false;
                        wake = true;
                    }
                }
                if (wake) SignalWriter();
            }
        }
    }

    /// <summary>Wykładnik krzywej perceptualnej ERM (domyślnie <see cref="BhapticsBlePacketEncoder.DefaultVibroGamma"/> = 0.72).</summary>
    public float VibroGamma
    {
        get => Volatile.Read(ref _vibroGamma);
        set => Volatile.Write(
            ref _vibroGamma,
            float.IsFinite(value) && value > 0f ? value : BhapticsBlePacketEncoder.DefaultVibroGamma);
    }

    public string BridgeId => $"lh.bridge.bhaptics.ble.{DeviceModel.ToString().ToLowerInvariant()}";
    public string DeviceName => $"bHaptics BLE ({DeviceModel})";
    public SupportedModalities Modalities => SupportedModalities.Vibration;
    public bool IsConnected { get; private set; }
    public bool IsScanning => _isScanning;
    public byte BatteryLevelPct { get; private set; }
    public bool HasBatteryReading { get; private set; }

    public event Action<DiscoveredBleDevice>? DeviceDiscovered;
    public event Action<bool>? ConnectionStateChanged;
    public event Action<byte>? BatteryLevelChanged;
    public event Action<bool>? ScanStateChanged;

    public static bool IsTactosyDeviceName(string? name) =>
        DiscoveredBleDevice.IsTactosyDeviceName(name);

    public AndroidBhapticsBleBridge(
        Context context,
        string targetDeviceAddress = "",
        BhapticsDeviceModel model = BhapticsDeviceModel.TactSuitX40,
        BhapticsGattProfile? gattProfile = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        TargetDeviceAddress = targetDeviceAddress;
        _encoder = new BhapticsBlePacketEncoder(model, gattProfile);
        _topology = model switch
        {
            BhapticsDeviceModel.TactSuitX16 => DeviceTopologies.CreateBhapticsX16(),
            BhapticsDeviceModel.TactalHead => DeviceTopologies.CreateBhapticsTactal(),
            BhapticsDeviceModel.TactosyArmLeft or BhapticsDeviceModel.TactosyArm => DeviceTopologies.CreateBhapticsTactosyArm(isLeft: true),
            BhapticsDeviceModel.TactosyArmRight => DeviceTopologies.CreateBhapticsTactosyArm(isLeft: false),
            BhapticsDeviceModel.Tactosy2ArmLeft => DeviceTopologies.CreateBhapticsTactosy2Arm(isLeft: true),
            BhapticsDeviceModel.Tactosy2ArmRight => DeviceTopologies.CreateBhapticsTactosy2Arm(isLeft: false),
            _ => DeviceTopologies.CreateBhapticsX40()
        };
        _latch = new PeakHoldFrameLatch(_topology.Count, MinBleFrameIntervalMs);
        _writerGainsScratch = new float[_topology.Count];
        _motorStoppedSinceTicks = new long[_topology.Count];
        _motorKickstartUntilTicks = new long[_topology.Count];

        int packetLen = _encoder.PacketByteLength;
        _pendingPacketBuffer = new byte[packetLen];
        _txSendBuffer = new byte[packetLen];
        _lastSentPacketBuffer = new byte[packetLen];
        _zeroPacketBuffer = new byte[packetLen];
    }

    public ActuatorLatencyProfile GetLatencyProfile() => ActuatorLatencyProfile.Erm;
    public float MaxTextureModulationHz => 14f;
    public IReadOnlyList<ActuatorDefinition> GetActuatorTopology() => _topology;

    /// <summary>
    /// Próbuje połączyć się z urządzeniem bHaptics o zapisanym adresie MAC, jeśli jest ono już
    /// połączone w profilu GATT lub sparowane w systemowym menu Bluetooth Androida.
    /// </summary>
    public bool TryConnectFromSystemBluetooth()
    {
        if (_disposed) return false;
        if (IsConnected) return true;
        if (IsConnectAttemptActive()) return false;

        string targetAddr = TargetDeviceAddress?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(targetAddr)) return false;

        try
        {
            EnsureAdapter();
            if (_adapter == null || !_adapter.IsEnabled) return false;

            // 1. Sprawdź urządzenia aktualnie połączone na poziomie profilu GATT w systemie Android
            var gattDevices = _bluetoothManager?.GetConnectedDevices(ProfileType.Gatt);
            if (gattDevices != null)
            {
                foreach (var dev in gattDevices)
                {
                    if (dev == null) continue;
                    string? addr = null;
                    try { addr = dev.Address; } catch { }
                    if (!string.IsNullOrWhiteSpace(addr) &&
                        string.Equals(addr, targetAddr, StringComparison.OrdinalIgnoreCase))
                    {
                        return ConnectToDevice(dev, resetReconnectCounter: false);
                    }
                }
            }

            // 2. Sprawdź urządzenia sparowane w systemowym menu Bluetooth Androida (BondedDevices)
            var bonded = _adapter.BondedDevices;
            if (bonded != null)
            {
                foreach (var dev in bonded)
                {
                    if (dev == null) continue;
                    string? addr = null;
                    try { addr = dev.Address; } catch { }
                    if (!string.IsNullOrWhiteSpace(addr) &&
                        string.Equals(addr, targetAddr, StringComparison.OrdinalIgnoreCase))
                    {
                        return ConnectToDevice(dev, resetReconnectCounter: false);
                    }
                }
            }
        }
        catch
        {
            // Izolacja SecurityException (brak BLUETOOTH_CONNECT) lub brak stosu BLE
        }

        return false;
    }

    public void StartScan(int timeoutMs = DefaultScanTimeoutMs)
    {
        if (_disposed) return;
        try
        {
            EnsureAdapter();
            if (_adapter == null || !_adapter.IsEnabled) return;
            _scanner = _adapter.BluetoothLeScanner;
            if (_scanner == null) return;

            int clampedTimeoutMs = Math.Clamp(timeoutMs, 2_000, 25_000);
            CancellationToken timeoutToken;
            bool stateChanged;

            lock (_scanLock)
            {
                _scanTimeoutCts?.Cancel();
                _scanTimeoutCts?.Dispose();
                _scanTimeoutCts = new CancellationTokenSource();
                timeoutToken = _scanTimeoutCts.Token;

                _scanCallback ??= new BleScanCallback(this);
                try { _scanner.StopScan(_scanCallback); } catch { }

                var settings = new ScanSettings.Builder()
                    .SetScanMode(global::Android.Bluetooth.LE.ScanMode.LowLatency)!
                    .Build();
                _scanner.StartScan(null, settings, _scanCallback);
                stateChanged = !_isScanning;
                _isScanning = true;
            }

            if (stateChanged)
            {
                ScanStateChanged?.Invoke(true);
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(clampedTimeoutMs, timeoutToken).ConfigureAwait(false);
                    if (!timeoutToken.IsCancellationRequested)
                    {
                        StopScan();
                    }
                }
                catch (global::System.OperationCanceledException)
                {
                }
            });
        }
        catch
        {
            // Brak uprawnień BLUETOOTH_SCAN lub niedostępny stos BLE
        }
    }

    public void StopScan()
    {
        bool wasScanning;
        lock (_scanLock)
        {
            wasScanning = _isScanning;
            _isScanning = false;
            try { _scanTimeoutCts?.Cancel(); } catch { }
            try { _scanTimeoutCts?.Dispose(); } catch { }
            _scanTimeoutCts = null;

            if (_scanner != null && _scanCallback != null)
            {
                try { _scanner.StopScan(_scanCallback); } catch { }
            }
        }

        if (wasScanning)
        {
            ScanStateChanged?.Invoke(false);
        }
    }

    public bool Initialize()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return ConnectByAddressInternal(resetReconnectCounter: true);
    }

    private bool ConnectByAddressInternal(bool resetReconnectCounter)
    {
        if (_disposed) return false;
        if (string.IsNullOrWhiteSpace(TargetDeviceAddress)) return false;

        try
        {
            EnsureAdapter();
            if (_adapter == null || !_adapter.IsEnabled) return false;

            var device = _adapter.GetRemoteDevice(TargetDeviceAddress.Trim().ToUpperInvariant());
            if (device == null) return false;

            return ConnectToDevice(device, resetReconnectCounter);
        }
        catch
        {
            // Nieprawidłowy adres MAC lub brak uprawnień BLUETOOTH_CONNECT
            return false;
        }
    }

    private bool ConnectToDevice(BluetoothDevice device, bool resetReconnectCounter)
    {
        if (_disposed) return false;

        _manualShutdown = false;
        if (resetReconnectCounter)
            ResetAutoReconnect();
        else
            CancelAutoReconnect();

        StopScan();
        StopWriterLoop();

        try
        {
            BluetoothGatt? gatt;
            lock (_gattLock)
            {
                try { _gatt?.Close(); } catch { }
                _isWriting = false;
                _isConnecting = true;
                Volatile.Write(ref _connectStartTicks, Stopwatch.GetTimestamp());
                _pendingEmergencyZero = false;
                ClearTxState();
                _gattCallback = new BleGattCallback(this);
                _gatt = device.ConnectGatt(_context, autoConnect: false, _gattCallback, BluetoothTransports.Le);
                gatt = _gatt;
                if (gatt == null)
                {
                    _isConnecting = false;
                }
            }

            if (gatt != null)
            {
                StartWriterLoop();
                return true;
            }

            return false;
        }
        catch
        {
            _isConnecting = false;
            return false;
        }
    }

    private bool IsConnectAttemptActive()
    {
        if (!_isConnecting) return false;
        long started = Volatile.Read(ref _connectStartTicks);
        if (started == 0) return false;
        double elapsedMs = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
        if (elapsedMs >= ConnectAttemptStaleMs)
        {
            _isConnecting = false;
            return false;
        }
        return true;
    }

    private void CancelAutoReconnect()
    {
        lock (_reconnectLock)
        {
            try { _reconnectCts?.Cancel(); } catch { }
            try { _reconnectCts?.Dispose(); } catch { }
            _reconnectCts = null;
        }
    }

    private void ResetAutoReconnect()
    {
        lock (_reconnectLock)
        {
            _reconnectAttempt = 0;
            try { _reconnectCts?.Cancel(); } catch { }
            try { _reconnectCts?.Dispose(); } catch { }
            _reconnectCts = null;
        }
    }

    private void ScheduleAutoReconnect()
    {
        if (_manualShutdown || _disposed || IsConnected || string.IsNullOrWhiteSpace(TargetDeviceAddress))
            return;

        int delayMs;
        CancellationToken ct;
        lock (_reconnectLock)
        {
            if (_manualShutdown || _disposed || IsConnected || _reconnectAttempt >= ReconnectBackoffMs.Length)
                return;

            delayMs = ReconnectBackoffMs[_reconnectAttempt++];
            try { _reconnectCts?.Cancel(); } catch { }
            try { _reconnectCts?.Dispose(); } catch { }
            _reconnectCts = new CancellationTokenSource();
            ct = _reconnectCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || _manualShutdown || _disposed || IsConnected)
                    return;

                if (!TryConnectFromSystemBluetooth())
                {
                    bool started = ConnectByAddressInternal(resetReconnectCounter: false);
                    if (!started && !ct.IsCancellationRequested && !_manualShutdown && !_disposed && !IsConnected)
                    {
                        ScheduleAutoReconnect();
                    }
                }
            }
            catch (global::System.OperationCanceledException)
            {
            }
            catch
            {
            }
        }, ct);
    }

    public void Shutdown()
    {
        _ = ShutdownAndReturnPendingWriter();
    }

    private Task? ShutdownAndReturnPendingWriter()
    {
        _manualShutdown = true;
        ResetAutoReconnect();
        StopScan();
        Task? pendingWriter = StopWriterLoop();

        lock (_gattLock)
        {
            IsConnected = false;
            _isConnecting = false;
            _isWriting = false;
            _pendingEmergencyZero = false;
            _batteryNotifyEnabled = false;
            HasBatteryReading = false;
            BatteryLevelPct = 0;
            _txCharacteristic = null;
            _batteryCharacteristic = null;
            _latch.Reset();
            ClearTxState();
            try
            {
                _gatt?.Disconnect();
                _gatt?.Close();
            }
            catch { }
            _gatt = null;
        }
        ConnectionStateChanged?.Invoke(false);
        return pendingWriter;
    }

    private void ClearTxState()
    {
        lock (_txLock)
        {
            Array.Clear(_pendingPacketBuffer);
            Array.Clear(_lastSentPacketBuffer);
            Array.Clear(_motorStoppedSinceTicks);
            Array.Clear(_motorKickstartUntilTicks);
            _hasPendingPacket = false;
            _pendingPacketIsZero = false;
            _pendingZeroFrame = false;
            _hasActiveLastSentMotors = false;
            _burstActiveBraking = false;
            _pendingZeroAfterHold = false;
            _lastSendTicks = 0;
            _vibroBurstStartTicks = 0;
        }
    }

    public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems = null)
        => SubmitFrame(actuatorGains, ems, VibroFrameHints.Default);

    public void SubmitFrame(ReadOnlySpan<float> actuatorGains, EmsFrameParameters? ems, in VibroFrameHints hints)
    {
        if (!IsConnected || _disposed || _txCharacteristic == null) return;

        // Peak-Hold Latch: accumulate peaks and frame hints between BLE (~12 ms) intervals
        _latch.Latch(actuatorGains, ems, in hints);
        SignalWriter();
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

    /// <summary>
    /// Natychmiastowe awaryjne wyzerowanie wszystkich silników z ominięciem ERM hold
    /// oraz asynchronicznym retry (do 3 prób co 20 ms) na wypadek Androidowego <c>mDeviceBusy</c>.
    /// </summary>
    public void EmergencyStop()
    {
        _latch.Reset();
        ClearTxState();
        _pendingEmergencyZero = true;

        bool sentImmediately = false;
        lock (_gattLock)
        {
            if (_gatt == null || _txCharacteristic == null)
            {
                _pendingEmergencyZero = false;
                return;
            }

            if (!_isWriting)
            {
                _isWriting = true;
                long nowTicks = Stopwatch.GetTimestamp();
                _lastWriteStartTicks = nowTicks;
                sentImmediately = WriteGattPacketImmediate(_gatt, _txCharacteristic, _zeroPacketBuffer);
                if (sentImmediately)
                {
                    _pendingEmergencyZero = false;
                    lock (_txLock) { _lastSendTicks = nowTicks; }
                }
                else
                {
                    _isWriting = false;
                }
            }
        }

        if (sentImmediately)
            return;

        SignalWriter();

        // Android 12–14 odrzuca równoczesny zapis GATT (mDeviceBusy) — ponawiamy max 3× co 20 ms.
        _ = Task.Run(async () =>
        {
            try
            {
                for (int attempt = 0; attempt < EmergencyMaxRetries; attempt++)
                {
                    if (!_pendingEmergencyZero || _manualShutdown)
                        return;

                    await Task.Delay(EmergencyRetryDelayMs).ConfigureAwait(false);
                    if (!_pendingEmergencyZero || _manualShutdown)
                        return;

                    lock (_gattLock)
                    {
                        if (!_pendingEmergencyZero || _manualShutdown || _gatt == null || _txCharacteristic == null)
                        {
                            if (_gatt == null || _txCharacteristic == null)
                                _pendingEmergencyZero = false;
                            return;
                        }

                        long nowTicks = Stopwatch.GetTimestamp();
                        if (WriteGattPacketImmediate(_gatt, _txCharacteristic, _zeroPacketBuffer))
                        {
                            _isWriting = true;
                            _lastWriteStartTicks = nowTicks;
                            _pendingEmergencyZero = false;
                            ClearTxState();
                            lock (_txLock) { _lastSendTicks = nowTicks; }
                            return;
                        }
                    }
                }
            }
            catch
            {
                // Kill-switch nie może rzucić nieobsłużonego wyjątku
            }
        });
    }

    private void StartWriterLoop()
    {
        StopWriterLoop();

        lock (_writerLifecycleLock)
        {
            _writerCts = new CancellationTokenSource();
            var ct = _writerCts.Token;
            _writerTask = Task.Run(async () =>
            {
                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        try
                        {
                            long nowTicks = Stopwatch.GetTimestamp();
                            bool readyToTx = IsConnected && _txCharacteristic != null;

                            double writeElapsedMs = _isWriting && _lastWriteStartTicks != 0
                                ? (nowTicks - _lastWriteStartTicks) * 1000.0 / Stopwatch.Frequency
                                : 0.0;
                            if (_isWriting && writeElapsedMs >= BleWriterSchedule.DefaultBhapticsWriteTimeoutMs)
                            {
                                _isWriting = false;
                                writeElapsedMs = 0.0;
                            }

                            // 1. Najwyższy priorytet: oczekujący EmergencyStop (omija ERM hold i latch)
                            if (readyToTx && _pendingEmergencyZero && !_isWriting)
                            {
                                bool sentEmergency = false;
                                lock (_gattLock)
                                {
                                    if (_gatt != null && _txCharacteristic != null && IsConnected)
                                    {
                                        _isWriting = true;
                                        long sentAt = Stopwatch.GetTimestamp();
                                        _lastWriteStartTicks = sentAt;
                                        sentEmergency = WriteGattPacketImmediate(_gatt, _txCharacteristic, _zeroPacketBuffer);
                                        if (sentEmergency)
                                        {
                                            _pendingEmergencyZero = false;
                                            ClearTxState();
                                            lock (_txLock) { _lastSendTicks = sentAt; }
                                        }
                                        else
                                        {
                                            _isWriting = false;
                                        }
                                    }
                                    else
                                    {
                                        _pendingEmergencyZero = false;
                                    }
                                }

                                if (sentEmergency)
                                    continue;

                                await Task.Delay(10, ct).ConfigureAwait(false);
                                continue;
                            }

                            // 2. Consume Peak-Hold (~12 ms), apply ERM cold-start kickstart, and encode zero-alloc packet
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
                                                ? BleWriterSchedule.DefaultBhapticsKeepaliveIntervalMs
                                                : (nowTicks - _lastSendTicks) * 1000.0 / Stopwatch.Frequency;
                                            bool isDuplicateOfActive = _hasActiveLastSentMotors &&
                                                !(_hasPendingPacket && !_pendingPacketIsZero) &&
                                                !_pendingZeroFrame &&
                                                sinceSendMs < BleWriterSchedule.DefaultBhapticsKeepaliveIntervalMs &&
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

                            // 3. Handle ERM hold and keepalive (800 ms when motors remain active)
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
                                            ? BleWriterSchedule.DefaultBhapticsKeepaliveIntervalMs
                                            : (nowTicks - _lastSendTicks) * 1000.0 / Stopwatch.Frequency;
                                        nextKeepaliveRemMs = BleWriterSchedule.DefaultBhapticsKeepaliveIntervalMs - sinceSendMs;

                                        if (!_isWriting && nextKeepaliveRemMs <= 0.0)
                                        {
                                            Buffer.BlockCopy(_lastSentPacketBuffer, 0, _pendingPacketBuffer, 0, _pendingPacketBuffer.Length);
                                            _hasPendingPacket = true;
                                            _pendingPacketIsZero = false;
                                            nextKeepaliveRemMs = BleWriterSchedule.DefaultBhapticsKeepaliveIntervalMs;
                                        }
                                    }

                                    hasQueuedPacket = _hasPendingPacket || _pendingZeroFrame || _pendingEmergencyZero;
                                }
                            }

                            // 4. Wysyłka najnowszego pakietu (pojedynczy slot latest-frame, zero alokacji)
                            if (readyToTx && !_isWriting && hasQueuedPacket)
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
                                    bool writeStarted = false;
                                    bool stillConnected = false;
                                    lock (_gattLock)
                                    {
                                        if (_gatt != null && _txCharacteristic != null && IsConnected)
                                        {
                                            stillConnected = true;
                                            _isWriting = true;
                                            long sentAt = Stopwatch.GetTimestamp();
                                            _lastWriteStartTicks = sentAt;
                                            writeStarted = WriteGattPacketImmediate(_gatt, _txCharacteristic, _txSendBuffer);
                                            if (writeStarted)
                                            {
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
                                            }
                                            else
                                            {
                                                _isWriting = false;
                                            }
                                        }
                                    }

                                    if (writeStarted)
                                        continue;

                                    if (stillConnected)
                                    {
                                        if (sendIsZero)
                                        {
                                            lock (_txLock)
                                            {
                                                if (!_hasPendingPacket)
                                                    _pendingZeroFrame = true;
                                            }
                                        }
                                        await Task.Delay(10, ct).ConfigureAwait(false);
                                        continue;
                                    }
                                }
                            }

                            // 5. Odczyt baterii (CCCD Notify fallback co 60 s lub polling co 15 s)
                            double batteryPollIntervalMs = _batteryNotifyEnabled
                                ? BatteryPollNotifyFallbackIntervalMs
                                : BatteryPollFallbackIntervalMs;
                            bool hasBattChar = _batteryCharacteristic != null;
                            double nextBatteryPollRemMs = double.PositiveInfinity;

                            if (readyToTx && hasBattChar)
                            {
                                double sincePollMs = _lastBatteryPollTicks == 0
                                    ? batteryPollIntervalMs
                                    : (nowTicks - _lastBatteryPollTicks) * 1000.0 / Stopwatch.Frequency;
                                nextBatteryPollRemMs = batteryPollIntervalMs - sincePollMs;

                                if (!_isWriting && nextBatteryPollRemMs <= 0.0)
                                {
                                    _lastBatteryPollTicks = nowTicks;
                                    nextBatteryPollRemMs = batteryPollIntervalMs;
                                    lock (_gattLock)
                                    {
                                        if (_gatt != null && _batteryCharacteristic != null && IsConnected)
                                        {
                                            _isWriting = true;
                                            _lastWriteStartTicks = Stopwatch.GetTimestamp();
                                            bool readStarted = false;
                                            try { readStarted = _gatt.ReadCharacteristic(_batteryCharacteristic); } catch { }
                                            if (!readStarted)
                                                _isWriting = false;
                                        }
                                    }
                                }
                            }

                            bool anyPending;
                            lock (_txLock)
                            {
                                anyPending = _hasPendingPacket || _pendingZeroFrame || _pendingEmergencyZero;
                            }

                            int latchWaitMs = readyToTx ? _latch.GetRemainingWaitMs(nowTicks) : Timeout.Infinite;
                            int waitMs = BleWriterSchedule.ComputeBhapticsWaitMs(
                                isConnected: readyToTx,
                                isWriting: _isWriting,
                                writeElapsedMs: writeElapsedMs,
                                hasQueuedPacket: anyPending,
                                latchRemainingWaitMs: latchWaitMs,
                                hasBatteryCharacteristic: hasBattChar,
                                nextBatteryPollRemainingMs: nextBatteryPollRemMs,
                                remainingErmHoldMs: remainingErmHoldMs,
                                nextKeepaliveRemainingMs: nextKeepaliveRemMs);

                            if (waitMs == 0)
                            {
                                if (!readyToTx) waitMs = Timeout.Infinite;
                                else continue;
                            }

                            await _wakeSignal.WaitAsync(waitMs, ct).ConfigureAwait(false);
                        }
                        catch (global::System.OperationCanceledException)
                        {
                            break;
                        }
                        catch
                        {
                            await Task.Delay(50, ct).ConfigureAwait(false);
                        }
                    }
                }
                catch (global::System.OperationCanceledException)
                {
                }
            }, ct);
        }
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
            ? Math.Min(MinErmHoldMs, ActiveBrakingMinErmHoldMs)
            : MinErmHoldMs;

    private bool IsMotorColdLocked(int motorIndex, long nowTicks)
    {
        long stoppedTicks = _motorStoppedSinceTicks[motorIndex];
        if (stoppedTicks == 0)
            return true;
        if (stoppedTicks < 0)
            return false;

        double idleMs = (nowTicks - stoppedTicks) * 1000.0 / Stopwatch.Frequency;
        return idleMs >= KickstartColdIdleMs;
    }

    private void ApplyColdStartKickstartLocked(long nowTicks, float peakSharpness)
    {
        long kickstartDurationTicks = (long)Math.Round(Math.Max(0.0, KickstartDurationMs) * Stopwatch.Frequency / 1000.0);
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
                        KickstartMaxBoost);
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

    private static bool IsAllZero(ReadOnlySpan<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] != 0)
                return false;
        }
        return true;
    }

    private Task? StopWriterLoop()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_writerLifecycleLock)
        {
            cts = _writerCts;
            task = _writerTask;
            _writerCts = null;
            _writerTask = null;
        }

        try { cts?.Cancel(); } catch { }
        SignalWriter();

        bool exited = true;
        if (task != null)
        {
            try { exited = task.Wait(400); }
            catch { exited = task.IsCompleted; }
        }

        if (exited || task == null)
        {
            try { cts?.Dispose(); } catch { }
            return null;
        }

        if (cts != null)
        {
            _ = task.ContinueWith(
                static (_, state) =>
                {
                    try { ((CancellationTokenSource)state!).Dispose(); } catch { }
                },
                cts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return task;
    }

    private static bool WriteGattPacketImmediate(BluetoothGatt gatt, BluetoothGattCharacteristic characteristic, byte[] payload)
    {
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
            {
                int status = gatt.WriteCharacteristic(characteristic, payload, (int)GattWriteType.NoResponse);
                return status == (int)CurrentBluetoothStatusCodes.Success;
            }
            else
            {
#pragma warning disable CA1422
                characteristic.WriteType = GattWriteType.NoResponse;
                characteristic.SetValue(payload);
                return gatt.WriteCharacteristic(characteristic);
#pragma warning restore CA1422
            }
        }
        catch
        {
            return false;
        }
    }

    private void EnsureAdapter()
    {
        _bluetoothManager ??= _context.GetSystemService(Context.BluetoothService) as BluetoothManager;
        _adapter ??= _bluetoothManager?.Adapter;
    }

    private sealed class BleScanCallback(AndroidBhapticsBleBridge owner) : ScanCallback
    {
        public override void OnScanResult(ScanCallbackType callbackType, ScanResult? result)
        {
            try
            {
                var device = result?.Device;
                if (device == null) return;
                string name = string.Empty;
                try { name = device.Name ?? string.Empty; } catch { }
                if (string.IsNullOrWhiteSpace(name))
                {
                    name = result?.ScanRecord?.DeviceName ?? string.Empty;
                }
                if (string.IsNullOrEmpty(name)) return;

                if (name.Contains("Tact", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("bHaptics", StringComparison.OrdinalIgnoreCase))
                {
                    owner.DeviceDiscovered?.Invoke(new DiscoveredBleDevice(name, device.Address ?? string.Empty, result?.Rssi ?? -99));
                }
            }
            catch
            {
                // Izolacja SecurityException podczas skanowania BLE
            }
        }
    }

    private sealed class BleGattCallback(AndroidBhapticsBleBridge owner) : BluetoothGattCallback
    {
        public override void OnConnectionStateChange(BluetoothGatt? gatt, GattStatus status, ProfileState newState)
        {
            if (gatt == null) return;
            try
            {
                if (newState == ProfileState.Connected)
                {
                    // Wymuszenie minimalnego opóźnienia ~11–15 ms (Connection Priority High)
                    gatt.RequestConnectionPriority(GattConnectionPriority.High);
                    gatt.DiscoverServices();
                }
                else if (newState == ProfileState.Disconnected)
                {
                    bool wasActive = false;
                    bool shouldReconnect = false;
                    lock (owner._gattLock)
                    {
                        try { gatt.Close(); } catch { }
                        if (ReferenceEquals(owner._gatt, gatt))
                        {
                            owner._gatt = null;
                            owner.IsConnected = false;
                            owner._isConnecting = false;
                            owner._isWriting = false;
                            owner._pendingEmergencyZero = false;
                            owner._batteryNotifyEnabled = false;
                            owner.HasBatteryReading = false;
                            owner.BatteryLevelPct = 0;
                            owner._txCharacteristic = null;
                            owner._batteryCharacteristic = null;
                            owner._latch.Reset();
                            owner.ClearTxState();
                            wasActive = true;
                            shouldReconnect = !owner._manualShutdown && !owner._disposed;
                        }
                    }

                    if (wasActive)
                    {
                        owner.ConnectionStateChanged?.Invoke(false);
                        if (shouldReconnect)
                        {
                            owner.ScheduleAutoReconnect();
                        }
                    }
                }
            }
            catch
            {
                try { gatt.Close(); } catch { }
            }
        }

        public override void OnServicesDiscovered(BluetoothGatt? gatt, GattStatus status)
        {
            if (gatt == null || status != GattStatus.Success) return;

            try
            {
                var serviceUuid = UUID.FromString(owner._encoder.Profile.ServiceUuid.ToString());
                var txUuid = UUID.FromString(owner._encoder.Profile.TxCharacteristicUuid.ToString());

                var service = gatt.GetService(serviceUuid);
                var txChar = service?.GetCharacteristic(txUuid);
                if (txChar != null)
                {
                    // Charakterystyka baterii: najpierw natywna bHaptics (0x0008), fallback na standardowy BLE BAS (0x180F / 0x2A19)
                    var bhBattUuid = UUID.FromString(BhapticsGattProfile.BhapticsBatteryCharacteristicUuid.ToString());
                    var battChar = service?.GetCharacteristic(bhBattUuid);
                    if (battChar == null)
                    {
                        var basSvc = gatt.GetService(UUID.FromString(BhapticsGattProfile.StandardBatteryServiceUuid.ToString()));
                        battChar = basSvc?.GetCharacteristic(UUID.FromString(BhapticsGattProfile.StandardBatteryLevelCharacteristicUuid.ToString()));
                    }

                    owner._txCharacteristic = txChar;
                    owner._batteryCharacteristic = battChar;
                    owner._batteryNotifyEnabled = false;
                    owner._lastBatteryPollTicks = 0;
                    owner._isConnecting = false;
                    owner.IsConnected = true;
                    owner.ResetAutoReconnect();
                    owner.ConnectionStateChanged?.Invoke(true);

                    bool gattOpInFlight = false;
                    if (battChar != null)
                    {
                        try
                        {
                            gatt.SetCharacteristicNotification(battChar, true);
                            var cccd = battChar.GetDescriptor(UUID.FromString(BhapticsGattProfile.ClientCharacteristicConfigUuid.ToString()));
                            if (cccd != null && BluetoothGattDescriptor.EnableNotificationValue != null)
                            {
                                owner._batteryNotifyEnabled = false;
                                owner._isWriting = true;
                                owner._lastWriteStartTicks = Stopwatch.GetTimestamp();
                                if (OperatingSystem.IsAndroidVersionAtLeast(33))
                                {
                                    int res = gatt.WriteDescriptor(cccd, BluetoothGattDescriptor.EnableNotificationValue.ToArray());
                                    gattOpInFlight = res == (int)CurrentBluetoothStatusCodes.Success;
                                }
                                else
                                {
#pragma warning disable CA1422
                                    cccd.SetValue(BluetoothGattDescriptor.EnableNotificationValue.ToArray());
                                    gattOpInFlight = gatt.WriteDescriptor(cccd);
#pragma warning restore CA1422
                                }
                                if (!gattOpInFlight) owner._isWriting = false;
                            }
                            else
                            {
                                owner._lastBatteryPollTicks = Stopwatch.GetTimestamp();
                                owner._isWriting = true;
                                owner._lastWriteStartTicks = Stopwatch.GetTimestamp();
                                gattOpInFlight = gatt.ReadCharacteristic(battChar);
                                if (!gattOpInFlight) owner._isWriting = false;
                            }
                        }
                        catch
                        {
                            owner._isWriting = false;
                            gattOpInFlight = false;
                        }
                    }

                    if (!gattOpInFlight)
                    {
                        owner.SignalWriter();
                    }
                }
            }
            catch
            {
                owner._isWriting = false;
            }
        }

        public override void OnDescriptorWrite(BluetoothGatt? gatt, BluetoothGattDescriptor? descriptor, GattStatus status)
        {
            if (descriptor?.Characteristic != null && IsBatteryCharacteristic(descriptor.Characteristic))
            {
                owner._batteryNotifyEnabled = status == GattStatus.Success;
            }

            bool readStarted = false;
            if (gatt != null && owner._batteryCharacteristic != null && owner.IsConnected)
            {
                owner._lastBatteryPollTicks = Stopwatch.GetTimestamp();
                owner._isWriting = true;
                owner._lastWriteStartTicks = Stopwatch.GetTimestamp();
                try { readStarted = gatt.ReadCharacteristic(owner._batteryCharacteristic); } catch { }
            }

            if (!readStarted)
            {
                owner._isWriting = false;
                owner.SignalWriter();
            }
        }

        public override void OnCharacteristicRead(BluetoothGatt gatt, BluetoothGattCharacteristic characteristic, byte[] value, GattStatus status)
        {
            if (status == GattStatus.Success && IsBatteryCharacteristic(characteristic))
            {
                owner.ApplyBatteryPayload(value);
            }
            owner._isWriting = false;
            owner.SignalWriter();
        }

#pragma warning disable CA1422
        public override void OnCharacteristicRead(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic, GattStatus status)
        {
            if (status == GattStatus.Success && characteristic != null && IsBatteryCharacteristic(characteristic))
            {
                owner.ApplyBatteryPayload(characteristic.GetValue());
            }
            owner._isWriting = false;
            owner.SignalWriter();
        }

        public override void OnCharacteristicChanged(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic)
        {
            if (characteristic != null && IsBatteryCharacteristic(characteristic))
            {
                owner.ApplyBatteryPayload(characteristic.GetValue());
            }
        }
#pragma warning restore CA1422

        public override void OnCharacteristicChanged(BluetoothGatt gatt, BluetoothGattCharacteristic characteristic, byte[] value)
        {
            if (IsBatteryCharacteristic(characteristic))
            {
                owner.ApplyBatteryPayload(value);
            }
        }

        private bool IsBatteryCharacteristic(BluetoothGattCharacteristic characteristic)
        {
            string? uuid = characteristic.Uuid?.ToString();
            if (string.IsNullOrWhiteSpace(uuid)) return false;
            return string.Equals(uuid, BhapticsGattProfile.BhapticsBatteryCharacteristicUuid.ToString(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(uuid, BhapticsGattProfile.StandardBatteryLevelCharacteristicUuid.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        public override void OnCharacteristicWrite(BluetoothGatt? gatt, BluetoothGattCharacteristic? characteristic, GattStatus status)
        {
            owner._isWriting = false;
            owner.SignalWriter();
        }
    }

    private void ApplyBatteryPayload(byte[]? data)
    {
        if (data == null || data.Length == 0) return;
        int rawPct = data.Length >= 2
            ? (data[0] | (data[1] << 8))
            : data[0];
        if (rawPct < 0 || rawPct > 100)
        {
            // Niektóre firmware'y mogą zwrócić sam bajt 0..100 w data[0] + śmieć w data[1]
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        EmergencyStop();
        Task? pendingWriter = ShutdownAndReturnPendingWriter();
        if (pendingWriter == null || pendingWriter.IsCompleted)
        {
            _wakeSignal.Dispose();
        }
        else
        {
            _ = pendingWriter.ContinueWith(
                static (_, state) =>
                {
                    try { ((SemaphoreSlim)state!).Dispose(); } catch { }
                },
                _wakeSignal,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }
}
