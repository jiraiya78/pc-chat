using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Provider;
using Android.Text;
using Android.Views;
using Android.Widget;
using Orientation = Android.Widget.Orientation;

namespace PCChat.Droid;

[Activity(Name = "io.github.jiraiya78.pcchat.MainActivity", Label = "PC-Chat", MainLauncher = true, Exported = true,
    LaunchMode = LaunchMode.SingleTask, Banner = "@drawable/banner", Theme = "@android:style/Theme.DeviceDefault.DayNight",
    WindowSoftInputMode = SoftInput.AdjustResize,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.KeyboardHidden)]
[IntentFilter(new[] { Intent.ActionMain }, Categories = new[] { Intent.CategoryLeanbackLauncher })]
[IntentFilter(new[] { Intent.ActionSend, Intent.ActionSendMultiple }, Categories = new[] { Intent.CategoryDefault }, DataMimeType = "*/*")]
public sealed class MainActivity : Activity
{
    const int PickFiles = 1;

    // The PC app's colours (Theme.cs).
    Color window, surface, field, line, text, muted, accent, onAccent, mine, good, wait, bad;
    Typeface ui = null!, strong = null!, code = null!;

    TextView status = null!, own = null!;
    LinearLayout chips = null!;
    HorizontalScrollView strip = null!;
    ImageButton again = null!;
    Button remove = null!;
    Talk? shown; // whose messages are on screen
    bool tv;    // driven by a remote
    ImageButton find = null!;
    readonly Dictionary<Talk, Button> chipFor = new();
    View dot = null!;
    EditText address = null!, input = null!;
    LinearLayout history = null!;
    ScrollView scroll = null!;
    TextView empty = null!;
    AlertDialog? question;
    readonly List<(FileItem Item, TextView Label, ProgressBar Bar)> moving = new();
    Handler timer = null!;
    bool ticking;

    protected override void OnCreate(Bundle? state)
    {
        base.OnCreate(state);
        ActionBar?.Hide();
        Colours();
        ui = Typeface.CreateFromAsset(Assets, "Inter-Regular.ttf")!;
        strong = Typeface.CreateFromAsset(Assets, "Inter-SemiBold.ttf")!;
        code = Typeface.CreateFromAsset(Assets, "JetBrainsMono-Regular.ttf")!;
        timer = new Handler(Looper.MainLooper!);
        tv = PackageManager!.HasSystemFeature(PackageManager.FeatureLeanback);
        Hub.Start();
        Build();
        AskPermissions();
        if (state == null && Intent?.Flags.HasFlag(ActivityFlags.LaunchedFromHistory) == false) Shared(Intent);
    }

    /// <summary>Permissions Android wants asked for while the app is open.</summary>
    void AskPermissions()
    {
        var wanted = new List<string>();
        if (OperatingSystem.IsAndroidVersionAtLeast(33)) wanted.Add("android.permission.POST_NOTIFICATIONS");
        if (OperatingSystem.IsAndroidVersionAtLeast(37)) wanted.Add("android.permission.ACCESS_LOCAL_NETWORK");
        wanted.RemoveAll(p => CheckSelfPermission(p) == Permission.Granted);
        if (wanted.Count > 0) RequestPermissions(wanted.ToArray(), 2);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Shared(intent);
    }

    protected override void OnStart()
    {
        base.OnStart();
        Hub.Start();
        HubService.Run(this);
        Hub.Visible = true;
        Hub.Quitting += Finish;
        Hub.Listen(true);
        Hub.Changed += Refresh;
        Hub.Added += Added;
        // Anything that arrived while the screen was away.
        if (Hub.Current != null) Hub.Current.Unread = 0;
        Render();
        Refresh();
        ticking = true;
        Tick();
    }

    protected override void OnStop()
    {
        ticking = false;
        if (shown != null) shown.Draft = input.Text ?? "";
        timer.RemoveCallbacksAndMessages(null);
        Hub.Changed -= Refresh;
        Hub.Quitting -= Finish;
        Hub.Added -= Added;
        Hub.Visible = false;
        Hub.Listen(false);
        base.OnStop();
    }

    int ticks;

