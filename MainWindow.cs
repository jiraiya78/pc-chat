using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace PCChat;

/// <summary>A stand-in identity for the demo recording: loopback only, its own folder, a made-up address.</summary>
public sealed record Rig(string Name, string Folder, string ShownAddress);

public sealed class MainWindow : Window
{
    const int DefaultPort = 53400;

    internal readonly Link? link;
    readonly Rig? rig;
    readonly Discovery? discovery;
    internal readonly ComboBox address = new() { IsEditable = true, Height = 40 };
    internal readonly Button connect = new() { Content = "Connect", MinWidth = 108, Margin = new Thickness(8, 0, 0, 0) };
    readonly TextBlock status = new() { FontSize = 13.5, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock own = new() { FontSize = 13.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(15, 1, 0, 0) };
    readonly System.Windows.Shapes.Ellipse dot = new() { Width = 8, Height = 8, Margin = new Thickness(0, 5, 7, 0), VerticalAlignment = VerticalAlignment.Top };
    readonly StackPanel history = new() { Margin = new Thickness(16, 14, 12, 6) };
    readonly ScrollViewer scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
    internal readonly TextBox input = new() { AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.Wrap, MinHeight = 38, MaxHeight = 140, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(4, 9, 4, 6), VerticalContentAlignment = VerticalAlignment.Top };
    readonly CheckBox autoCopy = new() { Content = "Auto-copy received text" };
    readonly CheckBox sound = new() { Content = "Sound", Margin = new Thickness(16, 0, 0, 0) };
    DateTime sounded;
    readonly Button themeButton = IconButton("\uE708", "Switch between light and dark");
    readonly List<(FileItem Item, TextBlock Label, ProgressBar Bar)> moving = new();
    internal readonly Grid layers = new();
    readonly DockPanel page = new();
    readonly StackPanel empty = new() { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(30), IsHitTestVisible = false };
    Grid? dropHint, question;
    bool busy; // connecting or connected: the button says Disconnect
    string? chatWith; // kept through a dropped connection, so reconnecting doesn't start a new chat

    public static string DownloadFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "PC-Chat");

    public MainWindow(bool offline = false, Rig? rig = null)
    {
        this.rig = rig;
        Title = $"PC-Chat {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)} — {Environment.MachineName}";
        Width = 640; Height = 800; MinWidth = 480; MinHeight = 500;
        SetResourceReference(FontFamilyProperty, "UiFont");
        FontSize = 15;
        UseLayoutRounding = true;
        AllowDrop = true;
        SetResourceReference(BackgroundProperty, "Window");
        SetResourceReference(ForegroundProperty, "Text");

        input.SetResourceReference(FontFamilyProperty, "CodeFont");
        input.FontSize = 14.5;
        BuildPage();
        layers.Children.Add(page);
        layers.SetResourceReference(Panel.BackgroundProperty, "Window");
        Content = layers;
        SourceInitialized += (_, _) => Theme.TitleBar(this);
        Loaded += (_, _) => { Theme.FadeIn(page, 350); input.Focus(); };

        themeButton.Click += (_, _) => SwitchTheme();
        connect.Click += (_, _) => ToggleConnection();
        input.PreviewKeyDown += InputKey;
        DataObject.AddPastingHandler(input, (_, e) => { if (!e.DataObject.GetDataPresent(DataFormats.UnicodeText)) e.CancelCommand(); });

        // Preview events, so a drop on the text box sends the file too instead of typing its path.
        PreviewDragOver += (_, e) =>
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
            ShowDropHint(true);
        };
        DragLeave += (_, e) =>
        {
            var at = e.GetPosition(layers);
            if (at.X <= 1 || at.Y <= 1 || at.X >= layers.ActualWidth - 1 || at.Y >= layers.ActualHeight - 1) ShowDropHint(false);
        };
        PreviewDrop += (_, e) =>
        {
            ShowDropHint(false);
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
            SendFiles(paths);
            e.Handled = true;
        };

        UpdateThemeIcon();
        ShowStatus("Not connected", false);
        if (offline) return;

