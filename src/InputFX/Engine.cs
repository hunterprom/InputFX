using System.Runtime.InteropServices;
using static InputFX.Native;

namespace InputFX;

public enum InputKind { Key, Mouse, Wheel }
public readonly record struct InputEvt(InputKind Kind, int Vk, string Button, bool Repeat, int X, int Y, int Scan = 0, bool Ext = false);

/// <summary>
/// Low-level keyboard/mouse hooks, remapping, macros, profile switching. Must be created on the UI thread.
/// The hooks live on their own thread, so a busy window never delays typing and Windows never drops the hooks for being slow.
/// Everything slow (text, programs, macros) goes to a separate worker, and every event is raised on the UI thread.
/// </summary>
public sealed class Engine : IDisposable
{
    public AppConfig Config { get; }
    public Profile Active { get; private set; }
    public MacroRunner Macros { get; } = new();

    public event Action<InputEvt>? Pressed;
    public event Action<Profile>? ProfileChanged;
    public event Action<string>? Notice;
    /// <summary>While a keyboard game runs, return true to swallow game keys.</summary>
    public Func<int, bool, bool>? GameKeyFilter;
    /// <summary>Auto clicker hotkeys: (vk, down, repeat) -> swallow?</summary>
    public Func<int, bool, bool, bool>? AutoKeyFilter;
    /// <summary>Returns true when repeating macros must not run (game running).</summary>
    public Func<bool>? MacroGuard;
    /// <summary>While set (calibration), every key press goes here first; return true to keep it from other programs.</summary>
    public volatile Func<InputEvt, bool>? Capture;

    bool enabled = true;
    public bool Enabled
    {
        get => enabled;
        set
        {
            if (enabled == value) return;
            enabled = value;
            if (!value) { Macros.StopAll(); Paused?.Invoke(); ReleaseAllRemaps(); }
            Config.Enabled = value;
            Say(value ? "InputFX enabled" : "InputFX paused (Ctrl+Alt+Shift+F12 to resume)");
            Ui(() => EnabledChanged?.Invoke(value));
        }
    }
    public event Action<bool>? EnabledChanged;
    /// <summary>Raised at once, on whichever thread paused InputFX (the auto tools stop here).</summary>
    public event Action? Paused;

