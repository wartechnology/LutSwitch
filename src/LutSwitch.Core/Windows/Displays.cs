using System.Runtime.InteropServices;

namespace LutSwitch.Core.Windows;

[StructLayout(LayoutKind.Sequential)]
public struct LUID
{
    public uint LowPart;
    public int HighPart;
    public override string ToString() => $"{HighPart:X8}{LowPart:X8}";
}

public enum ColorMode { Unknown = -1, Sdr = 0, Wcg = 1, Hdr = 2 }

/// <summary>Écran actif tel que vu par QueryDisplayConfig.</summary>
public sealed record DisplayInfo(LUID AdapterId, uint SourceId, uint TargetId, string FriendlyName, string DevicePath, string GdiName)
{
    public string Key => $"{FriendlyName} [{DevicePath}]";
}

public sealed record AdvancedColorState(bool HdrSupported, bool HdrEnabled, bool WcgEnabled, ColorMode Mode, uint RawValue)
{
    /// <summary>Profondeur de la sortie vers l'écran (bits par canal, 0 = inconnue).</summary>
    public int BitsPerChannel { get; init; }
}

public static class Displays
{
    const uint QDC_ONLY_ACTIVE_PATHS = 2;
    const uint GET_SOURCE_NAME = 1, GET_TARGET_NAME = 2, GET_ADVANCED_COLOR_INFO = 9, SET_ADVANCED_COLOR_STATE = 10, GET_ADVANCED_COLOR_INFO_2 = 15;

