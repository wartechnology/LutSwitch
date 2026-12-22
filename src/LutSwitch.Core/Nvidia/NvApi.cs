using LutSwitch.Core.Localization;
using System.Runtime.InteropServices;
using System.Text;

namespace LutSwitch.Core.Nvidia;

/// <summary>
/// Pipeline matériel de conversion couleur NVIDIA (fonctions NVAPI non documentées), même logique que
/// novideo_srgb (github.com/ledoge/novideo_srgb, Novideo.cs) :
///   degamma (LUT 1024 × RGB, entrée signal → linéaire) → matrice 3x3 → regamma (LUT 1024 × RGB, linéaire → signal écran).
/// Appliqué par l'étage d'affichage du GPU, après la composition : aucun passage par DWM, aucun coût en jeu.
/// Le pilote refuse tout réglage quand le HDR Windows est actif (erreur -104).
/// </summary>
public static class NvApi
{
    public const int LutSize = 1024;

    const uint ID_Initialize = 0x0150E828;
    const uint ID_GetErrorMessage = 0x6C2D048C;
    const uint ID_DISP_GetDisplayIdByDisplayName = 0xAE457190;
    const uint ID_GPU_GetColorSpaceConversion = 0x8159E87A;
    const uint ID_GPU_SetColorSpaceConversion = 0x0FCABD23A;

    const uint CscVersion1 = 0x1007C, CscVersion2 = 0x200A0;
    const int BufferBytes = 0x6000;              // 2 × 1024 × 3 floats
    const int RegammaOffsetFloats = 0x3000 / 4;  // la regamma commence à l'octet 0x3000

