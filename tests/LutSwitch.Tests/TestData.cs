namespace LutSwitch.Tests;

/// <summary>Accès aux fichiers de référence du dépôt (inputs/, meilleur-des-2-mondes/, pm_*.csv…).</summary>
public static class TestData
{
    static readonly Lazy<string> RootLazy = new(() =>
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(System.IO.Path.Combine(d.FullName, "LutSwitch.sln"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("racine du dépôt introuvable");
    });

    public static string Root => RootLazy.Value;
    public static string Path(string relative) => System.IO.Path.Combine(Root, relative);

    public const string Icc = @"inputs\ULTRAGEAR+ #1 2026-11-24 19-04 S XYZLUT+MTX.icm";
    public const string Ti3 = @"inputs\ULTRAGEAR+ #1 2026-11-24 19-04 S XYZLUT+MTX.ti3";
    public const string RefCube = @"inputs\LG_Rec709_Puissance_g24_v1.cube";
    public const string Chc = @"inputs\gamma bizarre lglow.chc";
    public const string NvBaseV2 = @"meilleur-des-2-mondes\LG_base_optimisee_v2.nvbase";
    public const string NvBaseV3 = @"meilleur-des-2-mondes\LG_base_optimisee_v3.nvbase";
    public const string NvBaseV4 = @"meilleur-des-2-mondes\LG_base_optimisee_v4.nvbase";
    public const string NvBaseV5 = @"meilleur-des-2-mondes\LG_base_optimisee_v5.nvbase";
    public const string ResidualCube = @"meilleur-des-2-mondes\LG_base_optimisee_residuel.cube";
    public const string PmWith = "pm_megabonk_avec.csv";
    public const string PmWithout = "pm_megabonk_sans.csv";
    public const string Argyll = @"%APPDATA%\DisplayCAL\dl\Argyll_V3.5.0\bin";
}

/// <summary>Test ignoré (et non échoué) quand un fichier de référence non versionné manque.</summary>
public sealed class DataFactAttribute : FactAttribute
{
    public DataFactAttribute(params string[] files)
    {
        foreach (var f in files)
        {
            var e = Environment.ExpandEnvironmentVariables(f);
            var p = System.IO.Path.IsPathRooted(e) ? e : TestData.Path(e);
            if (!File.Exists(p) && !Directory.Exists(p)) { Skip = $"donnée absente : {f}"; break; }
        }
    }
}
