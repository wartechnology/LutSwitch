using LutSwitch.Core.Localization;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using LutSwitch.Core.Color;
using LutSwitch.Core.Measure;

namespace LutSwitch.Core.Patterns;

/// <summary>
/// Générateur de mires plein écran : fenêtre popup sans bordure sur l'écran choisi + swapchain DXGI « flip »
/// au format <b>R10G10B10A2</b> (10 bits) ou R8G8B8A8. Les pixels sont écrits tels quels dans le back buffer
/// (UpdateSubresource) : aucun shader, aucune conversion, le code envoyé est exactement celui de la mire.
/// Un thread dédié possède la fenêtre et pompe ses messages.
/// <para>N'altère rien du système : la fenêtre disparaît à <see cref="Dispose"/>.</para>
/// </summary>
public sealed class PatternWindow : IPatternDisplay, IDisposable
{
    readonly BlockingCollection<Action> _queue = new();
    readonly Thread _thread;
    readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly int _x, _y, _w, _h;
    readonly PatternSettings _s;
    IntPtr _hwnd, _device, _context, _swap;
    uint[]? _pixels;
    volatile bool _stop;

    public int Width => _w;
    public int Height => _h;
    public PatternSettings Settings => _s;
    public Patch? Current { get; private set; }
    public double CurrentBackground { get; private set; }

    PatternWindow(int x, int y, int w, int h, PatternSettings s)
    {
        (_x, _y, _w, _h, _s) = (x, y, w, h, s);
        _thread = new Thread(Run) { IsBackground = true, Name = "LutSwitch mires" };
        _thread.SetApartmentState(ApartmentState.STA);
    }

    /// <summary>Ouvre la fenêtre de mires sur l'écran GDI donné (\\.\DISPLAYn).</summary>
    public static async Task<PatternWindow> OpenAsync(string gdiName, PatternSettings? settings = null)
    {
        var b = Windows.Displays.GetBounds(gdiName) ?? throw new InvalidOperationException(Loc.Pick($"écran {gdiName} introuvable", $"display {gdiName} not found"));
        var w = new PatternWindow(b.Left, b.Top, b.Width, b.Height, settings ?? new PatternSettings());
        w._thread.Start();
        await w._ready.Task;
        return w;
    }

    public Task ShowAsync(Patch p, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Add(() =>
        {
            try { Draw(p); tcs.SetResult(); }
            catch (Exception e) { tcs.SetException(e); }
        }, ct);
        return tcs.Task;
    }

    /// <summary>Remplit l'écran de noir (entre deux séries).</summary>
    public void Hide() => _queue.Add(() => Fill(Vec3.All(0)));

    void Run()
    {
        try
        {
            SetThreadDpiAwarenessContext(new IntPtr(-4)); // PER_MONITOR_AWARE_V2 : coordonnées en pixels physiques
            _hwnd = CreateWindowEx(WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, "STATIC", "LutSwitch – mires",
                WS_POPUP, _x, _y, _w, _h, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) throw new InvalidOperationException(Loc.Pick("création de la fenêtre de mires impossible", "could not create the patch window"));
            var desc = new DXGI_SWAP_CHAIN_DESC
            {
                BufferDesc = new DXGI_MODE_DESC { Width = (uint)_w, Height = (uint)_h, Format = _s.Bits >= 10 && !_s.Composed ? FMT_R10G10B10A2 : FMT_R8G8B8A8 },
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT,
                BufferCount = _s.Composed ? 1u : 2u,
                OutputWindow = _hwnd,
                Windowed = 1,
                SwapEffect = _s.Composed ? DXGI_SWAP_EFFECT_DISCARD : DXGI_SWAP_EFFECT_FLIP_DISCARD,
            };
            int hr = D3D11CreateDeviceAndSwapChain(IntPtr.Zero, 1 /*HARDWARE*/, IntPtr.Zero, 0, IntPtr.Zero, 0, 7, ref desc,
                out _swap, out _device, out _, out _context);
            if (hr != 0) throw new InvalidOperationException($"D3D11CreateDeviceAndSwapChain : 0x{hr:X8}");
            _pixels = new uint[_w * _h];
            Fill(Vec3.All(0));
            _ready.SetResult();
        }
        catch (Exception e) { _ready.TrySetException(e); Release(); return; }

        while (!_stop)
        {
            Pump();
            if (_queue.TryTake(out var a, 15))
                a();
        }
        Release();
    }

