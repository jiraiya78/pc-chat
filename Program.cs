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
        Theme.Load(app);
        app.Run(new MainWindow());
        return 0;
    }

    /// <summary>Renders the window with sample content to a PNG (to check the layout without a second PC).</summary>
    static int Shot(Application app, string png, string[] options)
    {
        Theme.Animate = false;
        Theme.Load(app, dark: options.Contains("dark"));
        var w = new MainWindow(offline: true) { ShowInTaskbar = false, Left = -3000, WindowStartupLocation = WindowStartupLocation.Manual };
        w.Show();
        w.AddDivider("OTHER-PC");
        w.AddText("OTHER-PC", "https://example.com/a-link-from-the-other-computer", mine: false);
        w.AddText("You", "Got it, thanks.\nSending the file now.", mine: true);
        w.AddFile(new FileItem { Name = "report.pdf", Size = 2_400_000, Done = 2_400_000, Finished = true, Incoming = true });
        w.AddFile(new FileItem { Name = "photos/holiday.jpg", Size = 5_000_000, Done = 3_000_000 });
        if (options.Contains("ask")) _ = w.Ask("OTHER-PC", "192.168.1.20");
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
            a.TextReceived += atA.Add;
            b.TextReceived += atB.Add;
            a.FileAdded += i => { lock (items) items.Add(i); };
            b.FileAdded += i => { lock (items) items.Add(i); };

            b.Ask = (_, _) => Task.FromResult(false);
            await a.Connect("127.0.0.1", b.Port).WaitAsync(TimeSpan.FromSeconds(10));
            Check("declined connection stays closed", !a.Connected && !b.Connected);

            int asked = 0;
            b.Ask = (_, _) => { asked++; return Task.FromResult(true); };
            _ = a.Connect("127.0.0.1", b.Port);
            Check("connects", await Wait(() => a.Connected && b.Connected));

            var big = "héllo 👋\r\n" + new string('x', 200_000);
            await a.SendText(big);
            await b.SendText("reply");
            Check("text A→B", await Wait(() => atB.Count == 1 && atB[0] == big));
            Check("text B→A", await Wait(() => atA.Count == 1 && atA[0] == "reply"));

            var folder = Directory.CreateDirectory(Path.Combine(dir, "src", "folder", "sub")).Parent!.FullName;
            var blob = RandomNumberGenerator.GetBytes(20_000_000);
            var file = Path.Combine(dir, "src", "blob.bin");
            File.WriteAllBytes(file, blob);
            File.WriteAllText(Path.Combine(folder, "sub", "note.txt"), "note");
            File.WriteAllBytes(Path.Combine(folder, "empty"), []);

            var send = a.SendPaths([file, folder]);
            await b.SendText("during transfer");
            await send.WaitAsync(TimeSpan.FromSeconds(30));
            var got = Path.Combine(dir, "b-got");
            Check("large file A→B", await Wait(() => File.Exists(Path.Combine(got, "blob.bin"))) && File.ReadAllBytes(Path.Combine(got, "blob.bin")).SequenceEqual(blob));
            Check("folder A→B", await Wait(() => File.Exists(Path.Combine(got, "folder", "sub", "note.txt")) && File.Exists(Path.Combine(got, "folder", "empty"))));
            await b.SendPaths([file]).WaitAsync(TimeSpan.FromSeconds(30));
            await a.SendPaths([file]).WaitAsync(TimeSpan.FromSeconds(30));
            Check("file B→A", await Wait(() => File.Exists(Path.Combine(dir, "a-got", "blob.bin"))));
            Check("same name is not overwritten", await Wait(() => File.Exists(Path.Combine(got, "blob (2).bin"))));
            Check("no failed or partial files", await Wait(() => items.All(i => i.Finished && i.Error == null)) && !Directory.EnumerateFiles(dir, "*.part", SearchOption.AllDirectories).Any());
            Check("unsafe names are cleaned", Link.SafeName(@"..\..\C:\CON\x?.txt") == "C_/_CON/x_.txt");

            await Task.Delay(25_000);
            Check("still connected after 25 s idle", a.Connected && b.Connected);

            a.DropForTest();
            Check("notices a dropped connection", await Wait(() => !a.Connected));
            Check("reconnects by itself", await Wait(() => a.Connected && b.Connected));

            a.Disconnect();
            Check("disconnect closes both sides", await Wait(() => !a.Connected && !b.Connected));
            Check("asked once", asked == 1);
            a.Dispose();
            b.Dispose();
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
