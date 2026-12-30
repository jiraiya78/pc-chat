using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace PCChat;

/// <summary>One file going either way; the window polls Done/Status to show progress.</summary>
public sealed class FileItem
{
    public string Name = "";
    public string Path = "";
    public long Size, Done;
    public bool Incoming, Finished;
    /// <summary>Who sent it, in a group.</summary>
    public string From = "";
    public string? Error;
    /// <summary>Where the bytes come from when there is no file path (Android). Size must be set.</summary>
    public Func<Stream>? Open;
}

/// <summary>One conversation with another device. It stays in the list after it disconnects, until removed.</summary>
public sealed class Chat
{
    public string Name { get; internal set; } = "";
    public string Address { get; internal set; } = "";
    /// <summary>Where to connect to; 0 when only the other side has connected so far.</summary>
    public int Port { get; internal set; }
    public string Message { get; internal set; } = "Not connected";
    /// <summary>A group: hosted here, or joined through the chat with its host.</summary>
    public bool IsGroup => Members != null || Via != null;
    public bool Hosting => Members != null;
    /// <summary>The chats in a group hosted here.</summary>
    public IReadOnlyList<Chat> People => Members ?? [];
    /// <summary>A connected device that can be put in a group (1.6 or later).</summary>
    public bool CanGroup => !IsGroup && Session is { Groups: true };
    public bool Connected => Members is { } all ? all.Any(m => m.Session != null)
        : Via != null ? Joined && Via.Session != null
        : Session != null;
    /// <summary>True while this side is connecting, connected or retrying.</summary>
    public bool Active => Outgoing != null;

    internal Link.Session? Session;
    internal volatile Chat[]? Members;  // on the host; replaced, never changed
    internal Chat? Via;                 // on a member: the chat with the host
    internal bool Joined;
    internal CancellationTokenSource? Outgoing;
    internal string? Token;   // the incoming token the user said yes to, so a reconnect doesn't ask again
    internal readonly SemaphoreSlim Files = new(1); // one file at a time per chat, so a slow device doesn't hold up the others
}

/// <summary>The connections to other devices: one TLS socket per chat that stays open, carrying text and files both ways.
/// Frames are [type:1][length:4][payload]; files travel in chunks, so text still gets through during a big one.
/// The side that connected reconnects by itself if the network drops.</summary>
public sealed class Link : IDisposable
{
    internal enum Kind : byte { Hello, Accept, Reject, Text, FileStart, FileChunk, FileEnd, FileAbort, Ping, Bye, Features, Group, GroupText, GroupLeave }

    const int Chunk = 1 << 17, MaxFrame = 8 << 20;
    public const int MaxText = 4 << 20;
    public const int DefaultPort = 53400;

    sealed record Hello(string Name, string Token, string? Key = null, string? Proof = null);
    sealed record Offer(string Name, long Size, bool Group = false, string? From = null);
    sealed record Roster(string[] Members, bool Closed);

    internal sealed class Session(TcpClient client, SslStream stream)
    {
        public readonly TcpClient Client = client;
        public readonly SslStream Stream = stream;
        public readonly SemaphoreSlim Write = new(1);
        public readonly CancellationTokenSource Cts = new();
        public string Peer = "", Token = "";
        public FileStream? File;
        public FileItem? Item;
        public bool Groups;   // the other side understands group frames
        public bool ForGroup; // the file being received is for the group
        Task queue = Task.CompletedTask;

        /// <summary>Sends without waiting, keeping the order, so one slow device doesn't hold up the reader.</summary>
        public void Post(Kind kind, byte[] data)
        {
            lock (this) queue = queue.ContinueWith(_ => Send(kind, data), TaskScheduler.Default).Unwrap();
        }

        public async Task Send(Kind kind, ReadOnlyMemory<byte> data)
        {
            var frame = new byte[5 + data.Length];
            frame[0] = (byte)kind;
            BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(1), data.Length);
            data.CopyTo(frame.AsMemory(5));
            await Write.WaitAsync(Cts.Token);
            try { await Stream.WriteAsync(frame, Cts.Token); }
            finally { Write.Release(); }
        }