    void Ui(Action a) { if (ui.CheckAccess()) a(); else ui.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, a); }
    void Say(string m) => Ui(() => Notice?.Invoke(m));

    // slow work, kept in order, away from the hooks
    readonly System.Collections.Concurrent.BlockingCollection<Action> jobs = new();
    public void Post(Action a) { try { jobs.Add(a); } catch (InvalidOperationException) { } }
    void Work()
    {
        foreach (var j in jobs.GetConsumingEnumerable())
            try { j(); } catch (Exception e) { Log.Write("job: " + e.Message); }
    }

    IntPtr kbHook, mouseHook, fgHook;
    readonly LowLevelProc kbProc, mouseProc;
    readonly WinEventProc fgProc;
    readonly System.Windows.Threading.Dispatcher ui;
    System.Windows.Threading.Dispatcher? hookLoop;
    readonly bool[] keyDown = new bool[256];
    volatile Dictionary<int, RemapRule> keyRules = new();
    volatile Dictionary<string, RemapRule> mouseRules = new();
    readonly object state = new();
    readonly Dictionary<string, List<int>> activeCombos = new();
    readonly Dictionary<string, string> heldMacros = new();
    readonly HashSet<string> swallowed = new();
    long lastHookTick = Environment.TickCount64;
    long lastReinstallLog;

    public Engine(AppConfig cfg, bool installHooks = true)
    {
        Config = cfg;
        enabled = cfg.Enabled;
        ui = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        Active = cfg.Profiles.FirstOrDefault(p => p.Name == cfg.ActiveProfile) ?? cfg.Profiles[0];
        RebuildRules();
        Macros.Guard = () => MacroGuard != null && MacroGuard();
        Macros.Stopped = m => Say(m);
        kbProc = KbProc; mouseProc = MouseProc; fgProc = FgProc;
        new Thread(Work) { IsBackground = true, Name = "input-jobs" }.Start();
        if (!installHooks) return;
        using var ready = new ManualResetEventSlim();
        var t = new Thread(() =>
        {
            hookLoop = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            Hook();
            var dog = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            dog.Tick += (_, _) => Watchdog();
            dog.Start();
            ready.Set();
            System.Windows.Threading.Dispatcher.Run();
            Unhook();
        }) { IsBackground = true, Name = "input-hooks", Priority = ThreadPriority.Highest };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        ready.Wait(3000);
        fgHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, fgProc, 0, 0, WINEVENT_OUTOFCONTEXT);
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPower;
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSession;
    }

    void Hook()
    {
        var mod = GetModuleHandle(null);
        kbHook = SetWindowsHookEx(WH_KEYBOARD_LL, kbProc, mod, 0);
        mouseHook = SetWindowsHookEx(WH_MOUSE_LL, mouseProc, mod, 0);
        lastHookTick = Environment.TickCount64;
        if (kbHook == IntPtr.Zero || mouseHook == IntPtr.Zero) Log.Write("hook install failed: " + Marshal.GetLastWin32Error());
    }

    void Unhook()
    {
        if (kbHook != IntPtr.Zero) UnhookWindowsHookEx(kbHook);
        if (mouseHook != IntPtr.Zero) UnhookWindowsHookEx(mouseHook);
        kbHook = mouseHook = IntPtr.Zero;
    }

    void Rehook() { Unhook(); Array.Clear(keyDown); Hook(); }

    /// <summary>Windows silently removes a hook that was too slow once. If there was input we did not see, hook again.</summary>
    void Watchdog()
    {
        var li = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref li)) return;
        long sinceInput = unchecked((uint)Environment.TickCount - li.dwTime);
        long sinceHook = Environment.TickCount64 - lastHookTick;
        if (sinceHook - sinceInput < 3000) return;
        if (Environment.TickCount64 - lastReinstallLog > 600_000) { lastReinstallLog = Environment.TickCount64; Log.Write("input hooks were quiet, installed again"); }
        Rehook();
    }

    void OnPower(object s, Microsoft.Win32.PowerModeChangedEventArgs e) { if (e.Mode == Microsoft.Win32.PowerModes.Resume) { hookLoop?.BeginInvoke(Rehook); Ui(() => Resumed?.Invoke()); } }
    void OnSession(object s, Microsoft.Win32.SessionSwitchEventArgs e) { if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock) hookLoop?.BeginInvoke(Rehook); }
    /// <summary>The PC woke up from sleep.</summary>
    public event Action? Resumed;

    // ---------------- profiles ----------------
    /// <param name="manual">true when the user picked it; it then also stays the profile we return to when no program matches.</param>
    public void SetActive(string name, bool manual = true)
    {
        var p = Config.Profiles.FirstOrDefault(x => x.Name == name);
        if (p == null) return;
        if (manual && Config.ActiveProfile != p.Name) { Config.ActiveProfile = p.Name; ConfigStore.Save(Config); }
        if (p == Active) { RebuildRules(); return; }
        Macros.StopAll(); ReleaseAllRemaps();
        Active = p;
        RebuildRules();
        ProfileChanged?.Invoke(p);
    }

    /// <summary>Call after the active profile was edited: picks up new rules without treating it as a profile switch.</summary>
    public void ProfileEdited() => RebuildRules();

    void FgProc(IntPtr hook, uint evt, IntPtr hwnd, int idObj, int idChild, uint thread, uint time)
    {
        if (!Config.AutoSwitch) return;
        try
        {
            var exe = ProcessNameOf(hwnd);
            if (exe == null || exe == "inputfx") return;
            var match = Config.Profiles.FirstOrDefault(p => p.Apps.Any(a => string.Equals(a.Trim().Replace(".exe", ""), exe, StringComparison.OrdinalIgnoreCase)))
                        ?? Config.Profiles.FirstOrDefault(p => p.Name == Config.ActiveProfile) ?? Config.Profiles.FirstOrDefault(p => p.IsDefault) ?? Config.Profiles[0];
            if (match != Active) SetActive(match.Name, false);
        }
        catch (Exception e) { Log.Write("fg: " + e.Message); }
    }

    // ---------------- remap rules ----------------
    void RebuildRules()
    {
        var k = new Dictionary<int, RemapRule>();
        var m = new Dictionary<string, RemapRule>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in Active.Remaps)
        {
            if (!r.Enabled || string.IsNullOrWhiteSpace(r.Source)) continue;
            if (r.Action != "Block" && string.IsNullOrWhiteSpace(r.Target)) continue; // unfinished row: leave the key alone
            if (r.Action == "Key" && Keys.ParseCombo(r.Target).Count == 0) continue;
            if (r.Source.StartsWith("Mouse", StringComparison.OrdinalIgnoreCase)) m[r.Source] = r;
            else { int vk = Keys.Parse(r.Source); if (vk != 0) k[vk] = r; }
        }
        keyRules = k; mouseRules = m;
    }

    void ReleaseAllRemaps()
    {
        lock (state)
        {
            foreach (var c in activeCombos.Values) Injector.Combo(c, false);
            activeCombos.Clear(); heldMacros.Clear(); swallowed.Clear();
        }
    }

    /// <summary>
    /// Returns true when the original event must be swallowed. A release always undoes exactly what its press did, even when the rule
    /// was edited or removed in between, so no key can stay stuck down.
    /// </summary>
    internal bool HandleRemap(RemapRule? r, string id, bool down, bool repeat)
    {
        lock (state)
        {
            if (!down)
            {
                if (activeCombos.Remove(id, out var held)) Injector.Combo(held, false);
                if (heldMacros.Remove(id, out var mn)) Post(() => Macros.Stop(mn));
                return swallowed.Remove(id);
            }
            if (repeat && swallowed.Contains(id))
            {
                if (activeCombos.TryGetValue(id, out var again)) Injector.Key(again[^1], true);
                return true;
            }
            if (r == null || !Press(r, id)) return false;
            swallowed.Add(id);
            return true;
        }
    }

    bool Press(RemapRule r, string id)
    {
        switch (r.Action)
        {
            case "Block": return true;
            case "Key":
                {
                    var combo = Keys.ParseCombo(r.Target);
                    if (combo.Count == 0) return false;
                    activeCombos[id] = combo; Injector.Combo(combo, true);
                    return true;
                }
            case "Text": { var t = r.Target; Post(() => Injector.Text(t)); return true; }
            case "Run": { var t = r.Target; Post(() => Injector.Run(t)); return true; }
            case "Profile": { var t = r.Target; Ui(() => SetActive(t)); return true; }
            case "Macro":
                {
                    var m = Active.Macros.ToArray().FirstOrDefault(x => string.Equals(x.Name, r.Target, StringComparison.OrdinalIgnoreCase));
                    if (m == null) return true;
                    if (m.Mode == "WhileHeld") heldMacros[id] = m.Name;
                    Post(() =>
                    {
                        if (m.Mode == "Toggle" && Macros.IsRunning(m.Name)) { Macros.Stop(m.Name); return; }
                        if ((m.Mode != "Once" || m.Repeat > 1) && MacroGuard != null && MacroGuard()) { Say("Repeating macros stay off while a game is running."); return; }
                        Macros.Start(m);
                    });
                    return true;
                }
        }
        return false;
    }

    // ---------------- hooks ----------------
    IntPtr KbProc(int n, IntPtr w, IntPtr l)
    {
        if (n < 0) return CallNextHookEx(kbHook, n, w, l);
        lastHookTick = Environment.TickCount64;
        try
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(l);
            if (k.dwExtraInfo == Injector.Marker || k.vkCode == 0xE7 || k.vkCode > 255) return CallNextHookEx(kbHook, n, w, l);
            int msg = (int)w;
            bool down = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            int vk = (int)k.vkCode;
            bool repeat = down && keyDown[vk];
            keyDown[vk] = down;

            if (down && vk == 0x7B && (GetAsyncKeyState(0x11) & 0x8000) != 0 && (GetAsyncKeyState(0x12) & 0x8000) != 0 && (GetAsyncKeyState(0x10) & 0x8000) != 0)
            {
                Enabled = !Enabled;
                return (IntPtr)1;
            }
            var ev = new InputEvt(InputKind.Key, vk, "", repeat, 0, 0, (int)k.scanCode, (k.flags & LLKHF_EXTENDED) != 0);
            var cap = Capture;
            if (cap != null) { if (down ? cap(ev) : true) return (IntPtr)1; }
            if (!enabled) return CallNextHookEx(kbHook, n, w, l);

            if (AutoKeyFilter != null && AutoKeyFilter(vk, down, repeat)) return (IntPtr)1;
            if (GameKeyFilter != null && GameKeyFilter(vk, down)) return (IntPtr)1;
            if (down) Raise(ev);
            keyRules.TryGetValue(vk, out var rule);
            if (HandleRemap(rule, "k" + vk, down, repeat)) return (IntPtr)1;
        }
        catch (Exception e) { Log.Write("kb hook: " + e.Message); }
        return CallNextHookEx(kbHook, n, w, l);
    }

    void Raise(InputEvt e) => ui.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => Pressed?.Invoke(e));

    IntPtr MouseProc(int n, IntPtr w, IntPtr l)
    {
        if (n < 0) return CallNextHookEx(mouseHook, n, w, l);
        lastHookTick = Environment.TickCount64;
        if ((int)w == WM_MOUSEMOVE) return CallNextHookEx(mouseHook, n, w, l);
        try
        {
            var m = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(l);
            if (m.dwExtraInfo == Injector.Marker || !enabled) return CallNextHookEx(mouseHook, n, w, l);
            int msg = (int)w;
            string? btn = null; bool down = false, isBtn = true;
            switch (msg)
            {
                case WM_LBUTTONDOWN: btn = "Left"; down = true; break;
                case WM_LBUTTONUP: btn = "Left"; break;
                case WM_RBUTTONDOWN: btn = "Right"; down = true; break;
                case WM_RBUTTONUP: btn = "Right"; break;
                case WM_MBUTTONDOWN: btn = "Middle"; down = true; break;
                case WM_MBUTTONUP: btn = "Middle"; break;
                case WM_XBUTTONDOWN: btn = (m.mouseData >> 16) == 1 ? "X1" : "X2"; down = true; break;
                case WM_XBUTTONUP: btn = (m.mouseData >> 16) == 1 ? "X1" : "X2"; break;
                case WM_MOUSEWHEEL: isBtn = false; Raise(new InputEvt(InputKind.Wheel, 0, "Wheel", false, m.pt.X, m.pt.Y)); break;
                default: isBtn = false; break;
            }
            if (isBtn && btn != null)
            {
                if (down) Raise(new InputEvt(InputKind.Mouse, 0, btn, false, m.pt.X, m.pt.Y));
                if (btn is "Middle" or "X1" or "X2")
                {
                    string src = "Mouse" + btn;
                    mouseRules.TryGetValue(src, out var rule);
                    if (HandleRemap(rule, src, down, false)) return (IntPtr)1;
                }
            }
        }
        catch (Exception e) { Log.Write("mouse hook: " + e.Message); }
        return CallNextHookEx(mouseHook, n, w, l);
    }

    public void Dispose()
    {
        Macros.StopAll(); ReleaseAllRemaps();
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPower;
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSession;
        hookLoop?.InvokeShutdown();
        jobs.CompleteAdding();
        if (fgHook != IntPtr.Zero) UnhookWinEvent(fgHook);
        fgHook = IntPtr.Zero;
    }
}