    void Pump()
    {
        while (PeekMessage(out var m, IntPtr.Zero, 0, 0, 1 /*PM_REMOVE*/))
        {
            TranslateMessage(ref m);
            DispatchMessage(ref m);
        }
    }

    // Invisible tant qu'aucune mire n'est affichée : pas d'écran noir pendant les calculs ou pendant que dispread mesure.
    bool _shown;
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);

    void Draw(Patch p)
    {
        if (!_shown) { ShowWindow(_hwnd, 4 /*SW_SHOWNOACTIVATE*/); _shown = true; }
        double bg = Apl.BackgroundFor(p, _s);
        var px = _pixels!;
        uint bgPix = Pack(Vec3.All(bg)), fgPix = Pack(p.Rgb);
        Array.Fill(px, bgPix);
        var (rx, ry, rw, rh) = Apl.Rect(_w, _h, _s.WindowArea);
        for (int y = ry; y < ry + rh; y++) Array.Fill(px, fgPix, y * _w + rx, rw);
        Upload();
        Current = p;
        CurrentBackground = bg;
    }

    void Fill(Vec3 c)
    {
        Array.Fill(_pixels!, Pack(c));
        Upload();
        Current = null;
    }

    uint Pack(Vec3 c) => _s.Bits >= 10 && !_s.Composed ? Apl.Pack1010102(c) : Apl.Pack8888(c);

    unsafe void Upload()
    {
        // Modèle flip : le back buffer courant est toujours le buffer 0.
        var iid = IID_ID3D11Texture2D;
        var getBuffer = (delegate* unmanaged[Stdcall]<IntPtr, uint, Guid*, IntPtr*, int>)VTable(_swap, 9);
        IntPtr tex;
        int hr = getBuffer(_swap, 0, &iid, &tex);
        if (hr != 0) throw new InvalidOperationException($"GetBuffer : 0x{hr:X8}");
        try
        {
            var update = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, IntPtr, void*, uint, uint, void>)VTable(_context, 48);
            fixed (uint* p = _pixels) update(_context, tex, 0, IntPtr.Zero, p, (uint)(_w * 4), 0);
        }
        finally { Marshal.Release(tex); }
        var present = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, int>)VTable(_swap, 8);
        present(_swap, 1, 0);
    }

    static unsafe IntPtr VTable(IntPtr com, int slot) => (*(IntPtr**)com)[slot];

    void Release()
    {
        if (_swap != IntPtr.Zero) { Marshal.Release(_swap); _swap = IntPtr.Zero; }
        if (_context != IntPtr.Zero) { Marshal.Release(_context); _context = IntPtr.Zero; }
        if (_device != IntPtr.Zero) { Marshal.Release(_device); _device = IntPtr.Zero; }
        if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
    }

    public void Dispose()
    {
        _stop = true;
        _queue.CompleteAdding();
        if (_thread.IsAlive && Thread.CurrentThread != _thread) _thread.Join(2000);
    }

    // ── interop ──
    static readonly Guid IID_ID3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    const uint WS_POPUP = 0x80000000, WS_VISIBLE = 0x10000000;
    const uint WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
    const uint FMT_R10G10B10A2 = 24, FMT_R8G8B8A8 = 28, DXGI_USAGE_RENDER_TARGET_OUTPUT = 0x20, DXGI_SWAP_EFFECT_FLIP_DISCARD = 4, DXGI_SWAP_EFFECT_DISCARD = 0;

    [StructLayout(LayoutKind.Sequential)] struct DXGI_RATIONAL { public uint Num, Den; }
    [StructLayout(LayoutKind.Sequential)] struct DXGI_MODE_DESC { public uint Width, Height; public DXGI_RATIONAL RefreshRate; public uint Format, ScanlineOrdering, Scaling; }
    [StructLayout(LayoutKind.Sequential)] struct DXGI_SAMPLE_DESC { public uint Count, Quality; }
    [StructLayout(LayoutKind.Sequential)]
    struct DXGI_SWAP_CHAIN_DESC
    {
        public DXGI_MODE_DESC BufferDesc; public DXGI_SAMPLE_DESC SampleDesc; public uint BufferUsage, BufferCount;
        public IntPtr OutputWindow; public int Windowed; public uint SwapEffect, Flags;
    }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    static extern int D3D11CreateDeviceAndSwapChain(IntPtr adapter, uint driverType, IntPtr software, uint flags, IntPtr levels, uint nLevels,
        uint sdk, ref DXGI_SWAP_CHAIN_DESC desc, out IntPtr swap, out IntPtr device, out uint level, out IntPtr context);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowEx(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
}
