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
                return peers.Values.Where(p => DateTime.Now - p.Seen < TimeSpan.FromSeconds(7))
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
            foreach (var ip in LocalAddresses())
                try
                {
                    // Bound to each adapter in turn, so the broadcast leaves on all of them.
                    using var s = new UdpClient(new IPEndPoint(ip, 0)) { EnableBroadcast = true };
                    await s.SendAsync(hello, hello.Length, new IPEndPoint(IPAddress.Broadcast, UdpPort));
                }
                catch { }
            try { await Task.Delay(2000, cts.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    public static List<IPAddress> LocalAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                .Where(n => !new[] { "Hyper-V", "VirtualBox", "VMware", "WSL" }.Any(v => (n.Description + n.Name).Contains(v, StringComparison.OrdinalIgnoreCase)))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !a.ToString().StartsWith("169.254."))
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
