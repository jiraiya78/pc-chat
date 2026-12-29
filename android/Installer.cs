using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Widget;

namespace PCChat.Droid;

/// <summary>Hands the downloaded APK to Android, which checks its signature and asks before installing.</summary>
static class Installer
{
    public static void Start(Context context, string apk)
    {
        var installer = context.PackageManager!.PackageInstaller;
        var wanted = new PackageInstaller.SessionParams(PackageInstallMode.FullInstall);
        wanted.SetAppPackageName(context.PackageName);
        int id = installer.CreateSession(wanted);
        using var session = installer.OpenSession(id);
        using (var from = File.OpenRead(apk))
        using (var to = session.OpenWrite("apk", 0, from.Length))
        {
            from.CopyTo(to);
            session.Fsync(to);
        }
        // Android fills in the answer, so the intent has to be changeable; it names our own receiver only.
        var flags = PendingIntentFlags.UpdateCurrent;
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) flags |= PendingIntentFlags.Mutable;
        var answer = PendingIntent.GetBroadcast(context, id, new Intent(context, typeof(InstallResult)), flags)!;
        session.Commit(answer.IntentSender);
    }
}

[BroadcastReceiver(Exported = false)]
public sealed class InstallResult : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context == null || intent == null) return;
        var status = (PackageInstallStatus)intent.GetIntExtra(PackageInstaller.ExtraStatus, (int)PackageInstallStatus.Failure);
        if (status == PackageInstallStatus.PendingUserAction)
        {
#pragma warning disable CA1422 // the old form still works and covers Android 11 and 12
            if (intent.GetParcelableExtra(Intent.ExtraIntent) is Intent confirm) context.StartActivity(confirm.AddFlags(ActivityFlags.NewTask));
#pragma warning restore CA1422
        }
        else if (status is not (PackageInstallStatus.Success or PackageInstallStatus.FailureAborted))
            Toast.MakeText(context, "Couldn't install the update: " + intent.GetStringExtra(PackageInstaller.ExtraStatusMessage), ToastLength.Long)!.Show();
    }
}

/// <summary>Android closes an app it updates and doesn't let it reopen itself, so it offers a tap.</summary>
[BroadcastReceiver(Exported = false)]
[IntentFilter(new[] { Intent.ActionMyPackageReplaced })]
public sealed class Updated : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context != null && intent?.Action == Intent.ActionMyPackageReplaced) Notices.Message(context, 4, "PC-Chat updated", "Tap to open it again");
    }
}
