using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace PCChat;

public sealed record Peer(string Id, string Name, string Address, int Port)
{
    public override string ToString() => $"{Name}  ({Address})";
}

/// <summary>Finds other PC-Chat windows on the network: each one broadcasts "I'm here" every two seconds.</summary>
public sealed class Discovery : IDisposable
{
    const int UdpPort = 53400;
    const string Magic = "PCCHAT1";
    readonly string id = Guid.NewGuid().ToString("N");
    readonly CancellationTokenSource cts = new();
    readonly Dictionary<string, (Peer Peer, DateTime Seen)> peers = new();
    readonly UdpClient udp = new(AddressFamily.InterNetwork);

    public Discovery(string name, int tcpPort)
    {
        udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        udp.Client.Bind(new IPEndPoint(IPAddress.Any, UdpPort));
        _ = Task.Run(Listen);
        _ = Task.Run(() => Announce(Encoding.UTF8.GetBytes($"{Magic}|{id}|{tcpPort}|{name}")));
    }

    public List<Peer> Peers
    {
        get
        {
            lock (peers)
                return peers.Values.Where(p => DateTime.Now - p.Seen < TimeSpan.FromSeconds(15))
                    .Select(p => p.Peer).OrderBy(p => p.Name).ToList();
        }
    }

    async Task Listen()
    {
        while (!cts.IsCancellationRequested)
        {
            try
            {
                var r = await udp.ReceiveAsync(cts.Token);
                var parts = Encoding.UTF8.GetString(r.Buffer).Split('|', 4);
                if (parts.Length < 4 || parts[0] != Magic || parts[1] == id || !int.TryParse(parts[2], out var port)) continue;
                lock (peers) peers[parts[1]] = (new Peer(parts[1], parts[3], r.RemoteEndPoint.Address.ToString(), port), DateTime.Now);
            }
            catch (OperationCanceledException) { return; }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { }
        }
    }

    async Task Announce(byte[] hello)
    {
        while (!cts.IsCancellationRequested)
        {
            foreach (var (ip, mask) in Local())
                try
                {
                    // Bound to each adapter in turn, so the broadcast leaves on all of them.
                    using var s = new UdpClient(new IPEndPoint(ip, 0)) { EnableBroadcast = true };
                    await s.SendAsync(hello, hello.Length, new IPEndPoint(IPAddress.Broadcast, UdpPort));
                    // Some routers and phones only pass on the subnet's own broadcast address.
                    var all = ip.GetAddressBytes().Zip(mask.GetAddressBytes(), (i, m) => (byte)(i | ~m)).ToArray();
                    await s.SendAsync(hello, hello.Length, new IPEndPoint(new IPAddress(all), UdpPort));
                }
                catch { }
            // Answer everyone heard from directly: some phones send broadcasts but never receive them.
            foreach (var peer in Peers)
                try
                {
                    var to = IPAddress.Parse(peer.Address);
                    if (SourceFor(to) is not { } from) continue;
                    using var s = new UdpClient(new IPEndPoint(from, 0));
                    await s.SendAsync(hello, hello.Length, new IPEndPoint(to, UdpPort));
                }
                catch { }
            try { await Task.Delay(2000, cts.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    public static List<IPAddress> LocalAddresses() => Local().Select(a => a.Address).ToList();

    /// <summary>This device's address on the same network as the target, or null if the target is elsewhere.
    /// Connecting from it keeps a VPN that claims the local network from swallowing the connection.</summary>
    public static IPAddress? SourceFor(IPAddress target) =>
        target.AddressFamily != AddressFamily.InterNetwork ? null
        : Local().FirstOrDefault(a => Network(a.Address, a.Mask) == Network(target, a.Mask)).Address;

    static uint Network(IPAddress ip, IPAddress mask) => BitConverter.ToUInt32(ip.GetAddressBytes()) & BitConverter.ToUInt32(mask.GetAddressBytes());

    /// <summary>Addresses on the local network: not loopback, virtual machines, VPNs or mobile data.</summary>
    static List<(IPAddress Address, IPAddress Mask)> Local()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .Where(n => !new[] { "Hyper-V", "VirtualBox", "VMware", "WSL", "TAP-", "VPN", "Wintun", "WireGuard", "Tailscale", "ZeroTier" }
                    .Any(v => (n.Description + n.Name).Contains(v, StringComparison.OrdinalIgnoreCase)))
                .Where(n => !new[] { "ccmni", "rmnet", "tun", "clat" }.Any(v => n.Name.StartsWith(v, StringComparison.Ordinal)))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254."))
                .Select(a => (a.Address, a.IPv4Mask))
                .ToList();
        }
        catch { return []; }
    }

    public void Dispose()
    {
        cts.Cancel();
        udp.Dispose();
    }
}
