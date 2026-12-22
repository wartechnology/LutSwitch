using System.Windows;
using LutSwitch.Core.Localization;
using Microsoft.Win32;

namespace LutSwitch.App;

/// <summary>Fenêtre principale : héberge <see cref="MainView"/>. Ouverte depuis le tray ; la fermer ne quitte pas LutSwitch.</summary>
public sealed class MainWindow : Window
{
    public MainView View { get; private set; } = null!;
    readonly IAppHost _host;
    MainViewModel _vm = null!;

    public MainWindow(IAppHost host)
    {
        _host = host;
        Width = 1000; Height = 720; MinWidth = 760; MinHeight = 540;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Build(0);
        SourceInitialized += (_, _) => ApplyTheme();
        SystemEvents.UserPreferenceChanged += OnWindowsTheme;
        Closed += (_, _) => { SystemEvents.UserPreferenceChanged -= OnWindowsTheme; _vm.Detach(); _vm.ReleaseSetup(); };
    }

    /// <summary>Vue et modèle (re)créés dans la langue courante ; <paramref name="tab"/> = onglet à rouvrir.</summary>
    void Build(int tab)
    {
        Title = Loc.T("app.title");
        View = new MainView();
        _vm = new MainViewModel(_host, a => { if (Dispatcher.CheckAccess()) a(); else Dispatcher.BeginInvoke(a); });
        View.DataContext = _vm;
        Content = View;
        if (View.FindName("Tabs") is System.Windows.Controls.TabControl t && tab < t.Items.Count) t.SelectedIndex = tab;
        ApplyTheme();
        _vm.ThemeChanged += ApplyTheme;
        _vm.LanguageChanged += OnLanguage;
    }

    /// <summary>Changement de langue en direct : la fenêtre est reconstruite (le menu du tray suit à sa prochaine ouverture).</summary>
    void OnLanguage()
    {
        Loc.Set(_host.Settings.Language);
        Loc.ApplyCulture();
        if (_vm.AnyBusy) return;   // mesure en cours : la nouvelle langue s'appliquera à la prochaine ouverture
        int tab = View.FindName("Tabs") is System.Windows.Controls.TabControl t ? Math.Max(0, t.SelectedIndex) : 0;
        Dispatcher.BeginInvoke(() =>
        {
            _vm.Detach();
            Build(tab);
        });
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