        try
        {
            link = rig == null
                ? new Link(Environment.MachineName, DownloadFolder, DefaultPort)
                : new Link(rig.Name, rig.Folder, 0, System.Net.IPAddress.Loopback);
        }
        catch (Exception ex)
        {
            status.Text = $"Can't listen on port {DefaultPort} (is PC-Chat already open?): {ex.Message}";
            connect.IsEnabled = false;
            return;
        }
        link.Ask = (name, from) => Dispatcher.InvokeAsync(() => Ask(name, from)).Task.Unwrap();
        link.Status += (message, connected) => Dispatcher.InvokeAsync(() => ShowStatus(message, connected));
        link.TextReceived += text => Dispatcher.InvokeAsync(() => Received(text));
        link.FileAdded += item => Dispatcher.InvokeAsync(() => AddFile(item));

        if (rig == null)
            try { discovery = new Discovery(Environment.MachineName, link.Port); }
            catch { } // the address can still be typed

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        var ticks = 0;
        timer.Tick += (_, _) =>
        {
            UpdateFiles();
            if (++ticks % 10 != 0) return;
            UpdatePeers();
            ShowOwnAddress();
        };
        timer.Start();
        Closed += (_, _) => { discovery?.Dispose(); link.Dispose(); };
    }

    // ── Layout ──

    void BuildPage()
    {
        // Header: name and status, then where to connect.
        var folder = IconButton("\uE8B7", "Open the received files folder");
        folder.Click += (_, _) => { Directory.CreateDirectory(DownloadFolder); Open(DownloadFolder); };

        var title = new TextBlock { Text = "PC-Chat", FontSize = 22, FontWeight = FontWeights.SemiBold };
        var statusRow = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
        DockPanel.SetDock(dot, Dock.Left);
        statusRow.Children.Add(dot);
        statusRow.Children.Add(Muted(status));
        var version = Muted(new TextBlock { Text = "v" + typeof(MainWindow).Assembly.GetName().Version?.ToString(3), FontSize = 12, Margin = new Thickness(7, 0, 0, 4), VerticalAlignment = VerticalAlignment.Bottom });
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(title);
        titleRow.Children.Add(version);
        var names = new StackPanel();
        names.Children.Add(titleRow);
        names.Children.Add(statusRow);
        names.Children.Add(Muted(own));
        ShowOwnAddress();

        var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
        tools.Children.Add(folder);
        tools.Children.Add(themeButton);
        var first = new DockPanel();
        DockPanel.SetDock(tools, Dock.Right);
        first.Children.Add(tools);
        first.Children.Add(names);

        connect.SetResourceReference(StyleProperty, "Primary");
        var second = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(connect, Dock.Right);
        second.Children.Add(connect);
        var where = new Grid();
        where.Children.Add(address);
        where.Children.Add(Placeholder(address, "Other PC: pick one or type its IP address", new Thickness(11, 0, 34, 0), () => address.Text.Length == 0,
            changed => address.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => changed()))));
        second.Children.Add(where);

        var headerStack = new StackPanel();
        headerStack.Children.Add(first);
        headerStack.Children.Add(second);
        var header = Card(headerStack, new Thickness(16, 12, 14, 14), new Thickness(0, 0, 0, 1), default);

        // Composer.
        var attach = IconButton("\uE723", "Send files");
        attach.Click += (_, _) =>
        {
            var d = new Microsoft.Win32.OpenFileDialog { Multiselect = true };
            if (d.ShowDialog(this) == true) SendFiles(d.FileNames);
        };
        var send = IconButton("\uE724", "Send (Enter)");
        send.SetResourceReference(StyleProperty, "Primary");
        send.Width = 38; send.Height = 38; send.Padding = default;
        send.Click += (_, _) => SendTyped();
        attach.Height = 38; attach.VerticalAlignment = VerticalAlignment.Bottom;
        send.VerticalAlignment = VerticalAlignment.Bottom;

        var row = new DockPanel();
        DockPanel.SetDock(attach, Dock.Left);
        DockPanel.SetDock(send, Dock.Right);
        row.Children.Add(attach);
        row.Children.Add(send);
        var typing = new Grid { Margin = new Thickness(4, 0, 8, 0) };
        typing.Children.Add(input);
        var prompt = Placeholder(input, "Type or paste text…", new Thickness(6, 9, 0, 0), () => input.Text.Length == 0,
            changed => input.TextChanged += (_, _) => changed());
        // Same face, size and position as what gets typed, so the two line up.
        prompt.SetResourceReference(TextBlock.FontFamilyProperty, "CodeFont");
        prompt.FontSize = input.FontSize;
        prompt.VerticalAlignment = VerticalAlignment.Top;
        input.VerticalAlignment = VerticalAlignment.Top;
        typing.Children.Add(prompt);
        row.Children.Add(typing);

        var box = Card(row, new Thickness(5), new Thickness(1), new CornerRadius(12));
        box.SetResourceReference(Border.BackgroundProperty, "Field");
        input.GotKeyboardFocus += (_, _) => box.SetResourceReference(Border.BorderBrushProperty, "Accent");
        input.LostKeyboardFocus += (_, _) => box.SetResourceReference(Border.BorderBrushProperty, "Line");

        var hint = Muted(new TextBlock { Text = "Shift+Enter for a new line", FontSize = 12.5, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center });
        var options = new Grid { Margin = new Thickness(2, 10, 2, 0) };
        sound.IsChecked = !File.Exists(MuteFile);
        sound.Click += (_, _) => SaveSound();
        var switches = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
        switches.Children.Add(autoCopy);
        switches.Children.Add(sound);
        options.Children.Add(switches);
        options.Children.Add(hint);
        var footerStack = new StackPanel();
        footerStack.Children.Add(box);
        footerStack.Children.Add(options);
        var footer = Card(footerStack, new Thickness(14, 12, 14, 10), new Thickness(0, 1, 0, 0), default);

        // Middle: the messages, or a hint while there are none.
        empty.Children.Add(Muted(new TextBlock { Text = "\uE8BD", FontSize = 40, HorizontalAlignment = HorizontalAlignment.Center }, icon: true));
        empty.Children.Add(new TextBlock { Text = "Nothing here yet", FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 4), HorizontalAlignment = HorizontalAlignment.Center });
        empty.Children.Add(Muted(new TextBlock { Text = "Connect to the other PC, then type, paste or drop files.", TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center }));
        scroll.Content = history;
        var middle = new Grid();
        middle.Children.Add(empty);
        middle.Children.Add(scroll);

        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        page.Children.Add(header);
        page.Children.Add(footer);
        page.Children.Add(middle);
    }

    internal void SwitchTheme()
    {
        // A picture of the old colours on top, faded away, makes the change gradual.
        Image? old = null;
        if (Theme.Animate && layers.ActualWidth > 0)
        {
            var dpi = VisualTreeHelper.GetDpi(layers);
            var picture = new RenderTargetBitmap((int)(layers.ActualWidth * dpi.DpiScaleX), (int)(layers.ActualHeight * dpi.DpiScaleY),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            picture.Render(layers);
            old = new Image { Source = picture, Stretch = Stretch.Fill, IsHitTestVisible = false };
            layers.Children.Add(old);
        }
        Theme.Apply(!Theme.Dark);
        Theme.Save();
        Theme.TitleBar(this);
        UpdateThemeIcon();
        if (old != null) Theme.FadeOut(old, 320, () => layers.Children.Remove(old));
    }

    internal void UpdateThemeIcon() => ((TextBlock)themeButton.Content).Text = Theme.Dark ? "\uE706" : "\uE708";

    Grid Overlay(UIElement content)
    {
        var grid = new Grid();
        var shade = new System.Windows.Shapes.Rectangle();
        shade.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Scrim");
        grid.Children.Add(shade);
        grid.Children.Add(content);
        layers.Children.Add(grid);
        return grid;
    }

    internal void ShowDropHint(bool show)
    {
        if (show == (dropHint != null)) return;
        if (!show)
        {
            var gone = dropHint!;
            dropHint = null;
            Theme.FadeOut(gone, 150, () => layers.Children.Remove(gone));
            return;
        }
        var text = new StackPanel();
        text.Children.Add(Muted(new TextBlock { Text = "\uE898", FontSize = 30, HorizontalAlignment = HorizontalAlignment.Center }, icon: true));
        text.Children.Add(new TextBlock { Text = link is { Connected: true } ? "Drop to send" : "Connect first to send files", FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0) });
        var card = Card(text, new Thickness(34, 24, 34, 24), new Thickness(2), new CornerRadius(16));
        card.SetResourceReference(Border.BorderBrushProperty, "Accent");
        card.HorizontalAlignment = HorizontalAlignment.Center;
        card.VerticalAlignment = VerticalAlignment.Center;
        dropHint = Overlay(card);
        dropHint.IsHitTestVisible = false;
        Theme.FadeIn(dropHint, 150);
    }

    /// <summary>The "may this PC connect?" card. Declines by itself after a minute, like the other side gives up.</summary>
    internal async Task<bool> Ask(string name, string from)
    {
        if (question != null) return false;
        if (rig == null) { Activate(); Flash(); Chime(); }
        var answer = new TaskCompletionSource<bool>();

        var yes = new Button { Content = "Accept", MinWidth = 96, Margin = new Thickness(8, 0, 0, 0) };
        yes.SetResourceReference(StyleProperty, "Primary");
        var no = new Button { Content = "Decline", MinWidth = 96, IsCancel = true };
        yes.Click += (_, _) => answer.TrySetResult(true);
        no.Click += (_, _) => answer.TrySetResult(false);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(no);
        buttons.Children.Add(yes);
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = $"{name} wants to connect", FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(Muted(new TextBlock { Text = $"From {from}. It will be able to send you text and files.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) }));
        body.Children.Add(buttons);

        var card = Card(body, new Thickness(22), new Thickness(1), new CornerRadius(14));
        card.MaxWidth = 360;
        card.Margin = new Thickness(24);
        card.VerticalAlignment = VerticalAlignment.Center;
        var overlay = question = Overlay(card);
        page.IsEnabled = false; // keys must not reach the page behind
        Theme.FadeIn(overlay, 180);
        Theme.Rise(card, 24);
        _ = Dispatcher.InvokeAsync(() => no.Focus(), DispatcherPriority.Input);

        var done = await Task.WhenAny(answer.Task, Task.Delay(TimeSpan.FromSeconds(60)));
        question = null;
        page.IsEnabled = true;
        input.Focus();
        Theme.FadeOut(overlay, 150, () => layers.Children.Remove(overlay));
        return done == answer.Task && answer.Task.Result;
    }

    // ── Connection ──

    async void ToggleConnection()
    {
        if (link == null) return;
        if (busy) { link.Disconnect(); return; }
        var (host, port) = address.SelectedItem is Peer p && address.Text == p.ToString() ? (p.Address, p.Port) : Parse(address.Text);
        if (host.Length == 0) { status.Text = "Pick the other PC from the list, or type its IP address."; return; }
        SetBusy(true);
        await Task.Run(() => link.Connect(host, port)); // off the UI thread, reading and writing included
        SetBusy(link.Connected || link.Active);
    }

    static (string, int) Parse(string text)
    {
        var parts = text.Trim().Split(':');
        return (parts[0], parts.Length == 2 && int.TryParse(parts[1], out var port) ? port : DefaultPort);
    }

    void ShowStatus(string message, bool connected)
    {
        SetBusy(connected || link?.Active == true);
        dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, connected ? "Good" : busy ? "Wait" : "Line");
        Theme.Pulse(dot, busy && !connected);
        status.Text = message;
        ShowOwnAddress();
        if (connected && link?.Peer is { } peer && peer != chatWith) AddDivider(chatWith = peer);
        else if (message == "Not connected" || message.EndsWith("disconnected")) chatWith = null;
        Theme.FadeIn(status, 250);
    }

    void ShowOwnAddress()
    {
        var mine = rig?.ShownAddress ?? string.Join(", ", Discovery.LocalAddresses());
        own.Text = mine.Length > 0 ? $"This PC: {mine}" : "This PC is not on a network";
    }

    void SetBusy(bool value)
    {
        busy = value;
        connect.Content = value ? "Disconnect" : "Connect";
        if (value) connect.ClearValue(StyleProperty);
        else connect.SetResourceReference(StyleProperty, "Primary");
        address.IsEnabled = !value;
    }

    void UpdatePeers()
    {
        if (discovery == null || address.IsDropDownOpen || busy) return;
        var found = discovery.Peers;
        if (found.SequenceEqual(address.Items.Cast<Peer>())) return;
        var text = address.Text;
        address.Items.Clear();
        foreach (var p in found) address.Items.Add(p);
        if (text.Length == 0 && found.Count > 0) address.SelectedIndex = 0;
        else address.Text = text;
    }

    // ── Sending ──

    void InputKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                input.SelectedText = Environment.NewLine;
                input.CaretIndex = input.SelectionStart + input.SelectionLength;
                input.SelectionLength = 0;
            }
            else SendTyped();
            e.Handled = true;
        }
        else if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
        {
            try
            {
                if (Clipboard.ContainsFileDropList())
                {
                    SendFiles(Clipboard.GetFileDropList().Cast<string>().ToArray());
                    e.Handled = true;
                }
                else if (!Clipboard.ContainsText() && Clipboard.GetImage() is { } image)
                {
                    SendImage(image);
                    e.Handled = true;
                }
            }
            catch (Exception ex) { status.Text = "Couldn't read the clipboard: " + ex.Message; }
        }
    }

    internal async void SendTyped()
    {
        var text = input.Text;
        if (text.Length == 0 || link == null) return;
        if (!link.Connected) { status.Text = "Not connected: nothing was sent."; return; }
        input.Clear();
        if (await link.SendText(text)) AddText("You", text, mine: true);
        else
        {
            input.Text = text;
            status.Text = "Couldn't send the text (connection lost, or larger than 4 MB).";
        }
    }

    internal async void SendFiles(string[] paths)
    {
        if (link is not { Connected: true }) { status.Text = "Not connected: connect first, then drop the files again."; return; }
        try { await Task.Run(() => link.SendPaths(paths)); }
        catch (Exception ex) { status.Text = "Couldn't send: " + ex.Message; }
    }

    void SendImage(BitmapSource image)
    {
        var folder = Path.Combine(Path.GetTempPath(), "PC-Chat");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, $"image {DateTime.Now:yyyy-MM-dd HH-mm-ss}.png");
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using (var fs = File.Create(file)) png.Save(fs);
        SendFiles([file]);
    }

    // ── History ──

    /// <summary>Sound is on unless this file is there.</summary>
    static string MuteFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PC-Chat", "mute.txt");

    void SaveSound()
    {
        try
        {
            if (sound.IsChecked == true) { File.Delete(MuteFile); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(MuteFile)!);
            File.WriteAllText(MuteFile, "");
        }
        catch { } // nowhere to save it: the switch still works until the window closes
    }

    /// <summary>One sound for something arriving; a folder of files doesn't rattle.</summary>
    void Chime()
    {
        if (rig != null || sound.IsChecked != true || DateTime.Now - sounded < TimeSpan.FromSeconds(2)) return;
        sounded = DateTime.Now;
        System.Media.SystemSounds.Asterisk.Play();
    }

    void Received(string text)
    {
        Chime();
        AddText(link?.Peer is { Length: > 0 } p ? p : "Other PC", text, mine: false);
        if (autoCopy.IsChecked == true) Copy(text);
        Flash();
    }

    internal void AddDivider(string peer)
    {
        var row = new Grid { Margin = new Thickness(0, 4, 0, 14) };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (var column in new[] { 0, 2 })
        {
            var rule = new System.Windows.Shapes.Rectangle { Height = 1, VerticalAlignment = VerticalAlignment.Center };
            rule.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Line");
            Grid.SetColumn(rule, column);
            row.Children.Add(rule);
        }
        var label = Muted(new TextBlock { Text = $"New chat with {peer} · {DateTime.Now:HH:mm}", FontSize = 12.5, Margin = new Thickness(10, 0, 10, 0) });
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        history.Children.Add(row);
        empty.Visibility = Visibility.Collapsed;
        scroll.ScrollToEnd();
    }

    internal void AddText(string who, string text, bool mine)
    {
        var body = new TextBox { Text = text, IsReadOnly = true, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(-2, 4, -2, 0), FontSize = 14.5 };
        body.SetResourceReference(FontFamilyProperty, "CodeFont");
        var copy = SmallButton("\uE8C8", "Copy");
        copy.Click += async (_, _) =>
        {
            if (!Copy(text)) return;
            SetSmall(copy, "\uE73E", "Copied");
            await Task.Delay(1500);
            SetSmall(copy, "\uE8C8", "Copy");
        };
        var panel = new StackPanel();
        panel.Children.Add(Caption(who));
        panel.Children.Add(body);
        panel.Children.Add(copy);
        Add(panel, mine);
    }

    internal void AddFile(FileItem item)
    {
        var label = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
        var bar = new ProgressBar { Margin = new Thickness(0, 8, 0, 0), Maximum = 1 };
        var icon = Muted(new TextBlock { Text = "\uE8A5", FontSize = 22, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center }, icon: true);
        var name = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        DockPanel.SetDock(icon, Dock.Left);
        name.Children.Add(icon);
        name.Children.Add(label);
        var panel = new StackPanel { Background = Brushes.Transparent, MinWidth = 260 };
        panel.Children.Add(Caption(item.Incoming ? "Received file" : "Sent file"));
        panel.Children.Add(name);
        panel.Children.Add(bar);
        if (item.Incoming)
        {
            var open = SmallButton("\uE838", "Show in folder");
            open.Click += (_, _) => Reveal(item.Path);
            panel.Children.Add(open);
            Chime();
            panel.ToolTip = "Drag this to a folder to copy the file there. Double-click to open it.";
            panel.Cursor = Cursors.Hand;
            Point? down = null;
            panel.PreviewMouseLeftButtonDown += (_, e) =>
            {
                down = e.GetPosition(panel);
                if (e.ClickCount == 2 && item.Finished && item.Error == null && File.Exists(item.Path)) Open(item.Path);
            };
            panel.PreviewMouseMove += (_, e) =>
            {
                if (down is not { } from || e.LeftButton != MouseButtonState.Pressed || !item.Finished || !File.Exists(item.Path)) return;
                if ((e.GetPosition(panel) - from).Length < 6) return;
                down = null;
                AllowDrop = false; // don't send it straight back if dropped on this window
                try { DragDrop.DoDragDrop(panel, new DataObject(DataFormats.FileDrop, new[] { item.Path }), DragDropEffects.Copy); }
                finally { AllowDrop = true; }
            };
            Flash();
        }
        moving.Add((item, label, bar));
        Add(panel, mine: !item.Incoming);
        UpdateFiles();
    }

    void UpdateFiles()
    {
        for (int i = moving.Count - 1; i >= 0; i--)
        {
            var (item, label, bar) = moving[i];
            bool finished = item.Finished;
            Theme.Glide(bar, item.Size > 0 ? (double)item.Done / item.Size : finished ? 1 : 0);
            label.Inlines.Clear();
            label.Inlines.Add(item.Name);
            var detail = new System.Windows.Documents.Run("\n" + Size(item.Size) + (item.Error != null ? $" · failed: {item.Error}" : "")) { FontSize = 12.5, FontWeight = FontWeights.Normal };
            detail.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, item.Error != null ? "Bad" : "Muted");
            label.Inlines.Add(detail);
            if (!finished) continue;
            moving.RemoveAt(i);
            Theme.FadeOut(bar, 500);
        }
    }

    void Add(UIElement content, bool mine)
    {
        bool atEnd = scroll.VerticalOffset >= scroll.ScrollableHeight - 20;
        var bubble = Card(content, new Thickness(12, 8, 12, 9), new Thickness(1), mine ? new CornerRadius(12, 12, 3, 12) : new CornerRadius(12, 12, 12, 3));
        bubble.SetResourceReference(Border.BackgroundProperty, mine ? "Mine" : "Surface");
        bubble.HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        bubble.MinWidth = 140;
        bubble.Margin = new Thickness(mine ? 56 : 0, 0, mine ? 0 : 56, 10);
        history.Children.Add(bubble);
        empty.Visibility = Visibility.Collapsed;
        Theme.Rise(bubble);
        if (atEnd || mine) scroll.ScrollToEnd();
    }

    bool Copy(string text)
    {
        // Another program can hold the clipboard for a moment.
        for (int i = 0; i < 5; i++)
        {
            try { Clipboard.SetDataObject(text, true); return true; }
            catch { Thread.Sleep(50); }
        }
        status.Text = "Couldn't copy: another program is using the clipboard.";
        return false;
    }

    void Flash()
    {
        if (!IsActive) FlashWindow(new System.Windows.Interop.WindowInteropHelper(this).Handle, true);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool FlashWindow(IntPtr window, bool invert);

    /// <summary>Opens with whatever Windows uses for it; for a folder that is the default file manager.</summary>
    static void Open(string path)
    {
        // The trailing "\" matters: for "…\Downloads\PC-Chat" the shell would start a PC-Chat.exe lying beside the folder.
        if (Directory.Exists(path)) path = Path.TrimEndingDirectorySeparator(path) + Path.DirectorySeparatorChar;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }

    /// <summary>Opens the file's folder. Only File Explorer can also be told to select the file.</summary>
    static void Reveal(string file)
    {
        if (!File.Exists(file)) return;
        if (ExplorerIsDefault())
            try { Process.Start("explorer.exe", $"/select,\"{file}\""); } catch { }
        else Open(Path.GetDirectoryName(file)!);
    }

    static bool ExplorerIsDefault()
    {
        foreach (var kind in new[] { "Directory", "Folder" })
        {
            using var shell = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(kind + @"\shell");
            if (shell?.GetValue(null) is not string { Length: > 0 } verb) continue;
            using var command = shell.OpenSubKey(verb + @"\command");
            if (command?.GetValue(null) is string line && !line.Contains("explorer.exe", StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    static T Muted<T>(T text, bool icon = false) where T : TextBlock
    {
        text.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        if (icon) text.SetResourceReference(TextBlock.FontFamilyProperty, "Icons");
        return text;
    }

    static TextBlock Caption(string who) => Muted(new TextBlock { Text = $"{who} · {DateTime.Now:HH:mm}", FontSize = 12.5 });

    static Border Card(UIElement child, Thickness padding, Thickness border, CornerRadius corners)
    {
        var card = new Border { Child = child, Padding = padding, BorderThickness = border, CornerRadius = corners };
        card.SetResourceReference(Border.BackgroundProperty, "Surface");
        card.SetResourceReference(Border.BorderBrushProperty, "Line");
        return card;
    }

    static TextBlock Placeholder(FrameworkElement over, string text, Thickness margin, Func<bool> show, Action<Action> onChange)
    {
        var hint = Muted(new TextBlock { Text = text, Margin = margin, IsHitTestVisible = false, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Opacity = 0.8 });
        onChange(() => hint.Visibility = show() ? Visibility.Visible : Visibility.Collapsed);
        return hint;
    }

    static Button IconButton(string glyph, string tip)
    {
        var text = new TextBlock { Text = glyph, FontSize = 18 };
        text.SetResourceReference(TextBlock.FontFamilyProperty, "Icons");
        var button = new Button { Content = text, ToolTip = tip, Padding = new Thickness(9, 7, 9, 7) };
        button.SetResourceReference(StyleProperty, "Ghost");
        System.Windows.Automation.AutomationProperties.SetName(button, tip);
        return button;
    }

    static Button SmallButton(string glyph, string label)
    {
        var button = new Button { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 4, -6, -4), FontSize = 12.5 };
        button.SetResourceReference(StyleProperty, "Ghost");
        SetSmall(button, glyph, label);
        return button;
    }

    static void SetSmall(Button button, string glyph, string label)
    {
        var icon = new TextBlock { Text = glyph, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "Icons");
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(icon);
        row.Children.Add(new TextBlock { Text = label });
        button.Content = row;
    }

    static string Size(long n) => n >= 1L << 30 ? $"{n / (double)(1L << 30):0.0} GB"
        : n >= 1 << 20 ? $"{n / (double)(1 << 20):0.0} MB"
        : n >= 1 << 10 ? $"{n / 1024.0:0} KB" : $"{n} bytes";
}
