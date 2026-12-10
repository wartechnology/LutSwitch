using System.Runtime.InteropServices;
using LutSwitch.Core.Windows;

namespace LutSwitch.Core.Nvidia;

/// <summary>
/// Contournement repris de msovideo_srgb (DXGISwapChainManager.DisableFlipOptimizationForMoment) : une fenêtre
/// invisible 1×1 avec une swapchain DXGI flip sur l'écran force DWM à composer cet écran un instant.
/// Depuis les pilotes R616, NvAPI_GPU_SetColorSpaceConversion renvoie -104 en SDR quand l'écran est en
/// « flip optimisé » (MPO / independent flip) ; on programme le pipeline pendant que la fenêtre est présente.
/// </summary>
public sealed class FlipNudge : IDisposable
{
    IntPtr _hwnd;
    IDXGISwapChain? _swap;
    object? _device, _context;

    public static FlipNudge? Create(DisplayInfo d)
    {
        try
        {
            var n = new FlipNudge();
            return n.Init(d) ? n : null;
        }
        catch { return null; }
    }

    bool Init(DisplayInfo d)
    {
        var adapter = FindAdapter(d.AdapterId);
        if (adapter == null) return false;
        try
        {
            if (!FindOutputRect(adapter, d.GdiName, out var rc)) return false;
            _hwnd = CreateWindowEx(WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                "STATIC", "LutSwitch", WS_POPUP, rc.left, rc.top, 1, 1, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) return false;
            SetLayeredWindowAttributes(_hwnd, 0, 0, LWA_ALPHA);
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);

            var desc = new DXGI_SWAP_CHAIN_DESC
            {
                BufferCount = 2,
                BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT,
                OutputWindow = _hwnd,
                BufferDesc = new DXGI_MODE_DESC { Width = 1, Height = 1, Format = DXGI_FORMAT_R8G8B8A8_UNORM },
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Windowed = true,
                SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD,
            };
            int hr = D3D11CreateDeviceAndSwapChain(adapter, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, 7, ref desc,
                out var swap, out var dev, out _, out var ctx);
            _device = dev; _context = ctx;
            if (hr != 0 || swap == null) return true; // la fenêtre seule peut suffire
            _swap = swap;
            Present();
            return true;
        }
        finally { Marshal.ReleaseComObject(adapter); }
    }

    public void Present()
    {
        try { _swap?.Present(0, 0); } catch { }
    }

    public void Dispose()
    {
        Present();
        if (_swap != null) { Marshal.ReleaseComObject(_swap); _swap = null; }
        if (_context != null) { Marshal.ReleaseComObject(_context); _context = null; }
        if (_device != null) { Marshal.ReleaseComObject(_device); _device = null; }
        if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
    }

    static IDXGIAdapter1? FindAdapter(LUID luid)
    {
        var g = typeof(IDXGIFactory1).GUID;
        if (CreateDXGIFactory1(ref g, out var factory) != 0 || factory == null) return null;
        try
        {
            for (uint i = 0; factory.EnumAdapters1(i, out var a) == 0; i++)
            {
                a.GetDesc1(out var desc);
                if (desc.AdapterLuid.LowPart == luid.LowPart && desc.AdapterLuid.HighPart == luid.HighPart) return a;
                Marshal.ReleaseComObject(a);
            }
        }
        finally { Marshal.ReleaseComObject(factory); }
        return null;
    }

    static bool FindOutputRect(IDXGIAdapter1 adapter, string gdiName, out RECT rc)
    {
        rc = default;
        for (uint i = 0; adapter.EnumOutputs(i, out var o) == 0; i++)
        {
            try
            {
                if (o.GetDesc(out var desc) == 0 && string.Equals(desc.DeviceName, gdiName, StringComparison.OrdinalIgnoreCase))
                {
                    rc = desc.DesktopCoordinates;
                    return true;
                }
            }
            finally { Marshal.ReleaseComObject(o); }
        }
        return false;
    }

    // ── interop ──
    const uint WS_POPUP = 0x80000000;
    const uint WS_EX_LAYERED = 0x00080000, WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    const int SW_SHOWNOACTIVATE = 4;
    const uint LWA_ALPHA = 2;
    const uint DXGI_USAGE_RENDER_TARGET_OUTPUT = 0x20, DXGI_FORMAT_R8G8B8A8_UNORM = 28, DXGI_SWAP_EFFECT_FLIP_DISCARD = 4;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowEx(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);
    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IDXGIFactory1 factory);
    [DllImport("d3d11.dll", ExactSpelling = true)]
    static extern int D3D11CreateDeviceAndSwapChain([MarshalAs(UnmanagedType.Interface)] IDXGIAdapter1 adapter, uint driverType, IntPtr software, uint flags,
        IntPtr levels, uint nLevels, uint sdk, ref DXGI_SWAP_CHAIN_DESC desc,
        [MarshalAs(UnmanagedType.Interface)] out IDXGISwapChain swap, [MarshalAs(UnmanagedType.IUnknown)] out object device, out uint level,
        [MarshalAs(UnmanagedType.IUnknown)] out object context);

    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int left, top, right, bottom; }
    [StructLayout(LayoutKind.Sequential)] struct DXGI_RATIONAL { public int Num, Den; }
    [StructLayout(LayoutKind.Sequential)] struct DXGI_MODE_DESC { public uint Width, Height; public DXGI_RATIONAL RefreshRate; public uint Format, ScanlineOrdering, Scaling; }
    [StructLayout(LayoutKind.Sequential)] struct DXGI_SAMPLE_DESC { public int Count, Quality; }
    [StructLayout(LayoutKind.Sequential)]
    struct DXGI_SWAP_CHAIN_DESC
    {
        public DXGI_MODE_DESC BufferDesc; public DXGI_SAMPLE_DESC SampleDesc; public uint BufferUsage, BufferCount;
        public IntPtr OutputWindow; [MarshalAs(UnmanagedType.Bool)] public bool Windowed; public uint SwapEffect, Flags;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint VendorId, DeviceId, SubSysId, Revision; public UIntPtr Dedicated, DedicatedSys, Shared; public LUID AdapterLuid; public uint Flags;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DXGI_OUTPUT_DESC
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public RECT DesktopCoordinates; [MarshalAs(UnmanagedType.Bool)] public bool AttachedToDesktop; public uint Rotation; public IntPtr Monitor;
    }

    [ComImport, Guid("770aae78-f26f-4dba-a829-253c83d1b387"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDXGIFactory1
    {
        [PreserveSig] int SetPrivateData(); [PreserveSig] int SetPrivateDataInterface(); [PreserveSig] int GetPrivateData(); [PreserveSig] int GetParent();
        [PreserveSig] int EnumAdapters(); [PreserveSig] int MakeWindowAssociation(); [PreserveSig] int GetWindowAssociation();
        [PreserveSig] int CreateSwapChain(); [PreserveSig] int CreateSoftwareAdapter();
        [PreserveSig] int EnumAdapters1(uint i, [MarshalAs(UnmanagedType.Interface)] out IDXGIAdapter1 a);
    }
    [ComImport, Guid("29038f61-3839-4626-91fd-086879011a05"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDXGIAdapter1
    {
        [PreserveSig] int SetPrivateData(); [PreserveSig] int SetPrivateDataInterface(); [PreserveSig] int GetPrivateData(); [PreserveSig] int GetParent();
        [PreserveSig] int EnumOutputs(uint i, [MarshalAs(UnmanagedType.Interface)] out IDXGIOutput o);
        [PreserveSig] int GetDesc(); [PreserveSig] int CheckInterfaceSupport();
        [PreserveSig] int GetDesc1(out DXGI_ADAPTER_DESC1 desc);
    }
    [ComImport, Guid("ae02eedb-c735-4690-8d52-5a8dc20213aa"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDXGIOutput
    {
        [PreserveSig] int SetPrivateData(); [PreserveSig] int SetPrivateDataInterface(); [PreserveSig] int GetPrivateData(); [PreserveSig] int GetParent();
        [PreserveSig] int GetDesc(out DXGI_OUTPUT_DESC desc);
    }
    [ComImport, Guid("310d36a0-d2e7-4c0a-aa04-6a9d23b8886a"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDXGISwapChain
    {
        [PreserveSig] int SetPrivateData(); [PreserveSig] int SetPrivateDataInterface(); [PreserveSig] int GetPrivateData(); [PreserveSig] int GetParent();
        [PreserveSig] int GetDevice();
        [PreserveSig] int Present(uint sync, uint flags);
    }
}
