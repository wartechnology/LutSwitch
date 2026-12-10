using System.Windows;
using LutSwitch.Core.Localization;
using Microsoft.Win32;

namespace LutSwitch.App;

/// <summary>Fenêtre principale : héberge <see cref="MainView"/>. Ouverte depuis le tray ; la fermer ne quitte pas LutSwitch.</summary>
public sealed class MainWindow : Window
{
    public MainView View { get; }
    readonly IAppHost _host;

    public MainWindow(IAppHost host)
    {
        _host = host;
        Title = Loc.T("app.title");
        Width = 1000; Height = 720; MinWidth = 760; MinHeight = 540;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        View = new MainView();
        var vm = new MainViewModel(host, a => { if (Dispatcher.CheckAccess()) a(); else Dispatcher.BeginInvoke(a); });
        View.DataContext = vm;
        Content = View;
        ApplyTheme();
        vm.ThemeChanged += ApplyTheme;
        SourceInitialized += (_, _) => ApplyTheme();
        SystemEvents.UserPreferenceChanged += OnWindowsTheme;
        Closed += (_, _) => { SystemEvents.UserPreferenceChanged -= OnWindowsTheme; vm.Detach(); vm.ReleaseSetup(); };
    }

    void ApplyTheme()
    {
        bool dark = Theme.IsDark(_host.Settings.Theme);
        Theme.Apply(View, dark);
        Theme.TitleBar(this, dark);
    }

    void OnWindowsTheme(object? s, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.General && _host.Settings.Theme is null or "" or "auto")
            Dispatcher.BeginInvoke(ApplyTheme);
    }
}