    /// <summary>Structure NVAPI (V1 = 0x7C octets, V2 = 0xA0 octets avec les pointeurs de LUT).</summary>
    [StructLayout(LayoutKind.Sequential)]
    unsafe struct Csc
    {
        public uint version;
        public uint contentColorSpace;   // transformations intégrées de contenu, défaut 2
        public uint monitorColorSpace;   // 0 = conversion désactivée (état neutre du pilote)
        public uint unknown1;
        public uint unknown2;
        public uint useMatrix1;
        public fixed float matrix1[12];  // 3x4, ligne par ligne (4e colonne = offset)
        public uint useMatrix2;
        public fixed float matrix2[12];
        public float* degamma;
        public float* regamma;
        public float* buffer;
        public int bufferSize;
    }

    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    static extern IntPtr QueryInterface(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int InitializeFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int GetErrorMessageFn(int status, [Out] byte[] text);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int GetDisplayIdByNameFn([MarshalAs(UnmanagedType.LPStr)] string name, out uint displayId);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int CscFn(uint displayId, ref Csc csc);

    static readonly object Lock = new();
    static bool _ready;
    static GetErrorMessageFn? _errMsg;
    static GetDisplayIdByNameFn? _displayIdByName;
    static CscFn? _getCsc, _setCsc;

    static T Fn<T>(uint id) where T : Delegate
    {
        var p = QueryInterface(id);
        if (p == IntPtr.Zero) throw new NvApiException(Loc.Pick($"fonction NVAPI 0x{id:X8} indisponible dans ce pilote", $"NVAPI function 0x{id:X8} not available in this driver"), 0);
        return Marshal.GetDelegateForFunctionPointer<T>(p);
    }

    static void Init()
    {
        lock (Lock)
        {
            if (_ready) return;
            try { _ = QueryInterface(ID_Initialize); }
            catch (DllNotFoundException) { throw new NvApiException(Loc.Pick("nvapi64.dll introuvable (pas de pilote NVIDIA ?)", "nvapi64.dll not found (no NVIDIA driver?)"), 0); }
            int st = Fn<InitializeFn>(ID_Initialize)();
            if (st != 0) throw new NvApiException("NvAPI_Initialize", st);
            _errMsg = Fn<GetErrorMessageFn>(ID_GetErrorMessage);
            _displayIdByName = Fn<GetDisplayIdByNameFn>(ID_DISP_GetDisplayIdByDisplayName);
            _getCsc = Fn<CscFn>(ID_GPU_GetColorSpaceConversion);
            _setCsc = Fn<CscFn>(ID_GPU_SetColorSpaceConversion);
            _ready = true;
        }
    }

    internal static void EnsureInit() => Init();
    internal static T Function<T>(uint id) where T : Delegate { Init(); return Fn<T>(id); }

    public static bool IsAvailable
    {
        get { try { Init(); return true; } catch { return false; } }
    }

    internal static string ErrorText(int status)
    {
        try
        {
            if (_errMsg == null) return "";
            var buf = new byte[64];
            return _errMsg(status, buf) == 0 ? Encoding.ASCII.GetString(buf).TrimEnd('\0') : "";
        }
        catch { return ""; }
    }

    /// <summary>displayId NVAPI à partir du nom GDI de la source (ex. \\.\DISPLAY2).</summary>
    public static uint DisplayIdFromGdiName(string gdiName)
    {
        Init();
        int st = _displayIdByName!(gdiName, out var id);
        if (st != 0) throw new NvApiException($"NvAPI_DISP_GetDisplayIdByDisplayName({gdiName})", st);
        return id;
    }

    /// <summary>État actuel (partie V1 : espaces et matrices ; le pilote ne relit pas les LUT).</summary>
    public static unsafe CscState Get(uint displayId)
    {
        Init();
        var csc = new Csc { version = CscVersion1 };
        int st = _getCsc!(displayId, ref csc);
        if (st != 0) throw new NvApiException("NvAPI_GPU_GetColorSpaceConversion", st);
        float[]? m1 = null, m2 = null;
        if (csc.useMatrix1 == 1) { m1 = new float[12]; for (int i = 0; i < 12; i++) m1[i] = csc.matrix1[i]; }
        if (csc.useMatrix2 == 1) { m2 = new float[12]; for (int i = 0; i < 12; i++) m2[i] = csc.matrix2[i]; }
        return new CscState(csc.contentColorSpace, csc.monitorColorSpace, m1, m2);
    }

    /// <summary>
    /// Programme degamma → matrice → regamma (comme novideo_srgb avec « Calibrate gamma »).
    /// degamma/regamma : [canal][1024], matrix : 3x3 ligne par ligne, linéaire cible → linéaire écran.
    /// </summary>
    public static void SetCalibration(uint displayId, float[][] degamma, float[] matrix3x3, float[][] regamma)
    {
        if (matrix3x3.Length != 9) throw new ArgumentException("dimensions");
        var m = new float[12];
        for (int r = 0; r < 3; r++) for (int c = 0; c < 3; c++) m[r * 4 + c] = matrix3x3[r * 3 + c];
        SetBase(displayId, degamma, m, regamma);
    }

    /// <summary>
    /// Base GPU complète (.nvbase) : degamma par canal [3][1024], matrice 3×4 ligne par ligne (4e colonne = offset),
    /// regamma par canal [3][1024]. Même chemin NVAPI V2 que novideo_srgb « valentin-base » (SetCustomBase).
    /// </summary>
    public static unsafe void SetBase(uint displayId, float[][] degamma, float[] matrix3x4, float[][] regamma)
    {
        Init();
        if (degamma.Length != 3 || regamma.Length != 3 || matrix3x4.Length != 12
            || degamma.Any(c => c.Length != LutSize) || regamma.Any(c => c.Length != LutSize))
            throw new ArgumentException("dimensions");
        var buf = new float[2 * LutSize * 3];
        for (int i = 0; i < LutSize; i++)
            for (int c = 0; c < 3; c++)
            {
                buf[i * 3 + c] = degamma[c][i];
                buf[RegammaOffsetFloats + i * 3 + c] = regamma[c][i];
            }
        fixed (float* p = buf)
        {
            var csc = new Csc
            {
                version = CscVersion2,
                contentColorSpace = 2,
                monitorColorSpace = 2,
                useMatrix1 = 1,
                degamma = p,
                regamma = p + RegammaOffsetFloats,
                buffer = p,
                bufferSize = BufferBytes,
            };
            for (int i = 0; i < 12; i++)
                csc.matrix1[i] = matrix3x4[i];
            int st = _setCsc!(displayId, ref csc);
            if (st != 0) throw new NvApiException("NvAPI_GPU_SetColorSpaceConversion", st);
        }
    }

    /// <summary>Remise à neutre : conversion désactivée, état par défaut du pilote (DisableColorSpaceConversion de novideo_srgb).</summary>
    public static void Disable(uint displayId)
    {
        Init();
        var csc = new Csc { version = CscVersion1, contentColorSpace = 2 };
        int st = _setCsc!(displayId, ref csc);
        if (st != 0) throw new NvApiException("NvAPI_GPU_SetColorSpaceConversion (neutre)", st);
    }
}

public sealed record CscState(uint ContentColorSpace, uint MonitorColorSpace, float[]? Matrix1, float[]? Matrix2)
{
    /// <summary>Même règle que novideo_srgb : 0 = désactivé ; 12/12 sans matrice = sortie HDR neutre.</summary>
    public bool IsActive => MonitorColorSpace switch
    {
        0 => false,
        12 when ContentColorSpace == 12 && Matrix1 == null && Matrix2 == null => false,
        _ => true,
    };

    public override string ToString() =>
        $"content {ContentColorSpace}, monitor {MonitorColorSpace}, matrice1 {(Matrix1 == null ? "non" : "oui")}, matrice2 {(Matrix2 == null ? "non" : "oui")}"
        + (IsActive ? " → conversion ACTIVE" : " → neutre");
}

public sealed class NvApiException : Exception
{
    public int Status { get; }
    public NvApiException(string what, int status)
        : base(status == 0 ? what : $"{what} : erreur NVAPI {status}{Describe(status)}") => Status = status;

    static string Describe(int status)
    {
        var t = NvApi.ErrorText(status);
        if (status == -104) t += Loc.Pick(" (le pilote refuse la conversion : HDR Windows actif, ou écran pris en plein écran / flip direct par une autre fenêtre)", " (the driver refuses the conversion: Windows HDR on, or display taken full screen / direct flip by another window)");
        return string.IsNullOrEmpty(t) ? "" : $" ({t})";
    }
}
