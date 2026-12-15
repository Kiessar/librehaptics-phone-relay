using System.Collections.Concurrent;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using LibreHaptics.Common.ABI;
using LibreHaptics.Loom.Lite;

namespace LibreHaptics.Ingress.Lite;

/// <summary>
/// Lock-free 128 KB ABI v1.1 SPSC Shared Memory ring buffer consumer for native PC games and creators.
/// Supports Windows named shared memory (<c>Local\LH_SharedHapticInterface_v1</c>),
/// POSIX <c>/dev/shm/librehaptics_loom_v1</c> on Linux/macOS, and custom backing file paths for isolated tests.
/// </summary>
public sealed unsafe class ShmEventReceiver : IDisposable
{
    private static readonly ConcurrentDictionary<string, byte> ActiveChannels = new(StringComparer.Ordinal);

    private readonly LoomLiteEngine _engine;
    private readonly object _lifecycleLock = new();
    private readonly object _telemetryLock = new();
    private readonly bool _allowCrossUserAccess;
    private readonly int _stopJoinTimeoutMs;
    private readonly string _channelOwnerKey;

    private FileStream? _ownerLockStream;
    private string? _ownerLockPath;
    private Mutex? _windowsOwnerMutex;
    private bool _ownsChannel;

    private FileStream? _fileStream;
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _viewAccessor;
    private byte* _basePtr;
    private Thread? _pollThread;

    private volatile bool _isReady;
    private bool _stopping;
    private bool _pollLoopActive;
    private bool _deferredCleanupPending;
    private bool _disposed;

    private long _receivedPacketCount;
    private long _droppedPacketCount;
    private long _consumerOverrunDropped;

    /// <summary>
    /// Logical IPC channel name (e.g. <c>Local\LH_SharedHapticInterface_v1</c> or <c>/librehaptics_loom_v1</c>).
    /// </summary>
    public string ChannelName { get; }

    /// <summary>
    /// Filesystem backing path on POSIX / custom file mode, or <see langword="null"/> for Windows named SHM.
    /// </summary>
    public string? BackingFilePath { get; }

    public bool IsReady => _isReady;
    public long ReceivedPacketCount => Interlocked.Read(ref _receivedPacketCount);
    public long DroppedPacketCount => Interlocked.Read(ref _droppedPacketCount);

    /// <summary>
    /// Raised when a <see cref="LH_ControlOp.SetActiveGame"/> frame arrives via shared memory.
    /// </summary>
    public event Action<string>? ActiveGameAnnounced;

    public ShmEventReceiver(
        LoomLiteEngine engine,
        string? channelName = null,
        string? customShmFilePath = null,
        bool allowCrossUserAccess = false,
        int stopJoinTimeoutMs = 1500)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _allowCrossUserAccess = allowCrossUserAccess;
        _stopJoinTimeoutMs = Math.Clamp(stopJoinTimeoutMs, 50, 10_000);

        if (!string.IsNullOrWhiteSpace(customShmFilePath))
        {
            BackingFilePath = Path.GetFullPath(customShmFilePath);
            ChannelName = BackingFilePath;
        }
        else if (OperatingSystem.IsWindows())
        {
            BackingFilePath = null;
            ChannelName = string.IsNullOrWhiteSpace(channelName)
                ? LH_IpcConstants.WindowsChannelName
                : channelName.Trim();
        }
        else
        {
            ChannelName = string.IsNullOrWhiteSpace(channelName)
                ? LH_IpcConstants.PosixChannelName
                : channelName.Trim();
            string fileName = ChannelName.TrimStart('/').Replace('/', '_');
            if (string.IsNullOrWhiteSpace(fileName))
                fileName = LH_IpcConstants.PosixShmFileName;
            BackingFilePath = Path.Combine("/dev/shm", fileName);
        }

