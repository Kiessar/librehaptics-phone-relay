using System.Collections.Concurrent;
using System.Diagnostics;
using LibreHaptics.HAL;

namespace LibreHaptics.Player.Tests;

public sealed class BleBridgeStateMachineTests
{
    [Fact]
    public void NameFilters_DistinguishBhapticsAndTrueGear_DespiteSharedNusUuid()
    {
        Assert.Equal(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, TrueGearBlePacketEncoder.ServiceUuid);
        Assert.Equal(BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);

        Assert.True(BleDeviceNameFilters.IsBhapticsName("TactSuit X40"));
        Assert.True(BleDeviceNameFilters.IsBhapticsName("TactSuit Air"));
        Assert.True(BleDeviceNameFilters.IsBhapticsName("Tactosy2_L"));
        Assert.True(BleDeviceNameFilters.IsBhapticsName("Tactal"));
        Assert.False(BleDeviceNameFilters.IsBhapticsName("Truegear-Vest"));
        Assert.False(BleDeviceNameFilters.IsBhapticsName(string.Empty));

        Assert.True(BleDeviceNameFilters.IsTrueGearName("Truegear-Vest"));
        Assert.True(BleDeviceNameFilters.IsTrueGearName("truegear me02"));
        Assert.False(BleDeviceNameFilters.IsTrueGearName("TactSuit X40"));
        Assert.False(BleDeviceNameFilters.IsTrueGearName(null));
    }

