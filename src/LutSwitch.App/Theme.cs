using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace LutSwitch.App;

/// <summary>
/// Thème de la fenêtre (style « B — clair épuré ») : "auto" (comme Windows), "light" ou "dark".
/// Les pinceaux sont des ressources dynamiques de <see cref="MainView"/> : les remplacer suffit à repeindre la fenêtre.
/// Lecture seule du réglage Windows (AppsUseLightTheme) ; rien n'est modifié dans le système.
/// </summary>
public static class Theme
{
    static readonly (string Key, string Light, string Dark)[] Palette =
    {
        ("Bg", "#F6F6F3", "#111216"),
        ("Surface", "#FFFFFF", "#16181C"),
        ("Surface2", "#FBFBF9", "#1D1F25"),
        ("HoverOverlay", "#0F000000", "#14FFFFFF"),
        ("Line", "#E4E3DD", "#2A2D34"),
        ("LineStrong", "#D9D8D1", "#3A3D46"),
        ("Text", "#1C1D21", "#ECECEF"),
        ("Muted", "#5E6068", "#A3A6B0"),
        ("Accent", "#3B5BDB", "#5B7CFA"),
        ("AccentText", "#FFFFFF", "#0B0D12"),
        ("AccentSoft", "#EDF1FD", "#1C2340"),
        ("TabOn", "#1C1D21", "#ECECEF"),
        ("TabOnText", "#FFFFFF", "#111216"),
        ("Ok", "#2F7A55", "#6AD6A0"),
        ("Warn", "#B54708", "#F0A55B"),
        ("Bad", "#B42318", "#F07167"),
    };

    public static IReadOnlyList<string> Modes { get; } = new[] { "auto", "light", "dark" };

    /// <summary>Windows est-il en mode sombre pour les applications ? (HKCU …\Themes\Personalize\AppsUseLightTheme = 0)</summary>
    public static bool WindowsDark()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch { return false; }
    }

    public static bool IsDark(string? mode) => mode == "dark" || (mode is null or "" or "auto" && WindowsDark());

    /// <summary>Remplace les pinceaux du thème dans les ressources de <paramref name="root"/>.</summary>
    public static void Apply(FrameworkElement root, bool dark)
    {
        foreach (var (key, light, darkHex) in Palette)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? darkHex : light));
            b.Freeze();
            root.Resources[key] = b;
        }
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>Barre de titre sombre ou claire pour cette fenêtre uniquement (DWMWA_USE_IMMERSIVE_DARK_MODE).</summary>
    public static void TitleBar(Window w, bool dark)
    {
        var h = new WindowInteropHelper(w).Handle;
        if (h == IntPtr.Zero) return;
        int v = dark ? 1 : 0;
        try { DwmSetWindowAttribute(h, 20, ref v, sizeof(int)); } catch { }
    }
}
