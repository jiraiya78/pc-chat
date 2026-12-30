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
    internal readonly Link? link;
    readonly Rig? rig;
    readonly Discovery? discovery;
    internal readonly ComboBox address = new() { IsEditable = true, Height = 40 };
    internal readonly Button connect = new() { Content = "Connect", MinWidth = 108, Margin = new Thickness(8, 0, 0, 0) };
    readonly TextBlock status = new() { FontSize = 13.5, TextWrapping = TextWrapping.Wrap };
    readonly TextBlock own = new() { FontSize = 13.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(15, 1, 0, 0) };
    readonly System.Windows.Shapes.Ellipse dot = new() { Width = 8, Height = 8, Margin = new Thickness(0, 5, 7, 0), VerticalAlignment = VerticalAlignment.Top };
    /// <summary>A chat as the window shows it: its row in the side list, its messages and what was being typed.</summary>
    sealed class View(Chat chat)
    {
        public readonly Chat Chat = chat;
        public readonly StackPanel History = new() { Margin = new Thickness(16, 14, 12, 6) };
        public readonly Button Item = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(10, 8, 8, 8), Margin = new Thickness(0, 0, 0, 2) };
        public readonly System.Windows.Shapes.Ellipse Dot = new() { Width = 8, Height = 8, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        public readonly TextBlock Name = new() { FontSize = 14, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        public readonly TextBlock Preview = new() { FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
        public readonly TextBlock Count = new() { FontSize = 11.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
        public Border Badge = null!;
        public int Unread;
        public string Draft = "", Last = "";
        public bool Greeted;  // the "new chat" line is there; kept through a dropped connection
        public bool Sample;   // for screenshots: shown as connected
        public bool Connected => Sample || Chat.Connected;
    }

    readonly List<View> views = new();
    View? current;
    readonly StackPanel list = new() { Margin = new Thickness(8, 4, 8, 4) };
    readonly TextBlock noChats = new() { Text = "No chats yet", FontSize = 13, Margin = new Thickness(10, 4, 10, 0) };
    readonly TextBlock chatName = new() { FontSize = 16, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly Button again = new() { MinWidth = 108, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly Button remove = IconButton("\uE711", "Remove this chat");
    readonly SemaphoreSlim asking = new(1); // one "wants to connect" card at a time
    readonly ScrollViewer scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };
    internal readonly TextBox input = new() { AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.Wrap, MinHeight = 38, MaxHeight = 140, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(4, 9, 4, 6), VerticalContentAlignment = VerticalAlignment.Top };
    readonly CheckBox autoCopy = new() { Content = "Auto-copy received text" };
    readonly CheckBox sound = new() { Content = "Sound", Margin = new Thickness(16, 0, 0, 0) };
    readonly CheckBox everyone = new() { Content = "Auto-accept all", ToolTip = "Any device on your network can connect and send files without asking", Margin = new Thickness(16, 2, 8, 2) };
    DateTime sounded;
    readonly Button themeButton = IconButton("\uE708", "Switch between light and dark");
    readonly List<(FileItem Item, TextBlock Label, ProgressBar Bar)> moving = new();
    internal readonly Grid layers = new();
    readonly DockPanel page = new();
    readonly StackPanel empty = new() { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(30), IsHitTestVisible = false };
    Grid? dropHint;

    public static string DownloadFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "PC-Chat");

    public MainWindow(bool offline = false, Rig? rig = null)
    {
        this.rig = rig;
        Title = $"PC-Chat {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)} — {Environment.MachineName}";
        Width = 860; Height = 800; MinWidth = 700; MinHeight = 500;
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
        connect.Click += (_, _) => ConnectTyped();
        again.Click += (_, _) => DisconnectOrReconnect();
        remove.Click += (_, _) => RemoveCurrent();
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
        ShowBar();
        if (offline) return;

        try
        {
            link = rig == null
                ? new Link(Environment.MachineName, DownloadFolder, Link.DefaultPort)
                : new Link(rig.Name, rig.Folder, 0, System.Net.IPAddress.Loopback);
        }
        catch (Exception ex)
        {
            status.Text = $"Can't listen on port {Link.DefaultPort} (is PC-Chat already open?): {ex.Message}";
            connect.IsEnabled = false;
            return;
        }
        link.Ask = (name, from, canTrust) => Dispatcher.InvokeAsync(() => Ask(name, from, canTrust)).Task.Unwrap();
        if (rig == null) link.Trust = new Trust(SettingsFolder);
        everyone.IsChecked = link.Trust?.AcceptAll == true;
        everyone.Click += (_, _) => { if (link.Trust is { } trust) trust.AcceptAll = everyone.IsChecked == true; };
        link.Status += (chat, message, connected) => Dispatcher.InvokeAsync(() => ShowStatus(chat, message, connected));
        link.TextReceived += (chat, who, text) => Dispatcher.InvokeAsync(() => Received(chat, who, text));
        link.FileAdded += (chat, item) => Dispatcher.InvokeAsync(() => AddFile(ViewOf(chat), item));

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
        // Side list: who this is, the chats, and the tools.
        var folder = IconButton("\uE8B7", "Open the received files folder");
        folder.Click += (_, _) => { Directory.CreateDirectory(DownloadFolder); Open(DownloadFolder); };

        var title = new TextBlock { Text = "PC-Chat", FontSize = 22, FontWeight = FontWeights.SemiBold };
        var version = Muted(new TextBlock { Text = "v" + typeof(MainWindow).Assembly.GetName().Version?.ToString(3), FontSize = 12, Margin = new Thickness(7, 0, 0, 4), VerticalAlignment = VerticalAlignment.Bottom });
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(title);
        titleRow.Children.Add(version);
        own.Margin = new Thickness(0, 2, 0, 0);
        own.FontSize = 12.5;
        var names = new StackPanel { Margin = new Thickness(16, 12, 12, 10) };
        names.Children.Add(titleRow);
        names.Children.Add(Muted(own));
        ShowOwnAddress();

        var tools = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 4, 8, 8) };
        tools.Children.Add(folder);
        tools.Children.Add(themeButton);
        var update = IconButton("\uE895", "Check for updates");
        update.Click += async (_, _) => await CheckForUpdate(update);
        tools.Children.Add(update);
        var group = IconButton("\uE716", "New group");
        group.Click += async (_, _) => await ChooseGroup();
        tools.Children.Add(group);
        var trusted = IconButton("\uEA18", "Trusted devices");
        trusted.Click += async (_, _) => await ShowTrusted();
        tools.Children.Add(trusted);
        var chats = new StackPanel();
        chats.Children.Add(Muted(noChats));
        chats.Children.Add(list);
        var side = new DockPanel();
        DockPanel.SetDock(names, Dock.Top);
        DockPanel.SetDock(tools, Dock.Bottom);
        side.Children.Add(names);
        side.Children.Add(tools);
        DockPanel.SetDock(everyone, Dock.Bottom);
        side.Children.Add(everyone);
        side.Children.Add(new ScrollViewer { Content = chats, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false });
        var sidebar = Card(side, default, new Thickness(0, 0, 1, 0), default);
        sidebar.Width = 220;

        // Header: where to connect, then the chat being shown.
        connect.SetResourceReference(StyleProperty, "Primary");
        var first = new DockPanel();
        DockPanel.SetDock(connect, Dock.Right);
        first.Children.Add(connect);
        var where = new Grid();
        where.Children.Add(address);
        where.Children.Add(Placeholder(address, "Connect to: pick one or type an IP address", new Thickness(11, 0, 34, 0), () => address.Text.Length == 0,
            changed => address.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => changed()))));
        first.Children.Add(where);

        var statusRow = new DockPanel { Margin = new Thickness(0, 2, 0, 0) };
        DockPanel.SetDock(dot, Dock.Left);
        statusRow.Children.Add(dot);
        statusRow.Children.Add(Muted(status));
        var who = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        who.Children.Add(chatName);
        who.Children.Add(statusRow);
        var second = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        remove.Margin = new Thickness(4, 0, 0, 0);
        remove.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(remove, Dock.Right);
        DockPanel.SetDock(again, Dock.Right);
        second.Children.Add(remove);
        second.Children.Add(again);
        second.Children.Add(who);

        var headerStack = new StackPanel();
        headerStack.Children.Add(first);
        headerStack.Children.Add(second);
        var header = Card(headerStack, new Thickness(16, 14, 14, 12), new Thickness(0, 0, 0, 1), default);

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
        // Side by side, so a narrow window shortens the hint instead of drawing it over the switches.
        options.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        options.ColumnDefinitions.Add(new ColumnDefinition());
        hint.Margin = new Thickness(12, 0, 0, 0);
        hint.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(hint, 1);
        options.Children.Add(switches);
        options.Children.Add(hint);
        var footerStack = new StackPanel();
        footerStack.Children.Add(box);
        footerStack.Children.Add(options);
        var footer = Card(footerStack, new Thickness(14, 12, 14, 10), new Thickness(0, 1, 0, 0), default);

        // Middle: the messages, or a hint while there are none.
        empty.Children.Add(Muted(new TextBlock { Text = "\uE8BD", FontSize = 40, HorizontalAlignment = HorizontalAlignment.Center }, icon: true));
        empty.Children.Add(new TextBlock { Text = "Nothing here yet", FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 4), HorizontalAlignment = HorizontalAlignment.Center });
        empty.Children.Add(Muted(new TextBlock { Text = "Connect to another device, then type, paste or drop files.", TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center }));
        var middle = new Grid();
        middle.Children.Add(empty);
        middle.Children.Add(scroll);

        DockPanel.SetDock(sidebar, Dock.Left);
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        page.Children.Add(sidebar);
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
        text.Children.Add(new TextBlock { Text = current is { Connected: true } ? $"Drop to send to {current.Chat.Name}" : "Connect first to send files", FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 10, 0, 0) });
        var card = Card(text, new Thickness(34, 24, 34, 24), new Thickness(2), new CornerRadius(16));
        card.SetResourceReference(Border.BorderBrushProperty, "Accent");
        card.HorizontalAlignment = HorizontalAlignment.Center;
        card.VerticalAlignment = VerticalAlignment.Center;
        dropHint = Overlay(card);
        dropHint.IsHitTestVisible = false;
        Theme.FadeIn(dropHint, 150);
    }

    /// <summary>The "may this PC connect?" card. Declines by itself after a minute, like the other side gives up.</summary>
    internal async Task<Allow> Ask(string name, string from, bool canTrust)
    {
        await asking.WaitAsync();
        try { return await AskNow(name, from, canTrust); }
        finally { asking.Release(); }
    }

    async Task<Allow> AskNow(string name, string from, bool canTrust)
    {
        if (rig == null) { Activate(); Flash(); Chime(); }
        var always = canTrust ? new CheckBox { Content = "Always accept from this device", Margin = new Thickness(0, 14, 0, 0) } : null;
        if (!await ShowCard($"{name} wants to connect", $"From {from}. It will be able to send you text and files.", "Accept", "Decline", always)) return Allow.No;
        return always?.IsChecked == true ? Allow.Always : Allow.Once;
    }

    /// <summary>The devices accepted without asking; unticking one forgets it.</summary>
    async Task ShowTrusted()
    {
        if (link?.Trust is not { } trust) return;
        await asking.WaitAsync();
        try
        {
            var choices = trust.Devices.Select(d => (d.Id, Box: new CheckBox { Content = d.Name, IsChecked = true, Margin = new Thickness(0, 12, 0, 0) })).ToList();
            if (choices.Count == 0)
            {
                await ShowCard("No trusted devices", "When a device asks to connect, tick \"Always accept from this device\". It needs PC-Chat 1.8 or later.", null, "Close");
                return;
            }
            var boxes = new StackPanel();
            foreach (var (_, box) in choices) boxes.Children.Add(box);
            if (!await ShowCard("Trusted devices", "These connect without asking. Untick one to be asked about it again.", "Save", "Cancel", boxes)) return;
            foreach (var (id, box) in choices)
                if (box.IsChecked != true) trust.Forget(id);
        }
        finally { asking.Release(); }
    }

    async Task CheckForUpdate(Button button)
    {
        button.IsEnabled = false;
        await asking.WaitAsync();
        try
        {
            var mine = Version.Parse(typeof(MainWindow).Assembly.GetName().Version!.ToString(3));
            var latest = await Updates.Latest(Updates.Exe);
            if (latest.Version <= mine)
            {
                await ShowCard("You're up to date", $"This is version {mine}. The latest release is {latest.Version}.", null, "Close");
                return;
            }
            var lose = link?.Chats.Any(c => c.Connected) == true ? " Connections will close and the chats on screen are cleared." : "";
            if (await ShowCard($"Version {latest.Version} is out", $"You have {mine}. PC-Chat will download it and restart.{lose}", "Update now", "Not now"))
                await Install(latest);
        }
        catch (Exception ex)
        {
            if (await ShowCard("Couldn't update", ex.Message, "Open download page", "Close")) Open(Updates.Page);
        }
        finally { asking.Release(); button.IsEnabled = true; }
    }

    /// <summary>Downloads beside this exe, swaps the two and starts the new one. Windows lets a running exe be renamed.</summary>
    async Task Install(Release release)
    {
        var exe = Environment.ProcessPath!;
        var fresh = exe + ".new";
        var old = exe + ".old";

        var text = new TextBlock { Text = $"Downloading {release.Version}…", FontSize = 17, FontWeight = FontWeights.SemiBold };
        var bar = new ProgressBar { Maximum = 1, Width = 280, Margin = new Thickness(0, 14, 0, 0) };
        var body = new StackPanel();
        body.Children.Add(text);
        body.Children.Add(bar);
        var card = Card(body, new Thickness(22), new Thickness(1), new CornerRadius(14));
        card.HorizontalAlignment = HorizontalAlignment.Center;
        card.VerticalAlignment = VerticalAlignment.Center;
        var overlay = Overlay(card);
        page.IsEnabled = false;
        try
        {
            double done = 0;
            var download = Task.Run(() => Updates.Download(release, fresh, v => Volatile.Write(ref done, v)));
            while (!download.IsCompleted)
            {
                bar.Value = Volatile.Read(ref done);
                await Task.WhenAny(download, Task.Delay(100));
            }
            await download;

            File.Delete(old);
            File.Move(exe, old);
            try { File.Move(fresh, exe); }
            catch { File.Move(old, exe); throw; }
        }
        finally
        {
            page.IsEnabled = true;
            layers.Children.Remove(overlay);
        }

        // Free the port before the new one asks for it.
        discovery?.Dispose();
        link?.Dispose();
        Process.Start(new ProcessStartInfo(exe, $"--updated {Environment.ProcessId}") { UseShellExecute = false });
        Close();
    }

    /// <summary>A card over the window with up to two answers. Goes away as "no" after a minute.</summary>
    async Task<bool> ShowCard(string title, string message, string? accept, string decline, UIElement? extra = null)
    {
        var answer = new TaskCompletionSource<bool>();

        var yes = new Button { Content = accept, MinWidth = 96, Margin = new Thickness(8, 0, 0, 0) };
        yes.SetResourceReference(StyleProperty, "Primary");
        var no = new Button { Content = decline, MinWidth = 96, IsCancel = true };
        yes.Click += (_, _) => answer.TrySetResult(true);
        no.Click += (_, _) => answer.TrySetResult(false);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        buttons.Children.Add(no);
        if (accept != null) buttons.Children.Add(yes);
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(Muted(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) }));
        if (extra != null) body.Children.Add(new ScrollViewer { Content = extra, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        body.Children.Add(buttons);

        var card = Card(body, new Thickness(22), new Thickness(1), new CornerRadius(14));
        card.MaxWidth = 360;
        card.Margin = new Thickness(24);
        card.VerticalAlignment = VerticalAlignment.Center;
        var overlay = Overlay(card);
        page.IsEnabled = false; // keys must not reach the page behind
        Theme.FadeIn(overlay, 180);
        Theme.Rise(card, 24);
        _ = Dispatcher.InvokeAsync(() => no.Focus(), DispatcherPriority.Input);

        var done = await Task.WhenAny(answer.Task, Task.Delay(TimeSpan.FromSeconds(60)));
        page.IsEnabled = true;
        input.Focus();
        Theme.FadeOut(overlay, 150, () => layers.Children.Remove(overlay));
        return done == answer.Task && answer.Task.Result;
    }

    // ── Connection ──

    async void ConnectTyped()
    {
        if (link == null) return;
        var picked = address.SelectedItem is Peer p && address.Text == p.ToString() ? p : null;
        var (host, port) = picked != null ? (picked.Address, picked.Port) : Parse(address.Text);
        if (host.Length == 0) { status.Text = "Pick a device from the list, or type its IP address."; return; }
        await Start(link.Open(host, port, picked?.Name));
    }

    /// <summary>Shows the chat and connects it, unless it already is.</summary>
    async Task Start(Chat chat)
    {
        var view = ViewOf(chat);
        Select(view);
        if (chat.Connected || chat.Active) return;
        await Task.Run(() => link!.Connect(chat)); // off the UI thread, reading and writing included
        Refresh(view);
    }

    async void DisconnectOrReconnect()
    {
        if (link == null || current == null) return;
        var chat = current.Chat;
        if (chat.Hosting) { await ChooseGroup(); return; }
        if (chat.Connected || chat.Active) link.Disconnect(chat);
        else await Start(chat);
    }

    /// <summary>Who is in the group this PC hosts.</summary>
    async Task ChooseGroup()
    {
        if (link == null) return;
        await asking.WaitAsync();
        try
        {
            var chats = link.Chats;
            var group = chats.Find(c => c.Hosting);
            var choices = chats.Where(c => c.CanGroup || group?.People.Contains(c) == true)
                .Select(c => (Chat: c, Box: new CheckBox { Content = c.Name, IsChecked = group == null || group.People.Contains(c), Margin = new Thickness(0, 12, 0, 0) })).ToList();
            if (choices.Count == 0)
            {
                await ShowCard("Nobody to add yet", "Connect to the other devices first. They need PC-Chat 1.6 or later.", null, "Close");
                return;
            }
            var boxes = new StackPanel();
            foreach (var (_, box) in choices) boxes.Children.Add(box);
            if (!await ShowCard(group == null ? "New group" : "Group members",
                "This PC hosts the group: it passes messages and files on, so it has to stay open.", group == null ? "Create" : "Save", "Cancel", boxes)) return;
            var picked = choices.Where(c => c.Box.IsChecked == true).Select(c => c.Chat).ToList();
            if (group == null && picked.Count == 0) return;
            Select(ViewOf(link.HostGroup(picked)));
        }
        finally { asking.Release(); }
    }

    void RemoveCurrent()
    {
        if (current is not { } view) return;
        link?.Remove(view.Chat);
        var at = views.IndexOf(view);
        var kept = link?.Chats ?? [];
        foreach (var gone in views.Where(v => v == view || (link != null && !kept.Contains(v.Chat))).ToList())
        {
            views.Remove(gone);
            list.Children.Remove(gone.Item);
        }
        noChats.Visibility = views.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        current = null;
        input.Clear();
        Select(views.Count == 0 ? null : views[Math.Min(at, views.Count - 1)]);
    }

    static (string, int) Parse(string text)
    {
        var parts = text.Trim().Split(':');
        return (parts[0], parts.Length == 2 && int.TryParse(parts[1], out var port) ? port : Link.DefaultPort);
    }

    void ShowStatus(Chat chat, string message, bool connected)
    {
        if (link?.Chats.Contains(chat) != true) return; // removed meanwhile
        var view = ViewOf(chat);
        if (connected && !view.Greeted)
        {
            view.Greeted = true;
            AddDivider(view, chat.Name);
        }
        else if (message == "Not connected" || message.EndsWith("disconnected")) view.Greeted = false;
        Refresh(view);
        if (view == current) Theme.FadeIn(status, 250);
        ShowOwnAddress();
    }

    // ── Chats ──

    /// <summary>The window's side of a chat, added to the list the first time. A new one is shown unless something is being typed.</summary>
    View ViewOf(Chat chat)
    {
        if (views.Find(v => v.Chat == chat) is { } found) return found;
        var view = new View(chat);
        views.Add(view);

        view.Count.SetResourceReference(TextBlock.ForegroundProperty, "OnAccent");
        view.Badge = new Border { Child = view.Count, MinWidth = 18, Height = 18, CornerRadius = new CornerRadius(9), Padding = new Thickness(5, 1, 5, 0), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        view.Badge.SetResourceReference(Border.BackgroundProperty, "Accent");
        view.Name.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        var lines = new StackPanel();
        lines.Children.Add(view.Name);
        lines.Children.Add(Muted(view.Preview));
        var row = new DockPanel();
        DockPanel.SetDock(view.Dot, Dock.Left);
        DockPanel.SetDock(view.Badge, Dock.Right);
        row.Children.Add(view.Dot);
        row.Children.Add(view.Badge);
        row.Children.Add(lines);
        view.Item.SetResourceReference(StyleProperty, "Chat");
        view.Item.Content = row;
        view.Item.Click += (_, _) => { Select(view); input.Focus(); };
        list.Children.Add(view.Item);
        noChats.Visibility = Visibility.Collapsed;

        Refresh(view);
        if (current == null || input.Text.Length == 0) Select(view);
        return view;
    }

    void Select(View? view)
    {
        if (view != current)
        {
            if (current != null)
            {
                current.Draft = input.Text;
                current.Item.SetResourceReference(BackgroundProperty, "Surface");
            }
            else if (view != null && view.Draft.Length == 0) view.Draft = input.Text;
            current = view;
            input.Text = view?.Draft ?? "";
            input.CaretIndex = input.Text.Length;
            scroll.Content = view?.History;
            scroll.ScrollToEnd();
        }
        if (view != null)
        {
            view.Unread = 0;
            view.Item.SetResourceReference(BackgroundProperty, "Mine");
            Refresh(view);
        }
        ShowBar();
    }

    /// <summary>Brings the chat's row up to date, and the header when it is the one shown.</summary>
    void Refresh(View view)
    {
        var chat = view.Chat;
        view.Name.Text = chat.Name;
        view.Preview.Text = view.Connected ? (view.Last.Length > 0 ? view.Last : "Connected") : chat.Active ? "Connecting…" : "Disconnected";
        view.Count.Text = view.Unread > 99 ? "99+" : view.Unread.ToString();
        view.Badge.Visibility = view.Unread > 0 ? Visibility.Visible : Visibility.Collapsed;
        State(view.Dot, view);
        System.Windows.Automation.AutomationProperties.SetName(view.Item, $"{chat.Name}, {view.Preview.Text}");
        if (view == current) ShowBar();
    }

    static void State(System.Windows.Shapes.Ellipse light, View? view)
    {
        bool connected = view?.Connected == true, trying = !connected && view?.Chat.Active == true;
        light.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, connected ? "Good" : trying ? "Wait" : "Line");
        Theme.Pulse(light, trying);
    }

    void ShowBar()
    {
        var chat = current?.Chat;
        chatName.Text = chat?.Name ?? "No chat open";
        status.Text = chat?.Message ?? "Not connected";
        if (current?.Sample == true) status.Text = "Connected to " + chat!.Name;
        State(dot, current);
        again.Visibility = remove.Visibility = current == null ? Visibility.Collapsed : Visibility.Visible;
        bool on = current is { } v && (v.Connected || v.Chat.Active);
        again.Content = chat?.Hosting == true ? "Members" : on ? "Disconnect" : "Reconnect";
        if (chat is { IsGroup: true, Hosting: false }) again.Visibility = Visibility.Collapsed; // X leaves
        remove.ToolTip = chat?.Hosting == true ? "Close the group" : chat?.IsGroup == true ? "Leave the group" : "Remove this chat";
        empty.Visibility = current == null || current.History.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>A made-up connected or disconnected chat, for screenshots.</summary>
    internal void Sample(string name, bool connected, string last = "", int unread = 0)
    {
        var view = ViewOf(new Chat { Name = name });
        view.Sample = connected;
        view.Last = last;
        Select(view);
        view.Unread = unread;
        Refresh(view);
    }

    void ShowOwnAddress()
    {
        var mine = rig?.ShownAddress ?? string.Join(", ", Discovery.LocalAddresses());
        own.Text = mine.Length > 0 ? $"This PC: {mine}" : "This PC is not on a network";
    }

    void UpdatePeers()
    {
        if (discovery == null || address.IsDropDownOpen) return;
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
        if (current is not { Connected: true } view) { status.Text = "Not connected: nothing was sent."; return; }
        input.Clear();
        if (await link.SendText(view.Chat, text)) AddText(view, "You", text, mine: true);
        else
        {
            // Back where it was typed, even if another chat is showing by now.
            if (view == current) input.Text = text;
            else view.Draft = text;
            status.Text = "Couldn't send the text (connection lost, or larger than 4 MB).";
        }
    }

    internal async void SendFiles(string[] paths)
    {
        if (link == null || current is not { Connected: true } view) { status.Text = "Not connected: connect first, then drop the files again."; return; }
        try { await Task.Run(() => link.SendPaths(view.Chat, paths)); }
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
    static string MuteFile => Path.Combine(SettingsFolder, "mute.txt");

    static string SettingsFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PC-Chat");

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

    void Received(Chat chat, string who, string text)
    {
        if (link?.Chats.Contains(chat) != true) return;
        Chime();
        AddText(ViewOf(chat), who, text, mine: false);
        if (autoCopy.IsChecked == true) Copy(text);
        Flash();
    }

    internal void AddDivider(string peer) => AddDivider(current!, peer);

    void AddDivider(View view, string peer)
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
        view.History.Children.Add(row);
        if (view != current) return;
        empty.Visibility = Visibility.Collapsed;
        scroll.ScrollToEnd();
    }

    internal void AddText(string who, string text, bool mine) => AddText(current!, who, text, mine);

    void AddText(View view, string who, string text, bool mine)
    {
        var body = MessageBody(text);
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
        var line = text.ReplaceLineEndings(" ").Trim();
        Add(view, panel, mine, (mine ? "You: " : "") + (line.Length > 60 ? line[..60] : line));
    }

    /// <summary>Selectable text; with web addresses in it, they can be clicked too.</summary>
    static FrameworkElement MessageBody(string text)
    {
        var links = Links.Find(text).ToList();
        if (links.Count == 0)
        {
            var plain = new TextBox { Text = text, IsReadOnly = true, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(-2, 4, -2, 0), FontSize = 14.5 };
            plain.SetResourceReference(FontFamilyProperty, "CodeFont");
            return plain;
        }

        var line = new System.Windows.Documents.Paragraph { Margin = default };
        int at = 0;
        foreach (var (start, length, url) in links)
        {
            line.Inlines.Add(new System.Windows.Documents.Run(text[at..start]));
            var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run(text.Substring(start, length))) { ToolTip = "Open in your browser", Cursor = Cursors.Hand };
            link.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Accent");
            link.Click += (_, _) => Open(url);
            line.Inlines.Add(link);
            at = start + length;
        }
        line.Inlines.Add(new System.Windows.Documents.Run(text[at..]));

        var rich = new RichTextBox { Margin = new Thickness(-5, 0, 0, 0), IsReadOnly = true, IsDocumentEnabled = true, MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalAlignment = HorizontalAlignment.Left, FontSize = 14.5 };
        rich.SetResourceReference(FontFamilyProperty, "CodeFont");
        rich.Document = new System.Windows.Documents.FlowDocument(line) { PagePadding = default };
        rich.Document.SetResourceReference(System.Windows.Documents.FlowDocument.FontFamilyProperty, "CodeFont");
        rich.Document.FontSize = 14.5;
        // A RichTextBox takes all the width it can get; a hidden copy of the text says how much it needs.
        var size = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Hidden, FontSize = 14.5, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, MaxHeight = 220 };
        size.SetResourceReference(TextBlock.FontFamilyProperty, "CodeFont");
        size.SizeChanged += (_, e) => rich.Width = e.NewSize.Width + 14;
        var both = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        both.Children.Add(size);
        both.Children.Add(rich);
        return both;
    }

    internal void AddFile(FileItem item) => AddFile(current!, item);

    void AddFile(View view, FileItem item)
    {
        var label = new TextBlock { TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold };
        var bar = new ProgressBar { Margin = new Thickness(0, 8, 0, 0), Maximum = 1 };
        var icon = Muted(new TextBlock { Text = "\uE8A5", FontSize = 22, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center }, icon: true);
        var name = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        DockPanel.SetDock(icon, Dock.Left);
        name.Children.Add(icon);
        name.Children.Add(label);
        var panel = new StackPanel { Background = Brushes.Transparent, MinWidth = 260 };
        panel.Children.Add(Caption(!item.Incoming ? "Sent file" : item.From.Length > 0 ? $"File from {item.From}" : "Received file"));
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
        Add(view, panel, mine: !item.Incoming, (item.Incoming ? "" : "You: ") + item.Name);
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

    void Add(View view, UIElement content, bool mine, string last)
    {
        bool atEnd = scroll.VerticalOffset >= scroll.ScrollableHeight - 20;
        var bubble = Card(content, new Thickness(12, 8, 12, 9), new Thickness(1), mine ? new CornerRadius(12, 12, 3, 12) : new CornerRadius(12, 12, 12, 3));
        bubble.SetResourceReference(Border.BackgroundProperty, mine ? "Mine" : "Surface");
        bubble.HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        bubble.MinWidth = 140;
        bubble.Margin = new Thickness(mine ? 56 : 0, 0, mine ? 0 : 56, 10);
        view.History.Children.Add(bubble);
        view.Last = last;
        if (view != current && !mine) view.Unread++;
        Refresh(view);
        if (view != current) return;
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
