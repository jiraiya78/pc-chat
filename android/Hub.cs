using Android.Content;
using Android.Net.Wifi;
using Android.OS;

namespace PCChat.Droid;

sealed record Entry(string Who, bool Mine, string? Text, FileItem? File, DateTime At);
sealed record Question(string Name, string From, bool CanTrust, TaskCompletionSource<Allow> Answer);

/// <summary>A chat as the app keeps it: its messages and what was being typed.</summary>
sealed class Talk(Chat chat, int id)
{
    public readonly Chat Chat = chat;
    public readonly int Id = id; // its notification
    public readonly List<Entry> History = new();
    public string Draft = "";
    public int Unread;
    public bool Greeted; // the "new chat" line is there; kept through a dropped connection
}

/// <summary>What outlives the screen: the connections, their history and anything waiting. Used from the main thread.</summary>
static class Hub
{
    public const int Port = PCChat.Link.DefaultPort;

    static readonly Handler main = new(Looper.MainLooper!);
    static Context App => global::Android.App.Application.Context;

    public static Link? Link { get; private set; }
    public static Discovery? Discovery { get; private set; }
    public static readonly List<Talk> Talks = new();
    public static Talk? Current { get; private set; }
    public static bool Typing; // don't switch chats under the user's fingers
    static readonly HashSet<Chat> removed = new();
    static int nextId = 10;
    public static readonly List<FileItem> Waiting = new(); // shared before there was a connection
    static string failed = "Not connected";
    public static string Message => Current?.Chat.Message ?? failed;
    public static bool Busy => Talks.Any(t => t.Chat.Connected || t.Chat.Active);
    public static int ConnectedCount => Talks.Count(t => !t.Chat.IsGroup && t.Chat.Connected);
    public static Question? Pending;
    public static bool Visible;

    public static event Action? Changed;
    public static event Action<Talk, Entry>? Added;
    public static event Action? Quitting;

    public static string OwnAddress
    {
        get
        {
            var here = string.Join(", ", PCChat.Discovery.LocalAddresses());
            return here.Length > 0 ? $"This device: {here}" : "This device is not on a network";
        }
    }

    /// <summary>Stops listening for PCs, from the notification. Opening the app starts it again.</summary>
    public static void Quit()
    {
        var link = Link;
        Link = null;
        Discovery?.Dispose();
        Discovery = null;
        failed = "Not connected";
        Talks.Clear();
        Current = null;
        removed.Clear();
        Waiting.Clear();
        Task.Run(() => link?.Dispose()).Wait(1500);
        Quitting?.Invoke();
    }

    public static string DownloadFolder => System.IO.Path.Combine(
        global::Android.OS.Environment.GetExternalStoragePublicDirectory(global::Android.OS.Environment.DirectoryDownloads)!.AbsolutePath, "PC-Chat");

