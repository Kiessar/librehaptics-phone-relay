using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibreHaptics.HAL;
using LibreHaptics.Player.Core;

namespace LibreHaptics.Player.UI.ViewModels;

public enum DeviceModuleKind
{
    TrueGearBle,
    BhapticsBle,
    BhapticsTactosyBle,
    OwoUdp
}

public sealed partial class AvailableDeviceOption : ObservableObject
{
    private readonly Action<DeviceModuleKind> _onAdd;

    public DeviceModuleKind Kind { get; }
    public string Name { get; }
    public string Subtitle { get; }
    public string ConnectionTypeBadge { get; }
    public bool IsComingSoon { get; }
    public bool CanAdd => !IsComingSoon;
    public double CardOpacity => IsComingSoon ? 0.65 : 1.0;

    public AvailableDeviceOption(
        DeviceModuleKind kind,
        string name,
        string subtitle,
        string connectionTypeBadge,
        Action<DeviceModuleKind> onAdd,
        bool isComingSoon = false)
    {
        Kind = kind;
        Name = name;
        Subtitle = subtitle;
        ConnectionTypeBadge = connectionTypeBadge;
        _onAdd = onAdd;
        IsComingSoon = isComingSoon;
    }

    [RelayCommand]
    private void Add()
    {
        if (IsComingSoon) return;
        _onAdd(Kind);
    }
}

public abstract partial class DeviceModuleViewModel : ObservableObject
{
    protected readonly Action<DeviceModuleViewModel> RequestRemove;
    protected readonly Action RequestConfigSave;
    protected readonly Action<string, string?> SendRuntimeCommand;

    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private bool _isNotConnected = true;
    [ObservableProperty] private string _connectionLabel = "Disconnected";
    [ObservableProperty] private IBrush _statusBrush = UiPalette.StatusDisconnected;
    [ObservableProperty] private string _batteryText = "Battery: --";

    public abstract DeviceModuleKind Kind { get; }
    public string ConfigKey => Kind.ToString();
    public abstract string DisplayName { get; }
    public abstract string Subtitle { get; }

    protected DeviceModuleViewModel(
        Action<DeviceModuleViewModel> requestRemove,
        Action requestConfigSave,
        Action<string, string?> sendRuntimeCommand)
    {
        RequestRemove = requestRemove;
        RequestConfigSave = requestConfigSave;
        SendRuntimeCommand = sendRuntimeCommand;
    }

    public abstract void LoadFromConfig(PlayerConfig cfg);
    public abstract void WriteToConfig(PlayerConfig cfg);
    public abstract void ApplyServiceStatus(LoomServiceStatusDto dto);

    protected void UpdateConnectionVisual(bool connected, string? customConnectedText = null)
    {
        IsConnected = connected;
        IsNotConnected = !connected;
        ConnectionLabel = connected ? (customConnectedText ?? "Connected") : "Disconnected";
        StatusBrush = connected ? UiPalette.StatusConnected : UiPalette.StatusDisconnected;
    }

    [RelayCommand]
    private void RemoveModule() => RequestRemove(this);
}

public sealed partial class TrueGearDeviceViewModel : DeviceModuleViewModel
{
    private readonly Action _requestIntensitySave;
    private readonly object _debounceLock = new();
    private CancellationTokenSource? _intensityDebounceCts;
    private bool _suppressAutoSave;

    [ObservableProperty] private double _vestIntensityPct = 70;
    [ObservableProperty] private double _emsIntensityPct = 30;
    [ObservableProperty] private string _emsBandsText = "EMS L: --  ·  EMS R: --";
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private bool _isReleasedForPc;

    public bool SupportsPcRelease { get; }
    public bool ShowReleaseButton => SupportsPcRelease && IsConnected;

    public string ScanButtonText => IsScanning
        ? "SCANNING..."
        : (IsReleasedForPc ? "RECONNECT VEST" : "CONNECT BLE");

    public string ScanHintText => IsReleasedForPc
        ? "Released to PC: phone auto-connect is OFF. The PC can connect BLE directly; tap RECONNECT VEST to take it back."
        : "Tap to pair over Bluetooth. Not found? Use the DEV view sidebar.";

    public override DeviceModuleKind Kind => DeviceModuleKind.TrueGearBle;
    public override string DisplayName => "TrueGear Vest";
    public override string Subtitle => "BLE Direct • 40 motors + 2 EMS";

    partial void OnIsScanningChanged(bool value) => OnPropertyChanged(nameof(ScanButtonText));
    partial void OnIsReleasedForPcChanged(bool value)
    {
        OnPropertyChanged(nameof(ScanButtonText));
        OnPropertyChanged(nameof(ScanHintText));
    }

