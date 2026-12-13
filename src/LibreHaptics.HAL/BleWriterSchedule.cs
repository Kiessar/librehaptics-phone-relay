namespace LibreHaptics.HAL;

/// <summary>
/// Czysty, w pełni testowalny kalkulator czasu uśpienia wątków nadawczych BLE
/// (<see cref="Timeout.Infinite"/> w pełnym spoczynku, dokładne wybudzenie dla okna Flow Control / Peak-Hold / baterii).
/// Eliminuje bezczynne budzenie CPU co 2–5 ms (200–500 Hz) w mostkach Android BLE.
/// </summary>
public static class BleWriterSchedule
{
    /// <summary>Default GATT write confirmation timeout for bHaptics (ms).</summary>
    public const double DefaultBhapticsWriteTimeoutMs = 80.0;
    /// <summary>Minimum ERM motor spin-up hold duration before sending a zero frame on bHaptics (ms).</summary>
    public const double DefaultBhapticsMinErmHoldMs = 45.0;
    /// <summary>Shortened ERM hold duration used when <see cref="VibroFrameHints.ActiveBraking"/> is set on bHaptics (ms).</summary>
    public const double DefaultBhapticsActiveBrakingMinErmHoldMs = 28.0;
    /// <summary>Active motor keepalive interval for bHaptics BLE (ms).</summary>
    public const double DefaultBhapticsKeepaliveIntervalMs = 800.0;
    /// <summary>Default Flow Control interval for TrueGear BLE (ms).</summary>
    public const double DefaultTrueGearFlowControlMs = 35.0;
    /// <summary>Default vibration refresh / zero-braking interval for TrueGear BLE (ms).</summary>
    public const double DefaultTrueGearRefreshIntervalMs = 80.0;
    /// <summary>Minimum ERM motor spin-up hold duration before sending a zero frame on TrueGear (ms).</summary>
    public const double DefaultTrueGearMinErmHoldMs = 55.0;
    /// <summary>Shortened ERM hold duration used when <see cref="VibroFrameHints.ActiveBraking"/> is set on TrueGear (ms).</summary>
    public const double DefaultTrueGearActiveBrakingMinErmHoldMs = 35.0;

    /// <summary>
    /// Wylicza dokładny czas oczekiwania (w ms lub <see cref="Timeout.Infinite"/>) dla wątku nadawczego bHaptics BLE.
    /// </summary>
    public static int ComputeBhapticsWaitMs(
        bool isConnected,
        bool isWriting,
        double writeElapsedMs,
        bool hasQueuedPacket,
        int latchRemainingWaitMs,
        bool hasBatteryCharacteristic,
        double nextBatteryPollRemainingMs,
        double writeTimeoutMs = DefaultBhapticsWriteTimeoutMs,
        double remainingErmHoldMs = 0.0,
        double nextKeepaliveRemainingMs = double.PositiveInfinity)
    {
        if (!isConnected)
            return Timeout.Infinite;

        if (!isWriting && hasQueuedPacket)
            return 0;

        int waitMs = Timeout.Infinite;

        if (isWriting)
        {
            double remWrite = writeTimeoutMs - Math.Max(0.0, writeElapsedMs);
            int writeWait = remWrite <= 0.0 ? 0 : Math.Max(1, (int)Math.Ceiling(remWrite));
            waitMs = MinWait(waitMs, writeWait);
        }

        if (latchRemainingWaitMs != Timeout.Infinite)
        {
            int latchWait = Math.Max(0, latchRemainingWaitMs);
            waitMs = MinWait(waitMs, latchWait);
        }

        if (remainingErmHoldMs > 0.0)
        {
            int holdWait = Math.Max(1, (int)Math.Ceiling(remainingErmHoldMs));
            waitMs = MinWait(waitMs, holdWait);
        }

        if (!isWriting && !double.IsInfinity(nextKeepaliveRemainingMs) && !double.IsNaN(nextKeepaliveRemainingMs))
        {
            int keepaliveWait = nextKeepaliveRemainingMs <= 0.0
                ? 0
                : Math.Max(1, (int)Math.Ceiling(nextKeepaliveRemainingMs));
            waitMs = MinWait(waitMs, keepaliveWait);
        }

        if (!isWriting && hasBatteryCharacteristic)
        {
            int battWait = nextBatteryPollRemainingMs <= 0.0
                ? 0
                : Math.Max(1, (int)Math.Ceiling(nextBatteryPollRemainingMs));
            waitMs = MinWait(waitMs, battWait);
        }

        return waitMs;
    }

    /// <summary>
    /// Wylicza dokładny czas oczekiwania (w ms lub <see cref="Timeout.Infinite"/>) dla wątku nadawczego TrueGear BLE.
    /// Gwarantuje natychmiastowe wybudzenie na kolejnym slocie 35 ms (Flow Control), terminowy refresh / zero-braking
    /// po 80 ms oraz głęboki sen (<see cref="Timeout.Infinite"/> = 0 wybudzeń/s), gdy silniki i EMS są wygaszone.
    /// </summary>
    public static int ComputeTrueGearWaitMs(
        bool isConnected,
        bool hasPendingDataOrEms,
        bool hasActiveLastSentMotors,
        double elapsedSinceSendMs,
        double minFlowControlMs = DefaultTrueGearFlowControlMs,
        double refreshIntervalMs = DefaultTrueGearRefreshIntervalMs,
        double remainingErmHoldMs = 0.0)
    {
        if (!isConnected)
            return Timeout.Infinite;

        if (!hasPendingDataOrEms && !hasActiveLastSentMotors)
            return Timeout.Infinite;

        double targetMs = hasPendingDataOrEms
            ? minFlowControlMs
            : refreshIntervalMs;

        double remainingMs = targetMs - Math.Max(0.0, elapsedSinceSendMs);
        int waitMs = remainingMs <= 0.0 ? 0 : Math.Max(1, (int)Math.Ceiling(remainingMs));

        if (hasActiveLastSentMotors && remainingErmHoldMs > 0.0)
        {
            double flowRemaining = minFlowControlMs - Math.Max(0.0, elapsedSinceSendMs);
            double holdTarget = Math.Max(remainingErmHoldMs, Math.Max(0.0, flowRemaining));
            int holdWait = holdTarget <= 0.0 ? 0 : Math.Max(1, (int)Math.Ceiling(holdTarget));
            if (!hasPendingDataOrEms)
                return holdWait;
            waitMs = MinWait(waitMs, holdWait);
        }

        return waitMs;
    }

    private static int MinWait(int current, int candidate)
    {
        if (current == Timeout.Infinite) return candidate;
        if (candidate == Timeout.Infinite) return current;
        return Math.Min(current, candidate);
    }
}