        public async Task<(Kind, byte[])> Read(TimeSpan timeout, int max = MaxFrame)
        {
            using var t = CancellationTokenSource.CreateLinkedTokenSource(Cts.Token);
            t.CancelAfter(timeout);
            var head = new byte[5];
            await Stream.ReadExactlyAsync(head, t.Token);
            int length = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(1));
            if (length < 0 || length > max) throw new InvalidDataException("Bad frame.");
            var data = new byte[length];
            await Stream.ReadExactlyAsync(data, t.Token);
            return ((Kind)head[0], data);
        }

        public void Close()
        {
            Cts.Cancel();
            Client.Close();
        }
    }

    readonly string name;
    readonly TcpListener listener;
    readonly X509Certificate2 certificate = MakeCertificate();
    readonly object gate = new();
    readonly object naming = new(); // two chats can receive files with the same name at once
    readonly List<Chat> chats = new();

    public string DownloadFolder;
    public int Port { get; }

    // All events are raised on background threads.
    public Func<string, string, bool, Task<Allow>>? Ask;   // name, address, can be always accepted → accept?
    /// <summary>Who gets in without asking; set before anyone connects. Without it, everyone is asked about.</summary>
    public Trust? Trust;
    public event Action<Chat, string, bool>? Status;        // chat, message, connected
    public event Action<Chat, string, string>? TextReceived; // chat, who, text
    public event Action<Chat, FileItem>? FileAdded;

    public List<Chat> Chats { get { lock (gate) return [.. chats]; } }
    internal void DropForTest(Chat chat) => chat.Session?.Close();

    public Link(string name, string downloadFolder, int port, IPAddress? bind = null)
    {
        this.name = name;
        DownloadFolder = downloadFolder;
        listener = new TcpListener(bind ?? IPAddress.Any, port);
        if (OperatingSystem.IsWindows()) listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ExclusiveAddressUse, true);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(Listen);
    }

    static X509Certificate2 MakeCertificate()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=PC-Chat", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(5));
        // Windows TLS needs the key re-imported from a PFX.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    // ── Incoming ──

    async Task Listen()
    {
        while (true)
        {
            TcpClient c;
            try { c = await listener.AcceptTcpClientAsync(); }
            catch (SocketException) { continue; }
            catch { return; } // disposed
            _ = Answer(c);
        }
    }

    async Task Answer(TcpClient c)
    {
        Session? s = null;
        try
        {
            c.NoDelay = true;
            var address = ((IPEndPoint)c.Client.RemoteEndPoint!).Address.MapToIPv4().ToString();
            var ssl = new SslStream(c.GetStream());
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate })
                .WaitAsync(TimeSpan.FromSeconds(10));
            s = new Session(c, ssl);
            var (kind, data) = await s.Read(TimeSpan.FromSeconds(10), 4096);
            if (kind != Kind.Hello || JsonSerializer.Deserialize<Hello>(data) is not { Name: not null, Token.Length: >= 32 } hello) { s.Close(); return; }
            s.Peer = hello.Name;
            s.Token = hello.Token;

            bool known;
            lock (gate) known = chats.Any(x => x.Token == s.Token);
            if (!known && !await Allowed(hello, address)) { await Refuse(s, "declined"); return; }

            // The same device coming back gets its old chat again.
            Chat? chat;
            CancellationTokenSource? retrying;
            lock (gate)
            {
                chat = chats.Find(x => x.Token == s.Token)
                    ?? chats.Find(x => !x.IsGroup && !x.Connected && x.Name == s.Peer)
                    ?? chats.Find(x => !x.Connected && x.Active && x.Address == address);
                if (chat == null) chats.Add(chat = new Chat());
                retrying = chat.Outgoing; // they connected to us instead: stop trying from this side
                chat.Outgoing = null;
                chat.Token = s.Token;
                chat.Name = s.Peer;
                if (chat.Address != address) { chat.Address = address; chat.Port = 0; }
            }
            retrying?.Cancel();
            await s.Send(Kind.Accept, Encoding.UTF8.GetBytes(name));
            await Run(chat, s);
        }
        catch { s?.Close(); c.Close(); }
    }

    async Task<bool> Allowed(Hello hello, string address)
    {
        var id = Trust == null ? null : Trust.Check(hello.Key, hello.Proof, certificate.GetCertHashString(HashAlgorithmName.SHA256), hello.Token);
        if (Trust?.AcceptAll == true || (id != null && Trust!.Has(id))) return true;
        var answer = Ask == null ? Allow.No : await Ask(hello.Name, address, id != null);
        if (answer == Allow.Always && id != null) Trust!.Add(id, hello.Name);
        return answer != Allow.No;
    }

    static async Task Refuse(Session s, string why)
    {
        try { await s.Send(Kind.Reject, Encoding.UTF8.GetBytes(why)); await s.Stream.ShutdownAsync(); }
        catch { }
        s.Close();
    }

    // ── Outgoing ──

    /// <summary>The chat for this address, made if there is none. Connect it next.</summary>
    public Chat Open(string host, int port, string? peerName = null)
    {
        lock (gate)
        {
            bool Here(Chat c) => !c.IsGroup && c.Address.Equals(host, StringComparison.OrdinalIgnoreCase) && (c.Port == 0 || c.Port == port);
            var chat = chats.Find(c => c.Connected && Here(c))
                ?? chats.Find(Here)
                ?? (peerName == null ? null : chats.Find(c => !c.IsGroup && !c.Connected && !c.Active && c.Name == peerName));
            if (chat == null) chats.Add(chat = new Chat { Name = peerName ?? host });
            if (!chat.Connected && !chat.Active) { chat.Address = host; chat.Port = port; }
            return chat;
        }
    }

    /// <summary>Returns when the connection is over for good; at once if the chat is already connected or connecting.</summary>
    public async Task Connect(Chat chat)
    {
        CancellationTokenSource cts;
        lock (gate)
        {
            if (chat.IsGroup || chat.Connected || chat.Active || !chats.Contains(chat)) return;
            cts = chat.Outgoing = new CancellationTokenSource();
        }
        try { await Keep(chat, cts); }
        finally { lock (gate) if (chat.Outgoing == cts) chat.Outgoing = null; }
    }

    /// <summary>Connects, and reconnects until disconnected by either side.</summary>
    async Task Keep(Chat chat, CancellationTokenSource cts)
    {
        var host = chat.Address;
        var port = chat.Port == 0 ? DefaultPort : chat.Port;
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string? pinned = null; // the other side's certificate, so a reconnect can't be answered by someone else
        bool was = false;
        while (!cts.IsCancellationRequested)
        {
            Session? s = null;
            try
            {
                Report(chat, was ? $"Reconnecting to {host}…" : $"Connecting to {host}… (accept on the other PC)");
                var c = await Client(host, cts.Token);
                using (var t = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
                {
                    t.CancelAfter(TimeSpan.FromSeconds(8));
                    await c.ConnectAsync(host, port, t.Token);
                }
                string seen = "";
                var ssl = new SslStream(c.GetStream(), false, (_, cert, _, _) =>
                {
                    seen = cert?.GetCertHashString(HashAlgorithmName.SHA256) ?? "";
                    return pinned == null || pinned == seen;
                });
                s = new Session(c, ssl) { Token = token };
                using var abort = cts.Token.Register(s.Close);
                await ssl.AuthenticateAsClientAsync("PC-Chat").WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
                var proof = Trust?.Prove(seen, token);
                await s.Send(Kind.Hello, JsonSerializer.SerializeToUtf8Bytes(new Hello(name, token, proof?.Key, proof?.Proof)));
                var (kind, data) = await s.Read(TimeSpan.FromSeconds(70), 4096);
                if (kind != Kind.Accept)
                {
                    s.Close();
                    Report(chat, $"{host}: {Encoding.UTF8.GetString(data)}");
                    return;
                }
                pinned = seen;
                s.Peer = Encoding.UTF8.GetString(data);
                was = true;
                if (cts.IsCancellationRequested) { s.Close(); return; }
                chat.Name = s.Peer;
                if (await Run(chat, s)) return; // the other side pressed Disconnect
            }
            catch (Exception ex)
            {
                s?.Close();
                if (cts.IsCancellationRequested) return;
                if (!was) { Report(chat, $"Couldn't connect to {host}: {ex.Message}"); return; }
            }
            try { await Task.Delay(3000, cts.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    static async Task<TcpClient> Client(string host, CancellationToken cancel)
    {
        IPAddress[] addresses = IPAddress.TryParse(host, out var ip) ? [ip] : await Dns.GetHostAddressesAsync(host, cancel);
        var source = addresses.Select(Discovery.SourceFor).FirstOrDefault(a => a != null);
        var client = source == null ? new TcpClient() : new TcpClient(new IPEndPoint(source, 0));
        client.NoDelay = true;
        return client;
    }

    // ── Connected ──

    /// <summary>Reads until the connection ends. True when the other side said goodbye.</summary>
    async Task<bool> Run(Chat chat, Session s)
    {
        Session? old;
        lock (gate) { old = chat.Session; chat.Session = s; }
        old?.Close();
        Report(chat, $"Connected to {s.Peer}");
        _ = Heartbeat(s);
        s.Post(Kind.Features, [1]);
        bool bye = false;
        try
        {
            while (!bye)
            {
                var (kind, data) = await s.Read(TimeSpan.FromSeconds(20));
                switch (kind)
                {
                    case Kind.Text: TextReceived?.Invoke(chat, chat.Name, Encoding.UTF8.GetString(data)); break;
                    case Kind.Features: s.Groups = true; Regroup(chat); break;
                    case Kind.Group: Joined(chat, JsonSerializer.Deserialize<Roster>(data)!); break;
                    case Kind.GroupText: GroupText(chat, data); break;
                    case Kind.GroupLeave: Left(chat); break;
                    case Kind.FileStart: StartFile(chat, s, JsonSerializer.Deserialize<Offer>(data)!); break;
                    case Kind.FileChunk: WriteChunk(s, data); break;
                    case Kind.FileEnd: var done = s.Item; EndFile(s, null); Relay(chat, s, done); break;
                    case Kind.FileAbort: EndFile(s, "the sender couldn't read it"); break;
                    case Kind.Bye: bye = true; break;
                }
            }
        }
        catch { }
        EndFile(s, "connection lost");
        s.Close();
        bool current;
        lock (gate)
        {
            current = chat.Session == s;
            if (current) chat.Session = null;
            if (bye && chat.Token == s.Token) chat.Token = null;
        }
        if (current) Report(chat, bye ? $"{s.Peer} disconnected" : $"Lost connection to {s.Peer}");
        return bye;
    }

    static async Task Heartbeat(Session s)
    {
        try
        {
            while (!s.Cts.IsCancellationRequested)
            {
                await Task.Delay(5000, s.Cts.Token);
                await s.Send(Kind.Ping, default);
            }
        }
        catch { s.Close(); }
    }

    public void Disconnect(Chat chat)
    {
        if (chat.IsGroup) return; // a group has no connection of its own: Remove closes or leaves it
        Session? s;
        CancellationTokenSource? trying;
        lock (gate) { s = chat.Session; chat.Session = null; chat.Token = null; trying = chat.Outgoing; chat.Outgoing = null; }
        // Say goodbye before cancelling, which closes the socket.
        if (s != null)
        {
            try { Task.Run(() => s.Send(Kind.Bye, default)).Wait(1000); } catch { }
            s.Close();
        }
        trying?.Cancel();
        Report(chat, "Not connected");
    }

    /// <summary>Takes the chat off the list: disconnects a device, closes a hosted group, leaves a joined one.</summary>
    public void Remove(Chat chat)
    {
        if (chat.Hosting)
        {
            var gone = Pack(new Roster([], true));
            foreach (var m in chat.People) m.Session?.Post(Kind.Group, gone);
        }
        else if (chat.Via is { } host) host.Session?.Post(Kind.GroupLeave, []);
        else
        {
            Disconnect(chat);
            Chat? joined, hosted;
            lock (gate)
            {
                joined = chats.Find(c => c.Via == chat);
                hosted = chats.Find(c => c.People.Contains(chat));
                if (joined != null) chats.Remove(joined); // it came through this device
                if (hosted != null) hosted.Members = hosted.People.Where(m => m != chat).ToArray();
            }
            if (hosted != null) Announce(hosted);
        }
        lock (gate) chats.Remove(chat);
    }

    void Report(Chat chat, string message)
    {
        chat.Message = message;
        Status?.Invoke(chat, message, chat.Connected);
        if (chat.IsGroup) return;
        // The groups this device is part of change with it.
        Chat? joined, hosted;
        lock (gate)
        {
            joined = chats.Find(c => c.Via == chat);
            hosted = chats.Find(c => c.People.Contains(chat));
        }
        if (joined != null && !chat.Connected && joined.Joined)
        {
            joined.Joined = false;
            Report(joined, "Not connected");
        }
        if (hosted != null && !chat.Connected) Announce(hosted);
    }

    // ── Groups ──

    static byte[] Pack(Roster roster) => JsonSerializer.SerializeToUtf8Bytes(roster);
    static byte[] Pack(string from, string text) => Encoding.UTF8.GetBytes(from.Replace("\0", "") + "\0" + text);

    /// <summary>Makes the group this device hosts, or changes who is in it. There is one.</summary>
    public Chat HostGroup(IReadOnlyCollection<Chat> members)
    {
        Chat group;
        Chat[] dropped;
        lock (gate)
        {
            if (chats.Find(c => c.Hosting) is { } found) group = found;
            else chats.Add(group = new Chat { Name = "Group", Members = [] });
            dropped = group.People.Where(m => !members.Contains(m)).ToArray();
            group.Members = members.Where(m => !m.IsGroup && chats.Contains(m)).ToArray();
        }
        var gone = Pack(new Roster([], true));
        foreach (var m in dropped) m.Session?.Post(Kind.Group, gone);
        Announce(group);
        return group;
    }

    /// <summary>Tells everyone in a hosted group who is in it.</summary>
    void Announce(Chat group)
    {
        var here = group.People.Where(m => m.CanGroup).ToArray();
        var roster = Pack(new Roster([name, .. here.Select(m => m.Name)], false));
        foreach (var m in here) m.Session?.Post(Kind.Group, roster);
        Report(group, here.Length > 0 ? "With " + string.Join(", ", here.Select(m => m.Name)) : "Nobody is connected");
    }

    /// <summary>A device (re)connected: put it back if it belongs to the group.</summary>
    void Regroup(Chat chat)
    {
        Chat? hosted;
        lock (gate) hosted = chats.Find(c => c.People.Contains(chat));
        if (hosted != null) Announce(hosted);
        Report(chat, chat.Message); // the window may want to know it can be grouped now
    }

    /// <summary>On a member: the host says who is in the group.</summary>
    void Joined(Chat host, Roster roster)
    {
        Chat? group;
        lock (gate)
        {
            group = chats.Find(c => c.Via == host);
            if (group == null && !roster.Closed && chats.Contains(host)) chats.Add(group = new Chat { Via = host });
        }
        if (group == null) return;
        group.Name = $"Group ({host.Name})";
        group.Joined = !roster.Closed;
        Report(group, roster.Closed ? "The host closed the group, or took you out" : "With " + string.Join(", ", (roster.Members ?? []).Where(m => m != name)));
    }

    void GroupText(Chat from, byte[] data)
    {
        var parts = Encoding.UTF8.GetString(data).Split('\0', 2);
        if (parts.Length != 2) return;
        Chat? group;
        lock (gate) group = chats.Find(c => c.Via == from) ?? chats.Find(c => c.People.Contains(from));
        if (group == null) return;
        if (!group.Hosting) { TextReceived?.Invoke(group, parts[0], parts[1]); return; }
        // The host says who it is from, not the sender.
        TextReceived?.Invoke(group, from.Name, parts[1]);
        var relay = Pack(from.Name, parts[1]);
        foreach (var m in group.People)
            if (m != from && m.CanGroup) m.Session?.Post(Kind.GroupText, relay);
    }

    void Left(Chat member)
    {
        Chat? group;
        lock (gate)
        {
            group = chats.Find(c => c.People.Contains(member));
            if (group != null) group.Members = group.People.Where(m => m != member).ToArray();
        }
        if (group != null) Announce(group);
    }

    // ── Sending ──

    public async Task<bool> SendText(Chat chat, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaxText) return false;
        if (chat.Hosting)
        {
            var packed = Pack(name, text);
            var to = chat.People.Where(m => m.CanGroup).ToArray();
            foreach (var m in to) m.Session?.Post(Kind.GroupText, packed);
            return to.Length > 0;
        }
        var s = chat.Via is { } host ? (chat.Joined ? host.Session : null) : chat.Session;
        if (s == null) return false;
        try { await s.Send(chat.Via == null ? Kind.Text : Kind.GroupText, chat.Via == null ? bytes : Pack(name, text)); return true; }
        catch { s.Close(); return false; }
    }

    /// <summary>Sends files and folders (folder structure is kept), one file at a time.</summary>
    public async Task SendPaths(Chat chat, IEnumerable<string> paths) => await SendItems(chat, await Task.Run(() => Collect(paths)));

    public async Task SendItems(Chat chat, IReadOnlyList<FileItem> list)
    {
        if (!chat.Connected) return;
        foreach (var item in list) FileAdded?.Invoke(chat, item);
        foreach (var item in list)
        {
            if (chat.Hosting) await ToAll(chat.People.Where(m => m.CanGroup), item, name);
            else
            {
                var device = chat.Via ?? chat;
                if (device.Session is { } s) await Queue(device, s, item, chat.Via != null, null);
                else item.Error = "connection lost";
            }
            item.Finished = true;
        }
    }

    static async Task Queue(Chat device, Session s, FileItem item, bool group, string? from)
    {
        await device.Files.WaitAsync();
        try { await SendFile(s, item, group, from); }
        finally { item.Finished = true; device.Files.Release(); }
    }

    /// <summary>One file to each group member at once; the item shown follows the slowest.</summary>
    static async Task ToAll(IEnumerable<Chat> members, FileItem item, string from)
    {
        var copies = new List<(Chat Member, FileItem Item)>();
        var sends = new List<Task>();
        foreach (var m in members)
        {
            if (m.Session is not { } s) continue;
            var copy = new FileItem { Name = item.Name, Path = item.Path, Size = item.Size, Open = item.Open };
            copies.Add((m, copy));
            sends.Add(Queue(m, s, copy, true, from));
        }
        if (sends.Count == 0) { item.Error = "nobody is connected"; return; }
        var all = Task.WhenAll(sends);
        while (!all.IsCompleted)
        {
            item.Done = copies.Min(c => c.Item.Done);
            await Task.WhenAny(all, Task.Delay(100));
        }
        await all;
        item.Done = copies.Min(c => c.Item.Done);
        var failed = copies.Where(c => c.Item.Error != null).ToList();
        if (failed.Count > 0) item.Error = string.Join(", ", failed.Select(c => $"{c.Member.Name}: {c.Item.Error}"));
    }

    static List<FileItem> Collect(IEnumerable<string> paths)
    {
        var list = new List<FileItem>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var p in paths)
        {
            if (Directory.Exists(p))
            {
                var root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(p)) ?? p;
                foreach (var f in new DirectoryInfo(p).EnumerateFiles("*", options))
                    list.Add(new FileItem { Path = f.FullName, Name = Path.GetRelativePath(root, f.FullName).Replace('\\', '/'), Size = f.Length });
            }
            else if (File.Exists(p))
                list.Add(new FileItem { Path = p, Name = Path.GetFileName(p), Size = new FileInfo(p).Length });
        }
        return list;
    }

    static async Task SendFile(Session s, FileItem item, bool group, string? from)
    {
        if (s.Cts.IsCancellationRequested) { item.Error = "connection lost"; return; }
        bool started = false;
        try
        {
            await using var fs = item.Open?.Invoke() ?? new FileStream(item.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, Chunk, true);
            if (item.Open == null) item.Size = fs.Length;
            await s.Send(Kind.FileStart, JsonSerializer.SerializeToUtf8Bytes(new Offer(item.Name, item.Size, group, from)));
            started = true;
            var buffer = new byte[Chunk];
            while (item.Done < item.Size)
            {
                int n = await fs.ReadAsync(buffer.AsMemory(0, (int)Math.Min(Chunk, item.Size - item.Done)));
                if (n == 0) throw new IOException("the file got shorter while sending");
                await s.Send(Kind.FileChunk, buffer.AsMemory(0, n));
                item.Done += n;
            }
            await s.Send(Kind.FileEnd, default);
        }
        catch (Exception ex)
        {
            item.Error = s.Cts.IsCancellationRequested ? "connection lost" : ex.Message;
            if (started) try { await s.Send(Kind.FileAbort, default); } catch { }
        }
    }

    // ── Receiving ──

    void StartFile(Chat chat, Session s, Offer offer)
    {
        EndFile(s, "interrupted");
        var safe = SafeName(offer.Name);
        if (safe.Length == 0) safe = "file";
        Chat? group = null;
        if (offer.Group) lock (gate) group = chats.Find(c => c.Via == chat) ?? chats.Find(c => c.People.Contains(chat));
        s.ForGroup = group != null;
        var item = s.Item = new FileItem { Name = safe, Size = offer.Size, Incoming = true };
        if (group != null) item.From = group.Hosting ? chat.Name : offer.From ?? chat.Name;
        FileAdded?.Invoke(group ?? chat, item);
        try
        {
            lock (naming)
            {
                item.Path = Unique(Path.Combine(DownloadFolder, safe.Replace('/', Path.DirectorySeparatorChar)));
                Directory.CreateDirectory(Path.GetDirectoryName(item.Path)!);
                s.File = new FileStream(item.Path + ".part", FileMode.CreateNew, FileAccess.Write, FileShare.None, Chunk);
            }
        }
        catch (Exception ex) { item.Error = ex.Message; }
    }

    /// <summary>On the host: a group file that arrived goes on to everyone else.</summary>
    void Relay(Chat from, Session s, FileItem? got)
    {
        if (!s.ForGroup || got is not { Error: null, Finished: true }) return;
        Chat? group;
        lock (gate) group = chats.Find(c => c.People.Contains(from));
        if (group == null) return;
        var item = new FileItem { Name = got.Name, Path = got.Path, Size = got.Size };
        var to = group.People.Where(m => m != from && m.CanGroup).ToArray();
        if (to.Length > 0) _ = Task.Run(() => ToAll(to, item, from.Name));
    }

    void WriteChunk(Session s, byte[] data)
    {
        if (s.File == null || s.Item == null) return;
        try
        {
            if (s.Item.Done + data.Length > s.Item.Size) throw new IOException("more data than announced");
            s.File.Write(data);
            s.Item.Done += data.Length;
        }
        catch (Exception ex) { EndFile(s, ex.Message); }
    }

    void EndFile(Session s, string? error)
    {
        var item = s.Item;
        if (item == null) return;
        s.Item = null;
        try
        {
            s.File?.Dispose();
            if (s.File != null)
            {
                if (error == null && item.Done != item.Size) error = "incomplete";
                if (error == null)
                {
                    lock (naming)
                    {
                        var part = item.Path + ".part";
                        if (Path.Exists(item.Path)) item.Path = Unique(item.Path);
                        File.Move(part, item.Path);
                    }
                }
                else File.Delete(item.Path + ".part");
            }
        }
        catch (Exception ex) { error ??= ex.Message; }
        s.File = null;
        item.Error ??= error;
        item.Finished = true;
    }

    // From MinExplorer's LocalSend receiver.

    /// <summary>Makes a name from the other PC safe to write: no drive letters, "..", reserved names or characters.</summary>
    public static string SafeName(string name) => string.Join('/', name.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
        .Select(p => new string(p.Select(ch => ch < 32 || "<>:\"|?*".Contains(ch) ? '_' : ch).ToArray()).Trim().TrimEnd('.'))
        .Where(p => p.Length > 0 && p != "." && p != "..")
        .Select(p => IsReserved(p) ? "_" + p : p));

    static bool IsReserved(string p)
    {
        var stem = Path.GetFileNameWithoutExtension(p).ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3]));
    }

    /// <summary>"a.jpg" → "a (2).jpg" when the name is taken.</summary>
    static string Unique(string path)
    {
        if (!Path.Exists(path) && !File.Exists(path + ".part")) return path;
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (int n = 2; ; n++)
        {
            var p = Path.Combine(dir, $"{stem} ({n}){ext}");
            if (!Path.Exists(p) && !File.Exists(p + ".part")) return p;
        }
    }

    public void Dispose()
    {
        listener.Stop();
        foreach (var chat in Chats) Disconnect(chat);
    }
}
