using System.IO.MemoryMappedFiles;
using System.Numerics;
using System.Runtime.InteropServices;
using LibreHaptics.Common.ABI;
using LibreHaptics.Core.LHFX.Models;
using LibreHaptics.HAL;
using LibreHaptics.Ingress.Lite;
using LibreHaptics.Loom.Lite;
using LibreHaptics.Player.Core;
using LibreHaptics.Player.Core.Abstractions;
using LibreHaptics.Player.Core.Runtime;

namespace LibreHaptics.Player.Tests;

public sealed class ShmEventReceiverTests : IDisposable
{
    private readonly string _tempDir;

    public ShmEventReceiverTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lh_shm_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    private string CreateTempShmPath(string name) => Path.Combine(_tempDir, name);

    [Fact]
    public void Start_InitializesAbiV11Header_And_Stop_CleansBackingFile()
    {
        string shmPath = CreateTempShmPath("init_cleanup.shm");
        using var engine = new LoomLiteEngine();
        using var receiver = new ShmEventReceiver(engine, customShmFilePath: shmPath);

        receiver.Start();

        Assert.True(receiver.IsReady);
        Assert.Equal(shmPath, receiver.ChannelName);
        Assert.True(File.Exists(shmPath));
        Assert.Equal(LH_IpcConstants.TotalMemorySize, new FileInfo(shmPath).Length);

        using (var fs = new FileStream(shmPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false))
        using (var view = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.Read))
        {
            Assert.Equal(LH_IpcConstants.ProtocolVersion, view.ReadUInt32(0));
            Assert.Equal(LH_IpcConstants.MagicSignature, view.ReadUInt32(4));
            Assert.Equal(0u, view.ReadUInt32(8));
            Assert.Equal(0u, view.ReadUInt32(12));
            Assert.Equal((uint)LH_IpcConstants.DefaultRingCapacity, view.ReadUInt32(16));
            Assert.Equal(0u, view.ReadUInt32(20));
        }

        receiver.Stop();

