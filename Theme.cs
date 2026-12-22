using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace PCChat;

/// <summary>Light (desert brown) and dark colours, and the few animations the window uses.</summary>
public static class Theme
{
    // name, light, dark
    static readonly (string Key, string Light, string Dark)[] Colors =
    [
        ("Window",   "#F3E9DA", "#16120E"),   // sand
        ("Surface",  "#FBF6EE", "#211B15"),
        ("Field",    "#FFFDF9", "#2A231C"),
        ("Line",     "#DFCBAC", "#3D3228"),
        ("Text",     "#3F2D1D", "#F1E7DA"),
        ("Muted",    "#7E654C", "#AC9C8B"),
        ("Accent",   "#99603A", "#D69A64"),
        ("OnAccent", "#FFF9F1", "#24170B"),
        ("Mine",     "#EAD6B8", "#3E2F21"),
        ("Veil",     "#1F7A4A1E", "#22FFE4C4"),
        ("Scrim",    "#8C3F2D1D", "#B3000000"),
        ("Good",     "#56793A", "#9CC47A"),
        ("Wait",     "#C4861C", "#E8B356"),
        ("Bad",      "#AE3F2C", "#EF8B76"),
    ];

    static string SettingFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PC-Chat", "theme.txt");

    public static bool Dark { get; private set; }
    /// <summary>Off for screenshots, and when Windows has animations turned off.</summary>
    public static bool Animate { get; set; } = SystemParameters.ClientAreaAnimation;

    public static void Load(Application app, bool? dark = null)
    {
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/PC-Chat;component/Theme.xaml") });
        Apply(dark ?? Saved() ?? WindowsIsDark());
    }

    public static void Apply(bool dark)
    {
        Dark = dark;
        foreach (var (key, light, night) in Colors)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? night : light));
            brush.Freeze();
            Application.Current.Resources[key] = brush;
        }
    }

    /// <summary>Off for the demo recording, so it doesn't change the user's choice.</summary>
    public static bool Persist { get; set; } = true;

    public static void Save()
    {
        if (!Persist) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingFile)!);
            File.WriteAllText(SettingFile, Dark ? "dark" : "light");
        }
        catch { }
    }

    static bool? Saved()
    {
        try { return File.ReadAllText(SettingFile).Trim() == "dark"; }
        catch { return null; }
    }

    static bool WindowsIsDark() =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1) is 0;

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    /// <summary>Colours the title bar to match (the caption colours need Windows 11).</summary>
    public static void TitleBar(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;
        void Set(int attribute, int value) => DwmSetWindowAttribute(handle, attribute, ref value, sizeof(int));
        int Rgb(string key)
        {
            var c = ((SolidColorBrush)Application.Current.Resources[key]).Color;
            return c.R | c.G << 8 | c.B << 16;
        }
        Set(20, Dark ? 1 : 0);
        Set(35, Rgb("Surface"));
        Set(36, Rgb("Text"));
    }

    static IEasingFunction Ease => new CubicEase { EasingMode = EasingMode.EaseOut };

    static DoubleAnimation Tween(double from, double to, int ms) =>
        new(from, to, TimeSpan.FromMilliseconds(Animate ? ms : 0)) { EasingFunction = Ease };

    public static void FadeIn(UIElement e, int ms = 200)
    {
        e.Visibility = Visibility.Visible;
        e.BeginAnimation(UIElement.OpacityProperty, Tween(0, 1, ms));
    }

    public static void FadeOut(UIElement e, int ms = 200, Action? then = null)
    {
        var a = Tween(e.Opacity, 0, ms);
        a.Completed += (_, _) =>
        {
            if (e.Opacity > 0.01) return; // shown again meanwhile
            e.Visibility = Visibility.Collapsed;
            then?.Invoke();
        };
        e.BeginAnimation(UIElement.OpacityProperty, a);
    }

    /// <summary>Fades in while sliding up from a little below.</summary>
    public static void Rise(FrameworkElement e, double distance = 16, int ms = 280)
    {
        var move = new TranslateTransform();
        e.RenderTransform = move;
        move.BeginAnimation(TranslateTransform.YProperty, Tween(distance, 0, ms));
        e.BeginAnimation(UIElement.OpacityProperty, Tween(0, 1, ms));
    }

    public static void Glide(System.Windows.Controls.ProgressBar bar, double value) =>
        bar.BeginAnimation(System.Windows.Controls.Primitives.RangeBase.ValueProperty,
            new DoubleAnimation(value, TimeSpan.FromMilliseconds(Animate ? 220 : 0)));

    public static void Pulse(UIElement e, bool on) =>
        e.BeginAnimation(UIElement.OpacityProperty, on && Animate
            ? new DoubleAnimation(1, 0.25, TimeSpan.FromMilliseconds(650)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever }
            : null);
}
