using System.Collections.ObjectModel;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibreHaptics.HAL;

namespace LibreHaptics.Player.UI.ViewModels;

/// <summary>One motor button in the TEST view's front/back 5x4 grids.</summary>
public sealed partial class TestMotorCell : ObservableObject
{
    public int Index { get; }
    public string Label => Index.ToString();

    [ObservableProperty]
    private bool _isSelected;

    public TestMotorCell(int index) => Index = index;
}

/// <summary>
/// TEST view: sends TrueGear protocol messages from the phone straight to the local emulator
/// socket (ws://127.0.0.1:18233/v1/tact/) so the chain engine -> HAL -> BLE -> vest can be
/// exercised without a PC, relay or game. Also exposes a raw TrueGear JSON sender.
/// </summary>
public sealed partial class TestEventsViewModel : ObservableObject
{
    public const string EmulatorEndpoint = "ws://127.0.0.1:18233/v1/tact/";

    private readonly MainViewModel _main;

    public ObservableCollection<TestMotorCell> FrontMotors { get; } = new();
    public ObservableCollection<TestMotorCell> BackMotors { get; } = new();
    public string[] IntensityModes { get; } = { "Const", "FadeInAndOut" };

    [ObservableProperty] private double _intensity = 60;
    [ObservableProperty] private double _durationMs = 300;
    [ObservableProperty] private int _modeIndex;
    [ObservableProperty] private string _statusText = "idle — tap motors, then SEND SHAKE (no PC needed)";
    [ObservableProperty] private string _rawEffectJson = DefaultRawJson();
    [ObservableProperty] private bool _isSending;

    public TestEventsViewModel(MainViewModel main)
    {
        _main = main;
        for (int i = 0; i < 20; i++) FrontMotors.Add(new TestMotorCell(i));
        for (int i = 100; i < 120; i++) BackMotors.Add(new TestMotorCell(i));
        SelectAllMotors();
    }

    private static string DefaultRawJson() => """
{
  "name": "phone-test-raw",
  "uuid": "phone-test-raw",
  "keep": false,
  "priority": 0,
  "tracks": [
    { "action_type": "Shake", "start_time": 0, "end_time": 300,
      "start_intensity": 60, "end_intensity": 60, "intensity_mode": "Const",
      "index": [5, 6, 105, 106] }
  ]
}
""";

    [RelayCommand]
    private void SelectAllMotors()
    {
        foreach (var m in FrontMotors) m.IsSelected = true;
        foreach (var m in BackMotors) m.IsSelected = true;
    }

    [RelayCommand]
    private void ClearMotors()
    {
        foreach (var m in FrontMotors) m.IsSelected = false;
        foreach (var m in BackMotors) m.IsSelected = false;
    }

    [RelayCommand]
    private void ResetRaw() => RawEffectJson = DefaultRawJson();

    private List<int> SelectedIndices()
    {
        var list = new List<int>(40);
        foreach (var m in FrontMotors) if (m.IsSelected) list.Add(m.Index);
        foreach (var m in BackMotors) if (m.IsSelected) list.Add(m.Index);
        return list;
    }

    [RelayCommand]
    private async Task SendShakeAsync()
    {
        var indices = SelectedIndices();
        if (indices.Count == 0)
        {
            StatusText = "no motors selected — tap some motors or ALL";
            return;
        }
        int intensity = (int)Math.Round(Math.Clamp(Intensity, 0, 150));
        int duration = (int)Math.Round(Math.Clamp(DurationMs, 20, 60000));
        var effect = new TrueGearEffectObject
        {
            Name = "phone-test-shake",
            Uuid = "phone-test-shake",
            Tracks = new List<TrueGearTrackObject>
            {
                new()
                {
                    ActionType = TrueGearActionType.Shake,
                    IntensityMode = ModeIndex == 1 ? TrueGearIntensityMode.FadeInAndOut : TrueGearIntensityMode.Const,
                    StartTime = 0,
                    EndTime = duration,
                    StartIntensity = intensity,
                    EndIntensity = intensity,
                    Index = indices
                }
            }
        };
        await SendWireAsync(BuildPlayWire(JsonSerializer.Serialize(effect)),
            $"shake · {indices.Count} motor(s) · {intensity}% · {duration} ms");
    }