    [StructLayout(LayoutKind.Sequential)] struct RATIONAL { public uint Num, Den; }
    [StructLayout(LayoutKind.Sequential)] struct PATH_SOURCE_INFO { public LUID adapterId; public uint id, modeInfoIdx, statusFlags; }
    [StructLayout(LayoutKind.Sequential)]
    struct PATH_TARGET_INFO
    {
        public LUID adapterId; public uint id, modeInfoIdx, outputTechnology, rotation, scaling;
        public RATIONAL refreshRate; public uint scanLineOrdering; public int targetAvailable; public uint statusFlags;
    }
    [StructLayout(LayoutKind.Sequential)] struct PATH_INFO { public PATH_SOURCE_INFO source; public PATH_TARGET_INFO target; public uint flags; }
    [StructLayout(LayoutKind.Sequential, Size = 64)] struct MODE_INFO { public uint infoType, id; public LUID adapterId; }
    [StructLayout(LayoutKind.Sequential)] struct HEADER { public uint type, size; public LUID adapterId; public uint id; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct TARGET_NAME
    {
        public HEADER header; public uint flags, outputTechnology; public ushort edidManufactureId, edidProductCodeId; public uint connectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string monitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string monitorDevicePath;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SOURCE_NAME { public HEADER header; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string viewGdiDeviceName; }
    [StructLayout(LayoutKind.Sequential)] struct SET_ADV_COLOR { public HEADER header; public uint value; }
    [StructLayout(LayoutKind.Sequential)] struct ADV_COLOR { public HEADER header; public uint value, colorEncoding, bitsPerColorChannel; }
    [StructLayout(LayoutKind.Sequential)] struct ADV_COLOR_2 { public HEADER header; public uint value, colorEncoding, bitsPerColorChannel, activeColorMode; }

    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPath, out uint numMode);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint numPath, [Out] PATH_INFO[] paths, ref uint numMode, [Out] MODE_INFO[] modes, IntPtr topology);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref TARGET_NAME req);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref SOURCE_NAME req);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref ADV_COLOR req);
    [DllImport("user32.dll")] static extern int DisplayConfigSetDeviceInfo(ref SET_ADV_COLOR req);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref ADV_COLOR_2 req);

    public static List<DisplayInfo> GetActive()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out var np, out var nm) != 0) break;
            var paths = new PATH_INFO[np];
            var modes = new MODE_INFO[nm];
            int rc = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero);
            if (rc == 122) continue; // ERROR_INSUFFICIENT_BUFFER : la config a changé entre-temps
            if (rc != 0) throw new InvalidOperationException($"QueryDisplayConfig : erreur {rc}");
            var list = new List<DisplayInfo>();
            for (int i = 0; i < np; i++)
            {
                var p = paths[i];
                var req = new TARGET_NAME
                {
                    header = new HEADER { type = GET_TARGET_NAME, size = (uint)Marshal.SizeOf<TARGET_NAME>(), adapterId = p.target.adapterId, id = p.target.id },
                    monitorFriendlyDeviceName = "", monitorDevicePath = "",
                };
                string name = "", path = "";
                if (DisplayConfigGetDeviceInfo(ref req) == 0) { name = req.monitorFriendlyDeviceName; path = req.monitorDevicePath; }
                var src = new SOURCE_NAME
                {
                    header = new HEADER { type = GET_SOURCE_NAME, size = (uint)Marshal.SizeOf<SOURCE_NAME>(), adapterId = p.source.adapterId, id = p.source.id },
                    viewGdiDeviceName = "",
                };
                string gdi = DisplayConfigGetDeviceInfo(ref src) == 0 ? src.viewGdiDeviceName : "";
                list.Add(new DisplayInfo(p.target.adapterId, p.source.id, p.target.id, name, path, gdi));
            }
            return list;
        }
        throw new InvalidOperationException("QueryDisplayConfig : échec");
    }

    /// <summary>Premier écran actif dont le nom ou le chemin contient <paramref name="match"/>.</summary>
    public static DisplayInfo? Find(string match) =>
        GetActive().FirstOrDefault(d => d.FriendlyName.Contains(match, StringComparison.OrdinalIgnoreCase)
                                     || d.DevicePath.Contains(match, StringComparison.OrdinalIgnoreCase));

    public static AdvancedColorState GetColorState(DisplayInfo d)
    {
        var r2 = new ADV_COLOR_2 { header = new HEADER { type = GET_ADVANCED_COLOR_INFO_2, size = (uint)Marshal.SizeOf<ADV_COLOR_2>(), adapterId = d.AdapterId, id = d.TargetId } };
        if (DisplayConfigGetDeviceInfo(ref r2) == 0)
        {
            var v = r2.value;
            return new((v & 0x10) != 0, (v & 0x20) != 0, (v & 0x80) != 0,
                r2.activeColorMode <= 2 ? (ColorMode)r2.activeColorMode : ColorMode.Unknown, v) { BitsPerChannel = (int)r2.bitsPerColorChannel };
        }
        // Avant Windows 11 24H2
        var r = new ADV_COLOR { header = new HEADER { type = GET_ADVANCED_COLOR_INFO, size = (uint)Marshal.SizeOf<ADV_COLOR>(), adapterId = d.AdapterId, id = d.TargetId } };
        if (DisplayConfigGetDeviceInfo(ref r) == 0)
        {
            bool enabled = (r.value & 2) != 0;
            return new((r.value & 1) != 0, enabled, false, enabled ? ColorMode.Hdr : ColorMode.Sdr, r.value) { BitsPerChannel = (int)r.bitsPerColorChannel };
        }
        return new(false, false, false, ColorMode.Unknown, 0);
    }

    /// <summary>
    /// Active/désactive la couleur avancée (API documentée DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE) :
    /// sur un écran HDR, true = HDR Windows ; false = SDR sans HDR ni ACM.
    /// </summary>
    public static void SetAdvancedColor(DisplayInfo d, bool enable)
    {
        var req = new SET_ADV_COLOR
        {
            header = new HEADER { type = SET_ADVANCED_COLOR_STATE, size = (uint)Marshal.SizeOf<SET_ADV_COLOR>(), adapterId = d.AdapterId, id = d.TargetId },
            value = enable ? 1u : 0u,
        };
        int rc = DisplayConfigSetDeviceInfo(ref req);
        if (rc != 0) throw new InvalidOperationException($"DisplayConfigSetDeviceInfo(couleur avancée = {enable}) : erreur {rc}");
    }

    /// <summary>Coin haut-gauche de l'écran sur le bureau (clé des LUT dans le moteur DWM, comme colordwm). Lecture seule.</summary>
    public static (int Left, int Top)? GetPosition(DisplayInfo d)
    {
        var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        if (!EnumDisplaySettingsEx(d.GdiName, -1 /*ENUM_CURRENT_SETTINGS*/, ref dm, 0)) return null;
        return (dm.dmPositionX, dm.dmPositionY);
    }

    /// <summary>Rectangle de l'écran sur le bureau, en pixels physiques (mode courant). Lecture seule.</summary>
    public static (int Left, int Top, int Width, int Height)? GetBounds(string gdiName)
    {
        var dm = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
        if (!EnumDisplaySettingsEx(gdiName, -1, ref dm, 0)) return null;
        return (dm.dmPositionX, dm.dmPositionY, (int)dm.dmPelsWidth, (int)dm.dmPelsHeight);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplaySettingsEx(string deviceName, int modeNum, ref DEVMODE devMode, uint flags);
}