    static WifiManager.MulticastLock? multicast;
    public static void Start()
    {
        if (Link != null) return;
        try { Link = new Link(DeviceName(), DownloadFolder, Port); }
        catch (Exception ex) { failed = $"Can't listen on port {Port}: {ex.Message}"; return; }
        Link.Trust = new Trust(App.FilesDir!.AbsolutePath);
        Link.Ask = Ask;
        Link.Status += (chat, message, connected) => main.Post(() => OnStatus(chat, message, connected));
        Link.TextReceived += (chat, who, text) => main.Post(() => Received(chat, who, text));
        Link.FileAdded += (chat, item) => main.Post(() =>
        {
            if (TalkOf(chat) is not { } talk) return;
            var who = item.From.Length > 0 ? item.From : chat.Name;
            Add(talk, new Entry(item.Incoming ? who : "You", !item.Incoming, null, item, DateTime.Now));
            if (!item.Incoming) return;
            Chime();
            if (!Visible) Notices.Message(App, talk.Id, chat.Name, (chat.IsGroup ? who + " is sending " : "Sending you ") + item.Name);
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

    static async Task<Allow> Ask(string name, string from, bool canTrust)
    {
        var q = new Question(name, from, canTrust, new TaskCompletionSource<Allow>(TaskCreationOptions.RunContinuationsAsynchronously));
        await asking.WaitAsync(); // one question at a time
        try { return await Put(q); }
        finally { asking.Release(); }
    }

    static readonly SemaphoreSlim asking = new(1);

    static async Task<Allow> Put(Question q)
    {
        var shown = new TaskCompletionSource();
        main.Post(() =>
        {
            Pending = q;
            if (Visible) Chime();
            else Notices.Ask(App, q.Name, q.From, q.CanTrust);
            Changed?.Invoke();
            shown.SetResult();
        });
        await shown.Task;
        var done = await Task.WhenAny(q.Answer.Task, Task.Delay(TimeSpan.FromSeconds(60)));
        var cleared = new TaskCompletionSource();
        main.Post(() => { Pending = null; Notices.ClearAsk(App); Changed?.Invoke(); cleared.SetResult(); });
        await cleared.Task; // the screen closes this card before the next one opens
        return done == q.Answer.Task ? q.Answer.Task.Result : Allow.No;
    }

    /// <summary>The app's side of a chat, made the first time; null once it has been removed.</summary>
    static Talk? TalkOf(Chat chat)
    {
        if (removed.Contains(chat) || Link == null) return null;
        if (Talks.Find(t => t.Chat == chat) is { } found) return found;
        var talk = new Talk(chat, nextId++);
        Talks.Add(talk);
        if (Current == null || !Typing) Current = talk;
        return talk;
    }

    public static void Select(Talk? talk)
    {
        Current = talk;
        if (talk != null) talk.Unread = 0;
        Changed?.Invoke();
    }

    static void OnStatus(Chat chat, string message, bool connected)
    {
        if (TalkOf(chat) is not { } talk) return;
        // An entry with neither text nor file is the line between two chats.
        if (connected && !talk.Greeted)
        {
            talk.Greeted = true;
            Add(talk, new Entry(chat.Name, false, null, null, DateTime.Now));
        }
        else if (message == "Not connected" || message.EndsWith("disconnected")) talk.Greeted = false;
        if (HubService.Running) HubService.Run(App); // brings the notification up to date
        if (connected && Waiting.Count > 0)
        {
            var items = Waiting.ToList();
            Waiting.Clear();
            Send(talk, items);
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

    static void Received(Chat chat, string who, string text)
    {
        if (TalkOf(chat) is not { } talk) return;
        Chime();
        Add(talk, new Entry(who, false, text, null, DateTime.Now));
        if (Settings.AutoCopy) Copy(text);
        var shown = text.Length > 200 ? text[..200] : text;
        if (!Visible) Notices.Message(App, talk.Id, chat.Name, chat.IsGroup ? $"{who}: {shown}" : shown);
    }

    static void Add(Talk talk, Entry entry)
    {
        talk.History.Add(entry);
        if (talk != Current && !entry.Mine && (entry.Text != null || entry.File != null)) talk.Unread++;
        Added?.Invoke(talk, entry);
        if (talk != Current) Changed?.Invoke();
    }

    public static void Copy(string text) =>
        ((ClipboardManager)App.GetSystemService(Context.ClipboardService)!).PrimaryClip = ClipData.NewPlainText("PC-Chat", text);

    public static void Connect(string host, int port, string? name = null)
    {
        if (Link is not { } link) return;
        var chat = link.Open(host, port, name);
        removed.Remove(chat);
        if (TalkOf(chat) is { } talk) { Select(talk); Run(link, chat); }
    }

    public static void Reconnect(Talk talk)
    {
        if (Link is { } link) Run(link, talk.Chat);
    }

    static void Run(Link link, Chat chat) => Task.Run(async () =>
    {
        await link.Connect(chat); // returns at once if it is already connected
        main.Post(() => { if (HubService.Running) HubService.Run(App); Changed?.Invoke(); });
    });

    public static void Disconnect(Talk talk)
    {
        var link = Link;
        Task.Run(() => link?.Disconnect(talk.Chat)); // sends a goodbye: not on the main thread
    }

    public static void DisconnectAll()
    {
        foreach (var talk in Talks) Disconnect(talk);
    }

    public static void Remove(Talk talk)
    {
        var link = Link;
        removed.Add(talk.Chat);
        var at = Talks.IndexOf(talk);
        Talks.Remove(talk);
        Notices.Clear(App, talk.Id);
        if (Current == talk) Current = Talks.Count == 0 ? null : Talks[Math.Min(at, Talks.Count - 1)];
        if (Current != null) Current.Unread = 0;
        Task.Run(() =>
        {
            link?.Remove(talk.Chat);
            main.Post(() => { Prune(); if (HubService.Running) HubService.Run(App); Changed?.Invoke(); });
        });
        Changed?.Invoke();
    }

    /// <summary>Removing a device also takes the group joined through it.</summary>
    static void Prune()
    {
        if (Link is not { } link) return;
        var kept = link.Chats;
        foreach (var gone in Talks.Where(t => !kept.Contains(t.Chat)).ToList())
        {
            removed.Add(gone.Chat);
            Talks.Remove(gone);
            Notices.Clear(App, gone.Id);
            if (Current == gone) Current = Talks.FirstOrDefault();
        }
    }

    public static async Task<bool> SendText(Talk talk, string text)
    {
        if (Link is not { } link || !talk.Chat.Connected || !await Task.Run(() => link.SendText(talk.Chat, text))) return false;
        Add(talk, new Entry("You", true, text, null, DateTime.Now));
        return true;
    }

    public static void Send(Talk? talk, List<FileItem> items)
    {
        if (items.Count == 0) return;
        if (Link is not { } link || talk is not { Chat.Connected: true })
        {
            Waiting.AddRange(items);
            Changed?.Invoke();
            return;
        }
        Task.Run(() => link.SendItems(talk.Chat, items));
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
