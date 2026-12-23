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
    public string? Error;
    /// <summary>Where the bytes come from when there is no file path (Android). Size must be set.</summary>
    public Func<Stream>? Open;
}

/// <summary>The connection to the other PC: one TLS socket that stays open, carrying text and files both ways.
/// Frames are [type:1][length:4][payload]; files travel in chunks, so text still gets through during a big one.
/// The side that connected reconnects by itself if the network drops.</summary>
public sealed class Link : IDisposable
{
    enum Kind : byte { Hello, Accept, Reject, Text, FileStart, FileChunk, FileEnd, FileAbort, Ping, Bye }

    const int Chunk = 1 << 17, MaxFrame = 8 << 20;
    public const int MaxText = 4 << 20;

    sealed record Hello(string Name, string Token);
    sealed record Offer(string Name, long Size);

    sealed class Session(TcpClient client, SslStream stream)
    {
        public readonly TcpClient Client = client;
        public readonly SslStream Stream = stream;
        public readonly SemaphoreSlim Write = new(1);
        public readonly CancellationTokenSource Cts = new();
        public string Peer = "", Token = "";
        public FileStream? File;
        public FileItem? Item;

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
    readonly SemaphoreSlim files = new(1);
    readonly HashSet<string> accepted = new();   // tokens the user said yes to, so a reconnect doesn't ask again
    Session? session;
    CancellationTokenSource? outgoing;

    public string DownloadFolder;
    public int Port { get; }

    // All events are raised on background threads.
    public Func<string, string, Task<bool>>? Ask;           // name, address → accept?
    public event Action<string, bool>? Status;              // message, connected
    public event Action<string>? TextReceived;
    public event Action<FileItem>? FileAdded;