    [Fact]
    public async Task BhapticsBridge_BatteryNotifySuccessVsFailure_And_PayloadParsing()
    {
        var transportOk = new FakeBleGattTransport
        {
            EnableNotificationsResult = true,
            ReadResponses =
            {
                [BhapticsGattProfile.BhapticsBatteryCharacteristicUuid] = [88, 0] // uint16 LE = 88%
            }
        };
        transportOk.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);
        transportOk.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.BhapticsBatteryCharacteristicUuid);

        var scanner = new FakeBleScanner();
        using var bridgeOk = new BhapticsBleBridge(
            transportOk,
            scanner,
            BhapticsDeviceModel.TactSuitX40,
            options: new BhapticsBridgeOptions
            {
                NotifyBatteryPollIntervalMs = 200,
                FallbackBatteryPollIntervalMs = 20,
                ReconnectDelaysMs = []
            });

        Assert.True(await bridgeOk.ConnectAsync("AA:BB:CC:DD:EE:01"));
        Assert.True(bridgeOk.HasBatteryReading);
        Assert.Equal((byte)88, bridgeOk.BatteryLevelPct);

        // Emit notification with firmware trailing garbage in byte[1] (> 100 uint16 -> fallback to byte[0])
        transportOk.RaiseNotification(BhapticsGattProfile.BhapticsBatteryCharacteristicUuid, [42, 0xFE]);
        Assert.Equal((byte)42, bridgeOk.BatteryLevelPct);

        // Verify fallback polling runs fast (~20 ms) when CCCD enable fails
        var transportFailNotify = new FakeBleGattTransport
        {
            EnableNotificationsResult = false,
            ReadResponses =
            {
                [BhapticsGattProfile.StandardBatteryLevelCharacteristicUuid] = [61]
            }
        };
        transportFailNotify.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);
        transportFailNotify.AddCharacteristic(BhapticsGattProfile.StandardBatteryServiceUuid, BhapticsGattProfile.StandardBatteryLevelCharacteristicUuid);

        using var bridgeFallback = new BhapticsBleBridge(
            transportFailNotify,
            new FakeBleScanner(),
            BhapticsDeviceModel.TactSuitX16,
            options: new BhapticsBridgeOptions
            {
                NotifyBatteryPollIntervalMs = 5_000,
                FallbackBatteryPollIntervalMs = 25,
                ReconnectDelaysMs = []
            });

        Assert.True(await bridgeFallback.ConnectAsync("AA:BB:CC:DD:EE:02"));
        Assert.Equal((byte)61, bridgeFallback.BatteryLevelPct);

        transportFailNotify.ReadResponses[BhapticsGattProfile.StandardBatteryLevelCharacteristicUuid] = [55];
        Assert.True(SpinWait.SpinUntil(() => bridgeFallback.BatteryLevelPct == 55, 800));
    }

    [Fact]
    public async Task BhapticsBridge_EnforcesErmHold_Keepalive_IntensityZero_And_EmergencyStopFlush()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);

        using var bridge = new BhapticsBleBridge(
            transport,
            new FakeBleScanner(),
            BhapticsDeviceModel.TactSuitX16,
            initialIntensityPct: 100,
            options: new BhapticsBridgeOptions
            {
                MinIntervalMs = 10.0,
                MinErmHoldMs = 80.0,
                KeepaliveIntervalMs = 140.0,
                EmergencyRetryDelayMs = 5,
                DisposeEmergencyWaitMs = 100,
                ReconnectDelaysMs = []
            });

        Assert.True(await bridge.ConnectAsync("AA:BB:CC:DD:EE:16"));

        float[] pulse = new float[16];
        pulse[0] = 1.0f;
        bridge.SubmitFrame(pulse);

        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= 1, 800));
        byte[] firstWrite = transport.Writes.First().Payload;
        Assert.Equal(8, firstWrite.Length);
        Assert.True(firstWrite[0] > 0);

        // Immediately submit zero frame: ERM hold (80 ms) must defer zero until >= 80 ms passes
        bridge.SubmitFrame(new float[16]);
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Skip(1).Any(w => w.Payload.All(b => b == 0)), 1200));
        var firstEntry = transport.Writes.First();
        var zeroEntry = transport.Writes.Skip(1).First(w => w.Payload.All(b => b == 0));
        double actualHoldMs = (zeroEntry.TimestampTicks - firstEntry.TimestampTicks) * 1000.0 / Stopwatch.Frequency;
        Assert.True(
            actualHoldMs >= 70.0,
            $"Expected ERM hold (80 ms) to defer zero frame, but zero arrived after {actualHoldMs:F1} ms");

        // Test keepalive on sustained non-zero burst, then IntensityPct = 0 immediate zero
        bridge.SubmitFrame(pulse);
        int writesBeforeKeepalive = transport.Writes.Count;
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= writesBeforeKeepalive + 2, 1200));

        int countBeforeMute = transport.Writes.Count;
        bridge.IntensityPct = 0;
        Assert.True(SpinWait.SpinUntil(
            () => transport.Writes.Skip(countBeforeMute).Any(w => w.Payload.All(b => b == 0)),
            500));

        // Verify Dispose calls EmergencyStop and transmits zero frame before disconnecting
        bridge.IntensityPct = 100;
        int countBeforeFinalPulse = transport.Writes.Count;
        bridge.SubmitFrame(pulse);
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count > countBeforeFinalPulse, 800));
        int countBeforeDispose = transport.Writes.Count;
        bridge.Dispose();
        Assert.Contains(transport.Writes.Skip(countBeforeDispose), w => w.Payload.All(b => b == 0));
    }

    [Fact]
    public async Task BhapticsBridge_RetriesEmergencyStop_And_ReconnectsWithBackoff()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);

        using var bridge = new BhapticsBleBridge(
            transport,
            new FakeBleScanner(),
            BhapticsDeviceModel.TactalHead,
            options: new BhapticsBridgeOptions
            {
                EmergencyRetryDelayMs = 5,
                DisposeEmergencyWaitMs = 100,
                ReconnectDelaysMs = [20, 40]
            });

        Assert.True(await bridge.ConnectAsync("AA:BB:CC:DD:EE:03"));

        // Fail first EmergencyStop write attempt; retry must succeed
        transport.FailNextWrites = 1;
        bridge.EmergencyStop();
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Any(w => w.Payload.All(b => b == 0)), 800));

        // Drop transport connection unexpectedly -> reconnect backoff triggers
        transport.SimulateUnexpectedDisconnect();
        Assert.False(bridge.IsConnected);
        Assert.True(SpinWait.SpinUntil(() => bridge.IsConnected, 1000));
        Assert.True(transport.ConnectCalls >= 2);
    }

    [Fact]
    public async Task TrueGearBridge_AlternatesErmAndEms_SendsEmsZeroBeforeShakeZero_And_ParsesTelemetry()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        using var bridge = new TrueGearBleBridge(
            transport,
            new FakeBleScanner(),
            options: new TrueGearBridgeOptions
            {
                FlowControlMs = 20.0,
                RefreshIntervalMs = 60.0,
                MinErmHoldMs = 50.0,
                MinEmsRetriggerMs = 40.0,
                EmergencyGapMs = 15,
                DisposeEmergencyWaitMs = 100,
                ReconnectDelaysMs = [20]
            });

        TrueGearTelemetry? lastTelemetry = null;
        bridge.TelemetryReceived += t => lastTelemetry = t;

        Assert.False(bridge.HasBatteryReading);
        Assert.Equal((byte)0, bridge.BatteryLevelPct);

        Assert.True(await bridge.ConnectAsync("TT:11:22:33:44:55"));
        Assert.True(bridge.IsConnected);

        // Parse 0x81 telemetry: main 4150 mV (100%), left active 3725 mV (50%), right inactive
        byte[] telemetryPacket = new byte[20];
        telemetryPacket[0] = 0x68;
        telemetryPacket[1] = 0x68;
        telemetryPacket[2] = 0x01;
        telemetryPacket[3] = TrueGearBlePacketEncoder.TelemetryMarkerByte;
        telemetryPacket[9] = 4150 >> 8;
        telemetryPacket[10] = 4150 & 0xFF;
        telemetryPacket[11] = 0x01;
        telemetryPacket[13] = 3725 >> 8;
        telemetryPacket[14] = 3725 & 0xFF;
        telemetryPacket[15] = 0x00;
        telemetryPacket[19] = 0x16;

        transport.RaiseNotification(TrueGearBlePacketEncoder.TxCharacteristicUuid, telemetryPacket);
        Assert.True(bridge.HasBatteryReading);
        Assert.Equal((byte)100, bridge.BatteryLevelPct);
        Assert.True(bridge.LeftArmEmsConnected);
        Assert.Equal((byte)50, bridge.LeftArmBatteryPct);
        Assert.False(bridge.RightArmEmsConnected);
        Assert.Equal((byte)0, bridge.RightArmBatteryPct);
        Assert.NotNull(lastTelemetry);

        // Submit frame with BOTH torso vibration and left arm EMS:
        // fair alternation sends Shake (0x01) first, then FadeIn EMS (0x12) on next slot
        float[] gains = new float[42];
        gains[0] = 0.85f;
        gains[40] = 0.90f;
        bridge.SubmitFrame(gains, new EmsFrameParameters(MaxCurrentMa: 60f, FrequencyHz: 80f, PulseWidthUs: 200f, Enabled: true));

        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= 2, 1000));
        var initialWrites = transport.Writes.ToArray();
        Assert.Equal(TrueGearBlePacketEncoder.ActionTypeShake, initialWrites[0].Payload[3]);
        Assert.Equal((byte)TrueGearBleEmsType.FadeIn, initialWrites[1].Payload[3]);

        // Test frames go through serialized writer
        int beforeTest = transport.Writes.Count;
        bridge.SendTestVibration();
        bridge.SendTestEmsBothArms();
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= beforeTest + 2, 1000));

        // EmergencyStop MUST transmit EMS zero BEFORE Shake zero
        int beforeEstop = transport.Writes.Count;
        bridge.EmergencyStop();
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= beforeEstop + 2, 1000));

        var estopWrites = transport.Writes.Skip(beforeEstop).ToArray();
        Assert.Equal((byte)TrueGearBleEmsType.Once, estopWrites[0].Payload[3]); // EncodeZeroEmsFrame (0x10, 0 mA)
        Assert.Equal(0, estopWrites[0].Payload[11] | estopWrites[0].Payload[12]);
        Assert.Equal(TrueGearBlePacketEncoder.ActionTypeShake, estopWrites[1].Payload[3]); // EncodeZeroShakeFrame
        Assert.Equal((byte)0, estopWrites[1].Payload[9]);
    }

    [Fact]
    public async Task BhapticsBridge_Reconnect_DoesNotCancelOwnToken_And_RetriesAcrossBackoffDelays()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);

        using var bridge = new BhapticsBleBridge(
            transport,
            new FakeBleScanner(),
            BhapticsDeviceModel.TactSuitX16,
            options: new BhapticsBridgeOptions
            {
                ReconnectDelaysMs = [20, 35, 50]
            });

        Assert.True(await bridge.ConnectAsync("AA:BB:CC:DD:EE:10"));
        Assert.Equal(1, transport.ConnectCalls);

        // First reconnect attempt fails, second attempt must still run (not self-cancelled) and succeed
        transport.FailNextConnects = 1;
        transport.SimulateUnexpectedDisconnect();
        Assert.False(bridge.IsConnected);

        Assert.True(SpinWait.SpinUntil(() => bridge.IsConnected, 2000));
        Assert.Equal(3, transport.ConnectCalls);
        Assert.Equal(0, transport.CancelledConnectCalls);
    }

    [Fact]
    public async Task TrueGearBridge_Reconnect_DoesNotCancelOwnToken_And_RetriesAcrossBackoffDelays()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        using var bridge = new TrueGearBleBridge(
            transport,
            new FakeBleScanner(),
            options: new TrueGearBridgeOptions
            {
                ReconnectDelaysMs = [20, 35, 50]
            });

        Assert.True(await bridge.ConnectAsync("TT:AA:BB:CC:DD:01"));
        Assert.Equal(1, transport.ConnectCalls);

        transport.FailNextConnects = 1;
        transport.SimulateUnexpectedDisconnect();
        Assert.False(bridge.IsConnected);

        Assert.True(SpinWait.SpinUntil(() => bridge.IsConnected, 2000));
        Assert.Equal(3, transport.ConnectCalls);
        Assert.Equal(0, transport.CancelledConnectCalls);
    }

    [Fact]
    public async Task BleBridges_DisposeWithHungWrite_DoesNotThrowObjectDisposedException()
    {
        var transport = new FakeBleGattTransport { WriteDelayMs = 700 };
        transport.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);

        var bridge = new BhapticsBleBridge(
            transport,
            new FakeBleScanner(),
            BhapticsDeviceModel.TactalHead,
            options: new BhapticsBridgeOptions
            {
                WriteTimeoutMs = 900,
                DisposeEmergencyWaitMs = 50,
                ReconnectDelaysMs = []
            });

        Assert.True(await bridge.ConnectAsync("AA:BB:CC:DD:EE:99"));
        float[] pulse = new float[6];
        pulse[0] = 1.0f;
        bridge.SubmitFrame(pulse);

        await Task.Delay(40);
        Exception? ex = Record.Exception(() => bridge.Dispose());
        Assert.Null(ex);
        await Task.Delay(750);
    }

    [Fact]
    public async Task BleBridges_TrackWriteFailureReasons_Timeouts_And_LatencyDiagnostics()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(BhapticsGattProfile.DefaultNordicUart.ServiceUuid, BhapticsGattProfile.DefaultNordicUart.TxCharacteristicUuid);

        using var bridge = new BhapticsBleBridge(
            transport,
            new FakeBleScanner(),
            BhapticsDeviceModel.TactalHead,
            options: new BhapticsBridgeOptions
            {
                MinIntervalMs = 5,
                WriteTimeoutMs = 40,
                ReconnectDelaysMs = []
            });

        Assert.True(await bridge.ConnectAsync("AA:BB:CC:DD:EE:77"));

        // 1. Force stack rejection on first write, then allow subsequent write to succeed
        transport.ForcedWriteFailureReason = BleWriteFailureReason.RejectedByStack;
        transport.FailNextWrites = 1;

        float[] pulse = new float[6];
        pulse[0] = 0.8f;
        bridge.SubmitFrame(pulse);
        Assert.True(SpinWait.SpinUntil(() => bridge.GetDiagnostics().FailedWrites >= 1, 1000));
        var diagAfterReject = bridge.GetDiagnostics();
        Assert.Equal(BleWriteFailureReason.RejectedByStack, diagAfterReject.LastFailureReason);

        // 2. Force write timeout (120 ms > WriteTimeoutMs 40 ms)
        transport.ForcedWriteFailureReason = null;
        transport.WriteDelayMs = 120;
        pulse[1] = 0.9f;
        bridge.SubmitFrame(pulse);
        Assert.True(SpinWait.SpinUntil(() => bridge.GetDiagnostics().TimeoutWrites >= 1, 1200));

        var diagAfterTimeout = bridge.GetDiagnostics();
        Assert.Equal(BleWriteFailureReason.Timeout, diagAfterTimeout.LastFailureReason);
        Assert.True(diagAfterTimeout.TotalWrites >= 2);
        Assert.True(diagAfterTimeout.AverageWriteDurationMs >= 0.0);

        // 3. Normal fast write succeeds and records EmergencyStop delivery
        transport.WriteDelayMs = 0;
        bridge.EmergencyStop();
        Assert.True(SpinWait.SpinUntil(() => bridge.LastEmergencyStopDelivered, 1000));
        Assert.True(bridge.GetDiagnostics().LastEmergencyStopDelivered);
    }

    [Fact]
    public async Task TrueGearBridge_SendTestEmsBothArms_ScalesCurrentByValidatedEms()
    {
        var transport = new FakeBleGattTransport();
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.RxCharacteristicUuid);
        transport.AddCharacteristic(TrueGearBlePacketEncoder.ServiceUuid, TrueGearBlePacketEncoder.TxCharacteristicUuid);

        using var bridge = new TrueGearBleBridge(
            transport,
            new FakeBleScanner(),
            options: new TrueGearBridgeOptions { ReconnectDelaysMs = [] });
        bridge.EmsIntensityPct = 50;

        Assert.True(await bridge.ConnectAsync("TT:11:22:33:44:99"));

        bridge.SendTestEmsBothArms(new EmsFrameParameters(MaxCurrentMa: 20f, FrequencyHz: 80f, PulseWidthUs: 200f, Enabled: true));
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count >= 1, 1000));
        byte[] lowFrame = transport.Writes.Last().Payload;
        ushort lowEndCurrent = (ushort)((lowFrame[13] << 8) | lowFrame[14]);

        int beforeHigh = transport.Writes.Count;
        bridge.SendTestEmsBothArms(new EmsFrameParameters(MaxCurrentMa: 80f, FrequencyHz: 80f, PulseWidthUs: 200f, Enabled: true));
        Assert.True(SpinWait.SpinUntil(() => transport.Writes.Count > beforeHigh, 1000));
        byte[] highFrame = transport.Writes.Last().Payload;
        ushort highEndCurrent = (ushort)((highFrame[13] << 8) | highFrame[14]);

        Assert.True(lowEndCurrent > 0);
        Assert.True(highEndCurrent > lowEndCurrent);
    }

    private sealed class FakeBleScanner : IBleScanner
    {
        public bool IsScanning { get; private set; }
        public List<DiscoveredBleDevice> KnownDevices { get; } = new();

        public event Action<DiscoveredBleDevice>? DeviceDiscovered;
        public event Action<bool>? ScanningStateChanged;

        public Task StartScanAsync(Func<string, bool> nameFilter, int timeoutMs = 12000, CancellationToken ct = default)
        {
            IsScanning = true;
            ScanningStateChanged?.Invoke(true);
            foreach (var d in KnownDevices)
            {
                if (nameFilter(d.Name))
                    DeviceDiscovered?.Invoke(d);
            }
            return Task.CompletedTask;
        }

        public Task StopScanAsync()
        {
            if (IsScanning)
            {
                IsScanning = false;
                ScanningStateChanged?.Invoke(false);
            }
            return Task.CompletedTask;
        }

        public IReadOnlyList<DiscoveredBleDevice> GetKnownSystemDevices(Func<string, bool> nameFilter)
            => KnownDevices.Where(d => nameFilter(d.Name)).ToList();

        public void Dispose() => IsScanning = false;
    }

    private sealed class FakeBleGattTransport : IBleGattTransport
    {
        private readonly HashSet<(Guid Service, Guid Char)> _chars = new();
        private volatile bool _connected;

        public ConcurrentQueue<(Guid CharUuid, byte[] Payload, long TimestampTicks)> Writes { get; } = new();
        public Dictionary<Guid, byte[]> ReadResponses { get; } = new();
        public bool EnableNotificationsResult { get; set; } = true;
        public int FailNextWrites { get; set; }
        public int FailNextConnects { get; set; }
        public int WriteDelayMs { get; set; }
        public BleWriteFailureReason? ForcedWriteFailureReason { get; set; }
        public int ConnectCalls { get; private set; }
        public int CancelledConnectCalls { get; private set; }

        public bool IsConnected => _connected;
        public string? ConnectedAddress { get; private set; }
        public string? ConnectedName { get; private set; }

        public event Action<bool>? ConnectionStateChanged;
        public event Action<Guid, byte[]>? CharacteristicNotificationReceived;
#pragma warning disable CS0067
        public event Action<string>? TransportError;
#pragma warning restore CS0067

        public void AddCharacteristic(Guid serviceUuid, Guid charUuid) => _chars.Add((serviceUuid, charUuid));

        public Task<bool> ConnectAsync(string address, CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested)
            {
                CancelledConnectCalls++;
                ct.ThrowIfCancellationRequested();
            }

            ConnectCalls++;
            if (FailNextConnects > 0)
            {
                FailNextConnects--;
                return Task.FromResult(false);
            }

            ConnectedAddress = address;
            ConnectedName = "FakeBle";
            _connected = true;
            ConnectionStateChanged?.Invoke(true);
            return Task.FromResult(true);
        }

        public Task DisconnectAsync()
        {
            if (_connected)
            {
                _connected = false;
                ConnectionStateChanged?.Invoke(false);
            }
            return Task.CompletedTask;
        }

        public void SimulateUnexpectedDisconnect()
        {
            _connected = false;
            ConnectionStateChanged?.Invoke(false);
        }

        public bool HasCharacteristic(Guid serviceUuid, Guid characteristicUuid)
            => _chars.Contains((serviceUuid, characteristicUuid));

        public async Task<bool> WriteWithoutResponseAsync(
            Guid serviceUuid,
            Guid characteristicUuid,
            ReadOnlyMemory<byte> payload,
            CancellationToken ct = default)
            => (await WriteWithoutResponseDetailedAsync(serviceUuid, characteristicUuid, payload, ct).ConfigureAwait(false)).Success;

        public async Task<BleWriteResult> WriteWithoutResponseDetailedAsync(
            Guid serviceUuid,
            Guid characteristicUuid,
            ReadOnlyMemory<byte> payload,
            CancellationToken ct = default)
        {
            if (WriteDelayMs > 0)
            {
                await Task.Delay(WriteDelayMs, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();

            if (!_connected)
                return BleWriteResult.Fail(BleWriteFailureReason.NotConnected);

            if (FailNextWrites > 0)
            {
                FailNextWrites--;
                var reason = ForcedWriteFailureReason ?? BleWriteFailureReason.RejectedByStack;
                return BleWriteResult.Fail(reason, "Simulated write failure");
            }

            Writes.Enqueue((characteristicUuid, payload.ToArray(), Stopwatch.GetTimestamp()));
            return BleWriteResult.Ok;
        }

        public Task<byte[]?> ReadCharacteristicAsync(
            Guid serviceUuid,
            Guid characteristicUuid,
            CancellationToken ct = default)
        {
            ReadResponses.TryGetValue(characteristicUuid, out byte[]? data);
            return Task.FromResult(data);
        }

        public Task<bool> EnableNotificationsAsync(
            Guid serviceUuid,
            Guid characteristicUuid,
            CancellationToken ct = default)
            => Task.FromResult(EnableNotificationsResult);

        public void RaiseNotification(Guid charUuid, byte[] payload)
            => CharacteristicNotificationReceived?.Invoke(charUuid, payload);

        public void Dispose() => _connected = false;
    }
}
