using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using LutSwitch.Core.Localization;

namespace LutSwitch.App;

/// <summary>
/// Fenêtre à faire glisser sur l'écran à calibrer : à la validation, l'écran sous son centre devient l'écran mesuré
/// (les mires s'ouvrent ensuite en plein écran dessus). Évite toute confusion de numérotation d'écrans.
/// </summary>
public sealed class PlacementWindow : Window
{
    /// <summary>Écran choisi (\\.\DISPLAYn), null si annulé.</summary>
    public string? Gdi { get; private set; }

    public PlacementWindow(FrameworkElement themeSource, string? startOn = null, MainViewModel? probe = null)
    {
        Title = Loc.T("wiz.place.title");
        Width = 560; Height = probe != null ? 470 : 300; MinWidth = 420; MinHeight = 240;
        WindowStartupLocation = startOn == null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.Manual;
        Brush B(string k) => (Brush)themeSource.FindResource(k);
        Background = B("Bg");
        var text = new TextBlock
        {
            Text = Loc.T("wiz.place.text"), TextWrapping = TextWrapping.Wrap, FontSize = 15, Foreground = B("Text"), LineHeight = 22,
            Margin = new Thickness(0, 0, 0, 18),
        };
        var title = new TextBlock { Text = Loc.T("wiz.place.title"), FontSize = 22, FontWeight = FontWeights.Bold, Foreground = B("Text"), Margin = new Thickness(0, 0, 0, 10) };
        var screen = new TextBlock { Foreground = B("Muted"), Margin = new Thickness(0, 0, 0, 14) };
        var ok = new Button { Content = Loc.T("wiz.place.ok"), IsDefault = true, Style = (Style)themeSource.FindResource("Primary") };
        var cancel = new Button { Content = Loc.T("common.cancel"), IsCancel = true };
        ok.Click += (_, _) => { Gdi = MonitorOf(this); DialogResult = true; };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Children = { ok, cancel } };
        var panel = new StackPanel { Margin = new Thickness(28, 24, 28, 24), Children = { title, text, screen } };
        if (probe != null)
        {
            // avant chaque mesure : type de dalle et correction de sonde, confirmés (rien n'est supposé)
            panel.Children.Add(new TextBlock { Text = Loc.T("wiz.place.tech"), Foreground = B("Text"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
            var tech = new ComboBox { ItemsSource = probe.Techs, DisplayMemberPath = "Label", Margin = new Thickness(0, 0, 0, 12), MinWidth = 260, HorizontalAlignment = HorizontalAlignment.Left };
            bool chosen = !string.IsNullOrWhiteSpace(probe.Host.Settings.Calibration.Technology);
            if (chosen) tech.SelectedItem = probe.Tech;
            panel.Children.Add(tech);
            panel.Children.Add(new TextBlock { Text = Loc.T("wiz.place.correction"), Foreground = B("Text"), FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
            var corr = new TextBlock { Foreground = B("Muted"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
            void ShowCorr() => corr.Text = string.IsNullOrEmpty(probe.Correction) ? Loc.T("wiz.place.nocorrection") : System.IO.Path.GetFileName(probe.Correction);
            ShowCorr();
            var browse = new Button { Content = Loc.T("wiz.place.browse") };
            browse.Click += (_, _) =>
            {
                var d = new Microsoft.Win32.OpenFileDialog { Filter = "Correction (*.ccss;*.ccmx)|*.ccss;*.ccmx|*.*|*.*" };
                if (d.ShowDialog(this) == true) { probe.Correction = d.FileName; ShowCorr(); }
            };
            var none = new Button { Content = Loc.T("wiz.place.none") };
            none.Click += (_, _) => { probe.Correction = null; ShowCorr(); };
            panel.Children.Add(corr);
            panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16), Children = { browse, none } });
            ok.IsEnabled = tech.SelectedItem != null;
            tech.SelectionChanged += (_, _) => { if (tech.SelectedItem is Choice c) { probe.Tech = c; ok.IsEnabled = true; } };
        }
        panel.Children.Add(buttons);
        // les styles (boutons…) viennent de la vue principale
        foreach (var k in themeSource.Resources.Keys) Resources[k] = themeSource.Resources[k];
        Content = panel;
        void Where() => screen.Text = Loc.F("wiz.place.now", MonitorOf(this)?.Replace(@"\\.\", "") ?? "?");
        LocationChanged += (_, _) => Where();
        SourceInitialized += (_, _) =>
        {
            Theme.TitleBar(this, ((SolidColorBrush)B("Bg")).Color.R < 128);
            if (startOn != null) CenterOn(startOn);
            Where();
        };
        Topmost = true;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MonitorInfoEx
    {
        public int Size;
        public int L, T, R, Bm, WL, WT, WR, WB;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out Rect32 r);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [StructLayout(LayoutKind.Sequential)] struct Rect32 { public int L, T, R, B; }

    /// <summary>Centre la fenêtre sur l'écran donné (pixels physiques, indépendant du DPI de chaque écran).</summary>
    void CenterOn(string gdi)
    {
        if (LutSwitch.Core.Windows.Displays.GetBounds(gdi) is not { } b) return;
        var h = new WindowInteropHelper(this).Handle;
        if (!GetWindowRect(h, out var r)) return;
        int w = r.R - r.L, hh = r.B - r.T;
        SetWindowPos(h, IntPtr.Zero, b.Left + (b.Width - w) / 2, b.Top + (b.Height - hh) / 2, 0, 0, 0x0001 | 0x0004 /*NOSIZE|NOZORDER*/);
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr mon, ref MonitorInfoEx info);

    /// <summary>Écran GDI qui contient la plus grande partie de la fenêtre.</summary>
    public static string? MonitorOf(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        if (h == IntPtr.Zero) return null;
        var mon = MonitorFromWindow(h, 2 /*NEAREST*/);
        var mi = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
        return GetMonitorInfo(mon, ref mi) ? mi.Device : null;
    }
}
