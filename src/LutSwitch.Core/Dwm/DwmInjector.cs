using LutSwitch.Core.Localization;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace LutSwitch.Core.Dwm;

/// <summary>
/// Injection / retrait de <c>lutswitch_dwm.dll</c> dans dwm.exe. Portage de <c>DwmLutGUI/Injector.cs</c> (colordwm, GPL-3.0) :
///  • DLL et LUT copiées dans %ProgramData%\LutSwitch\dwm avec une DACL restreinte (SYSTEM/admins en écriture, DWM en lecture) ;
///  • LoadLibraryA par thread distant, puis export <c>DwmLutInitialize</c> appelé sur un thread dédié (hors verrou du chargeur) ;
///  • retrait : export <c>DwmLutShutdown</c> puis FreeLibrary ; jamais de kill.
/// ⚠ Agit sur dwm.exe : à n'utiliser qu'à la demande explicite de l'utilisateur.
/// </summary>
public static class DwmInjector
{
    public const string DllName = "lutswitch_dwm.dll";
    /// <summary>DLL de DwmLutGUI/colordwm : ne jamais avoir deux moteurs de hook dans DWM.</summary>
    public const string ForeignDllName = "dwm_lut.dll";
    const string InitializeExport = "DwmLutInitialize";
    const string ShutdownExport = "DwmLutShutdown";

    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "LutSwitch", "dwm");
    public static string InstalledDll => Path.Combine(Root, DllName);
    public static string LutsDir => Path.Combine(Root, "luts");
    public static string CompositionMarker => Path.Combine(Root, "force_composition.on");

    static readonly IntPtr LoadLibraryA, FreeLibraryPtr;

    static DwmInjector()
    {
        var k32 = GetModuleHandle("kernel32.dll");
        LoadLibraryA = GetProcAddress(k32, "LoadLibraryA");
        FreeLibraryPtr = GetProcAddress(k32, "FreeLibrary");
    }

    /// <summary>Vrai si notre DLL est chargée dans au moins une instance de DWM ; null si illisible (droits).</summary>
    public static bool? IsLoaded() => AnyDwmHasModule(DllName);

    /// <summary>Vrai si la DLL de DwmLutGUI/colordwm est chargée dans DWM.</summary>
    public static bool? IsForeignLoaded() => AnyDwmHasModule(ForeignDllName);

    static bool? AnyDwmHasModule(string name)
    {
        bool? result = false;
        foreach (var dwm in Process.GetProcessesByName("dwm"))
        {
            using (dwm)
            {
                try { if (ModuleBase(dwm, name) != IntPtr.Zero) result = true; }
                catch { result ??= null; }
            }
        }
        return result;
    }

    /// <summary>
    /// Injecte la DLL. Les LUT doivent déjà être déposées dans <see cref="LutsDir"/> (« left_top.cube », « left_top_hdr.cube »).
    /// Le dossier des LUT est vidé après l'injection (la DLL les a lues en mémoire).
    /// </summary>
    public static void Inject(string sourceDll, Action<string>? log = null)
    {
        if (!File.Exists(sourceDll)) throw new FileNotFoundException(Loc.Pick("DLL du moteur DWM introuvable", "DWM engine DLL not found"), sourceDll);
        if (IsForeignLoaded() == true)
            throw new InvalidOperationException(Loc.Pick("La DLL de DwmLutGUI/colordwm (dwm_lut.dll) est chargée dans DWM : la couper d'abord (deux moteurs de hook = plantage).", "The DwmLutGUI/colordwm DLL (dwm_lut.dll) is loaded in DWM: stop it first (two hook engines would crash)."));
        EnterDebugMode();
        ElevateToSystem();
        try
        {
            if (!UnloadAll(log)) throw new InvalidOperationException(Loc.Pick("Impossible de retirer la version précédente de la DLL de DWM.", "Could not remove the previous version of the DLL from DWM."));
            Directory.CreateDirectory(Root);
            Secure(Root, directory: true);
            CopyWithRetry(sourceDll, InstalledDll);
            Secure(InstalledDll, directory: false);

            bool failed = false;
            foreach (var dwm in Process.GetProcessesByName("dwm"))
            {
                using (dwm)
                {
                    var b = LoadRemote(dwm, InstalledDll);
                    if (b == IntPtr.Zero) { failed = true; log?.Invoke($"DWM {dwm.Id} : LoadLibrary a échoué"); continue; }
                    if (!CallExport(dwm, b, InitializeExport, 30000)) { failed = true; log?.Invoke($"DWM {dwm.Id} : DwmLutInitialize a échoué (LUT invalide ou DWM mis à jour ?)"); }
                }
            }
            if (failed)
            {
                UnloadAll(log);
                TryDelete(InstalledDll);
                throw new InvalidOperationException(Loc.Pick("Échec du chargement/initialisation du moteur DWM (LUT invalide ou version de Windows non gérée). Voir C:\\DWMLOG\\dwm.log.", "The DWM engine failed to load or start (invalid LUT or unsupported Windows version). See C:\\DWMLOG\\dwm.log."));
            }
            log?.Invoke("Moteur DWM injecté.");
        }
        finally
        {
            try { if (Directory.Exists(LutsDir)) Directory.Delete(LutsDir, true); } catch { }
            RevertToSelf();
        }
    }

    /// <summary>Retire proprement la DLL (DwmLutShutdown puis FreeLibrary). Vrai si plus aucune instance ne la contient.</summary>
    public static bool Uninject(Action<string>? log = null)
    {
        EnterDebugMode();
        bool elevated = false;
        try { ElevateToSystem(); elevated = true; } catch (Exception ex) { log?.Invoke($"Élévation SYSTEM impossible : {ex.Message}"); }
        try
        {
            bool ok = UnloadAll(log);
            if (ok) TryDelete(InstalledDll);
            log?.Invoke(ok ? "Moteur DWM retiré." : "Moteur DWM : retrait incomplet (module encore présent).");
            return ok;
        }
        finally
        {
            try { if (Directory.Exists(LutsDir)) Directory.Delete(LutsDir, true); } catch { }
            if (elevated) RevertToSelf();
        }
    }

    // ───────────── interne ─────────────

    static void EnterDebugMode()
    {
        try { Process.EnterDebugMode(); }
        catch (Exception ex) { throw new InvalidOperationException(Loc.Pick("Mode débogage refusé (LutSwitch doit tourner en administrateur).", "Debug privilege refused (LutSwitch must run as administrator)."), ex); }
    }

    /// <summary>Emprunte le jeton SYSTEM de lsass (comme DwmLutGUI) pour ouvrir dwm.exe et écrire dans ProgramData protégé.</summary>
    static void ElevateToSystem()
    {
        var lsass = Process.GetProcessesByName("lsass");
        if (lsass.Length == 0) throw new InvalidOperationException("lsass introuvable");
        int pid = lsass[0].Id;
        foreach (var p in lsass) p.Dispose();
        var h = OpenProcess(0x1000 /*QUERY_LIMITED*/, false, (uint)pid);
        if (h == IntPtr.Zero) throw new InvalidOperationException("OpenProcess(lsass) refusé");
        try
        {
            if (!OpenProcessToken(h, 0x02000000 /*MAXIMUM_ALLOWED*/, out var tok)) throw new InvalidOperationException("OpenProcessToken refusé");
            try
            {
                if (!ImpersonateLoggedOnUser(tok)) throw new InvalidOperationException("ImpersonateLoggedOnUser refusé");
            }
            finally { CloseHandle(tok); }
        }
        finally { CloseHandle(h); }
        using var id = WindowsIdentity.GetCurrent();
        if (!id.IsSystem) { RevertToSelf(); throw new InvalidOperationException("Jeton SYSTEM non obtenu"); }
    }

    static bool UnloadAll(Action<string>? log)
    {
        bool allGone = true;
        foreach (var dwm in Process.GetProcessesByName("dwm"))
        {
            using (dwm)
            {
                try
                {
                    if (dwm.HasExited) continue;
                    var b = ModuleBase(dwm, DllName);
                    if (b == IntPtr.Zero) continue;
                    // Arrête hooks + pipe + ressources D3D sur un thread dédié, puis FreeLibrary.
                    CallExport(dwm, b, ShutdownExport, 8000);
                    FreeRemote(dwm, b);
                    for (int i = 0; i < 40 && !dwm.HasExited && ModuleBase(dwm, DllName) != IntPtr.Zero; i++) Thread.Sleep(50);
                    if (!dwm.HasExited && ModuleBase(dwm, DllName) != IntPtr.Zero) { allGone = false; log?.Invoke($"DWM {dwm.Id} : module toujours chargé"); }
                }
                catch { try { if (!dwm.HasExited) allGone = false; } catch { } }
            }
        }
        return allGone;
    }

    static IntPtr LoadRemote(Process dwm, string dllPath)
    {
        var bytes = Encoding.ASCII.GetBytes(dllPath + "\0");
        var mem = VirtualAllocEx(dwm.Handle, IntPtr.Zero, (UIntPtr)bytes.Length, 0x3000, 0x04);
        if (mem == IntPtr.Zero) return IntPtr.Zero;
        try
        {
            if (!WriteProcessMemory(dwm.Handle, mem, bytes, (UIntPtr)bytes.Length, out _)) return IntPtr.Zero;
            var t = CreateRemoteThread(dwm.Handle, IntPtr.Zero, 0, LoadLibraryA, mem, 0, out _);
            if (t == IntPtr.Zero) return IntPtr.Zero;
            try
            {
                WaitForSingleObject(t, 30000);
                GetExitCodeThread(t, out var code);
                if (code == 0) return IntPtr.Zero;
            }
            finally { CloseHandle(t); }
        }
        finally { VirtualFreeEx(dwm.Handle, mem, 0, 0x8000); }
        for (int i = 0; i < 20; i++)
        {
            var b = ModuleBase(dwm, DllName);
            if (b != IntPtr.Zero) return b;
            Thread.Sleep(50);
        }
        return IntPtr.Zero;
    }

    static bool CallExport(Process p, IntPtr moduleBase, string export, uint timeoutMs)
    {
        IntPtr addr;
        try
        {
            var exports = PeExports.Read((rva, buf) => ReadProcessMemory(p.Handle, moduleBase + (nint)rva, buf, (UIntPtr)buf.Length, out _));
            if (!exports.TryGetValue(export, out var fnRva) || fnRva == 0) return false;
            addr = moduleBase + (nint)fnRva;
        }
        catch { return false; }
        var t = CreateRemoteThread(p.Handle, IntPtr.Zero, 0, addr, IntPtr.Zero, 0, out _);
        if (t == IntPtr.Zero) return false;
        try
        {
            var w = WaitForSingleObject(t, timeoutMs);
            GetExitCodeThread(t, out var r);
            return w == 0 && r == 0;
        }
        finally { CloseHandle(t); }
    }

    static void FreeRemote(Process p, IntPtr moduleBase)
    {
        var t = CreateRemoteThread(p.Handle, IntPtr.Zero, 0, FreeLibraryPtr, moduleBase, 0, out _);
        if (t == IntPtr.Zero) return;
        try { WaitForSingleObject(t, 5000); } finally { CloseHandle(t); }
    }

    static IntPtr ModuleBase(Process p, string name)
    {
        try
        {
            foreach (ProcessModule m in p.Modules)
                using (m)
                    if (string.Equals(m.ModuleName, name, StringComparison.OrdinalIgnoreCase)) return m.BaseAddress;
        }
        catch { }
        return IntPtr.Zero;
    }

    static void CopyWithRetry(string src, string dst)
    {
        for (int i = 0; ; i++)
        {
            try { File.Copy(src, dst, true); return; }
            catch (IOException) when (i < 20) { Thread.Sleep(50); }
        }
    }

    static void TryDelete(string f) { try { if (File.Exists(f)) File.Delete(f); } catch { } }

    /// <summary>DACL : SYSTEM + admins contrôle total, Utilisateurs + compte DWM-n lecture seule (rien d'autre ne peut remplacer le code chargé par DWM).</summary>
    public static void Secure(string path, bool directory)
    {
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var dwm = new SecurityIdentifier("S-1-5-90-" + Process.GetCurrentProcess().SessionId);
        var inherit = directory ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
        FileSystemAccessRule Rule(SecurityIdentifier s, FileSystemRights r) => new(s, r, inherit, PropagationFlags.None, AccessControlType.Allow);
        if (directory)
        {
            var sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(true, false);
            sec.AddAccessRule(Rule(system, FileSystemRights.FullControl));
            sec.AddAccessRule(Rule(admins, FileSystemRights.FullControl));
            sec.AddAccessRule(Rule(users, FileSystemRights.ReadAndExecute));
            sec.AddAccessRule(Rule(dwm, FileSystemRights.ReadAndExecute));
            new DirectoryInfo(path).SetAccessControl(sec);
        }
        else
        {
            var sec = new FileSecurity();
            sec.SetAccessRuleProtection(true, false);
            sec.AddAccessRule(Rule(system, FileSystemRights.FullControl));
            sec.AddAccessRule(Rule(admins, FileSystemRights.FullControl));
            sec.AddAccessRule(Rule(users, FileSystemRights.ReadAndExecute));
            sec.AddAccessRule(Rule(dwm, FileSystemRights.ReadAndExecute));
            new FileInfo(path).SetAccessControl(sec);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr h, string name);
    [DllImport("kernel32.dll")] static extern IntPtr VirtualAllocEx(IntPtr p, IntPtr a, UIntPtr size, uint type, uint protect);
    [DllImport("kernel32.dll")] static extern bool VirtualFreeEx(IntPtr p, IntPtr a, int size, uint type);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool ReadProcessMemory(IntPtr p, IntPtr a, byte[] buf, UIntPtr n, out UIntPtr read);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool WriteProcessMemory(IntPtr p, IntPtr a, byte[] buf, UIntPtr n, out UIntPtr written);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateRemoteThread(IntPtr p, IntPtr attr, uint stack, IntPtr start, IntPtr param, uint flags, out uint tid);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeThread(IntPtr h, out uint code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr p, uint access, out IntPtr tok);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool ImpersonateLoggedOnUser(IntPtr tok);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool RevertToSelf();
}
