using LutSwitch.Core.Localization;
using System.Runtime.InteropServices;

namespace LutSwitch.Core.Nvidia;

/// <summary>État du tramage : Default = choix du pilote (souvent désactivé en RGB plage complète), Enabled/Disabled = forcé.</summary>
public enum DitherState { Default = 0, Enabled = 1, Disabled = 2 }
/// <summary>Profondeur de tramage : doit correspondre à la sortie (8 ou 10 bits).</summary>
public enum DitherBits { Bits6 = 0, Bits8 = 1, Bits10 = 2 }
public enum DitherMode { SpatialDynamic = 0, SpatialStatic = 1, SpatialDynamic2x2 = 2, SpatialStatic2x2 = 3, Temporal = 4 }

public readonly record struct DitherInfo(DitherState State, DitherBits Bits, DitherMode Mode, uint BitsCaps, uint ModeCaps)
{
    public bool Supports(DitherBits b) => ((BitsCaps >> (int)b) & 1) == 1;
    public bool Supports(DitherMode m) => ((ModeCaps >> (int)m) & 1) == 1;
    public static int BitCount(DitherBits b) => 6 + 2 * (int)b;

    public override string ToString()
    {
        if (State == DitherState.Disabled) return Loc.Pick("désactivé (forcé)", "disabled (forced)");
        if (State == DitherState.Default && Bits == 0 && Mode == 0) return Loc.Pick("désactivé (défaut du pilote)", "disabled (driver default)");
        return $"{BitCount(Bits)} bits {Mode} ({(State == DitherState.Default ? Loc.Pick("défaut du pilote", "driver default") : Loc.Pick("forcé", "forced"))})";
    }

    /// <summary>« on », « off », « default » → état.</summary>
    public static DitherState ParseState(string s) => s.Trim().ToLowerInvariant() switch
    {
        "on" or "enabled" or "oui" or "1" => DitherState.Enabled,
        "off" or "disabled" or "non" or "2" => DitherState.Disabled,
        "default" or "auto" or "defaut" or "défaut" or "0" => DitherState.Default,
        _ => throw new ArgumentException($"état de tramage inconnu : {s} (on, off, default)"),
    };

    public static DitherBits ParseBits(int bits) => bits switch
    {
        6 => DitherBits.Bits6, 8 => DitherBits.Bits8, 10 => DitherBits.Bits10,
        _ => throw new ArgumentException($"profondeur de tramage : 6, 8 ou 10 (pas {bits})"),
    };

    public static DitherMode ParseMode(string s) =>
        Enum.TryParse<DitherMode>(s.Replace("-", "").Replace("_", ""), true, out var m) ? m
        : throw new ArgumentException($"mode de tramage inconnu : {s} ({string.Join(", ", Enum.GetNames<DitherMode>())})");
}

/// <summary>
/// Tramage (dithering) de la sortie NVIDIA, fonctions NVAPI non documentées reprises de novideo_srgb (Novideo.cs) :
/// lecture par displayId, réglage par (gpuId, outputId). Sans tramage, une correction GPU en RGB plage complète fait du banding.
/// </summary>
public static class NvDither
{
    const uint ID_GPU_GetDitherControl = 0x932AC8FB;
    const uint ID_GPU_SetDitherControl = 0xDF0DFCDD;
    const uint ID_SYS_GetGpuAndOutputIdFromDisplayId = 0x112BA1A5;
    const uint ID_GetGPUIDfromPhysicalGPU = 0x6533EA3E;
    const uint DitherVersion = 0x10018;   // structure de 24 octets, version 1

    [StructLayout(LayoutKind.Sequential)]
    struct Dither { public uint version; public int state, bits, mode; public uint bitsCaps, modeCaps; }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int GetFn(uint displayId, ref Dither d);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int SetFn(uint gpuId, uint outputId, int state, int bits, int mode);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int GpuOutputFn(uint displayId, out IntPtr physicalGpu, out uint outputId);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int GpuIdFn(IntPtr physicalGpu, out uint gpuId);

    public static DitherInfo Get(uint displayId)
    {
        var d = new Dither { version = DitherVersion };
        int st = NvApi.Function<GetFn>(ID_GPU_GetDitherControl)(displayId, ref d);
        if (st != 0) throw new NvApiException("NvAPI_GPU_GetDitherControl", st);
        return new DitherInfo((DitherState)d.state, (DitherBits)d.bits, (DitherMode)d.mode, d.bitsCaps, d.modeCaps);
    }

    /// <summary>GPU et sortie (masque d'un bit) de l'écran, nécessaires au réglage.</summary>
    public static (uint GpuId, uint OutputId) Output(uint displayId)
    {
        int st = NvApi.Function<GpuOutputFn>(ID_SYS_GetGpuAndOutputIdFromDisplayId)(displayId, out var gpu, out var output);
        if (st != 0) throw new NvApiException("NvAPI_SYS_GetGpuAndOutputIdFromDisplayId", st);
        st = NvApi.Function<GpuIdFn>(ID_GetGPUIDfromPhysicalGPU)(gpu, out var gpuId);
        if (st != 0) throw new NvApiException("NvAPI_GetGPUIDfromPhysicalGPU", st);
        return (gpuId, output);
    }

    /// <summary>⚠ Matériel : règle le tramage de la sortie puis le relit. Renvoie l'état relu.</summary>
    public static DitherInfo Set(uint displayId, DitherState state, DitherBits bits, DitherMode mode)
    {
        var (gpuId, outputId) = Output(displayId);
        int st = NvApi.Function<SetFn>(ID_GPU_SetDitherControl)(gpuId, outputId, (int)state, (int)bits, (int)mode);
        if (st != 0) throw new NvApiException("NvAPI_GPU_SetDitherControl", st);
        return Get(displayId);
    }

    /// <summary>Le réglage demandé est-il celui relu ? (en « défaut du pilote », bits/mode ne sont pas comparés)</summary>
    public static bool Matches(DitherInfo now, DitherState state, DitherBits bits, DitherMode mode) =>
        now.State == state && (state != DitherState.Enabled || (now.Bits == bits && now.Mode == mode));
}
