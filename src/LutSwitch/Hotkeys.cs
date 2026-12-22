using LutSwitch.Core.Localization;
using System.Runtime.InteropServices;

namespace LutSwitch;

/// <summary>Raccourcis globaux via RegisterHotKey sur une fenêtre message invisible.</summary>
sealed class Hotkeys : NativeWindow, IDisposable
{
    const int WM_HOTKEY = 0x0312;
    const uint MOD_ALT = 1, MOD_CONTROL = 2, MOD_SHIFT = 4, MOD_WIN = 8, MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    readonly Dictionary<int, Action> _actions = new();
    int _nextId = 1;

    public Hotkeys() => CreateHandle(new CreateParams());

    /// <summary>Enregistre "Ctrl+Alt+F12" etc. Renvoie un message d'erreur ou null.</summary>
    public string? Register(string combo, Action action)
    {
        if (string.IsNullOrWhiteSpace(combo)) return null;
        if (!TryParse(combo, out var mods, out var vk)) return Loc.Pick($"raccourci invalide « {combo} »", $"invalid hotkey “{combo}”");
        int id = _nextId++;
        if (!RegisterHotKey(Handle, id, mods | MOD_NOREPEAT, vk))
            return Loc.Pick($"raccourci « {combo} » déjà utilisé par une autre appli", $"hotkey “{combo}” already used by another app");
        _actions[id] = action;
        return null;
    }

    /// <summary>Raccourci temporaire (ex. Échap pendant une mesure) : renvoie son id, ou null s'il est pris.</summary>
    public int? RegisterTemp(string combo, Action action)
    {
        if (!TryParse(combo, out var mods, out var vk)) return null;
        int id = _nextId++;
        if (!RegisterHotKey(Handle, id, mods | MOD_NOREPEAT, vk)) return null;
        _actions[id] = action;
        return id;
    }

    public void Unregister(int id)
    {
        if (_actions.Remove(id)) UnregisterHotKey(Handle, id);
    }

    public void UnregisterAll()
    {
        foreach (var id in _actions.Keys) UnregisterHotKey(Handle, id);
        _actions.Clear();
    }

    static bool TryParse(string combo, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        foreach (var raw in combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "ctrl": case "control": mods |= MOD_CONTROL; break;
                case "alt": mods |= MOD_ALT; break;
                case "shift": mods |= MOD_SHIFT; break;
                case "win": mods |= MOD_WIN; break;
                default:
                    var name = raw.Length == 1 && char.IsDigit(raw[0]) ? "D" + raw : raw;
                    if (!Enum.TryParse<Keys>(name, true, out var k)) return false;
                    vk = (uint)k;
                    break;
            }
        }
        return vk != 0;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && _actions.TryGetValue((int)m.WParam, out var a)) a();
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        UnregisterAll();
        DestroyHandle();
    }
}
