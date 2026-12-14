using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;

namespace LutSwitch.App;

public partial class MainView : UserControl
{
    public MainView()
    {
        InitializeComponent();
        Tabs.SelectionChanged += (_, e) => { if (e.Source == Tabs && Tabs.SelectedIndex == 3) Vm.RefreshCalibrations(); };
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not MainViewModel vm) return;
            vm.ConfirmScreen = AskScreen;
            vm.Navigate = i => Tabs.SelectedIndex = i;
            _ = vm.RefreshHealthAsync();
        };
    }

    /// <summary>Fenêtre posée sur l'écran présélectionné ; renvoie l'écran où l'utilisateur l'a laissée, ou null.</summary>
    string? AskScreen(string? preselected)
    {
        var w = new PlacementWindow(this, preselected, Vm) { Owner = Window.GetWindow(this) };
        return w.ShowDialog() == true ? w.Gdi : null;
    }

    MainViewModel Vm => (MainViewModel)DataContext;

    /// <summary>Onglet affiché (0 = accueil … 5 = aide).</summary>
    public int SelectedTab { get => Tabs.SelectedIndex; set => Tabs.SelectedIndex = value; }

    /// <summary>« Modifier » sur l'accueil : ouvre Avancé (correction par écran).</summary>
    void GoScreens(object sender, RoutedEventArgs e) => Tabs.SelectedIndex = 5;
    void GoCalibrations(object sender, RoutedEventArgs e) { Vm.RefreshCalibrations(); Tabs.SelectedIndex = 3; }

    async void AnchorGrays(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not MainViewModel.CalRow row) return;
        var d = new OpenFileDialog { Title = Core.Localization.Loc.T("cal.anchor.pick"), Filter = "LUT 3D ou base GPU (*.cube;*.nvbase)|*.cube;*.nvbase" };
        if (d.ShowDialog() == true) await Vm.AnchorGraysAsync(row, d.FileName);
    }

    void AddCalibration(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "Base GPU ou LUT 3D (*.nvbase;*.cube)|*.nvbase;*.cube" };
        if (d.ShowDialog() == true) Vm.AddCalibrationFile(d.FileName);
    }

    /// <summary>Fenêtre à poser sur l'écran à calibrer : son écran devient l'écran mesuré.</summary>
    void PlaceWindow(object sender, RoutedEventArgs e)
    {
        if (AskScreen(null) is { } g) Vm.PickScreenByGdi(g);
    }

    void BrowseCorrection(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "Correction (*.ccss;*.ccmx)|*.ccss;*.ccmx|*.*|*.*" };
        if (d.ShowDialog() == true) Vm.Correction = d.FileName;
    }

    void AddGame(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "*.exe|*.exe" };
        if (d.ShowDialog() == true) Vm.AddGame(d.FileName);
    }

    void ImportFile(object sender, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Filter = "LUT / base / mesures (*.cube;*.nvbase;*.chc;*.ti3)|*.cube;*.nvbase;*.chc;*.ti3" };
        if (d.ShowDialog() == true) Vm.ImportFile(d.FileName);
    }

    void ExportFiles(object sender, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog();
        if (d.ShowDialog() == true) Vm.ExportTo(d.FolderName);
    }
}

public sealed class InverseBoolToVisibility : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