    public bool Connected => session != null;
    /// <summary>True while this side is connecting, connected or retrying.</summary>
    public bool Active => outgoing != null;
    internal void DropForTest() => session?.Close();
    public string Peer => session?.Peer ?? "";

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
            lock (gate)
            {
                known = accepted.Contains(hello.Token);
                if (!known && session != null) { _ = Refuse(s, "busy with another connection"); return; }
            }
            if (!known && !(Ask != null && await Ask(hello.Name, address))) { await Refuse(s, "declined"); return; }
            lock (gate)
            {
                if (session != null && session.Token != s.Token) { _ = Refuse(s, "busy with another connection"); return; }
                accepted.Add(s.Token);
            }
            await s.Send(Kind.Accept, Encoding.UTF8.GetBytes(name));
            await Run(s);
        }
        catch { s?.Close(); c.Close(); }
    }

    static async Task Refuse(Session s, string why)
    {
        try { await s.Send(Kind.Reject, Encoding.UTF8.GetBytes(why)); await s.Stream.ShutdownAsync(); }
        catch { }
        s.Close();
    }

    // ── Outgoing ──

    public async Task Connect(string host, int port)
    {
        Disconnect();
        var cts = outgoing = new CancellationTokenSource();
        try { await Keep(host, port, cts); }
        finally { if (outgoing == cts) outgoing = null; }
    }

    /// <summary>Connects, and reconnects until disconnected by either side.</summary>
    async Task Keep(string host, int port, CancellationTokenSource cts)
    {
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string? pinned = null; // the other side's certificate, so a reconnect can't be answered by someone else
        bool was = false;
        while (!cts.IsCancellationRequested)
        {
            Session? s = null;
            try
            {
                Report(was ? $"Reconnecting to {host}…" : $"Connecting to {host}… (accept on the other PC)");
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
                await s.Send(Kind.Hello, JsonSerializer.SerializeToUtf8Bytes(new Hello(name, token)));
                var (kind, data) = await s.Read(TimeSpan.FromSeconds(70), 4096);
                if (kind != Kind.Accept)
                {
                    s.Close();
                    Report($"{host}: {Encoding.UTF8.GetString(data)}");
                    return;
                }
                pinned = seen;
                s.Peer = Encoding.UTF8.GetString(data);
                was = true;
                if (await Run(s)) return; // the other side pressed Disconnect
            }
            catch (Exception ex)
            {
                s?.Close();
                if (cts.IsCancellationRequested) return;
                if (!was) { Report($"Couldn't connect to {host}: {ex.Message}"); return; }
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
    async Task<bool> Run(Session s)
    {
        Session? old;
        lock (gate) { old = session; session = s; }
        old?.Close();
        Report($"Connected to {s.Peer}");
        _ = Heartbeat(s);
        bool bye = false;
        try
        {
            while (!bye)
            {
                var (kind, data) = await s.Read(TimeSpan.FromSeconds(20));
                switch (kind)
                {
                    case Kind.Text: TextReceived?.Invoke(Encoding.UTF8.GetString(data)); break;
                    case Kind.FileStart: StartFile(s, JsonSerializer.Deserialize<Offer>(data)!); break;
                    case Kind.FileChunk: WriteChunk(s, data); break;
                    case Kind.FileEnd: EndFile(s, null); break;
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
            current = session == s;
            if (current) session = null;
            if (bye) accepted.Remove(s.Token);
        }
        if (current) Report(bye ? $"{s.Peer} disconnected" : $"Lost connection to {s.Peer}");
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

    public void Disconnect()
    {
        outgoing?.Cancel();
        outgoing = null;
        Session? s;
        lock (gate) { s = session; session = null; accepted.Clear(); }
        if (s != null)
        {
            try { Task.Run(() => s.Send(Kind.Bye, default)).Wait(1000); } catch { }
            s.Close();
        }
        Report("Not connected");
    }

    void Report(string message) => Status?.Invoke(message, Connected);

    // ── Sending ──

    public async Task<bool> SendText(string text)
    {
        var s = session;
        var bytes = Encoding.UTF8.GetBytes(text);
        if (s == null || bytes.Length > MaxText) return false;
        try { await s.Send(Kind.Text, bytes); return true; }
        catch { s.Close(); return false; }
    }

    /// <summary>Sends files and folders (folder structure is kept), one file at a time.</summary>
    public async Task SendPaths(IEnumerable<string> paths) => await SendItems(await Task.Run(() => Collect(paths)));

    public async Task SendItems(IReadOnlyList<FileItem> list)
    {
        var s = session;
        if (s == null) return;
        foreach (var item in list) FileAdded?.Invoke(item);
        foreach (var item in list)
        {
            await files.WaitAsync();
            try { await SendFile(s, item); }
            finally { item.Finished = true; files.Release(); }
        }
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

    static async Task SendFile(Session s, FileItem item)
    {
        if (s.Cts.IsCancellationRequested) { item.Error = "connection lost"; return; }
        bool started = false;
        try
        {
            await using var fs = item.Open?.Invoke() ?? new FileStream(item.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, Chunk, true);
            if (item.Open == null) item.Size = fs.Length;
            await s.Send(Kind.FileStart, JsonSerializer.SerializeToUtf8Bytes(new Offer(item.Name, item.Size)));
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

    void StartFile(Session s, Offer offer)
    {
        EndFile(s, "interrupted");
        var safe = SafeName(offer.Name);
        if (safe.Length == 0) safe = "file";
        var item = s.Item = new FileItem { Name = safe, Size = offer.Size, Incoming = true };
        FileAdded?.Invoke(item);
        try
        {
            item.Path = Unique(Path.Combine(DownloadFolder, safe.Replace('/', Path.DirectorySeparatorChar)));
            Directory.CreateDirectory(Path.GetDirectoryName(item.Path)!);
            s.File = new FileStream(item.Path + ".part", FileMode.Create, FileAccess.Write, FileShare.None, Chunk);
        }
        catch (Exception ex) { item.Error = ex.Message; }
    }

    static void WriteChunk(Session s, byte[] data)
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

    static void EndFile(Session s, string? error)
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
                    if (Path.Exists(item.Path)) item.Path = Unique(item.Path);
                    File.Move(item.Path + ".part", item.Path);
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
        Disconnect();
        listener.Stop();
    }
}