    [RelayCommand]
    private async Task SendRawAsync()
    {
        string raw = (RawEffectJson ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            StatusText = "raw JSON is empty";
            return;
        }
        try
        {
            using var _ = JsonDocument.Parse(raw);
        }
        catch (JsonException ex)
        {
            StatusText = $"invalid JSON: {ex.Message}";
            return;
        }
        bool isWire = LooksLikeWireMessage(raw);
        await SendWireAsync(isWire ? raw : BuildPlayWire(raw),
            isWire ? "raw wire message" : "raw EffectObject");
    }

    [RelayCommand]
    private async Task StopAllAsync()
    {
        await SendWireAsync("{\"Method\":\"stop_all\"}", "stop_all", readReply: true);
    }

    /// <summary>Uses the existing SafetyGuard-validated manual EMS pulse (same as sidebar TEST EMS L/R).</summary>
    [RelayCommand]
    private void SendEmsTest()
    {
        var vest = _main.PrimaryVest;
        if (vest == null || !vest.IsConnected)
        {
            StatusText = "EMS test ignored — vest not connected";
            return;
        }
        vest.TestEmsCommand.Execute(null);
        StatusText = "OK · EMS L/R safe manual pulse requested (SafetyGuard capped, ~30% / 45 mA)";
    }

    private static bool LooksLikeWireMessage(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && (doc.RootElement.TryGetProperty("Method", out _) || doc.RootElement.TryGetProperty("method", out _));
        }
        catch
        {
            return false;
        }
    }

    private static string BuildPlayWire(string effectJson) => JsonSerializer.Serialize(
        new Dictionary<string, object?>
        {
            ["Method"] = "play_effect_by_content",
            ["Body"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(effectJson))
        });

    private async Task SendWireAsync(string wireJson, string summary, bool readReply = false)
    {
        if (IsSending) return;
        IsSending = true;
        DateTime started = DateTime.UtcNow;
        try
        {
            using var ws = new ClientWebSocket();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await ws.ConnectAsync(new Uri(EmulatorEndpoint), cts.Token);
            byte[] payload = Encoding.UTF8.GetBytes(wireJson);
            await ws.SendAsync(payload, WebSocketMessageType.Text, endOfMessage: true, cts.Token);

            string? reply = readReply ? await TryReadReplyAsync(ws, 1500) : null;
            double elapsedMs = (DateTime.UtcNow - started).TotalMilliseconds;
            StatusText = $"OK · sent {summary} ({elapsedMs:0} ms)"
                         + (string.IsNullOrWhiteSpace(reply) ? string.Empty : $" · reply: {reply}");
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeCts.Token);
                }
            }
            catch
            {
                ws.Abort();
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = $"TIMEOUT talking to {EmulatorEndpoint} — engine running? TrueGear Emulator enabled in SETTINGS?";
        }
        catch (Exception ex)
        {
            StatusText = $"SEND FAILED: {ex.Message} — engine running? TrueGear Emulator enabled in SETTINGS?";
        }
        finally
        {
            IsSending = false;
        }
    }

    private static async Task<string?> TryReadReplyAsync(ClientWebSocket ws, int timeoutMs)
    {
        var buffer = new byte[8192];
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            while (true)
            {
                var result = await ws.ReceiveAsync(buffer, cts.Token);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                ms.Write(buffer, 0, result.Count);
                if (result.EndOfMessage) break;
            }
            return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
        catch (OperationCanceledException) { return null; }
        catch (WebSocketException) { return null; }
    }
}