    public TrueGearDeviceViewModel(
        Action<DeviceModuleViewModel> requestRemove,
        Action requestConfigSave,
        Action<string, string?> sendRuntimeCommand,
        Action? requestIntensitySave = null,
        bool supportsPcRelease = false)
        : base(requestRemove, requestConfigSave, sendRuntimeCommand)
    {
        _requestIntensitySave = requestIntensitySave ?? requestConfigSave;
        SupportsPcRelease = supportsPcRelease;
    }

    partial void OnVestIntensityPctChanged(double value)
    {
        if (!_suppressAutoSave) ScheduleDebouncedIntensitySave();
    }

    partial void OnEmsIntensityPctChanged(double value)
    {
        if (!_suppressAutoSave) ScheduleDebouncedIntensitySave();
    }

    private void ScheduleDebouncedIntensitySave()
    {
        CancellationToken token;
        lock (_debounceLock)
        {
            _intensityDebounceCts?.Cancel();
            _intensityDebounceCts?.Dispose();
            _intensityDebounceCts = new CancellationTokenSource();
            token = _intensityDebounceCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(180, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(_requestIntensitySave);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    public override void LoadFromConfig(PlayerConfig cfg)
    {
        _suppressAutoSave = true;
        try
        {
            VestIntensityPct = cfg.TrueGearVestIntensityPct;
            EmsIntensityPct = cfg.TrueGearEmsIntensityPct;
            IsReleasedForPc = !cfg.TrueGearBleAutoConnect;
        }
        finally
        {
            _suppressAutoSave = false;
        }
    }

    public override void WriteToConfig(PlayerConfig cfg)
    {
        cfg.TrueGearBleEnabled = true;
        cfg.TrueGearBleAutoConnect = !IsReleasedForPc;
        cfg.TrueGearVestIntensityPct = (byte)Math.Clamp((int)Math.Round(VestIntensityPct), 0, 100);
        cfg.TrueGearEmsIntensityPct = (byte)Math.Clamp((int)Math.Round(EmsIntensityPct), 0, 100);
    }

    public override void ApplyServiceStatus(LoomServiceStatusDto dto)
    {
        UpdateConnectionVisual(dto.TrueGearConnected, "Connected BLE");
        if (dto.TrueGearReleased) IsReleasedForPc = true;
        OnPropertyChanged(nameof(ShowReleaseButton));
        IsScanning = dto.TrueGearScanning;
        BatteryText = dto.TrueGearConnected && dto.TrueGearBatteryPct > 0
            ? $"Battery: {dto.TrueGearBatteryPct}%"
            : "Battery: --";
        string leftEms = dto.TrueGearLeftArmEmsConnected
            ? (dto.TrueGearLeftArmEmsBatteryPct > 0 ? $"{dto.TrueGearLeftArmEmsBatteryPct}%" : "OK")
            : "--";
        string rightEms = dto.TrueGearRightArmEmsConnected
            ? (dto.TrueGearRightArmEmsBatteryPct > 0 ? $"{dto.TrueGearRightArmEmsBatteryPct}%" : "OK")
            : "--";
        EmsBandsText = $"EMS L: {leftEms}  ·  EMS R: {rightEms}";
    }

    [RelayCommand]
    private void Connect()
    {
        IsReleasedForPc = false;
        RequestConfigSave();
        SendRuntimeCommand(LoomIpcContract.ActionScanTrueGearBle, null);
    }

    /// <summary>
    /// Phone relay fork: disconnect the vest and disable phone auto-connect/reconnect so the
    /// PC (TrueGear Player or LibreHaptics desktop) can connect to the vest over BLE directly.
    /// </summary>
    [RelayCommand]
    private void ReleaseForPc()
    {
        IsReleasedForPc = true;
        RequestConfigSave();
        SendRuntimeCommand(LoomIpcContract.ActionDisconnectTrueGearBle, null);
    }

    [RelayCommand]
    private void TestVibro()
    {
        _requestIntensitySave();
        SendRuntimeCommand(LoomIpcContract.ActionTestTrueGearVibro, null);
    }

    [RelayCommand]
    private void TestEms()
    {
        _requestIntensitySave();
        SendRuntimeCommand(LoomIpcContract.ActionTestTrueGearEms, null);
    }
}

public sealed record BhapticsModelOption(BhapticsDeviceModel Model, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class BhapticsDeviceViewModel : DeviceModuleViewModel
{
    private readonly Action _requestIntensitySave;
    private readonly object _debounceLock = new();
    private CancellationTokenSource? _intensityDebounceCts;
    private bool _suppressAutoSave;
    private BhapticsDeviceModel? _lastServiceModel;

    public IReadOnlyList<BhapticsModelOption> AvailableModels { get; } =
    [
        new(BhapticsDeviceModel.TactSuitX40, "X40 (40 motors)"),
        new(BhapticsDeviceModel.TactSuitX16, "X16 / Air (16 motors)")
    ];

    [ObservableProperty] private DiscoveredBleDevice? _selectedDevice;
    [ObservableProperty] private BhapticsModelOption _selectedModel;
    [ObservableProperty] private double _vestIntensityPct = 65;
    [ObservableProperty] private bool _isScanning;

    public string ScanButtonText => IsScanning ? "SCANNING..." : "SCAN BLE";

    public ObservableCollection<DiscoveredBleDevice> DiscoveredDevices { get; } = new();

    public override DeviceModuleKind Kind => DeviceModuleKind.BhapticsBle;
    public override string DisplayName => "bHaptics TactSuit";
    public override string Subtitle => "BLE Native • X40 / X16";

    partial void OnIsScanningChanged(bool value) => OnPropertyChanged(nameof(ScanButtonText));

    partial void OnVestIntensityPctChanged(double value)
    {
        if (!_suppressAutoSave) ScheduleDebouncedIntensitySave();
    }

    partial void OnSelectedModelChanged(BhapticsModelOption value)
    {
        if (!_suppressAutoSave && value != null) RequestConfigSave();
    }

    public BhapticsDeviceViewModel(
        Action<DeviceModuleViewModel> requestRemove,
        Action requestConfigSave,
        Action<string, string?> sendRuntimeCommand,
        Action? requestIntensitySave = null)
        : base(requestRemove, requestConfigSave, sendRuntimeCommand)
    {
        _requestIntensitySave = requestIntensitySave ?? requestConfigSave;
        _selectedModel = AvailableModels[0];
        _lastServiceModel = _selectedModel.Model;
    }

    private void ScheduleDebouncedIntensitySave()
    {
        CancellationToken token;
        lock (_debounceLock)
        {
            _intensityDebounceCts?.Cancel();
            _intensityDebounceCts?.Dispose();
            _intensityDebounceCts = new CancellationTokenSource();
            token = _intensityDebounceCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(180, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(_requestIntensitySave);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    public override void LoadFromConfig(PlayerConfig cfg)
    {
        _suppressAutoSave = true;
        try
        {
            VestIntensityPct = cfg.BhapticsVestIntensityPct;
            var match = AvailableModels.FirstOrDefault(m => m.Model == cfg.BhapticsModel) ?? AvailableModels[0];
            SelectedModel = match;
            _lastServiceModel = match.Model;
        }
        finally
        {
            _suppressAutoSave = false;
        }
    }

    public override void WriteToConfig(PlayerConfig cfg)
    {
        cfg.BhapticsBleEnabled = true;
        cfg.BhapticsModel = SelectedModel?.Model ?? BhapticsDeviceModel.TactSuitX40;
        cfg.BhapticsVestIntensityPct = (byte)Math.Clamp((int)Math.Round(VestIntensityPct), 0, 100);
    }

    public override void ApplyServiceStatus(LoomServiceStatusDto dto)
    {
        UpdateConnectionVisual(dto.BleConnected, "Connected BLE");
        IsScanning = dto.BleScanning;
        BatteryText = dto.BleConnected
            ? (dto.BleHasBattery ? $"Battery: {dto.BleBatteryPct}%" : "Battery: ...")
            : "Battery: --";

        if (dto.BhapticsModel is BhapticsDeviceModel.TactSuitX40 or BhapticsDeviceModel.TactSuitX16 &&
            _lastServiceModel != dto.BhapticsModel)
        {
            _lastServiceModel = dto.BhapticsModel;
            var match = AvailableModels.FirstOrDefault(m => m.Model == dto.BhapticsModel);
            if (match != null && SelectedModel?.Model != match.Model)
            {
                _suppressAutoSave = true;
                try { SelectedModel = match; }
                finally { _suppressAutoSave = false; }
            }
        }

        SelectedDevice = BleDeviceListSync.SyncAndPreserveSelection(
            DiscoveredDevices,
            dto.DiscoveredBleDevices.Where(d => !d.IsTactosy),
            SelectedDevice);
    }

    [RelayCommand]
    private void ScanBle()
    {
        RequestConfigSave();
        SendRuntimeCommand(LoomIpcContract.ActionScanBle, null);
    }

    [RelayCommand]
    private void ConnectSelected()
    {
        string? addr = SelectedDevice?.Address;
        if (string.IsNullOrWhiteSpace(addr)) return;
        SendRuntimeCommand(LoomIpcContract.ActionConnectBle, addr);
    }

    [RelayCommand]
    private void TestPulse()
    {
        _requestIntensitySave();
        SendRuntimeCommand(LoomIpcContract.ActionTestPulse, null);
    }
}

public sealed partial class BhapticsTactosyDeviceViewModel : DeviceModuleViewModel
{
    private readonly Action _requestIntensitySave;
    private readonly object _debounceLock = new();
    private CancellationTokenSource? _intensityDebounceCts;
    private bool _suppressAutoSave;

    [ObservableProperty] private DiscoveredBleDevice? _selectedDevice;
    [ObservableProperty] private string _armsStatusText = "L: --  ·  R: --";
    [ObservableProperty] private double _armsIntensityPct = 65;
    [ObservableProperty] private bool _isScanning;

    public string ScanButtonText => IsScanning ? "SCANNING..." : "SCAN BLE";

    public ObservableCollection<DiscoveredBleDevice> DiscoveredDevices { get; } = new();

    public override DeviceModuleKind Kind => DeviceModuleKind.BhapticsTactosyBle;
    public override string DisplayName => "bHaptics Tactosy";
    public override string Subtitle => "BLE Arms L / R";

    partial void OnIsScanningChanged(bool value) => OnPropertyChanged(nameof(ScanButtonText));

    partial void OnArmsIntensityPctChanged(double value)
    {
        if (!_suppressAutoSave) ScheduleDebouncedIntensitySave();
    }

    public BhapticsTactosyDeviceViewModel(
        Action<DeviceModuleViewModel> requestRemove,
        Action requestConfigSave,
        Action<string, string?> sendRuntimeCommand,
        Action? requestIntensitySave = null)
        : base(requestRemove, requestConfigSave, sendRuntimeCommand)
    {
        _requestIntensitySave = requestIntensitySave ?? requestConfigSave;
    }

    private void ScheduleDebouncedIntensitySave()
    {
        CancellationToken token;
        lock (_debounceLock)
        {
            _intensityDebounceCts?.Cancel();
            _intensityDebounceCts?.Dispose();
            _intensityDebounceCts = new CancellationTokenSource();
            token = _intensityDebounceCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(180, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                Dispatcher.UIThread.Post(_requestIntensitySave);
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    public override void LoadFromConfig(PlayerConfig cfg)
    {
        _suppressAutoSave = true;
        try
        {
            ArmsIntensityPct = cfg.BhapticsTactosyIntensityPct;
        }
        finally
        {
            _suppressAutoSave = false;
        }
    }

    public override void WriteToConfig(PlayerConfig cfg)
    {
        cfg.BhapticsTactosyEnabled = true;
        cfg.BhapticsTactosyIntensityPct = (byte)Math.Clamp((int)Math.Round(ArmsIntensityPct), 0, 100);
    }

    public override void ApplyServiceStatus(LoomServiceStatusDto dto)
    {
        bool anyConnected = dto.TactosyLeftConnected || dto.TactosyRightConnected;
        string label = (dto.TactosyLeftConnected, dto.TactosyRightConnected) switch
        {
            (true, true) => "L + R Connected",
            (true, false) => "Left Connected",
            (false, true) => "Right Connected",
            _ => "Disconnected"
        };
        UpdateConnectionVisual(anyConnected, label);
        IsScanning = dto.BleScanning;
        string leftArm = dto.TactosyLeftConnected
            ? (dto.TactosyLeftHasBattery ? $"{dto.TactosyLeftBatteryPct}%" : "OK")
            : "--";
        string rightArm = dto.TactosyRightConnected
            ? (dto.TactosyRightHasBattery ? $"{dto.TactosyRightBatteryPct}%" : "OK")
            : "--";
        ArmsStatusText = $"L: {leftArm}  ·  R: {rightArm}";
        BatteryText = (dto.TactosyLeftHasBattery, dto.TactosyRightHasBattery) switch
        {
            (true, true) => $"Battery: {Math.Min(dto.TactosyLeftBatteryPct, dto.TactosyRightBatteryPct)}%",
            (true, false) => $"Battery: {dto.TactosyLeftBatteryPct}%",
            (false, true) => $"Battery: {dto.TactosyRightBatteryPct}%",
            _ => anyConnected ? "Battery: ..." : "Battery: --"
        };

        SelectedDevice = BleDeviceListSync.SyncAndPreserveSelection(
            DiscoveredDevices,
            dto.DiscoveredBleDevices.Where(d => d.IsTactosy),
            SelectedDevice);
    }

    [RelayCommand]
    private void ScanBle()
    {
        RequestConfigSave();
        SendRuntimeCommand(LoomIpcContract.ActionScanBle, null);
    }

    [RelayCommand]
    private void ConnectLeft()
    {
        string? addr = SelectedDevice?.Address;
        if (string.IsNullOrWhiteSpace(addr)) return;
        SendRuntimeCommand(LoomIpcContract.ActionConnectTactosyLeft, addr);
    }

    [RelayCommand]
    private void ConnectRight()
    {
        string? addr = SelectedDevice?.Address;
        if (string.IsNullOrWhiteSpace(addr)) return;
        SendRuntimeCommand(LoomIpcContract.ActionConnectTactosyRight, addr);
    }

    [RelayCommand]
    private void TestArms()
    {
        _requestIntensitySave();
        SendRuntimeCommand(LoomIpcContract.ActionTestTactosyArms, null);
    }
}

internal static class BleDeviceListSync
{
    public static DiscoveredBleDevice? SyncAndPreserveSelection(
        ObservableCollection<DiscoveredBleDevice> target,
        IEnumerable<DiscoveredBleDevice> incomingSource,
        DiscoveredBleDevice? currentSelected)
    {
        var incoming = incomingSource as IList<DiscoveredBleDevice> ?? incomingSource.ToList();

        if (incoming.Count == target.Count)
        {
            bool identical = true;
            for (int i = 0; i < incoming.Count; i++)
            {
                if (!target[i].Equals(incoming[i]))
                {
                    identical = false;
                    break;
                }
            }
            if (identical)
            {
                return currentSelected ?? target.FirstOrDefault();
            }
        }

        string? prevAddr = currentSelected?.Address;

        for (int i = target.Count - 1; i >= 0; i--)
        {
            string existingAddr = target[i].Address;
            if (!incoming.Any(d => string.Equals(d.Address, existingAddr, StringComparison.OrdinalIgnoreCase)))
            {
                target.RemoveAt(i);
            }
        }

        for (int i = 0; i < incoming.Count; i++)
        {
            var item = incoming[i];
            int idx = -1;
            for (int j = 0; j < target.Count; j++)
            {
                if (string.Equals(target[j].Address, item.Address, StringComparison.OrdinalIgnoreCase))
                {
                    idx = j;
                    break;
                }
            }

            if (idx < 0)
            {
                target.Add(item);
            }
            else if (!target[idx].Equals(item))
            {
                target[idx] = item;
            }
        }

        if (!string.IsNullOrEmpty(prevAddr))
        {
            var matched = target.FirstOrDefault(d => string.Equals(d.Address, prevAddr, StringComparison.OrdinalIgnoreCase));
            if (matched != null) return matched;
        }
        return target.FirstOrDefault();
    }
}

public sealed partial class OwoDeviceViewModel : DeviceModuleViewModel
{
    [ObservableProperty] private string _targetIp = "192.168.1.50";
    [ObservableProperty] private int _targetPort = 54020;

    public override DeviceModuleKind Kind => DeviceModuleKind.OwoUdp;
    public override string DisplayName => "OWO Skin";
    public override string Subtitle => "Wi-Fi UDP • 10 EMS channels";

    public OwoDeviceViewModel(
        Action<DeviceModuleViewModel> requestRemove,
        Action requestConfigSave,
        Action<string, string?> sendRuntimeCommand)
        : base(requestRemove, requestConfigSave, sendRuntimeCommand)
    {
    }

    public override void LoadFromConfig(PlayerConfig cfg)
    {
        TargetIp = cfg.OwoTargetIp;
        TargetPort = cfg.OwoTargetPort;
    }

    public override void WriteToConfig(PlayerConfig cfg)
    {
        cfg.OwoEnabled = true;
        cfg.OwoTargetIp = TargetIp.Trim();
        cfg.OwoTargetPort = TargetPort;
    }

    public override void ApplyServiceStatus(LoomServiceStatusDto dto)
    {
        UpdateConnectionVisual(dto.OwoConnected, "Connected UDP");
        BatteryText = dto.OwoConnected ? $"Port {TargetPort} active" : "Waiting for IP";
    }

    [RelayCommand]
    private void ConnectAndSave() => RequestConfigSave();

    [RelayCommand]
    private void TestPulse()
    {
        SendRuntimeCommand(LoomIpcContract.ActionTestPulse, null);
    }
}
