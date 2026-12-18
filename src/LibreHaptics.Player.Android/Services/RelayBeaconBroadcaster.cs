using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LibreHaptics.Player.Core;

namespace LibreHaptics.Player.Android.Services;

/// <summary>
/// UDP broadcast beacon (port <see cref="LoomRelayProtocol.DiscoveryPort"/>) sent every 2 s
/// while the PC link is enabled, so the PC relay web UI can list this phone without typing an
/// IP address. Carries no secrets - only id/name/ports/key-present flag.
/// </summary>
public sealed class RelayBeaconBroadcaster : IDisposable
{
    private const int TrueGearWsPort = 18233;

    private readonly string _id;
    private readonly string _name;
    private System.Threading.Timer? _timer;
    private volatile bool _hasKey;
    private bool _disposed;

    public RelayBeaconBroadcaster(string id, string name)
    {
        _id = id;
        _name = name;
    }

    public void SetHasKey(bool hasKey) => _hasKey = hasKey;

    public void Start()
    {
        lock (this)
        {
            if (_timer != null || _disposed) return;
            _timer = new System.Threading.Timer(_ => SendOnce(), null, 250, 2000);
        }
    }

    public void Stop()
    {
        lock (this)
        {
            _timer?.Dispose();
            _timer = null;
        }
    }

    /// <summary>Send a beacon immediately (e.g. right after pairing) instead of waiting for the 2 s tick.</summary>
    public void SendNow()
    {
        if (_disposed) return;
        SendOnce();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private void SendOnce()
    {
        try
        {
            string json = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["proto"] = LoomRelayProtocol.ProtocolName,
                ["id"] = _id,
                ["name"] = _name,
                ["port"] = TrueGearWsPort,
                ["ctl"] = LoomRelayProtocol.ControlPort,
                ["hasKey"] = _hasKey,
                ["app"] = "LibreHaptics Phone Relay"
            });
            byte[] data = Encoding.UTF8.GetBytes(json);
            using var udp = new UdpClient { EnableBroadcast = true };
            try
            {
                udp.Send(data, data.Length, new IPEndPoint(IPAddress.Broadcast, LoomRelayProtocol.DiscoveryPort));
            }
            catch
            {
            }
            foreach (IPEndPoint ep in DirectedBroadcasts())
            {
                try { udp.Send(data, data.Length, ep); } catch { }
            }
        }
        catch
        {
        }
    }

    private static List<IPEndPoint> DirectedBroadcasts()
    {
        var list = new List<IPEndPoint>();
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (UnicastIPAddressInformation ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null)
                        continue;
                    byte[] ip = ua.Address.GetAddressBytes();
                    byte[] mask = ua.IPv4Mask.GetAddressBytes();
                    byte[] bc = new byte[4];
                    for (int i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~mask[i]);
                    list.Add(new IPEndPoint(new IPAddress(bc), LoomRelayProtocol.DiscoveryPort));
                }
            }
        }
        catch
        {
        }
        return list;
    }
}
