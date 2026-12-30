using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net.Wifi;
using Android.OS;

namespace PCChat.Droid;

/// <summary>Keeps the app running while it waits for a PC or is connected, also with the screen off.</summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeConnectedDevice)]
public sealed class HubService : Service
{
    const string Disconnect = "disconnect", Quit = "quit";
    public const string Accept = "accept", Decline = "decline", Always = "always";
    PowerManager.WakeLock? wake;
    WifiManager.WifiLock? wifi;

    public static bool Running { get; private set; }

    public static void Run(Context context)
    {
        try { context.StartForegroundService(new Intent(context, typeof(HubService))); Running = true; }
        catch (Exception ex) { global::Android.Util.Log.Warn("PC-Chat", ex.Message); } // not allowed from the background
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        var action = intent?.Action;
        if (action is Accept or Decline or Always) Hub.Pending?.Answer.TrySetResult(action == Accept ? Allow.Once : action == Always ? Allow.Always : Allow.No);
        if (action == Disconnect) Hub.DisconnectAll();

        var next = Hub.Busy ? Disconnect : Quit;
        var button = PendingIntent.GetService(this, 1, new Intent(this, typeof(HubService)).SetAction(next), PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
        var connected = Hub.ConnectedCount;
        var text = connected > 1 ? $"{connected} chats connected" : Hub.Busy || Hub.Message != "Not connected" ? Hub.Message : "Waiting for a PC";
        StartForeground(1, Notices.Link(this, $"{text} · {Hub.OwnAddress}", Hub.Busy ? (connected > 1 ? "Disconnect all" : "Disconnect") : "Quit", button), ForegroundService.TypeConnectedDevice);

        // Awake only for a connection, or one that dropped and may come back: waiting costs no battery.
        Hold(Hub.Busy || Hub.Talks.Any(t => t.Chat.Message.StartsWith("Lost connection")));

        if (action == Quit)
        {
            Running = false;
            Hub.Quit();
            StopForeground(StopForegroundFlags.Remove);
            StopSelf();
        }
        return StartCommandResult.NotSticky;
    }

    void Hold(bool on)
    {
        if (on == (wake != null)) return;
        if (on)
        {
            wake = ((PowerManager)GetSystemService(PowerService)!).NewWakeLock(WakeLockFlags.Partial, "pcchat:link")!;
            wake.Acquire();
            wifi = ((WifiManager)GetSystemService(WifiService)!).CreateWifiLock(global::Android.Net.WifiMode.FullHighPerf, "pcchat:link")!;
            wifi.Acquire();
            return;
        }
        if (wake!.IsHeld) wake.Release();
        if (wifi!.IsHeld) wifi.Release();
        wake = null;
    }

    public override void OnDestroy()
    {
        Running = false;
        Hold(false);
        base.OnDestroy();
    }
}

static class Notices
{
    static NotificationManager Manager(Context c)
    {
        var m = (NotificationManager)c.GetSystemService(Context.NotificationService)!;
        m.CreateNotificationChannel(new NotificationChannel("link", "Connection", NotificationImportance.Low));
        m.CreateNotificationChannel(new NotificationChannel("messages", "Messages", NotificationImportance.High));
        // A channel's sound can't be changed once made, so "sound off" is a second channel.
        var quiet = new NotificationChannel("quiet", "Messages without sound", NotificationImportance.High);
        quiet.SetSound(null, null);
        m.CreateNotificationChannel(quiet);
        return m;
    }

    static string Messages => Settings.Sound ? "messages" : "quiet";

    static PendingIntent Open(Context c) =>
        PendingIntent.GetActivity(c, 0, new Intent(c, typeof(MainActivity)), PendingIntentFlags.Immutable)!;

    static Notification.Action Button(string label, PendingIntent does) =>
        new Notification.Action.Builder((global::Android.Graphics.Drawables.Icon?)null, label, does).Build()!;

    static PendingIntent Answer(Context c, int request, string action) =>
        PendingIntent.GetService(c, request, new Intent(c, typeof(HubService)).SetAction(action), PendingIntentFlags.Immutable)!;

    public static void Ask(Context c, string name, string from, bool canTrust)
    {
        var notice = new Notification.Builder(c, Messages)
            .SetSmallIcon(global::Android.Resource.Drawable.StatNotifyChat)!
            .SetContentTitle(name + " wants to connect")!
            .SetContentText("From " + from)!
            .SetContentIntent(Open(c))!
            .AddAction(Button("Accept", Answer(c, 2, HubService.Accept)))!
            .AddAction(Button("Decline", Answer(c, 3, HubService.Decline)))!
            .SetAutoCancel(true)!;
        if (canTrust) notice.AddAction(Button("Always accept", Answer(c, 4, HubService.Always)));
        Manager(c).Notify(3, notice.Build());
    }

    public static void ClearAsk(Context c) => Manager(c).Cancel(3);

    public static Notification Link(Context c, string text, string label, PendingIntent does)
    {
        Manager(c);
        return new Notification.Builder(c, "link")
            .SetSmallIcon(global::Android.Resource.Drawable.StatNotifyChat)!
            .SetContentTitle("PC-Chat")!
            .SetContentText(text)!
            .SetContentIntent(Open(c))!
            .SetOnlyAlertOnce(true)!
            .SetOngoing(true)!
            .AddAction(Button(label, does))!
            .Build()!;
    }

    public static void Clear(Context c, int id) => Manager(c).Cancel(id);

    public static void Message(Context c, int id, string title, string text) =>
        Manager(c).Notify(id, new Notification.Builder(c, Messages)
            .SetSmallIcon(global::Android.Resource.Drawable.StatNotifyChat)!
            .SetContentTitle(title)!
            .SetContentText(text)!
            .SetContentIntent(Open(c))!
            .SetAutoCancel(true)!
            .Build());
}
