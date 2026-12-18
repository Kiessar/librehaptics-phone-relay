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
                ["v6"] = Ipv6Addresses(),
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
            SendIpv6Multicast(data);
        }
        catch
        {
        }
    }

    /// <summary>Global/ULA IPv6 addresses advertised in the beacon payload (informational; the relay also sees source addresses).</summary>
    private static List<string> Ipv6Addresses()
    {
        var list = new List<string>();
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (UnicastIPAddressInformation ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetworkV6) continue;
                    IPAddress a = ua.Address;
                    if (IPAddress.IsLoopback(a) || a.IsIPv6LinkLocal || a.IsIPv6Multicast) continue;
                    string s = a.ToString();
                    if (!list.Contains(s)) list.Add(s);
                    if (list.Count >= 4) return list;
                }
            }
        }
        catch
        {
        }
        return list;
    }

    /// <summary>
    /// IPv6 discovery: all-nodes link-local multicast (ff02::1) on every multicast-capable
    /// interface that has an IPv6 address. The relay joins ff02::1 on its own sockets, so IPv6-only
    /// networks work without changing the beacon payload.
    /// </summary>
    private static void SendIpv6Multicast(byte[] data)
    {
        try
        {
            byte[] groupBytes = IPAddress.Parse("ff02::1").GetAddressBytes();
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    !nic.SupportsMulticast)
                    continue;
                IPInterfaceProperties props = nic.GetIPProperties();
                bool hasV6 = false;
                foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetworkV6 && !IPAddress.IsLoopback(ua.Address))
                    {
                        hasV6 = true;
                        break;
                    }
                }
                if (!hasV6) continue;
                int ifIndex;
                try { ifIndex = props.GetIPv6Properties().Index; } catch { continue; }
                try
                {
                    using var udp6 = new UdpClient(AddressFamily.InterNetworkV6);
                    udp6.Client.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.MulticastInterface, ifIndex);
                    var ep = new IPEndPoint(new IPAddress(groupBytes, ifIndex), LoomRelayProtocol.DiscoveryPort);
                    udp6.Send(data, data.Length, ep);
                }
                catch
                {
                }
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