        _channelOwnerKey = !string.IsNullOrEmpty(BackingFilePath)
            ? $"FILE:{Path.GetFullPath(BackingFilePath)}"
            : $"WIN:{ChannelName.ToUpperInvariant()}";
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_pollThread != null)
                return;
            if (_pollLoopActive || _deferredCleanupPending)
                throw new InvalidOperationException($"Shared memory channel '{ChannelName}' is still shutting down.");

            if (!ActiveChannels.TryAdd(_channelOwnerKey, 0))
            {
                throw new InvalidOperationException($"Shared memory channel '{ChannelName}' is already owned by another receiver.");
            }

            _ownsChannel = true;

            try
            {
                AcquireOsOwnershipLocked();

                if (!string.IsNullOrEmpty(BackingFilePath))
                {
                    RejectSymlinkPath(BackingFilePath);

                    string? parent = Path.GetDirectoryName(BackingFilePath);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);

                    if (!OperatingSystem.IsWindows())
                    {
                        UnixFileMode targetMode = _allowCrossUserAccess
                            ? (UnixFileMode.UserRead | UnixFileMode.UserWrite |
                               UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                               UnixFileMode.OtherRead | UnixFileMode.OtherWrite)
                            : (UnixFileMode.UserRead | UnixFileMode.UserWrite);

                        var options = new FileStreamOptions
                        {
                            Mode = FileMode.OpenOrCreate,
                            Access = FileAccess.ReadWrite,
                            Share = FileShare.ReadWrite,
                            UnixCreateMode = targetMode
                        };
                        _fileStream = new FileStream(BackingFilePath, options);

                        try
                        {
                            File.SetUnixFileMode(BackingFilePath, targetMode);
                        }
                        catch
                        {
                            // Best-effort tightening for pre-existing files; creation mode already enforces targetMode
                        }
                    }
                    else
                    {
                        _fileStream = new FileStream(
                            BackingFilePath,
                            FileMode.OpenOrCreate,
                            FileAccess.ReadWrite,
                            FileShare.ReadWrite);
                    }

                    _fileStream.SetLength(LH_IpcConstants.TotalMemorySize);

                    _mmf = MemoryMappedFile.CreateFromFile(
                        _fileStream,
                        mapName: null,
                        capacity: LH_IpcConstants.TotalMemorySize,
                        MemoryMappedFileAccess.ReadWrite,
                        HandleInheritability.None,
                        leaveOpen: false);
                }
                else
                {
                    if (!OperatingSystem.IsWindows())
                        throw new PlatformNotSupportedException("Named shared memory requires Windows or a POSIX backing file path.");

                    _mmf = MemoryMappedFile.CreateOrOpen(
                        ChannelName,
                        LH_IpcConstants.TotalMemorySize,
                        MemoryMappedFileAccess.ReadWrite,
                        MemoryMappedFileOptions.None,
                        HandleInheritability.None);
                }

                _viewAccessor = _mmf.CreateViewAccessor(
                    0,
                    LH_IpcConstants.TotalMemorySize,
                    MemoryMappedFileAccess.ReadWrite);

                byte* rawPtr = null;
                _viewAccessor.SafeMemoryMappedViewHandle.AcquirePointer(ref rawPtr);
                _basePtr = rawPtr + _viewAccessor.PointerOffset;

                // Clear entire 128 KB segment so stale data from an unclean exit cannot replay
                new Span<byte>(_basePtr, LH_IpcConstants.TotalMemorySize).Clear();

                LH_IPCHeader* header = (LH_IPCHeader*)_basePtr;
                header->protocol_version = LH_IpcConstants.ProtocolVersion;
                header->ring_head = 0;
                header->ring_tail = 0;
                header->ring_capacity = LH_IpcConstants.DefaultRingCapacity;
                header->dropped_packets = 0;
                header->pcm_write_head = 0;
                Thread.MemoryBarrier();

                // Publish magic signature last so attaching producers observe a fully initialized header
                Volatile.Write(ref header->magic_signature, LH_IpcConstants.MagicSignature);

                Interlocked.Exchange(ref _receivedPacketCount, 0);
                Interlocked.Exchange(ref _droppedPacketCount, 0);
                Interlocked.Exchange(ref _consumerOverrunDropped, 0);

                Volatile.Write(ref _stopping, false);
                _isReady = true;
                _deferredCleanupPending = false;
                _pollLoopActive = true;

                _pollThread = new Thread(PollLoop)
                {
                    Name = "LibreHaptics.ShmIngress",
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal
                };
                _pollThread.Start();
            }
            catch
            {
                _pollLoopActive = false;
                _pollThread = null;
                _isReady = false;
                bool deleteBacking = _ownerLockStream != null || _windowsOwnerMutex != null;
                CleanupMappingsLocked(deleteBackingFile: deleteBacking);
                throw;
            }
        }
    }

    private void AcquireOsOwnershipLocked()
    {
        if (!string.IsNullOrEmpty(BackingFilePath))
        {
            string? parent = Path.GetDirectoryName(BackingFilePath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            string lockPath = BackingFilePath + ".lock";
            RejectSymlinkPath(lockPath);

            try
            {
                if (!OperatingSystem.IsWindows())
                {
                    var lockOptions = new FileStreamOptions
                    {
                        Mode = FileMode.OpenOrCreate,
                        Access = FileAccess.ReadWrite,
                        Share = FileShare.None,
                        UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                    };
                    _ownerLockStream = new FileStream(lockPath, lockOptions);
                    try
                    {
                        File.SetUnixFileMode(lockPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }
                    catch
                    {
                    }
                }
                else
                {
                    _ownerLockStream = new FileStream(
                        lockPath,
                        FileMode.OpenOrCreate,
                        FileAccess.ReadWrite,
                        FileShare.None);
                }

                _ownerLockPath = lockPath;
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException(
                    $"Shared memory channel '{ChannelName}' is already owned by another active receiver.",
                    ex);
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            string mutexName = $"Local\\LH_ShmOwner_{SanitizeMutexName(ChannelName)}";
            var mutex = new Mutex(initiallyOwned: false, name: mutexName);
            bool acquired = false;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(0);
                }
                catch (AbandonedMutexException)
                {
                    // Previous owner exited unexpectedly; we now hold exclusive ownership
                    acquired = true;
                }

                if (!acquired)
                {
                    throw new InvalidOperationException(
                        $"Shared memory channel '{ChannelName}' is already owned by another active receiver.");
                }

                _windowsOwnerMutex = mutex;
            }
            catch
            {
                mutex.Dispose();
                throw;
            }
        }
    }

    private static void RejectSymlinkPath(string path)
    {
        if (File.Exists(path) && new FileInfo(path).LinkTarget != null)
        {
            throw new IOException($"Refusing to open symbolic link at shared memory path '{path}'.");
        }
    }

    private static string SanitizeMutexName(string name)
    {
        Span<char> buffer = stackalloc char[Math.Min(name.Length, 128)];
        for (int i = 0; i < buffer.Length; i++)
        {
            char c = name[i];
            buffer[i] = char.IsLetterOrDigit(c) || c is '_' or '-' or '.' ? c : '_';
        }
        return new string(buffer);
    }

    /// <summary>
    /// Writes compositor device telemetry into offset <see cref="LH_IpcConstants.TelemetryOffset"/> (0x1FF00).
    /// </summary>
    public void WriteTelemetry(in LH_DeviceTelemetry telemetry)
    {
        lock (_telemetryLock)
        {
            if (Volatile.Read(ref _stopping) || _basePtr == null || !_isReady)
                return;

            var dest = new Span<byte>(_basePtr + LH_IpcConstants.TelemetryOffset, LH_IpcConstants.TelemetrySize);
            MemoryMarshal.Write(dest, in telemetry);
            Thread.MemoryBarrier();
        }
    }

    private void PollLoop()
    {
        int idleIterations = 0;
        Span<byte> localPacket = stackalloc byte[LH_EventPacket.PacketSizeBytes];

        try
        {
            while (!Volatile.Read(ref _stopping))
            {
                byte* basePtr = _basePtr;
                if (basePtr == null)
                    break;

                LH_IPCHeader* header = (LH_IPCHeader*)basePtr;
                uint capacity = header->ring_capacity;
                if (capacity == 0 || capacity > LH_IpcConstants.DefaultRingCapacity)
                    capacity = LH_IpcConstants.DefaultRingCapacity;

                uint head = Volatile.Read(ref header->ring_head);
                uint tail = Volatile.Read(ref header->ring_tail);

                uint producerDrops = Volatile.Read(ref header->dropped_packets);
                long totalDrops = producerDrops + Interlocked.Read(ref _consumerOverrunDropped);
                Interlocked.Exchange(ref _droppedPacketCount, totalDrops);

                if (head == tail)
                {
                    idleIterations++;
                    if (idleIterations < 50)
                    {
                        Thread.SpinWait(64);
                    }
                    else if (idleIterations < 150)
                    {
                        Thread.Yield();
                    }
                    else
                    {
                        Thread.Sleep(1);
                    }
                    continue;
                }

                idleIterations = 0;

                // Acquire barrier: ensure slot writes performed before ring_head update are visible
                Thread.MemoryBarrier();

                uint available = unchecked(head - tail);
                if (available > capacity)
                {
                    uint skipped = available - capacity;
                    tail = unchecked(head - capacity);
                    long overrun = Interlocked.Add(ref _consumerOverrunDropped, skipped);
                    Interlocked.Exchange(ref _droppedPacketCount, producerDrops + overrun);
                }

                HashSet<uint>? overriddenHashes = null;
                int processedInBatch = 0;

                while (tail != head &&
                       processedInBatch < (int)capacity &&
                       !Volatile.Read(ref _stopping))
                {
                    uint slotIndex = tail % capacity;
                    byte* slotPtr = basePtr + LH_IpcConstants.RingOffset + ((int)slotIndex * LH_EventPacket.PacketSizeBytes);
                    new ReadOnlySpan<byte>(slotPtr, LH_EventPacket.PacketSizeBytes).CopyTo(localPacket);
                    PacketBatchDispatcher.DispatchPacket(
                        _engine,
                        localPacket,
                        ref overriddenHashes,
                        ActiveGameAnnounced);

                    tail = unchecked(tail + 1);
                    processedInBatch++;
                }

                // Release barrier before updating ring_tail so producers only see freed slots
                Thread.MemoryBarrier();
                Volatile.Write(ref header->ring_tail, tail);
                Interlocked.Add(ref _receivedPacketCount, processedInBatch);
            }
        }
        finally
        {
            lock (_lifecycleLock)
            {
                _pollLoopActive = false;
                if (_deferredCleanupPending)
                {
                    _deferredCleanupPending = false;
                    CleanupMappingsLocked(deleteBackingFile: true);
                }
            }
        }
    }

    public void Stop()
    {
        Thread? pollThread;
        lock (_lifecycleLock)
        {
            _isReady = false;
            Volatile.Write(ref _stopping, true);
            pollThread = _pollThread;
            _pollThread = null;

            lock (_telemetryLock)
            {
                if (_basePtr != null)
                {
                    try
                    {
                        LH_IPCHeader* header = (LH_IPCHeader*)_basePtr;
                        Volatile.Write(ref header->magic_signature, 0u);
                        Thread.MemoryBarrier();
                    }
                    catch
                    {
                    }
                }
            }
        }

        bool joined = true;
        if (pollThread != null)
        {
            try
            {
                joined = pollThread.Join(_stopJoinTimeoutMs);
            }
            catch
            {
                joined = false;
            }
        }

        lock (_lifecycleLock)
        {
            if (joined || !_pollLoopActive)
            {
                _deferredCleanupPending = false;
                CleanupMappingsLocked(deleteBackingFile: true);
            }
            else
            {
                // Keep memory mapped until PollLoop exits to prevent use-after-free on _basePtr
                _deferredCleanupPending = true;
            }
        }
    }

    private void CleanupMappingsLocked(bool deleteBackingFile)
    {
        lock (_telemetryLock)
        {
            if (_basePtr != null)
            {
                try
                {
                    LH_IPCHeader* header = (LH_IPCHeader*)_basePtr;
                    Volatile.Write(ref header->magic_signature, 0u);
                    Thread.MemoryBarrier();
                }
                catch
                {
                    // Ignore unmapped view errors during shutdown
                }

                _basePtr = null;
                try
                {
                    _viewAccessor?.SafeMemoryMappedViewHandle.ReleasePointer();
                }
                catch
                {
                    // Ignore release failure if handle already invalidated
                }
            }

            _viewAccessor?.Dispose();
            _viewAccessor = null;

            _mmf?.Dispose();
            _mmf = null;
            _fileStream = null;
        }

        if (deleteBackingFile && _ownsChannel && !string.IsNullOrEmpty(BackingFilePath))
        {
            try
            {
                if (File.Exists(BackingFilePath))
                    File.Delete(BackingFilePath);
            }
            catch
            {
                // Safe cleanup; another process might hold an open descriptor temporarily
            }
        }

        if (_ownerLockStream != null)
        {
            try { _ownerLockStream.Dispose(); } catch { }
            _ownerLockStream = null;
        }

        if (_ownsChannel && !string.IsNullOrEmpty(_ownerLockPath))
        {
            try
            {
                if (File.Exists(_ownerLockPath))
                    File.Delete(_ownerLockPath);
            }
            catch
            {
            }
            _ownerLockPath = null;
        }

        if (_windowsOwnerMutex != null)
        {
            try { _windowsOwnerMutex.ReleaseMutex(); } catch { }
            try { _windowsOwnerMutex.Dispose(); } catch { }
            _windowsOwnerMutex = null;
        }

        if (_ownsChannel)
        {
            _ownsChannel = false;
            ActiveChannels.TryRemove(_channelOwnerKey, out _);
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        Stop();
    }
}
