using Android.Content;
using Android.Net.Wifi;
using Android.OS;

namespace PCChat.Droid;

sealed record Entry(string Who, bool Mine, string? Text, FileItem? File, DateTime At);
sealed record Question(string Name, string From, TaskCompletionSource<bool> Answer);

/// <summary>What outlives the screen: the connection, the history and anything waiting. Used from the main thread.</summary>
static class Hub
{
    public const int Port = 53400;

    static readonly Handler main = new(Looper.MainLooper!);
    static Context App => global::Android.App.Application.Context;

    public static Link? Link { get; private set; }
    public static Discovery? Discovery { get; private set; }
    public static readonly List<Entry> History = new();
    public static readonly List<FileItem> Waiting = new(); // shared before there was a connection
    public static string Message = "Not connected";
    public static bool Busy;
    public static Question? Pending;
    public static bool Visible;

    public static event Action? Changed;
    public static event Action<Entry>? Added;
    public static event Action? Quitting;

    public static string OwnAddress
    {
        get
        {
            var here = string.Join(", ", PCChat.Discovery.LocalAddresses());
            return here.Length > 0 ? $"This phone: {here}" : "This phone is not on Wi-Fi";
        }
    }

    /// <summary>Stops listening for PCs, from the notification. Opening the app starts it again.</summary>
    public static void Quit()
    {
        var link = Link;
        Link = null;
        Discovery?.Dispose();
        Discovery = null;
        Message = "Not connected";
        Busy = false;
        Waiting.Clear();
        Task.Run(() => link?.Dispose()).Wait(1500);
        Quitting?.Invoke();
    }

    public static string DownloadFolder => System.IO.Path.Combine(
        global::Android.OS.Environment.GetExternalStoragePublicDirectory(global::Android.OS.Environment.DirectoryDownloads)!.AbsolutePath, "PC-Chat");

    static WifiManager.MulticastLock? multicast;
    static string? chatWith; // kept through a dropped connection, so reconnecting doesn't start a new chat

    public static void Start()
    {
        if (Link != null) return;
        try { Link = new Link(DeviceName(), DownloadFolder, Port); }
        catch (Exception ex) { Message = $"Can't listen on port {Port}: {ex.Message}"; return; }
        Link.Ask = Ask;
        Link.Status += (message, connected) => main.Post(() => OnStatus(message, connected));
        Link.TextReceived += text => main.Post(() => Received(text));
        Link.FileAdded += item => main.Post(() =>
        {
            Add(new Entry(item.Incoming ? Link.Peer : "You", !item.Incoming, null, item, DateTime.Now));
            if (item.Incoming) Chime();
            if (item.Incoming && !Visible) Notices.Message(App, Link.Peer, "Sending you " + item.Name);
        });
        try { Discovery = new Discovery(DeviceName(), Link.Port); }
        catch { } // the address can still be typed
    }

    static string DeviceName() =>
        global::Android.Provider.Settings.Global.GetString(App.ContentResolver, "device_name") is { Length: > 0 } name ? name : Build.Model ?? "Phone";

    /// <summary>Android drops broadcasts unless this is held; only needed while the app is on screen.</summary>
    public static void Listen(bool on)
    {
        if (multicast == null)
        {
            multicast = ((WifiManager)App.GetSystemService(Context.WifiService)!).CreateMulticastLock("pcchat")!;
            multicast.SetReferenceCounted(false);
        }
        if (on) multicast.Acquire();
        else if (multicast.IsHeld) multicast.Release();
    }