    /// <summary>Back to the typing box, e.g. after a dialog, the file picker or another app.</summary>
    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        if (hasFocus && !tv) input.RequestFocus(); // with a remote, stay where the user was
    }

    void Tick()
    {
        if (!ticking) return;
        UpdateFiles();
        if (++ticks % 10 == 0) ShowOwnAddress(); // Wi-Fi can change while the app is open
        timer.PostDelayed(Tick, 200);
    }

    // ── Layout ──

    void Colours()
    {
        bool dark = (Resources!.Configuration!.UiMode & UiMode.NightMask) == UiMode.NightYes;
        Color C(string light, string night) => Color.ParseColor(dark ? night : light);
        window = C("#F3E9DA", "#16120E");
        surface = C("#FBF6EE", "#211B15");
        field = C("#FFFDF9", "#2A231C");
        line = C("#DFCBAC", "#3D3228");
        text = C("#3F2D1D", "#F1E7DA");
        muted = C("#7E654C", "#AC9C8B");
        accent = C("#99603A", "#D69A64");
        onAccent = C("#FFF9F1", "#24170B");
        mine = C("#EAD6B8", "#3E2F21");
        good = C("#56793A", "#9CC47A");
        wait = C("#C4861C", "#E8B356");
        bad = C("#AE3F2C", "#EF8B76");
    }

    int Dp(double v) => (int)(v * Resources!.DisplayMetrics!.Density + 0.5);

    GradientDrawable Shape(Color fill, double radius, Color? stroke = null)
    {
        var d = new GradientDrawable();
        d.SetColor(fill);
        d.SetCornerRadius(Dp(radius));
        if (stroke is { } s) d.SetStroke(Dp(1), s);
        return d;
    }

    /// <summary>A shape that gets a thick ring while the remote (or keyboard) is on it.</summary>
    Drawable Ring(Color fill, double radius, Color? stroke, Color ring)
    {
        var focused = Shape(fill, radius);
        focused.SetStroke(Dp(3), ring);
        var states = new StateListDrawable();
        states.AddState([global::Android.Resource.Attribute.StateFocused], focused);
        states.AddState([], Shape(fill, radius, stroke));
        return states;
    }

    TextView Label(string value, float size, Color color, Typeface? face = null)
    {
        var t = new TextView(this) { Text = value, TextSize = size, Typeface = face ?? ui };
        t.SetTextColor(color);
        return t;
    }

    Button Press(string value, bool primary, Action click)
    {
        var b = new Button(this) { Text = value, TextSize = 14, Typeface = strong, StateListAnimator = null };
        b.SetAllCaps(false);
        b.SetTextColor(primary ? onAccent : text);
        b.Background = Ring(primary ? accent : surface, 10, primary ? null : line, primary ? text : accent);
        b.SetMinWidth(Dp(48));
        b.SetMinimumWidth(Dp(48));
        b.SetPadding(Dp(14), 0, Dp(14), 0);
        b.Click += (_, _) => click();
        return b;
    }

    ImageButton Icon(int picture, string name, bool primary, Action click)
    {
        var b = new ImageButton(this) { ContentDescription = name, TooltipText = name, StateListAnimator = null };
        b.SetImageResource(picture);
        b.ImageTintList = ColorStateList.ValueOf(primary ? onAccent : text);
        b.SetScaleType(ImageView.ScaleType.FitCenter);
        b.Background = Ring(primary ? accent : surface, 10, primary ? null : line, primary ? text : accent);
        b.SetPadding(Dp(11), Dp(11), Dp(11), Dp(11));
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>What the disconnect button does just now.</summary>
    void Again(bool on)
    {
        again.SetImageResource(on ? Resource.Drawable.ic_disconnect : Resource.Drawable.ic_reconnect);
        again.ContentDescription = again.TooltipText = on ? "Disconnect" : "Reconnect";
    }

    EditText Field(string hint, Typeface face)
    {
        var e = new EditText(this) { Hint = hint, TextSize = 15, Typeface = face };
        e.SetTextColor(text);
        e.SetHintTextColor(muted);
        e.Background = Ring(field, 10, line, accent);
        e.SetPadding(Dp(12), Dp(11), Dp(12), Dp(11));
        return e;
    }

    const int Fill = ViewGroup.LayoutParams.MatchParent, Wrap = ViewGroup.LayoutParams.WrapContent;

    static LinearLayout.LayoutParams Size(int w, int h, float weight = 0) => new(w, h, weight);

    LinearLayout Row(params (View View, LinearLayout.LayoutParams Size)[] children)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        foreach (var (view, size) in children) row.AddView(view, size);
        return row;
    }

    LinearLayout.LayoutParams After(LinearLayout.LayoutParams p, double left = 8)
    {
        p.LeftMargin = Dp(left);
        return p;
    }

    void Build()
    {
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical };
        page.SetBackgroundColor(window);

        var header = new LinearLayout(this) { Orientation = Orientation.Vertical };
        header.SetBackgroundColor(surface);
        header.SetPadding(Dp(14), Dp(10), Dp(14), Dp(12));
        var title = Label("PC-Chat", 21, text, strong);
        var version = Label("v" + PackageManager!.GetPackageInfo(PackageName!, 0)!.VersionName, 12, muted);
        header.AddView(Row((title, Size(Wrap, Wrap)), (version, After(Size(0, Wrap, 1), 7)), (Icon(Resource.Drawable.ic_download, "Downloads", false, OpenDownloads), Size(Dp(44), Dp(44))), (Icon(Resource.Drawable.ic_settings, "Settings", false, ShowSettings), After(Size(Dp(44), Dp(44))))));
        dot = new View(this);
        status = Label("", 13, muted);
        var dotSize = Size(Dp(8), Dp(8));
        dotSize.TopMargin = Dp(5);
        var statusRow = Row((dot, dotSize), (status, After(Size(0, Wrap, 1), 7)));
        statusRow.SetPadding(0, Dp(4), 0, 0);
        own = Label("", 13, muted);
        own.SetPadding(0, Dp(2), 0, Dp(10));
        header.AddView(own);
        address = Field("PC IP address", ui);
        address.InputType = InputTypes.ClassText | InputTypes.TextVariationUri;
        address.ImeOptions = global::Android.Views.InputMethods.ImeAction.Go;
        address.EditorAction += (_, e) => { if (e.ActionId == global::Android.Views.InputMethods.ImeAction.Go) ConnectTyped(); else e.Handled = false; };
        address.Text = Settings.Address;
        find = Icon(Resource.Drawable.ic_find, "Find PCs", false, Find);
        header.AddView(Row((address, Size(0, Wrap, 1)), (find, After(Size(Dp(48), Dp(46)))), (Icon(Resource.Drawable.ic_connect, "Connect", true, ConnectTyped), After(Size(Dp(48), Dp(46))))));

        chips = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        strip = new HorizontalScrollView(this) { HorizontalScrollBarEnabled = false };
        strip.SetPadding(0, Dp(10), 0, 0);
        strip.AddView(chips);
        header.AddView(strip, Size(Fill, Wrap));

        // The chat being shown.
        statusRow.SetPadding(0, 0, 0, 0);
        again = Icon(Resource.Drawable.ic_disconnect, "Disconnect", false, DisconnectOrReconnect);
        remove = Press("✕", false, () => { if (shown != null) Hub.Remove(shown); });
        remove.ContentDescription = "Remove this chat";
        var bar = Row((statusRow, Size(0, Wrap, 1)), (again, After(Size(Dp(44), Dp(40)))), (remove, After(Size(Dp(44), Dp(40)))));
        bar.SetGravity(GravityFlags.CenterVertical);
        bar.SetPadding(0, Dp(8), 0, 0);
        header.AddView(bar);
        page.AddView(header, Size(Fill, Wrap));

        history = new LinearLayout(this) { Orientation = Orientation.Vertical };
        history.SetPadding(Dp(12), Dp(12), Dp(12), Dp(4));
        scroll = new ScrollView(this);
        scroll.AddView(history);
        empty = Label("Nothing here yet\nConnect to your PC, then type or send files.", 14, muted);
        empty.Gravity = GravityFlags.Center;
        var middle = new FrameLayout(this);
        middle.AddView(empty, new FrameLayout.LayoutParams(Fill, Fill));
        middle.AddView(scroll, new FrameLayout.LayoutParams(Fill, Fill));
        page.AddView(middle, Size(Fill, 0, 1));

        var footer = new LinearLayout(this) { Orientation = Orientation.Vertical };
        footer.SetBackgroundColor(surface);
        footer.SetPadding(Dp(10), Dp(10), Dp(10), Dp(6));
        input = Field("Type or paste text…", code);
        input.InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine | InputTypes.TextFlagCapSentences;
        input.TextChanged += (_, _) => Hub.Typing = input.Text?.Length > 0;
        input.SetMaxLines(6);
        if (tv)
        {
            // A TV keyboard has no good way out of a many-line box: one line, and its action key sends.
            input.InputType = InputTypes.ClassText | InputTypes.TextFlagCapSentences;
            input.ImeOptions = global::Android.Views.InputMethods.ImeAction.Send;
            input.EditorAction += (_, e) => { if (e.ActionId == global::Android.Views.InputMethods.ImeAction.Send) SendTyped(); else e.Handled = false; };
        }
        var attach = Size(Dp(48), Dp(46));
        var send = After(Size(Dp(52), Dp(46)));
        attach.Gravity = send.Gravity = GravityFlags.Bottom;
        var plus = Press("+", false, Pick);
        plus.ContentDescription = "Send files";
        footer.AddView(Row((plus, attach), (input, After(Size(0, Wrap, 1))), (Icon(Resource.Drawable.ic_send, "Send", true, SendTyped), send)));
        page.AddView(footer, Size(Fill, Wrap));

        // TVs can cut off the edges of the picture.
        if (tv) page.SetPadding(Dp(28), Dp(12), Dp(28), Dp(12));

        // Android draws apps under the status bar, navigation bar and keyboard: keep clear of them.
        if (!tv) page.SetOnApplyWindowInsetsListener(new Insets(header, footer, Dp(10), Dp(6)));
        SetContentView(page);
        if (tv) find.RequestFocus();
        else input.RequestFocus();
    }

    sealed class Insets(View header, View footer, int top, int bottom) : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
        {
            var i = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.Ime() | WindowInsets.Type.DisplayCutout());
            header.SetPadding(header.PaddingLeft, top + i.Top, header.PaddingRight, header.PaddingBottom);
            footer.SetPadding(footer.PaddingLeft, footer.PaddingTop, footer.PaddingRight, bottom + i.Bottom);
            v.SetPadding(i.Left, 0, i.Right, 0);
            return insets;
        }
    }

    // ── Connection ──

    void Added(Talk talk, Entry entry)
    {
        if (talk == shown) Show(entry);
    }

    void Render()
    {
        history.RemoveAllViews();
        moving.Clear();
        empty.Visibility = ViewStates.Visible;
        foreach (var entry in shown?.History ?? []) Show(entry);
    }

    /// <summary>Changed in place: making them again would throw the remote's focus away.</summary>
    void Chips()
    {
        foreach (var gone in chipFor.Keys.Where(t => !Hub.Talks.Contains(t)).ToList())
        {
            chips.RemoveView(chipFor[gone]);
            chipFor.Remove(gone);
        }
        foreach (var talk in Hub.Talks)
        {
            bool made = !chipFor.TryGetValue(talk, out var chip);
            if (made)
            {
                chipFor[talk] = chip = Press("", false, () => Hub.Select(talk));
                chips.AddView(chip, After(Size(Wrap, Dp(40)), chips.ChildCount == 0 ? 0 : 6));
            }
            var count = talk.Unread > 0 ? $"  ({talk.Unread})" : "";
            chip!.Text = (talk.Chat.Connected ? "● " : "○ ") + talk.Chat.Name + count;
            if (made || chip.Selected != (talk == shown))
            {
                chip.Selected = talk == shown;
                chip.Background = Ring(talk == shown ? mine : surface, 18, line, accent);
            }
        }
        strip.Visibility = Hub.Talks.Count > 0 ? ViewStates.Visible : ViewStates.Gone;
    }

    void Refresh()
    {
        if (shown != Hub.Current)
        {
            // A new screen keeps what is already in the box, e.g. text shared from another app.
            bool keep = shown == null && input.Text?.Length > 0;
            if (shown != null) shown.Draft = input.Text ?? "";
            shown = Hub.Current;
            if (!keep) input.Text = shown?.Draft ?? "";
            input.SetSelection(input.Text?.Length ?? 0);
            Render();
        }
        Chips();
        var chat = shown?.Chat;
        bool connected = chat?.Connected == true, on = connected || chat?.Active == true;
        dot.Background = Shape(connected ? good : on ? wait : line, 4);
        Again(on);
        bool hadFocus = again.HasFocus || remove.HasFocus;
        remove.Visibility = shown == null ? ViewStates.Gone : ViewStates.Visible;
        again.Visibility = shown == null || chat!.IsGroup ? ViewStates.Gone : ViewStates.Visible; // a group is left with ✕
        remove.ContentDescription = chat?.IsGroup == true ? "Leave the group" : "Remove this chat";
        if (tv && hadFocus && shown == null) find.RequestFocus();
        ShowOwnAddress();
        var message = Hub.Message;
        if (Hub.Waiting.Count > 0) message += $" · {Hub.Waiting.Count} file(s) will send once connected";
        status.Text = message;

        if (Hub.Pending is { } q && question == null)
        {
            var asked = new AlertDialog.Builder(this)
                .SetTitle($"{q.Name} wants to connect")!
                .SetMessage($"From {q.From}. It will be able to send you text and files.")!
                .SetPositiveButton("Accept", (_, _) => q.Answer.TrySetResult(Allow.Once))!
                .SetNegativeButton("Decline", (_, _) => q.Answer.TrySetResult(Allow.No))!
                .SetCancelable(false)!;
            if (q.CanTrust) asked.SetNeutralButton("Always accept", (_, _) => q.Answer.TrySetResult(Allow.Always));
            question = asked.Show();
        }
        else if (Hub.Pending == null && question != null)
        {
            question.Dismiss();
            question = null;
        }
    }

    void ShowOwnAddress() => own.Text = Hub.OwnAddress;

    /// <summary>A full-screen page over the chat; Back closes it, and a connect request still shows on top.</summary>
    void ShowSettings()
    {
        var page = new Dialog(this, global::Android.Resource.Style.ThemeDeviceDefaultDayNight);
        page.RequestWindowFeature((int)WindowFeatures.NoTitle);

        var list = new LinearLayout(this) { Orientation = Orientation.Vertical };
        list.SetPadding(Dp(14), Dp(10), Dp(14), Dp(14));
        list.AddView(Row((Label("Settings", 21, text, strong), Size(0, Wrap, 1)), (Press("Done", false, page.Dismiss), Size(Wrap, Dp(40)))));

        void Heading(string value)
        {
            var label = Label(value, 13, accent, strong);
            label.SetPadding(Dp(4), Dp(18), 0, Dp(6));
            list.AddView(label);
        }
        void Item(View view)
        {
            var place = Size(Fill, Wrap);
            place.BottomMargin = Dp(8);
            list.AddView(view, place);
        }
        void Toggle(string name, string about, bool on, Action<bool> changed)
        {
            var value = new SpannableString($"{name}\n{about}");
            value.SetSpan(new global::Android.Text.Style.ForegroundColorSpan(muted), name.Length, value.Length(), SpanTypes.ExclusiveExclusive);
            value.SetSpan(new global::Android.Text.Style.RelativeSizeSpan(0.85f), name.Length, value.Length(), SpanTypes.ExclusiveExclusive);
            var box = new Switch(this) { Typeface = ui, TextSize = 15, Checked = on, TextFormatted = value };
            box.SetTextColor(text);
            box.ThumbTintList = ColorStateList.ValueOf(accent);
            box.TrackTintList = ColorStateList.ValueOf(muted);
            box.Background = Ring(surface, 12, line, accent);
            box.SetPadding(Dp(14), Dp(12), Dp(14), Dp(12));
            box.SwitchPadding = Dp(12);
            box.CheckedChange += (_, e) => changed(e.IsChecked);
            Item(box);
        }
        void Action(string name, Action click)
        {
            var b = Press(name, false, click);
            b.Gravity = GravityFlags.Left | GravityFlags.CenterVertical;
            b.TextSize = 15;
            b.SetMinHeight(Dp(52));
            Item(b);
        }

        Heading("Connections");
        Toggle("Auto-accept all", "Any device on your network can connect and send files without asking.",
            Hub.Link?.Trust?.AcceptAll == true, on => { if (Hub.Link?.Trust is { } trust) trust.AcceptAll = on; });
        Action("Trusted devices", ShowTrusted);
        Heading("Messages");
        Toggle("Auto-copy received text", "Copies each message as it arrives.", Settings.AutoCopy, on => Settings.AutoCopy = on);
        Toggle("Sound", "Play a sound when something arrives.", Settings.Sound, on => Settings.Sound = on);
        Heading($"PC-Chat v{PackageManager!.GetPackageInfo(PackageName!, 0)!.VersionName}");
        Action("Check for updates", CheckForUpdate);

        var scroller = new ScrollView(this) { FillViewport = true };
        scroller.SetBackgroundColor(window);
        scroller.AddView(list);
        if (tv) scroller.SetPadding(Dp(28), Dp(12), Dp(28), Dp(12));
        else scroller.SetOnApplyWindowInsetsListener(new Edges());
        page.SetContentView(scroller);
        page.Show();
        page.Window!.SetLayout(Fill, Fill);
    }

    sealed class Edges : Java.Lang.Object, View.IOnApplyWindowInsetsListener
    {
        public WindowInsets OnApplyWindowInsets(View v, WindowInsets insets)
        {
            var i = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout());
            v.SetPadding(i.Left, i.Top, i.Right, i.Bottom);
            return insets;
        }
    }

    /// <summary>The devices accepted without asking; unticking one forgets it.</summary>
    void ShowTrusted()
    {
        if (Hub.Link?.Trust is not { } trust) return;
        var devices = trust.Devices;
        var dialog = new AlertDialog.Builder(this).SetTitle("Trusted devices")!;
        if (devices.Count == 0)
        {
            dialog.SetMessage("None yet. When a device asks to connect, choose \"Always accept\". It needs PC-Chat 1.8 or later.")!
                .SetPositiveButton("Close", (_, _) => { })!.Show();
            return;
        }
        var keep = devices.Select(_ => true).ToArray();
        dialog.SetMultiChoiceItems(devices.Select(d => d.Name).ToArray(), keep, (_, e) => keep[e.Which] = e.IsChecked)!
            .SetPositiveButton("Save", (_, _) =>
            {
                for (int i = 0; i < devices.Count; i++)
                    if (!keep[i]) trust.Forget(devices[i].Id);
            })!
            .SetNegativeButton("Cancel", (_, _) => { })!
            .Show();
    }

    void ConnectTyped()
    {
        input.RequestFocus();
        var parts = (address.Text ?? "").Trim().Split(':');
        if (parts[0].Length == 0) { Find(); return; }
        Settings.Address = address.Text!.Trim();
        Hub.Connect(parts[0], parts.Length == 2 && int.TryParse(parts[1], out var port) ? port : Hub.Port);
    }

    void DisconnectOrReconnect()
    {
        if (shown == null) return;
        if (shown.Chat.Connected || shown.Chat.Active) Hub.Disconnect(shown);
        else Hub.Reconnect(shown);
    }

    async void Find()
    {
        var found = Hub.Discovery?.Peers ?? [];
        if (found.Count == 0)
        {
            // A PC answers a few seconds after the app opens, so keep looking for a while.
            bool stopped = false;
            var searching = new AlertDialog.Builder(this)
                .SetTitle("Searching…")!
                .SetMessage("Looking for PCs running PC-Chat.")!
                .SetNegativeButton("Cancel", (_, _) => stopped = true)!
                .Show()!;
            searching.CancelEvent += (_, _) => stopped = true;
            for (int i = 0; i < 20 && !stopped && found.Count == 0; i++)
            {
                await Task.Delay(500);
                found = Hub.Discovery?.Peers ?? [];
            }
            if (IsDestroyed) return;
            searching.Dismiss();
            if (stopped) return;
            if (found.Count == 0) { Say("No PC found. Open PC-Chat 1.4 or later on it, or type its IP address."); return; }
        }
        new AlertDialog.Builder(this)
            .SetTitle("Connect to")!
            .SetItems(found.Select(p => p.ToString()).ToArray(), (_, e) =>
            {
                var p = found[e.Which];
                address.Text = p.Port == Hub.Port ? p.Address : $"{p.Address}:{p.Port}";
                Settings.Address = address.Text;
                Hub.Connect(p.Address, p.Port, p.Name);
            })!
            .Show();
    }

    void Say(string message) => Toast.MakeText(this, message, ToastLength.Long)!.Show();

    bool checking;

    async void CheckForUpdate()
    {
        if (checking) return;
        checking = true;
        Say("Checking for updates…");
        try
        {
            var mine = Version.Parse(PackageManager!.GetPackageInfo(PackageName!, 0)!.VersionName!);
            var latest = await Updates.Latest(Updates.Apk);
            if (IsFinishing || IsDestroyed) return;
            var dialog = new AlertDialog.Builder(this);
            if (latest.Version > mine)
                dialog.SetTitle($"Version {latest.Version} is out")!
                    .SetMessage($"You have {mine}. PC-Chat will download it, then Android asks you to confirm. Connections close while it installs.")!
                    .SetPositiveButton("Update now", (_, _) => Install(latest))!
                    .SetNegativeButton("Not now", (_, _) => { });
            else
                dialog.SetTitle("You're up to date")!
                    .SetMessage($"This is version {mine}. The latest release is {latest.Version}.")!
                    .SetPositiveButton("Close", (_, _) => { });
            dialog.Show();
        }
        catch (Exception ex) { UpdateFailed(ex.Message); }
        finally { checking = false; }
    }

    async void Install(Release release)
    {
        if (checking) return;
        checking = true;
        var bar = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal) { Max = 1000 };
        bar.SetPadding(Dp(24), Dp(16), Dp(24), 0);
        var waiting = new AlertDialog.Builder(this).SetTitle($"Downloading {release.Version}…")!.SetView(bar)!.SetCancelable(false)!.Show()!;
        try
        {
            var file = System.IO.Path.Combine(CacheDir!.AbsolutePath, "update.apk");
            var context = ApplicationContext!;
            await Task.Run(async () =>
            {
                await Updates.Download(release, file, v => RunOnUiThread(() => bar.Progress = (int)(1000 * v)));
                try { Installer.Start(context, file); }
                finally { File.Delete(file); }
            });
        }
        catch (Exception ex) { UpdateFailed(ex.Message); }
        finally
        {
            checking = false;
            if (!IsDestroyed) waiting.Dismiss();
        }
    }

    void UpdateFailed(string why)
    {
        if (IsFinishing || IsDestroyed) return;
        new AlertDialog.Builder(this).SetTitle("Couldn't update")!.SetMessage(why)!
            .SetPositiveButton("Open download page", (_, _) =>
            {
                try { StartActivity(new Intent(Intent.ActionView, global::Android.Net.Uri.Parse(Updates.Page))); }
                catch (ActivityNotFoundException) { Say("No browser found."); }
            })!
            .SetNegativeButton("Close", (_, _) => { })!
            .Show();
    }

    // ── Sending ──

    async void SendTyped()
    {
        input.RequestFocus();
        var value = input.Text ?? "";
        if (value.Length == 0) return;
        if (shown is not { Chat.Connected: true } talk) { Say("Not connected: nothing was sent."); return; }
        input.Text = "";
        if (await Hub.SendText(talk, value)) return;
        // Back where it was typed, even if another chat is showing by now.
        if (talk == shown) input.Text = value;
        else talk.Draft = value;
        Say("Couldn't send the text.");
    }

    void Pick()
    {
        var intent = new Intent(Intent.ActionOpenDocument).SetType("*/*").AddCategory(Intent.CategoryOpenable)!.PutExtra(Intent.ExtraAllowMultiple, true);
        try { StartActivityForResult(intent, PickFiles); }
        catch (ActivityNotFoundException) { Say("This device has no file picker. Share the file to PC-Chat from a file manager instead."); }
    }

    protected override void OnActivityResult(int request, Result result, Intent? data)
    {
        base.OnActivityResult(request, result, data);
        if (request != PickFiles || result != Result.Ok || data == null) return;
        var uris = new List<global::Android.Net.Uri>();
        if (data.ClipData is { } clip)
            for (int i = 0; i < clip.ItemCount; i++) uris.Add(clip.GetItemAt(i)!.Uri!);
        else if (data.Data is { } one) uris.Add(one);
        SendUris(uris);
    }

    /// <summary>Something shared to PC-Chat from another app.</summary>
    void Shared(Intent? intent)
    {
        if (intent?.Action is not (Intent.ActionSend or Intent.ActionSendMultiple)) return;
        var uris = new List<global::Android.Net.Uri>();
        if (intent.ClipData is { } clip)
            for (int i = 0; i < clip.ItemCount; i++)
                if (clip.GetItemAt(i)!.Uri is { } uri) uris.Add(uri);
#pragma warning disable CA1422 // the old form still works and covers Android 11 and 12
        if (uris.Count == 0 && intent.GetParcelableExtra(Intent.ExtraStream) is global::Android.Net.Uri single) uris.Add(single);
#pragma warning restore CA1422
        // Only content other apps hand over: a file:// address could point at this app's own files.
        uris.RemoveAll(u => u.Scheme != ContentResolver.SchemeContent);
        if (uris.Count > 0) SendUris(uris);
        else if (intent.GetStringExtra(Intent.ExtraText) is { Length: > 0 } shared)
        {
            input.Text = shared;
            input.SetSelection(shared.Length);
        }
    }

    void SendUris(List<global::Android.Net.Uri> uris)
    {
        var items = new List<FileItem>();
        foreach (var uri in uris)
            try { items.Add(Item(uri)); }
            catch (Exception ex) { Say("Couldn't read a file: " + ex.Message); }
        // With several connected, say which one, so a file can't go to the wrong device.
        var open = Hub.Talks.Where(t => t.Chat.Connected).ToList();
        if (open.Count < 2) { Hub.Send(open.FirstOrDefault(), items); return; }
        new AlertDialog.Builder(this)
            .SetTitle("Send to")!
            .SetItems(open.Select(t => t.Chat.Name).ToArray(), (_, e) =>
            {
                Hub.Select(open[e.Which]);
                Hub.Send(open[e.Which], items);
            })!
            .Show();
    }

    FileItem Item(global::Android.Net.Uri uri)
    {
        var resolver = ApplicationContext!.ContentResolver!;
        string name = uri.LastPathSegment ?? "file";
        long size = -1;
        using (var c = resolver.Query(uri, null, null, null, null))
            if (c != null && c.MoveToFirst())
            {
                int n = c.GetColumnIndex(IOpenableColumns.DisplayName), s = c.GetColumnIndex(IOpenableColumns.Size);
                if (n >= 0 && c.GetString(n) is { } shown) name = shown;
                if (s >= 0 && !c.IsNull(s)) size = c.GetLong(s);
            }
        if (size >= 0) return new FileItem { Name = name, Size = size, Open = () => resolver.OpenInputStream(uri)! };

        // Size unknown: the other side has to be told first, so copy it here to measure it.
        var copy = System.IO.Path.Combine(CacheDir!.AbsolutePath, Guid.NewGuid().ToString("N"));
        using (var from = resolver.OpenInputStream(uri)!)
        using (var to = File.Create(copy)) from.CopyTo(to);
        return new FileItem { Name = name, Path = copy, Size = new FileInfo(copy).Length };
    }

    // ── History ──

    void Show(Entry entry)
    {
        empty.Visibility = ViewStates.Gone;
        if (entry.Text == null && entry.File == null)
        {
            var divider = Label($"───  New chat with {entry.Who} · {entry.At:HH:mm}  ───", 12, muted);
            divider.Gravity = GravityFlags.Center;
            divider.SetPadding(0, Dp(4), 0, Dp(14));
            history.AddView(divider, Size(Fill, Wrap));
            ScrollToEnd();
            return;
        }
        var bubble = new LinearLayout(this) { Orientation = Orientation.Vertical };
        bubble.Background = Shape(entry.Mine ? mine : surface, 12, line);
        bubble.SetPadding(Dp(12), Dp(8), Dp(12), Dp(9));
        bubble.SetMinimumWidth(Dp(170));
        var who = entry.File == null ? entry.Who : !entry.File.Incoming ? "Sent file" : entry.File.From.Length > 0 ? $"File from {entry.File.From}" : "Received file";
        bubble.AddView(Label($"{who} · {entry.At:HH:mm}", 12, muted));

        if (entry.Text is { } value)
        {
            var body = Label(value, 14, text, code);
            body.SetTextIsSelectable(!tv); // a remote would get stuck in it
            body.SetPadding(0, Dp(4), 0, Dp(6));
            var links = Links.Find(value).ToList();
            if (links.Count > 0)
            {
                var marked = new SpannableString(value);
                foreach (var (start, length, url) in links)
                    marked.SetSpan(new global::Android.Text.Style.URLSpan(url), start, start + length, SpanTypes.ExclusiveExclusive);
                body.TextFormatted = marked;
                body.SetLinkTextColor(accent);
                body.MovementMethod = global::Android.Text.Method.LinkMovementMethod.Instance; // opens the default browser
                body.Background = Ring(Color.Transparent, 8, null, accent); // the remote can stop on it
            }
            bubble.AddView(body);
            var copy = Label("Copy", 13, accent, strong);
            copy.Gravity = GravityFlags.Right;
            copy.SetPadding(Dp(12), Dp(4), 0, Dp(2));
            copy.Click += (_, _) => { Hub.Copy(value); Say("Copied"); };
            copy.Focusable = true;
            copy.Background = Ring(entry.Mine ? mine : surface, 8, null, accent);
            bubble.AddView(copy, Size(Fill, Wrap));
        }
        else if (entry.File is { } item)
        {
            var label = Label(item.Name, 14, text, strong);
            label.SetPadding(0, Dp(4), 0, 0);
            var bar = new ProgressBar(this, null, global::Android.Resource.Attribute.ProgressBarStyleHorizontal) { Max = 1000 };
            bar.ProgressTintList = ColorStateList.ValueOf(accent);
            bubble.AddView(label);
            bubble.AddView(bar, Size(Dp(220), Wrap));
            if (item.Incoming)
            {
                bubble.Click += (_, _) => Open(item);
                bubble.Focusable = true;
                bubble.Background = Ring(surface, 12, line, accent);
            }
            moving.Add((item, label, bar));
        }

        var place = Size(Wrap, Wrap);
        place.Gravity = entry.Mine ? GravityFlags.Right : GravityFlags.Left;
        place.LeftMargin = Dp(entry.Mine ? 40 : 0);
        place.RightMargin = Dp(entry.Mine ? 0 : 40);
        place.BottomMargin = Dp(10);
        history.AddView(bubble, place);
        UpdateFiles();
        ScrollToEnd();
    }

    /// <summary>Not FullScroll: that also moves the focus, taking the cursor out of the typing box.</summary>
    void ScrollToEnd() => scroll.Post(() => scroll.SmoothScrollTo(0, history.Height));

    void UpdateFiles()
    {
        for (int i = moving.Count - 1; i >= 0; i--)
        {
            var (item, label, bar) = moving[i];
            bool finished = item.Finished;
            bar.Progress = item.Size > 0 ? (int)(1000 * item.Done / item.Size) : finished ? 1000 : 0;
            var detail = Readable(item.Size) + (item.Error != null ? $" · failed: {item.Error}" : finished && item.Incoming ? " · tap to open" : "");
            var value = new SpannableString($"{item.Name}\n{detail}");
            value.SetSpan(new global::Android.Text.Style.ForegroundColorSpan(item.Error != null ? bad : muted), item.Name.Length, value.Length(), SpanTypes.ExclusiveExclusive);
            value.SetSpan(new global::Android.Text.Style.RelativeSizeSpan(0.88f), item.Name.Length, value.Length(), SpanTypes.ExclusiveExclusive);
            label.TextFormatted = value;
            if (!finished) continue;
            moving.RemoveAt(i);
            bar.Visibility = ViewStates.Gone;
        }
    }

    static string Readable(long n) => n >= 1L << 30 ? $"{n / (double)(1L << 30):0.0} GB"
        : n >= 1 << 20 ? $"{n / (double)(1 << 20):0.0} MB"
        : n >= 1 << 10 ? $"{n / 1024.0:0} KB" : $"{n} bytes";

    void Open(FileItem item)
    {
        if (!item.Finished || item.Error != null || !File.Exists(item.Path)) return;
        // The media scanner turns the path into an address another app is allowed to read.
        global::Android.Media.MediaScannerConnection.ScanFile(this, [item.Path], null, new Scanned((uri, type) => RunOnUiThread(() =>
        {
            if (uri == null) { OpenDownloads(); return; }
            var view = new Intent(Intent.ActionView).SetDataAndType(uri, type ?? "*/*")!.AddFlags(ActivityFlags.GrantReadUriPermission);
            try { StartActivity(view); }
            catch (ActivityNotFoundException) { Say("No app can open this. It is in Downloads/PC-Chat."); }
        })));
    }

    sealed class Scanned(Action<global::Android.Net.Uri?, string?> done) : Java.Lang.Object, global::Android.Media.MediaScannerConnection.IOnScanCompletedListener
    {
        public void OnScanCompleted(string? path, global::Android.Net.Uri? uri) =>
            done(uri, global::Android.Webkit.MimeTypeMap.Singleton!.GetMimeTypeFromExtension(System.IO.Path.GetExtension(path)?.TrimStart('.').ToLowerInvariant()));
    }

    void OpenDownloads()
    {
        try { StartActivity(new Intent(global::Android.App.DownloadManager.ActionViewDownloads)); }
        catch (ActivityNotFoundException) { Say("Received files are in Downloads/PC-Chat."); }
    }
}