        Assert.False(receiver.IsReady);
        Assert.False(File.Exists(shmPath));
    }

    [Fact]
    public void ParametricPacket_FlowsThroughShmRing_ToMockHardwareBridge()
    {
        string shmPath = CreateTempShmPath("parametric.shm");
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
        mock.Initialize();
        engine.RegisterBridge(mock);

        using var receiver = new ShmEventReceiver(engine, customShmFilePath: shmPath);
        receiver.Start();

        var packet = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.3f, 1.0f),
            energy: 0.9f,
            sharpness: 0.85f,
            baseFreqHz: 150f,
            decayMs: 200f,
            spreadRadius: 0.5f,
            bus: LH_BusID.CriticalImpact,
            zone: LH_ZoneHint.Torso);

        WriteSinglePacketToBackingFile(shmPath, in packet);

        Assert.True(SpinWait.SpinUntil(() => receiver.ReceivedPacketCount >= 1, 1500));
        engine.ProcessTick(10.0);

        Assert.Equal(1, engine.ActiveVoiceCount);
        Assert.NotNull(mock.LastFrame);
        Assert.True(mock.LastFrame!.Gains.Max() > 0.25f);
    }

    [Fact]
    public void ControlPackets_SetActiveGame_And_StopByHash_WorkOverShm()
    {
        string shmPath = CreateTempShmPath("control.shm");
        using var engine = new LoomLiteEngine();
        using var mock = new MockHardwareBridge(DeviceTopologies.CreateBhapticsX40());
        mock.Initialize();
        engine.RegisterBridge(mock);

        string? announcedGame = null;
        using var receiver = new ShmEventReceiver(engine, customShmFilePath: shmPath);
        receiver.ActiveGameAnnounced += gameId => announcedGame = gameId;
        receiver.Start();

        byte[] setGameBytes = UdpEventReceiver.BuildSetActiveGameControlPacket("pc-HalfLifeAlyx");
        WriteRawPacket64ToBackingFile(shmPath, setGameBytes);

        Assert.True(SpinWait.SpinUntil(() => announcedGame == "pc-HalfLifeAlyx", 1500));
        engine.ProcessTick(5.0);
        Assert.Equal(0, engine.ActiveVoiceCount);

        const uint loopHash = 0x13572468u;
        var loopVoice = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0f, 1f),
            energy: 0.85f,
            decayMs: 500f,
            spreadRadius: 0.6f);
        loopVoice.effect_hash = loopHash;
        WriteSinglePacketToBackingFile(shmPath, in loopVoice);

        Assert.True(SpinWait.SpinUntil(() => receiver.ReceivedPacketCount >= 2, 1500));
        engine.ProcessTick(5.0);
        Assert.Equal(1, engine.ActiveVoiceCount);

        var stopControl = new LH_EventPacket
        {
            payload_type = LH_PayloadType.Control,
            pcm_offset = (uint)LH_ControlOp.StopByHash,
            effect_hash = loopHash
        };
        WriteSinglePacketToBackingFile(shmPath, in stopControl);

        Assert.True(SpinWait.SpinUntil(() => receiver.ReceivedPacketCount >= 3, 1500));
        engine.ProcessTick(5.0);
        Assert.Equal(0, engine.ActiveVoiceCount);
    }

    [Fact]
    public void RingWrapAround_2500Packets_DeliveredWithoutLoss()
    {
        string shmPath = CreateTempShmPath("wraparound_2500.shm");
        using var engine = new LoomLiteEngine();
        using var receiver = new ShmEventReceiver(engine, customShmFilePath: shmPath);
        receiver.Start();

        const int totalPackets = 2500;
        byte[] packetBytes = new byte[LH_EventPacket.PacketSizeBytes];
        var pkt = LH_EventPacket.CreateKinetic(
            new Vector3(0f, 0.2f, 1f),
            energy: 0.4f,
            decayMs: 40f,
            spreadRadius: 0.3f);
        MemoryMarshal.Write(packetBytes, in pkt);

        using (var fs = new FileStream(shmPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        using (var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false))
        using (var view = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite))
        {
            uint capacity = view.ReadUInt32(16);
            uint head = 0;

            for (int i = 0; i < totalPackets; i++)
            {
                bool hasSpace = SpinWait.SpinUntil(() =>
                {
                    Thread.MemoryBarrier();
                    uint tail = view.ReadUInt32(12);
                    return unchecked(head - tail) < capacity;
                }, 2000);
                Assert.True(hasSpace, $"Ring buffer stalled at packet {i}/{totalPackets}");

                uint slotIdx = head % capacity;
                int offset = LH_IpcConstants.RingOffset + ((int)slotIdx * LH_EventPacket.PacketSizeBytes);
                view.WriteArray(offset, packetBytes, 0, packetBytes.Length);
                Thread.MemoryBarrier();
                head = unchecked(head + 1);
                view.Write(8, head);
                Thread.MemoryBarrier();
            }
        }

        Assert.True(SpinWait.SpinUntil(() => receiver.ReceivedPacketCount >= totalPackets, 4000));
        Assert.Equal(totalPackets, receiver.ReceivedPacketCount);
        Assert.Equal(0, receiver.DroppedPacketCount);
    }

    [Fact]
    public void Overflow_PropagatesProducerDrops_And_DetectsConsumerOverrun()
    {
        string shmPath = CreateTempShmPath("overflow.shm");
        using var engine = new LoomLiteEngine();
        using var receiver = new ShmEventReceiver(engine, customShmFilePath: shmPath);
        receiver.Start();

        using (var fs = new FileStream(shmPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        using (var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false))
        using (var view = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite))
        {
            view.Write(20, 42u); // producer-reported dropped_packets
            Thread.MemoryBarrier();
            Assert.True(SpinWait.SpinUntil(() => receiver.DroppedPacketCount >= 42, 1500));

            // Simulate sudden ring overrun by jumping head past tail + capacity
            uint tail = view.ReadUInt32(12);
            uint capacity = view.ReadUInt32(16);
            uint overrunHead = unchecked(tail + capacity + 15);
            view.Write(8, overrunHead);
            Thread.MemoryBarrier();

            Assert.True(SpinWait.SpinUntil(() => receiver.DroppedPacketCount >= 42 + 15, 1500));
            Assert.True(receiver.DroppedPacketCount >= 57);
        }
    }

    [Fact]
    public void WriteTelemetry_PopulatesBackChannelSection_ViaLoomRuntimeHost()
    {
        string shmPath = CreateTempShmPath("telemetry.shm");
        using var engine = new LoomLiteEngine();
        using var receiver = new ShmEventReceiver(engine, customShmFilePath: shmPath);
        receiver.Start();

        var expectedTelemetry = new LH_DeviceTelemetry
        {
            compositor_version = LH_IpcConstants.ProtocolVersion,
            active_hardware_mask = 0x05u, // bHaptics (0x01) + TrueGear (0x04)
            mixer_saturation_pct = 37,
            thermal_throttle_pct = 0,
            battery_charge_pct = 84,
            active_actuator_count = 60,
            measured_ipc_latency_us = 180.5f,
            estimated_output_latency_ms = 18.0f
        };

        receiver.WriteTelemetry(in expectedTelemetry);

        using (var fs = new FileStream(shmPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false))
        using (var view = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.Read))
        {
            view.Read(LH_IpcConstants.TelemetryOffset, out LH_DeviceTelemetry readBack);
            Assert.Equal(LH_IpcConstants.ProtocolVersion, readBack.compositor_version);
            Assert.Equal(0x05u, readBack.active_hardware_mask);
            Assert.Equal((byte)37, readBack.mixer_saturation_pct);
            Assert.Equal((byte)84, readBack.battery_charge_pct);
            Assert.Equal((byte)60, readBack.active_actuator_count);
            Assert.Equal(180.5f, readBack.measured_ipc_latency_us, 1);
            Assert.Equal(18.0f, readBack.estimated_output_latency_ms, 1);
        }

        // Also validate LoomRuntimeHost.WriteShmTelemetry integration end-to-end
        var appPaths = new TestTempAppPaths(Path.Combine(_tempDir, "host_app"));
        var caps = PlatformCapabilities.CreateDesktop(OperatingSystem.IsWindows(), appPaths.DefaultPacksDirectory);
        using var host = new LoomRuntimeHost(appPaths, caps);
        var cfg = PlayerConfigStore.CreateDefault(caps, appPaths.DefaultPacksDirectory);
        cfg.EnableSharedMemoryIpc = true;
        cfg.EnableBhapticsEmulator = false;
        cfg.EnableTrueGearEmulator = false;
        cfg.EnableOwoEmulator = false;
        cfg.LocalUdpEventPort = 0;

        host.Initialize(cfg);
        Assert.True(host.IsShmReady);

        var hw = new RuntimeHardwareStatusSnapshot
        {
            BleConnected = true,
            BleHasBattery = true,
            BleBatteryPct = 77,
            BhapticsModel = BhapticsDeviceModel.TactSuitX40,
            TrueGearConnected = true,
            TrueGearBatteryPct = 64
        };
        host.WriteShmTelemetry(in hw, measuredIpcLatencyUs: 120f);

        LH_DeviceTelemetry hostTel = ReadHostTelemetry(host.ShmChannelName);
        Assert.Equal(0x05u, hostTel.active_hardware_mask);
        Assert.Equal((byte)64, hostTel.battery_charge_pct);
        Assert.Equal((byte)80, hostTel.active_actuator_count);
    }

    [Fact]
    public async Task ConcurrentProducerAndTelemetryWrites_CompleteWithoutCorruption()
    {
        string shmPath = CreateTempShmPath("stress.shm");
        using var engine = new LoomLiteEngine();
        using var receiver = new ShmEventReceiver(engine, customShmFilePath: shmPath);
        receiver.Start();

        const int totalPackets = 1200;
        var cts = new CancellationTokenSource();

        Task telemetryTask = Task.Run(() =>
        {
            byte tick = 0;
            while (!cts.Token.IsCancellationRequested)
            {
                var tel = new LH_DeviceTelemetry
                {
                    compositor_version = LH_IpcConstants.ProtocolVersion,
                    active_hardware_mask = 0x01u,
                    mixer_saturation_pct = (byte)(tick++ % 100),
                    battery_charge_pct = 90,
                    active_actuator_count = 40
                };
                receiver.WriteTelemetry(in tel);
                Thread.Sleep(2);
            }
        });

        byte[] pktBytes = new byte[LH_EventPacket.PacketSizeBytes];
        var pkt = LH_EventPacket.CreateKinetic(new Vector3(0f, 0f, 1f), energy: 0.5f, decayMs: 30f, spreadRadius: 0.4f);
        MemoryMarshal.Write(pktBytes, in pkt);

        using (var fs = new FileStream(shmPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        using (var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false))
        using (var view = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite))
        {
            uint capacity = view.ReadUInt32(16);
            uint head = 0;
            for (int i = 0; i < totalPackets; i++)
            {
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    Thread.MemoryBarrier();
                    return unchecked(head - view.ReadUInt32(12)) < capacity;
                }, 2000));

                uint slotIdx = head % capacity;
                view.WriteArray(LH_IpcConstants.RingOffset + ((int)slotIdx * LH_EventPacket.PacketSizeBytes), pktBytes, 0, pktBytes.Length);
                Thread.MemoryBarrier();
                head = unchecked(head + 1);
                view.Write(8, head);
                Thread.MemoryBarrier();
            }
        }

        Assert.True(SpinWait.SpinUntil(() => receiver.ReceivedPacketCount >= totalPackets, 4000));
        cts.Cancel();
        await telemetryTask;

        Assert.Equal(totalPackets, receiver.ReceivedPacketCount);
        Assert.Equal(0, receiver.DroppedPacketCount);
    }

    [Fact]
    public void BatchLhfxOverrideDeduplication_MatchesBetweenUdpAndShmReceivers()
    {
        LhfxAsset asset = CreateOverrideAsset("shotgun_kick");
        uint effectHash = LH_EffectHash.ComputeFnv1a32("shotgun_kick");

        var pktA = LH_EventPacket.CreateKinetic(new Vector3(0f, 0.2f, 1f), energy: 0.6f, decayMs: 120f, spreadRadius: 0.4f);
        pktA.effect_hash = effectHash;
        var pktB = LH_EventPacket.CreateKinetic(new Vector3(0f, 0.2f, -1f), energy: 0.7f, decayMs: 120f, spreadRadius: 0.4f);
        pktB.effect_hash = effectHash;

        byte[] batch128 = new byte[128];
        MemoryMarshal.Write(batch128.AsSpan(0, 64), in pktA);
        MemoryMarshal.Write(batch128.AsSpan(64, 64), in pktB);

        // 1. UDP batch path
        using var udpEngine = new LoomLiteEngine();
        udpEngine.Assets.RegisterGameAsset(asset);
        using var udpReceiver = new UdpEventReceiver(udpEngine, listenPort: 0);
        int processedUdp = udpReceiver.ProcessDatagram(batch128);
        Assert.Equal(2, processedUdp);
        udpEngine.ProcessTick(5.0);
        int udpVoices = udpEngine.ActiveVoiceCount;
        Assert.Equal(1, udpVoices);

        // 2. SHM batch path
        string shmPath = CreateTempShmPath("dedup.shm");
        using var shmEngine = new LoomLiteEngine();
        shmEngine.Assets.RegisterGameAsset(asset);
        using var shmReceiver = new ShmEventReceiver(shmEngine, customShmFilePath: shmPath);
        shmReceiver.Start();

        WriteTwoPacketsInSingleBatch(shmPath, in pktA, in pktB);
        Assert.True(SpinWait.SpinUntil(() => shmReceiver.ReceivedPacketCount >= 2, 1500));
        shmEngine.ProcessTick(5.0);

        Assert.Equal(udpVoices, shmEngine.ActiveVoiceCount);
    }

    [Fact]
    public void Start_OnUnix_Sets0600PermissionsByDefault_And_RejectsSymlink()
    {
        if (OperatingSystem.IsWindows())
            return;

        string shmPath = CreateTempShmPath("perms_0600.shm");
        using var engine = new LoomLiteEngine();
        using (var receiver = new ShmEventReceiver(engine, customShmFilePath: shmPath))
        {
            receiver.Start();
            UnixFileMode mode = File.GetUnixFileMode(shmPath);
            UnixFileMode expected = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Assert.Equal(expected, mode);

            string lockPath = shmPath + ".lock";
            Assert.True(File.Exists(lockPath));
            Assert.Equal(expected, File.GetUnixFileMode(lockPath));
        }

        string realTarget = CreateTempShmPath("real_target.shm");
        File.WriteAllBytes(realTarget, new byte[64]);
        string symlinkPath = CreateTempShmPath("symlink.shm");
        File.CreateSymbolicLink(symlinkPath, realTarget);

        using var symlinkReceiver = new ShmEventReceiver(engine, customShmFilePath: symlinkPath);
        Assert.Throws<IOException>(() => symlinkReceiver.Start());
    }

    [Fact]
    public void Start_SecondReceiverOnSameChannel_ThrowsWithoutZeroingActiveSegment()
    {
        string shmPath = CreateTempShmPath("exclusive_owner.shm");
        using var engine1 = new LoomLiteEngine();
        using var engine2 = new LoomLiteEngine();
        using var first = new ShmEventReceiver(engine1, customShmFilePath: shmPath);
        first.Start();

        var packet = LH_EventPacket.CreateKinetic(new Vector3(0f, 0.2f, 1f), energy: 0.7f, decayMs: 100f);
        WriteSinglePacketToBackingFile(shmPath, in packet);
        Assert.True(SpinWait.SpinUntil(() => first.ReceivedPacketCount >= 1, 1500));

        using var second = new ShmEventReceiver(engine2, customShmFilePath: shmPath);
        Assert.Throws<InvalidOperationException>(() => second.Start());

        // Active segment owned by the first receiver must remain intact and functional
        Assert.True(first.IsReady);
        Assert.True(File.Exists(shmPath));
        WriteSinglePacketToBackingFile(shmPath, in packet);
        Assert.True(SpinWait.SpinUntil(() => first.ReceivedPacketCount >= 2, 1500));
    }

    [Fact]
    public async Task Stop_WhenSubscriberBlocksBeyondTimeout_DoesNotCrashAndCleansUpAfterUnblock()
    {
        string shmPath = CreateTempShmPath("deferred_cleanup.shm");
        using var engine = new LoomLiteEngine();
        using var receiver = new ShmEventReceiver(engine, customShmFilePath: shmPath, stopJoinTimeoutMs: 120);

        using var subscriberEntered = new ManualResetEventSlim(false);
        using var releaseSubscriber = new ManualResetEventSlim(false);
        receiver.ActiveGameAnnounced += _ =>
        {
            subscriberEntered.Set();
            releaseSubscriber.Wait(3000);
        };

        receiver.Start();
        WriteRawPacket64ToBackingFile(shmPath, UdpEventReceiver.BuildSetActiveGameControlPacket("pc-CS2"));
        Assert.True(subscriberEntered.Wait(2000));

        // Stop() expires its 120 ms join timeout while PollLoop is still inside the blocked subscriber
        Task stopTask = Task.Run(() => receiver.Stop());
        Task completedStop = await Task.WhenAny(stopTask, Task.Delay(1500));
        Assert.Same(stopTask, completedStop);
        await stopTask;

        // Unblock the subscriber; PollLoop should exit cleanly and run deferred cleanup (both backing and lock files)
        releaseSubscriber.Set();
        Assert.True(SpinWait.SpinUntil(() => !File.Exists(shmPath) && !File.Exists(shmPath + ".lock"), 3000));
    }

    [Fact]
    public async Task LoomRuntimeHost_DisposeDuringActiveGameShmPacket_DoesNotDeadlock()
    {
        var appPaths = new TestTempAppPaths(Path.Combine(_tempDir, "host_deadlock_check"));
        var caps = PlatformCapabilities.CreateDesktop(OperatingSystem.IsWindows(), appPaths.DefaultPacksDirectory);
        using var host = new LoomRuntimeHost(appPaths, caps);
        var cfg = PlayerConfigStore.CreateDefault(caps, appPaths.DefaultPacksDirectory);
        cfg.EnableSharedMemoryIpc = true;
        cfg.EnableBhapticsEmulator = false;
        cfg.EnableTrueGearEmulator = false;
        cfg.EnableOwoEmulator = false;
        cfg.LocalUdpEventPort = 0;

        host.Initialize(cfg);
        Assert.True(host.IsShmReady);

        byte[] setGame = UdpEventReceiver.BuildSetActiveGameControlPacket("pc-HalfLifeAlyx");
        if (OperatingSystem.IsWindows())
        {
            using var mmf = MemoryMappedFile.OpenExisting(host.ShmChannelName, MemoryMappedFileRights.ReadWrite);
            using var view = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite);
            uint capacity = view.ReadUInt32(16);
            for (uint i = 0; i < 8; i++)
            {
                view.WriteArray(LH_IpcConstants.RingOffset + ((int)(i % capacity) * LH_EventPacket.PacketSizeBytes), setGame, 0, setGame.Length);
                Thread.MemoryBarrier();
                view.Write(8, i + 1);
                Thread.MemoryBarrier();
            }
        }
        else
        {
            string posixPath = Path.Combine("/dev/shm", host.ShmChannelName.TrimStart('/'));
            using var fs = new FileStream(posixPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            using var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
            using var view = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite);
            uint capacity = view.ReadUInt32(16);
            for (uint i = 0; i < 8; i++)
            {
                view.WriteArray(LH_IpcConstants.RingOffset + ((int)(i % capacity) * LH_EventPacket.PacketSizeBytes), setGame, 0, setGame.Length);
                Thread.MemoryBarrier();
                view.Write(8, i + 1);
                Thread.MemoryBarrier();
            }
        }

        Task disposeTask = Task.Run(() => host.Dispose());
        Task completed = await Task.WhenAny(disposeTask, Task.Delay(4000));
        Assert.Same(disposeTask, completed);
        await disposeTask;
    }

    private static void WriteSinglePacketToBackingFile(string shmPath, in LH_EventPacket packet)
    {
        byte[] raw = new byte[LH_EventPacket.PacketSizeBytes];
        MemoryMarshal.Write(raw, in packet);
        WriteRawPacket64ToBackingFile(shmPath, raw);
    }

    private static void WriteRawPacket64ToBackingFile(string shmPath, byte[] raw64)
    {
        using var fs = new FileStream(shmPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        using var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
        using var view = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite);

        uint head = view.ReadUInt32(8);
        uint capacity = view.ReadUInt32(16);
        uint slot = head % capacity;

        view.WriteArray(LH_IpcConstants.RingOffset + ((int)slot * LH_EventPacket.PacketSizeBytes), raw64, 0, raw64.Length);
        Thread.MemoryBarrier();
        view.Write(8, unchecked(head + 1));
        Thread.MemoryBarrier();
    }

    private static void WriteTwoPacketsInSingleBatch(string shmPath, in LH_EventPacket first, in LH_EventPacket second)
    {
        byte[] raw1 = new byte[LH_EventPacket.PacketSizeBytes];
        byte[] raw2 = new byte[LH_EventPacket.PacketSizeBytes];
        MemoryMarshal.Write(raw1, in first);
        MemoryMarshal.Write(raw2, in second);

        using var fs = new FileStream(shmPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        using var mmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
        using var view = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.ReadWrite);

        uint head = view.ReadUInt32(8);
        uint capacity = view.ReadUInt32(16);

        view.WriteArray(LH_IpcConstants.RingOffset + ((int)(head % capacity) * LH_EventPacket.PacketSizeBytes), raw1, 0, raw1.Length);
        view.WriteArray(LH_IpcConstants.RingOffset + ((int)(unchecked(head + 1) % capacity) * LH_EventPacket.PacketSizeBytes), raw2, 0, raw2.Length);
        Thread.MemoryBarrier();
        view.Write(8, unchecked(head + 2));
        Thread.MemoryBarrier();
    }

    private static LH_DeviceTelemetry ReadHostTelemetry(string channelName)
    {
        if (OperatingSystem.IsWindows())
        {
            using var mmf = MemoryMappedFile.OpenExisting(channelName, MemoryMappedFileRights.Read);
            using var view = mmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.Read);
            view.Read(LH_IpcConstants.TelemetryOffset, out LH_DeviceTelemetry tel);
            return tel;
        }

        string posixPath = Path.Combine("/dev/shm", channelName.TrimStart('/'));
        using var fs = new FileStream(posixPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var posixMmf = MemoryMappedFile.CreateFromFile(fs, null, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: false);
        using var posixView = posixMmf.CreateViewAccessor(0, LH_IpcConstants.TotalMemorySize, MemoryMappedFileAccess.Read);
        posixView.Read(LH_IpcConstants.TelemetryOffset, out LH_DeviceTelemetry posixTel);
        return posixTel;
    }

    private static LhfxAsset CreateOverrideAsset(string id)
    {
        return new LhfxAsset
        {
            LhfxVersion = "1.1",
            Metadata = new LhfxMetadata { Id = id, Name = id, TargetBus = "WEAPON_RECOIL" },
            Spatial = new LhfxSpatial { Mode = "tcs_point", DefaultPosition = new LhfxPosition(0f, 0.2f, 1f), SpreadRadius = 0.4f },
            Layers = new List<LhfxLayer>
            {
                new()
                {
                    Id = "v1",
                    Modality = "vibro",
                    Parameters = new Dictionary<string, object> { ["intensity"] = 0.8f, ["base_freq_hz"] = 140f, ["decay_ms"] = 180f }
                }
            }
        };
    }

    private sealed class TestTempAppPaths : IAppPaths
    {
        public string ConfigDirectory { get; }
        public string CacheDirectory { get; }
        public string LogsDirectory { get; }
        public string DefaultPacksDirectory { get; }
        public string UserOverridesDirectory { get; }
        public string RuntimeDirectory { get; }

        public TestTempAppPaths(string root)
        {
            ConfigDirectory = Path.Combine(root, "config");
            CacheDirectory = Path.Combine(root, "cache");
            LogsDirectory = Path.Combine(root, "logs");
            DefaultPacksDirectory = Path.Combine(root, "packs");
            UserOverridesDirectory = Path.Combine(root, "overrides");
            RuntimeDirectory = Path.Combine(root, "runtime");

            Directory.CreateDirectory(ConfigDirectory);
            Directory.CreateDirectory(CacheDirectory);
            Directory.CreateDirectory(LogsDirectory);
            Directory.CreateDirectory(DefaultPacksDirectory);
            Directory.CreateDirectory(UserOverridesDirectory);
            Directory.CreateDirectory(RuntimeDirectory);
        }
    }
}
