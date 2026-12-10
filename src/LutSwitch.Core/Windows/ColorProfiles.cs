using System.Runtime.InteropServices;
using System.Text;

namespace LutSwitch.Core.Windows;

public enum ProfileScope { SystemWide = 0, CurrentUser = 1 }

/// <summary>Wrappers mscms.dll (Windows 10 2004+) pour les associations de profils écran.</summary>
public static class ColorProfiles
{
    const int CPT_ICC = 0;
    const int CPST_STANDARD_DISPLAY_COLOR_MODE = 7, CPST_EXTENDED_DISPLAY_COLOR_MODE = 8;

    [DllImport("mscms.dll", CharSet = CharSet.Unicode)] static extern int ColorProfileAddDisplayAssociation(int scope, string profileName, LUID adapter, uint sourceId, bool setAsDefault, bool associateAsAdvancedColor);
    [DllImport("mscms.dll", CharSet = CharSet.Unicode)] static extern int ColorProfileRemoveDisplayAssociation(int scope, string profileName, LUID adapter, uint sourceId, bool dissociateAdvancedColor);
    [DllImport("mscms.dll", CharSet = CharSet.Unicode)] static extern int ColorProfileSetDisplayDefaultAssociation(int scope, string profileName, int type, int subType, LUID adapter, uint sourceId);
    [DllImport("mscms.dll", CharSet = CharSet.Unicode)] static extern int ColorProfileGetDisplayList(int scope, LUID adapter, uint sourceId, out IntPtr list, out uint count);
    [DllImport("mscms.dll", CharSet = CharSet.Unicode)] static extern int ColorProfileGetDisplayDefault(int scope, LUID adapter, uint sourceId, int type, int subType, out IntPtr name);
    [DllImport("mscms.dll")] static extern int ColorProfileGetDisplayUserScope(LUID adapter, uint sourceId, out int scope);
    [DllImport("mscms.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool InstallColorProfileW(string? machine, string path);
    [DllImport("mscms.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool UninstallColorProfileW(string? machine, string name, bool delete);
    [DllImport("mscms.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetColorDirectoryW(string? machine, StringBuilder buf, ref uint size);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);

    static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"{what} : 0x{hr:X8}", hr);
    }

    public static string ColorDirectory
    {
        get
        {
            uint size = 520;
            var sb = new StringBuilder((int)size);
            if (!GetColorDirectoryW(null, sb, ref size)) return Path.Combine(Environment.SystemDirectory, @"spool\drivers\color");
            return sb.ToString();
        }
    }

    public static ProfileScope GetUserScope(DisplayInfo d)
    {
        Check(ColorProfileGetDisplayUserScope(d.AdapterId, d.SourceId, out var s), "ColorProfileGetDisplayUserScope");
        return (ProfileScope)s;
    }

    public static List<string> GetList(DisplayInfo d, ProfileScope scope)
    {
        Check(ColorProfileGetDisplayList((int)scope, d.AdapterId, d.SourceId, out var p, out var n), "ColorProfileGetDisplayList");
        var r = new List<string>();
        if (p == IntPtr.Zero) return r;
        try
        {
            for (int i = 0; i < n; i++) r.Add(Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, i * IntPtr.Size)) ?? "");
        }
        finally { LocalFree(p); }
        return r;
    }

    /// <summary>Profil par défaut (SDR = liste standard, advanced = liste couleur avancée/HDR). Null si aucun.</summary>
    public static string? GetDefault(DisplayInfo d, ProfileScope scope, bool advanced)
    {
        int hr = ColorProfileGetDisplayDefault((int)scope, d.AdapterId, d.SourceId, CPT_ICC,
            advanced ? CPST_EXTENDED_DISPLAY_COLOR_MODE : CPST_STANDARD_DISPLAY_COLOR_MODE, out var p);
        if (hr < 0 || p == IntPtr.Zero) return null;
        try { var s = Marshal.PtrToStringUni(p); return string.IsNullOrEmpty(s) ? null : s; }
        finally { LocalFree(p); }
    }

    public static void Associate(DisplayInfo d, ProfileScope scope, string profileName, bool advanced, bool setDefault) =>
        Check(ColorProfileAddDisplayAssociation((int)scope, profileName, d.AdapterId, d.SourceId, setDefault, advanced), $"Association {profileName}");

    public static void Dissociate(DisplayInfo d, ProfileScope scope, string profileName, bool advanced) =>
        Check(ColorProfileRemoveDisplayAssociation((int)scope, profileName, d.AdapterId, d.SourceId, advanced), $"Dissociation {profileName}");

    public static void SetDefault(DisplayInfo d, ProfileScope scope, string profileName, bool advanced) =>
        Check(ColorProfileSetDisplayDefaultAssociation((int)scope, profileName, CPT_ICC,
            advanced ? CPST_EXTENDED_DISPLAY_COLOR_MODE : CPST_STANDARD_DISPLAY_COLOR_MODE, d.AdapterId, d.SourceId), $"Profil par défaut {profileName}");

    /// <summary>Copie le profil dans le dossier couleur de Windows (remplace une version précédente du même nom).</summary>
    public static string Install(string iccPath)
    {
        var dest = Path.Combine(ColorDirectory, Path.GetFileName(iccPath));
        if (File.Exists(dest))
        {
            // Mise à jour d'un profil déjà installé : copie directe (l'API refuse d'écraser).
            File.Copy(iccPath, dest, overwrite: true);
            return dest;
        }
        if (!InstallColorProfileW(null, iccPath))
            throw new COMException($"InstallColorProfile {Path.GetFileName(iccPath)} : erreur {Marshal.GetLastWin32Error()}");
        return dest;
    }

    public static bool IsInstalled(string fileName) => File.Exists(Path.Combine(ColorDirectory, fileName));

    public static void Uninstall(string fileName)
    {
        if (!UninstallColorProfileW(null, fileName, true))
            throw new COMException($"UninstallColorProfile {fileName} : erreur {Marshal.GetLastWin32Error()}");
    }
}
