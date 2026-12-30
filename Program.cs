using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace PCChat;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--selftest", var report]) return SelfTest(report).GetAwaiter().GetResult();
        var app = new Application();
        if (args is ["--demo", var frames]) return Demo.Record(app, frames);
        if (args is ["--shot", var png, .. var options]) return Shot(app, png, options);
        AfterUpdate(args);
        Theme.Load(app);
        app.Run(new MainWindow());
        return 0;
    }

    /// <summary>Waits for the version that started this one to go, and deletes its file.</summary>
    static void AfterUpdate(string[] args)
    {
        if (args is ["--updated", var id] && int.TryParse(id, out var old))
            try { System.Diagnostics.Process.GetProcessById(old).WaitForExit(10_000); }
            catch { } // already gone
        try { File.Delete(Environment.ProcessPath + ".old"); }
        catch { }
    }

    /// <summary>Renders the window with sample content to a PNG (to check the layout without a second PC).</summary>
    static int Shot(Application app, string png, string[] options)
    {
        Theme.Animate = false;
        Theme.Load(app, dark: options.Contains("dark"));
        var w = new MainWindow(offline: true) { ShowInTaskbar = false, Left = -3000, WindowStartupLocation = WindowStartupLocation.Manual };
        w.Show();
        w.Sample("Laptop", false);
        w.Sample("Pixel phone", true, "Photo is on the way", unread: 2);
        w.Sample("OTHER-PC", true);
        w.AddDivider("OTHER-PC");
        w.AddText("OTHER-PC", "https://example.com/a-link-from-the-other-computer", mine: false);
        w.AddText("You", "Got it, thanks.\nSending the file now.", mine: true);
        w.AddFile(new FileItem { Name = "report.pdf", Size = 2_400_000, Done = 2_400_000, Finished = true, Incoming = true });
        w.AddFile(new FileItem { Name = "photos/holiday.jpg", Size = 5_000_000, Done = 3_000_000 });
        if (options.Contains("ask")) _ = w.Ask("OTHER-PC", "192.168.1.20", true);
        w.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        var root = (FrameworkElement)w.Content;
        var visual = new DrawingVisual();
        var area = new Rect(0, 0, root.ActualWidth, root.ActualHeight);
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, area);
            dc.DrawRectangle(new VisualBrush(root), null, area);
        }
        var bitmap = new RenderTargetBitmap((int)area.Width, (int)area.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var fs = File.Create(png)) encoder.Save(fs);
        w.Close();
        return 0;
    }

    /// <summary>Two links on loopback: connect, text both ways, files and a folder both ways, disconnect.</summary>
    static async Task<int> SelfTest(string report)
    {
        var log = new List<string>();
        int failed = 0;
        void Check(string what, bool ok) { log.Add((ok ? "PASS " : "FAIL ") + what); if (!ok) failed++; }

        var dir = Directory.CreateTempSubdirectory("pcchat-test").FullName;
        try
        {
            var a = new Link("A", Path.Combine(dir, "a-got"), 0, IPAddress.Loopback);
            var b = new Link("B", Path.Combine(dir, "b-got"), 0, IPAddress.Loopback);
            var atA = new List<string>();
            var atB = new List<string>();
            var items = new List<FileItem>();
            var groupA = new List<string>();
            a.TextReceived += (chat, who, t) => { if (chat.IsGroup) groupA.Add($"{who}: {t}"); else atA.Add(t); };
            b.TextReceived += (_, _, t) => atB.Add(t);
            a.FileAdded += (_, i) => { lock (items) items.Add(i); };
            b.FileAdded += (_, i) => { lock (items) items.Add(i); };

            var ab = a.Open("127.0.0.1", b.Port);
            b.Ask = (_, _, _) => Task.FromResult(Allow.No);
            await a.Connect(ab).WaitAsync(TimeSpan.FromSeconds(10));
            Check("declined connection stays closed", !ab.Connected && b.Chats.Count == 0);

            int asked = 0;
            b.Ask = (_, _, _) => { asked++; return Task.FromResult(Allow.Once); };
            _ = a.Connect(ab);
            Check("connects", await Wait(() => ab.Connected && b.Chats is [{ Connected: true }]));
            var ba = b.Chats[0];
            Check("chat is named after the other side", ab.Name == "B" && ba.Name == "A");

            var big = "héllo 👋\r\n" + new string('x', 200_000);
            await a.SendText(ab, big);
            await b.SendText(ba, "reply");
            Check("text A→B", await Wait(() => atB.Count == 1 && atB[0] == big));
            Check("text B→A", await Wait(() => atA.Count == 1 && atA[0] == "reply"));

            var folder = Directory.CreateDirectory(Path.Combine(dir, "src", "folder", "sub")).Parent!.FullName;
            var blob = RandomNumberGenerator.GetBytes(20_000_000);
            var file = Path.Combine(dir, "src", "blob.bin");
            File.WriteAllBytes(file, blob);
            File.WriteAllText(Path.Combine(folder, "sub", "note.txt"), "note");
            File.WriteAllBytes(Path.Combine(folder, "empty"), []);

            var send = a.SendPaths(ab, [file, folder]);
            await b.SendText(ba, "during transfer");
            await send.WaitAsync(TimeSpan.FromSeconds(30));
            var got = Path.Combine(dir, "b-got");
            Check("large file A→B", await Wait(() => File.Exists(Path.Combine(got, "blob.bin"))) && File.ReadAllBytes(Path.Combine(got, "blob.bin")).SequenceEqual(blob));
            Check("folder A→B", await Wait(() => File.Exists(Path.Combine(got, "folder", "sub", "note.txt")) && File.Exists(Path.Combine(got, "folder", "empty"))));
            await b.SendPaths(ba, [file]).WaitAsync(TimeSpan.FromSeconds(30));
            await a.SendPaths(ab, [file]).WaitAsync(TimeSpan.FromSeconds(30));
            Check("file B→A", await Wait(() => File.Exists(Path.Combine(dir, "a-got", "blob.bin"))));
            Check("same name is not overwritten", await Wait(() => File.Exists(Path.Combine(got, "blob (2).bin"))));
            Check("no failed or partial files", await Wait(() => items.All(i => i.Finished && i.Error == null)) && !Directory.EnumerateFiles(dir, "*.part", SearchOption.AllDirectories).Any());
            Check("links are found", Links.Find("see https://example.com/a_(b), www.test.org. and file://c:/x or (http://x.io)").Select(l => l.Url)
                .SequenceEqual(["https://example.com/a_(b)", "https://www.test.org", "http://x.io"]));
            Check("unsafe names are cleaned", Link.SafeName(@"..\..\C:\CON\x?.txt") == "C_/_CON/x_.txt");

            // A second chat at the same time.
            var c = new Link("C", Path.Combine(dir, "c-got"), 0, IPAddress.Loopback);
            var atC = new List<string>();
            var fromAt = new List<string>();
            var groupC = new List<string>();
            c.TextReceived += (chat, who, t) => { if (chat.IsGroup) groupC.Add($"{who}: {t}"); else atC.Add(t); };
            b.TextReceived += (chat, _, t) => { if (t.StartsWith("from ")) fromAt.Add(chat.Name + ": " + t); };
            var cb = c.Open("127.0.0.1", b.Port);
            _ = c.Connect(cb);
            Check("second device connects", await Wait(() => cb.Connected && b.Chats.Count(x => x.Connected) == 2));
            var bc = b.Chats.First(x => x.Name == "C");
            await a.SendText(ab, "from a");
            await c.SendText(cb, "from c");
            Check("each text arrives in its own chat", await Wait(() => fromAt.Count == 2) && fromAt.Contains("A: from a") && fromAt.Contains("C: from c"));
            await b.SendText(bc, "only for c");
            Check("text goes to the chosen chat only", await Wait(() => atC.SequenceEqual(["only for c"])) && !atA.Contains("only for c"));
            var same = RandomNumberGenerator.GetBytes(3_000_000);
            var twin = Path.Combine(dir, "src", "twin.bin");
            File.WriteAllBytes(twin, same);
            await Task.WhenAll(a.SendPaths(ab, [twin]), c.SendPaths(cb, [twin])).WaitAsync(TimeSpan.FromSeconds(30));
            Check("same name from two chats at once", await Wait(() => File.Exists(Path.Combine(got, "twin.bin")) && File.Exists(Path.Combine(got, "twin (2).bin")))
                && File.ReadAllBytes(Path.Combine(got, "twin (2).bin")).SequenceEqual(same));

            await Task.Delay(25_000);
            Check("still connected after 25 s idle", ab.Connected && ba.Connected && cb.Connected);

            // A group hosted by b.
            var atHost = new List<string>();
            b.TextReceived += (chat, who, t) => { if (chat.IsGroup) atHost.Add($"{who}: {t}"); };
            var group = b.HostGroup([ba, bc]);
            Chat? Joined(Link l) => l.Chats.FirstOrDefault(x => x.IsGroup);
            Check("members join the group", await Wait(() => Joined(a) is { Connected: true } && Joined(c) is { Connected: true }));
            var ga = Joined(a)!;
            var gc = Joined(c)!;
            await a.SendText(ga, "hi all");
            Check("a member's text reaches the host and the others", await Wait(() => atHost.SequenceEqual(["A: hi all"]) && groupC.SequenceEqual(["A: hi all"])) && groupA.Count == 0);
            await b.SendText(group, "welcome");
            Check("the host's text reaches everyone", await Wait(() => groupA.SequenceEqual(["B: welcome"]) && groupC.Contains("B: welcome")));
            var shared = RandomNumberGenerator.GetBytes(3_000_000);
            var fromC = Path.Combine(dir, "src", "shared.bin");
            File.WriteAllBytes(fromC, shared);
            var relayed = new List<FileItem>();
            a.FileAdded += (chat, i) => { if (chat.IsGroup) lock (relayed) relayed.Add(i); };
            await c.SendPaths(gc, [fromC]).WaitAsync(TimeSpan.FromSeconds(30));
            var atHostFile = Path.Combine(got, "shared.bin");
            var atAFile = Path.Combine(dir, "a-got", "shared.bin");
            Check("a member's file reaches the host and the others", await Wait(() => File.Exists(atHostFile) && File.Exists(atAFile))
                && File.ReadAllBytes(atAFile).SequenceEqual(shared) && relayed is [{ From: "C" }] && !File.Exists(Path.Combine(dir, "c-got", "shared.bin")));
            File.WriteAllText(Path.Combine(dir, "src", "host.txt"), "from the host");
            await b.SendPaths(group, [Path.Combine(dir, "src", "host.txt")]).WaitAsync(TimeSpan.FromSeconds(30));
            Check("the host's file reaches everyone", await Wait(() => File.Exists(Path.Combine(dir, "a-got", "host.txt")) && File.Exists(Path.Combine(dir, "c-got", "host.txt"))));
            a.DropForTest(ab);
            Check("a member that drops leaves", await Wait(() => !ga.Connected));
            Check("and is back after reconnecting", await Wait(() => ga.Connected) && a.Chats.Count(x => x.IsGroup) == 1);
            c.Remove(gc);
            Check("a member can leave", await Wait(() => group.People.Count == 1) && cb.Connected);
            b.Remove(group);
            Check("closing the group tells the members", await Wait(() => !ga.Connected) && ab.Connected);
            a.Remove(ga);

            a.DropForTest(ab);
            Check("notices a dropped connection", await Wait(() => !ab.Connected));
            Check("reconnects by itself", await Wait(() => ab.Connected && ba.Connected));
            Check("reconnect keeps the same chat", b.Chats.Count == 2);

            a.Disconnect(ab);
            Check("disconnect closes both sides", await Wait(() => !ab.Connected && !ba.Connected));
            Check("the other chat stays connected", cb.Connected && bc.Connected);
            Check("asked once per device", asked == 2);
            _ = a.Connect(ab);
            Check("connecting again reuses the chat", await Wait(() => ab.Connected) && b.Chats.Count == 2 && ba.Connected);
            b.Remove(bc);
            Check("removing a chat disconnects it", await Wait(() => !cb.Connected) && b.Chats.Count == 1);
            a.Dispose();
            b.Dispose();
            c.Dispose();

            // Trusted devices and accepting everyone.
            var home = new Link("Home", Path.Combine(dir, "home-got"), 0, IPAddress.Loopback) { Trust = new Trust(Path.Combine(dir, "home")) };
            var questions = 0;
            var answer = Allow.Always;
            home.Ask = (_, _, canTrust) => { questions++; return Task.FromResult(canTrust ? answer : Allow.No); };
            // Each visit is a new run of the guest, so only trust or an answer can let it in.
            async Task<bool> Visit(Trust? who, string guestName)
            {
                using var guest = new Link(guestName, Path.Combine(dir, "guest-got"), 0, IPAddress.Loopback) { Trust = who };
                var chat = guest.Open("127.0.0.1", home.Port);
                var run = guest.Connect(chat);
                await Wait(() => chat.Connected || run.IsCompleted);
                var ok = chat.Connected;
                guest.Disconnect(chat);
                await Wait(() => home.Chats.All(x => !x.Connected));
                return ok;
            }
            var friend = new Trust(Path.Combine(dir, "friend"));
            Check("always accept: asked the first time", await Visit(friend, "Friend") && questions == 1);
            answer = Allow.No;
            Check("and not again, also after a restart", await Visit(new Trust(Path.Combine(dir, "friend")), "Friend") && questions == 1);
            home.Trust = new Trust(Path.Combine(dir, "home"));
            Check("the trusted list is saved", home.Trust.Devices is [{ Name: "Friend" }] && await Visit(friend, "Friend") && questions == 1);
            Check("the same name is not enough", !await Visit(new Trust(Path.Combine(dir, "other")), "Friend") && questions == 2);
            home.Trust.Forget(home.Trust.Devices[0].Id);
            Check("a forgotten device is asked about", !await Visit(friend, "Friend") && questions == 3);
            home.Trust.AcceptAll = true;
            Check("accept all asks nothing", new Trust(Path.Combine(dir, "home")).AcceptAll && await Visit(null, "Old version") && questions == 3);
            home.Trust.AcceptAll = false;
            Check("and stops when turned off", !new Trust(Path.Combine(dir, "home")).AcceptAll && !await Visit(friend, "Friend"));
            home.Dispose();
        }
        catch (Exception ex) { Check(ex.ToString(), false); }
        finally { try { Directory.Delete(dir, true); } catch { } }

        log.Add(failed == 0 ? "ALL PASSED" : $"{failed} FAILED");
        File.WriteAllLines(report, log);
        return failed;
    }

    static async Task<bool> Wait(Func<bool> done)
    {
        for (int i = 0; i < 200; i++)
        {
            if (done()) return true;
            await Task.Delay(50);
        }
        return false;
    }
}