    static async Task<bool> Ask(string name, string from)
    {
        var q = new Question(name, from, new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        var taken = new TaskCompletionSource<bool>();
        main.Post(() =>
        {
            if (Pending != null) { taken.SetResult(false); return; }
            Pending = q;
            taken.SetResult(true);
            if (Visible) Chime();
            else Notices.Ask(App, name, from);
            Changed?.Invoke();
        });
        if (!await taken.Task) return false;
        var done = await Task.WhenAny(q.Answer.Task, Task.Delay(TimeSpan.FromSeconds(60)));
        main.Post(() => { Pending = null; Notices.ClearAsk(App); Changed?.Invoke(); });
        return done == q.Answer.Task && q.Answer.Task.Result;
    }

    static void OnStatus(string message, bool connected)
    {
        Message = message;
        Busy = connected || Link?.Active == true;
        // An entry with neither text nor file is the line between two chats.
        if (connected && Link?.Peer is { } peer && peer != chatWith) Add(new Entry(chatWith = peer, false, null, null, DateTime.Now));
        else if (message == "Not connected" || message.EndsWith("disconnected")) chatWith = null;
        if (HubService.Running) HubService.Run(App); // brings the notification up to date
        if (connected && Waiting.Count > 0)
        {
            var items = Waiting.ToList();
            Waiting.Clear();
            Send(items);
        }
        Changed?.Invoke();
    }

    static long sounded;

    /// <summary>With the app on screen; in the background the notification makes the sound.</summary>
    static void Chime()
    {
        if (!Visible || !Settings.Sound || System.Environment.TickCount64 - sounded < 2000) return;
        sounded = System.Environment.TickCount64;
        var tone = global::Android.Media.RingtoneManager.GetDefaultUri(global::Android.Media.RingtoneType.Notification);
        global::Android.Media.RingtoneManager.GetRingtone(App, tone)?.Play();
    }

    static void Received(string text)
    {
        Chime();
        var who = Link?.Peer is { Length: > 0 } p ? p : "PC";
        Add(new Entry(who, false, text, null, DateTime.Now));
        if (Settings.AutoCopy) Copy(text);
        if (!Visible) Notices.Message(App, who, text.Length > 200 ? text[..200] : text);
    }

    static void Add(Entry entry)
    {
        History.Add(entry);
        Added?.Invoke(entry);
    }

    public static void Copy(string text) =>
        ((ClipboardManager)App.GetSystemService(Context.ClipboardService)!).PrimaryClip = ClipData.NewPlainText("PC-Chat", text);

    public static void Connect(string host, int port)
    {
        if (Link is not { } link) return;
        Busy = true;
        Changed?.Invoke();
        Task.Run(async () =>
        {
            await link.Connect(host, port);
            main.Post(() => { Busy = link.Connected || link.Active; if (HubService.Running) HubService.Run(App); Changed?.Invoke(); });
        });
    }

    public static void Disconnect()
    {
        var link = Link;
        Task.Run(() => link?.Disconnect()); // sends a goodbye: not on the main thread
    }

    public static async Task<bool> SendText(string text)
    {
        if (Link is not { Connected: true } link || !await Task.Run(() => link.SendText(text))) return false;
        Add(new Entry("You", true, text, null, DateTime.Now));
        return true;
    }

    public static void Send(List<FileItem> items)
    {
        if (items.Count == 0) return;
        if (Link is not { Connected: true } link)
        {
            Waiting.AddRange(items);
            Changed?.Invoke();
            return;
        }
        Task.Run(() => link.SendItems(items));
    }
}

static class Settings
{
    static ISharedPreferences Prefs => global::Android.App.Application.Context.GetSharedPreferences("pcchat", FileCreationMode.Private)!;

    public static bool Sound
    {
        get => Prefs.GetBoolean("sound", true);
        set => Prefs.Edit()!.PutBoolean("sound", value)!.Apply();
    }

    public static bool AutoCopy
    {
        get => Prefs.GetBoolean("autocopy", false);
        set => Prefs.Edit()!.PutBoolean("autocopy", value)!.Apply();
    }

    public static string Address
    {
        get => Prefs.GetString("address", "") ?? "";
        set => Prefs.Edit()!.PutString("address", value)!.Apply();
    }
}
