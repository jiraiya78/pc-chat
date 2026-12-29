using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace PCChat;

/// <summary>Records the README demo: real windows, connected over loopback, driven by a script.
/// Writes a JPEG per window per frame, a few full-quality screenshots, and demo.json for tools/render_demo.py.</summary>
static class Demo
{
    const double Scale = 1.1;

    public static int Record(Application app, string dir)
    {
        Directory.CreateDirectory(dir);
        Theme.Animate = true;
        Theme.Persist = false;
        Theme.Load(app, dark: false);
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        int code = 0;
        app.Startup += async (_, _) =>
        {
            try { await Run(dir); }
            catch (Exception ex) { File.WriteAllText(Path.Combine(dir, "error.txt"), ex.ToString()); code = 1; }
            app.Shutdown(code);
        };
        app.Run();
        return code;
    }

    static async Task Run(string dir)
    {
        var work = Directory.CreateTempSubdirectory("pcchat-demo").FullName;
        MainWindow Open(string name, string ip)
        {
            var w = new MainWindow(rig: new Rig(name, Path.Combine(work, name), ip))
            {
                Width = 760, Height = 800, Left = -4000, Top = 0, ShowInTaskbar = false, ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
            };
            w.Show();
            return w;
        }
        var a = Open("Office-PC", "192.168.1.10");
        var b = Open("Laptop", "192.168.1.20");
        var windows = new List<MainWindow> { a, b }; // a third joins for the group

        var frames = new List<double>();
        var events = new List<object>();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        double Now() => clock.Elapsed.TotalSeconds;

        RenderTargetBitmap Picture(MainWindow w)
        {
            var bitmap = new RenderTargetBitmap((int)(w.layers.ActualWidth * Scale), (int)(w.layers.ActualHeight * Scale), 96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
            bitmap.Render(w.layers);
            return bitmap;
        }
        void Write(BitmapEncoder encoder, BitmapSource bitmap, string file)
        {
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var fs = File.Create(Path.Combine(dir, file));
            encoder.Save(fs);
        }
        void Shot(string name)
        {
            Write(new PngBitmapEncoder(), Picture(a), name + "-a.png");
            Write(new PngBitmapEncoder(), Picture(b), name + "-b.png");
        }

        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
        timer.Tick += (_, _) =>
        {
            for (int i = 0; i < windows.Count; i++) Write(new JpegBitmapEncoder { QualityLevel = 94 }, Picture(windows[i]), $"f{frames.Count:0000}-{i}.jpg");
            frames.Add(Now());
        };

        void Caption(string text) => events.Add(new { t = Now(), kind = "caption", text });
        void Key(int win, string text) => events.Add(new { t = Now(), kind = "key", win, text });
        async Task Click(int win, FrameworkElement target, Action action)
        {
            var at = target.TranslatePoint(new Point(target.ActualWidth / 2, target.ActualHeight / 2), windows[win].layers);
            events.Add(new { t = Now() + 0.6, kind = "click", win, x = at.X * Scale, y = at.Y * Scale });
            await Task.Delay(600);
            action();
        }
        static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        static async Task Type(MainWindow w, string text)
        {
            foreach (var c in text)
            {
                w.input.AppendText(c.ToString());
                w.input.CaretIndex = w.input.Text.Length;
                await Task.Delay(45);
            }
        }

        await Task.Delay(800);
        var peer = new Peer("demo", "Laptop", "127.0.0.1", b.link!.Port);
        a.address.Items.Add(peer);
        a.address.SelectedItem = peer;
        await Task.Delay(200);
        timer.Start();

        Caption("Two PCs, one connection that stays open");
        await Task.Delay(1600);
        await Click(0, a.connect, () => Press(a.connect));
        await Task.Delay(900);
        Caption("The other PC accepts");
        await Task.Delay(1100);
        Shot("connect");
        var accept = Find(b, x => x.Content as string == "Accept") ?? throw new InvalidOperationException("no Accept button");
        await Click(1, accept, () => Press(accept));
        await Task.Delay(1500);

        Caption("Paste text, many lines at once");
        await Task.Delay(700);
        Key(0, "Ctrl + V");
        a.input.Text = "cd D:\\projects\\website\r\nnpm install\r\nnpm run build";
        a.input.CaretIndex = a.input.Text.Length;
        await Task.Delay(1500);
        Key(0, "Enter");
        a.SendTyped();
        await Task.Delay(1800);
        await Type(b, "Build passed, thanks!");
        await Task.Delay(300);
        Key(1, "Enter");
        b.SendTyped();
        await Task.Delay(1600);

        Caption("Drop files or folders, in either direction");
        var files = Directory.CreateDirectory(Path.Combine(work, "send")).FullName;
        var report = Path.Combine(files, "Quarterly report.pdf");
        var assets = Path.Combine(files, "design-assets.zip");
        File.WriteAllBytes(report, new byte[2_400_000]);
        using (var fs = File.Create(assets)) fs.SetLength(400_000_000);
        b.ShowDropHint(true);
        await Task.Delay(1400);
        b.ShowDropHint(false);
        b.SendFiles([report, assets]);
        await Task.Delay(3800);
        Shot("chat-light");

        Caption("Group chat: one PC is the host");
        var c = Open("Studio-PC", "192.168.1.30");
        await Task.Delay(300);
        windows.Add(c);
        events.Add(new { t = Now(), kind = "three" });
        var host = new Peer("host", "Office-PC", "127.0.0.1", a.link!.Port);
        c.address.Items.Add(host);
        c.address.SelectedItem = host;
        await Task.Delay(1300);
        await Click(2, c.connect, () => Press(c.connect));
        await Task.Delay(900);
        var join = Find(a, x => x.Content as string == "Accept") ?? throw new InvalidOperationException("no Accept button for the third PC");
        await Click(0, join, () => Press(join));
        await Task.Delay(1200);
        await Click(0, Find(a, x => x.ToolTip as string == "New group")!, () => Press(Find(a, x => x.ToolTip as string == "New group")!));
        await Task.Delay(1500);
        var create = Find(a, x => x.Content as string == "Create") ?? throw new InvalidOperationException("no Create button");
        await Click(0, create, () => Press(create));
        await Task.Delay(1500);

        Caption("Everyone sees who sent what");
        await Type(a, "New build is up, please test");
        Key(0, "Enter");
        a.SendTyped();
        await Task.Delay(1300);
        await Type(c, "On it!");
        Key(2, "Enter");
        c.SendTyped();
        await Task.Delay(1300);
        var notes = Path.Combine(files, "test-notes.txt");
        File.WriteAllBytes(notes, new byte[48_000]);
        b.SendFiles([notes]);
        await Task.Delay(2600);
        Shot("group");
        Write(new PngBitmapEncoder(), Picture(c), "group-c.png");
        await Task.Delay(600);

        Caption("Desert brown light theme, or dark");
        await Task.Delay(600);
        await Click(0, Find(a, x => x.ToolTip as string == "Switch between light and dark")!, () => { a.SwitchTheme(); b.SwitchTheme(); b.SwitchTheme(); c.SwitchTheme(); c.SwitchTheme(); });
        b.UpdateThemeIcon();
        c.UpdateThemeIcon();
        await Task.Delay(2600);
        Shot("chat-dark");
        await Task.Delay(400);
        timer.Stop();

        var start = frames[0];
        File.WriteAllText(Path.Combine(dir, "demo.json"), JsonSerializer.Serialize(new { start, frames, events }));
        foreach (var w in windows) w.Close();
        try { Directory.Delete(work, true); } catch { }
    }

    static Button? Find(DependencyObject root, Func<Button, bool> match)
    {
        if (root is Button button && match(button)) return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (Find(VisualTreeHelper.GetChild(root, i), match) is { } found) return found;
        return null;
    }
}
