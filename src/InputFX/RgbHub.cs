using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace InputFX;

/// <summary>One light source the hub paints: where each of its LEDs sits in the shared picture, and how to send colours to it.</summary>
public sealed class HubDevice
{
    public string Id = "", Name = "", Kind = "", Note = "";
    public int Leds;
    public bool IsKeyboard, IsOwnMouse;
    /// <summary>LED names from the driver, for calibration hints.</summary>
    public List<string> LedNames = new();
    public Action<byte[]>? Send;
    public Action? TakeOver, GiveBack;
    /// <summary>Fan and strip headers whose number of lights has to be typed in: (zone, name, now, max).</summary>
    public List<(int Zone, string Name, int Now, int Max)> Headers = new();
    public int MinGapMs = 30;
    /// <summary>Slower limit while a full-screen game runs. 0 = no difference.</summary>
    public int GameGapMs;

    /// <summary>Per LED: the matching key of the picture (>= 0), or a horizontal place 0..1 when there is none.</summary>
    public (int key, double x)[] Place = Array.Empty<(int, double)>();

    internal (int led, double w)[][] Mix = Array.Empty<(int, double)[]>();
    internal byte[]? LastSent; internal long LastSendAt; internal bool Taken; internal int Errors;
    public bool CanSync => Send != null && Leds > 0;
}

/// <summary>
/// Paints every connected RGB device from the same picture at the same moment (see Scene): OpenRGB devices and room lights.
/// The built-in keyboard driver reads the same picture, so a wave that starts under a key continues on the fans, the graphics card and the strip.
/// </summary>
public sealed class RgbHub : IDisposable
{
    readonly SyncCfg cfg;
    readonly Scene scene;
    readonly object gate = new();
    Thread? worker;
    volatile ManualResetEvent? stop;
    List<HubDevice> devices = new();
    volatile bool relook, remix;
    OpenRgbClient? client;
    readonly List<Action<OpenRgbClient>> clientJobs = new();

    public string OpenRgbStatus { get; private set; } = "off";
    public event Action? DevicesUpdated;
    /// <summary>Calibration and "show me": (device id, its raw colours). Overrides the picture for that one device.</summary>
    volatile Tuple<string, byte[]>? over;

    public RgbHub(SyncCfg c, Scene s) { cfg = c; scene = s; }

    public bool Running => stop != null;
    public List<HubDevice> Devices { get { lock (gate) return devices.ToList(); } }

    /// <param name="wait">Wait until the devices are given back. Without it this returns at once.</param>
    public void Enable(bool on, bool wait = false)
    {
        Thread? leaving = null;
        lock (this)
        {
            if (on == Running) return;
            if (on)
            {
                var me = stop = new ManualResetEvent(false);
                relook = true;
                var before = worker;
                worker = new Thread(() => { before?.Join(); Loop(me); }) { IsBackground = true, Name = "rgb-hub" };
                worker.Start();
            }
            else { var s = stop; stop = null; s?.Set(); leaving = worker; }
        }
        if (wait) leaving?.Join(4000);
    }

    /// <summary>Settings of a device changed (side, direction, calibration).</summary>
    public void Refresh() => remix = true;
    /// <summary>Look for devices again.</summary>
    public void Reconnect() => relook = true;
    public void Show(string id, byte[]? rgb) => over = rgb == null ? null : Tuple.Create(id, rgb);
    public void Resize(HubDevice d, int zone, int count)
    {
        lock (clientJobs) clientJobs.Add(c => { if (orgb.TryGetValue(d.Id, out var o)) c.Resize(o, zone, count); });
    }

    readonly Dictionary<string, OrgbDevice> orgb = new();
    /// <summary>The mode each device had before InputFX took it over. Kept when the connection is lost: afterwards OpenRGB only reports our live mode.</summary>
    readonly Dictionary<string, int> ownMode = new();

    // ---------------------------------------------------------------- OpenRGB on this PC
    public static string? FindOpenRgb()
    {
        var c = new List<string>();
        foreach (var root in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.LocalApplicationData })
            c.Add(Path.Combine(Environment.GetFolderPath(root), "OpenRGB", "OpenRGB.exe"));
        foreach (var (hive, path) in new[] { (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"), (Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall") })
            try
            {
                using var k = hive.OpenSubKey(path); if (k == null) continue;
                foreach (var n in k.GetSubKeyNames())
                {
                    using var e = k.OpenSubKey(n);
                    if (e?.GetValue("DisplayName") is string dn && dn.StartsWith("OpenRGB") && e.GetValue("InstallLocation") is string loc && loc.Length > 0) c.Add(Path.Combine(loc.Trim('"'), "OpenRGB.exe"));
                }
            }
            catch { }
        return c.FirstOrDefault(File.Exists);
    }

    static long lastStart = -100_000;
    static bool StartOpenRgb(int port)
    {
        if (Process.GetProcessesByName("OpenRGB").Length > 0) return false;
        if (Environment.TickCount64 - lastStart < 60_000) return true;
        if (FindOpenRgb() is not { } exe) return false;
        lastStart = Environment.TickCount64;
        try
        {
            Process.Start(new ProcessStartInfo(exe, $"--server --server-host 127.0.0.1 --server-port {port} --startminimized") { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! });
            Log.Write("started OpenRGB");
            return true;
        }
        catch (Exception e) { Log.Write("start OpenRGB: " + e.Message); return false; }
    }

    static bool IsThisPc(string host) => host is "127.0.0.1" or "localhost" or "::1";

    // ---------------------------------------------------------------- device list
    static string Norm(string s) => new(s.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    static readonly Dictionary<string, int> KeyNames = Build();
    static Dictionary<string, int> Build()
    {
        var d = new Dictionary<string, int>();
        foreach (var (n, vk) in new[]
        {
            ("Escape", 0x1B), ("Esc", 0x1B), ("Tab", 9), ("Caps Lock", 0x14), ("Left Shift", 0xA0), ("Right Shift", 0xA1), ("Left Control", 0xA2), ("Right Control", 0xA3), ("Left Ctrl", 0xA2), ("Right Ctrl", 0xA3),
            ("Left Alt", 0xA4), ("Right Alt", 0xA5), ("Left Windows", 0x5B), ("Right Windows", 0x5C), ("Left Win", 0x5B), ("Right Win", 0x5C), ("Space", 0x20), ("Spacebar", 0x20), ("Enter", 13), ("Enter ISO", 13), ("Return", 13), ("Backspace", 8),
            ("Menu", 0x5D), ("Right Fn", 0xFA), ("Left Fn", 0xFA), ("Fn", 0xFA), ("Print Screen", 0x2C), ("Scroll Lock", 0x91), ("Pause Break", 0x13), ("Pause", 0x13), ("Insert", 0x2D), ("Delete", 0x2E), ("Home", 0x24), ("End", 0x23),
            ("Page Up", 0x21), ("Page Down", 0x22), ("Up Arrow", 0x26), ("Down Arrow", 0x28), ("Left Arrow", 0x25), ("Right Arrow", 0x27), ("Up", 0x26), ("Down", 0x28), ("Left", 0x25), ("Right", 0x27), ("Num Lock", 0x90),
            ("Number Pad Enter", PhysicalKey.NumEnter), ("\\ (ISO)", 0xE2),
        }) d[Norm(n)] = vk;
        for (int i = 0; i < 10; i++) d["numberpad" + i] = 0x60 + i;
        for (int i = 1; i <= 24; i++) d["f" + i] = 0x6F + i;
        return d;
    }

    /// <summary>Which physical key an LED name such as "Key: Left Shift" or "Key: ;" means, or 0.</summary>
    public static int KeyOfLedName(string led)
    {
        var n = led.Trim();
        if (n.StartsWith("Key:", StringComparison.OrdinalIgnoreCase)) n = n[4..].Trim();
        if (n.StartsWith("Number Pad", StringComparison.OrdinalIgnoreCase) && n.Length > 10)
            switch (n[10..].Trim()) { case "+": return 0x6B; case "-": return 0x6D; case "*": return 0x6A; case "/": return 0x6F; case ".": return 0x6E; }
        if (KeyNames.TryGetValue(Norm(n), out int vk) && Norm(n) != "") return vk;
        if (n.StartsWith("\\")) return n.Contains("ISO") ? 0xE2 : 0xDC;
        if (n.Length == 1) return n[0] is >= 'a' and <= 'z' ? n[0] - 32 : char.IsLetterOrDigit(n[0]) ? n[0] : Keys.Parse(n);
        return 0;
    }

    static HubDevice FromOpenRgb(OrgbDevice o, OpenRgbClient c, string id, KbLayout layout, bool mouseJoins)
    {
        var d = new HubDevice { Id = id, Name = o.Name, Kind = o.TypeName, Leds = o.Leds.Count, IsKeyboard = o.Type is 5 or 18 or 19, LedNames = o.Leds };
        for (int z = 0; z < o.Zones.Count; z++) if (o.Zones[z].Max > o.Zones[z].Min) d.Headers.Add((z, o.Zones[z].Name, o.Zones[z].Count, o.Zones[z].Max));
        if (o.IsOwnKeyboard) { d.Note = "InputFX lights this one itself, with the same picture."; return d; }
        if (o.IsOwnMouse) { d.IsOwnMouse = true; if (!mouseJoins) { d.Note = "InputFX pulses this one itself."; return d; } d.Note = "Shows the picture in color. The click pulse is off meanwhile."; }
        // a graphics card is reached over a slow bus inside its driver; many updates there can make games stutter
        if (o.SlowBus) { d.MinGapMs = 100; d.GameGapMs = 2000; }
        if (o.LiveMode < 0) { d.Note = "This device cannot take live colors, so it is left alone."; return d; }
        d.Send = rgb => c.SetColors(o, rgb);
        d.TakeOver = () => c.TakeOver(o);
        d.GiveBack = () => c.GiveBack(o);
        d.Place = new (int, double)[d.Leds];
        double minX = layout.Keys.Min(k => k.X), maxX = layout.Keys.Max(k => k.X), minY = layout.Keys.Min(k => k.Y), maxY = layout.Keys.Max(k => k.Y);
        int first = 0;
        foreach (var z in o.Zones)
        {
            for (int i = 0; i < z.Count && first + i < d.Leds; i++) d.Place[first + i] = (-1, z.Count < 2 ? 0.5 : i / (double)(z.Count - 1));
            if (z.W > 1 && z.H > 0)
                for (int cell = 0; cell < z.Matrix.Length; cell++)
                {
                    uint led = z.Matrix[cell]; if (led == uint.MaxValue || led >= z.Count || first + led >= d.Leds) continue;
                    double fx = cell % z.W / (double)(z.W - 1), fy = z.H < 2 ? .5 : cell / z.W / (double)(z.H - 1);
                    int key = -1;
                    if (d.IsKeyboard) key = layout.Keys.MinBy(k => Math.Abs(k.X - (minX + fx * (maxX - minX))) + 1.5 * Math.Abs(k.Y - (minY + fy * (maxY - minY))))!.Led;
                    d.Place[first + (int)led] = (key, fx);
                }
            first += z.Count;
        }
        if (d.IsKeyboard)
            for (int i = 0; i < d.Leds; i++) if (KeyOfLedName(o.Leds[i]) is > 0 and var vk && layout.FindPhysical(vk) is { } k) d.Place[i] = (k.Led, d.Place[i].x);
        return d;
    }

    static HubDevice? FromNet(NetLight l)
    {
        var d = new HubDevice { Id = l.Kind.ToLowerInvariant() + ":" + l.Address, Name = string.IsNullOrWhiteSpace(l.Name) ? l.Address : l.Name, Kind = l.Kind + " light" };
        if (l.Kind == "Govee") { d.Leds = 1; d.MinGapMs = 110; d.Send = NetLights.GoveeSender(l.Address); d.Place = new[] { (-1, 0.5) }; if (d.Send == null) d.Note = "Not a home network address."; return d; }
        var info = NetLights.AskWled(l.Address);
        if (info == null) { d.Note = "No answer. Check the address and that the light is on."; return d; }
        d.Leds = info.Leds; d.MinGapMs = 33; d.Send = NetLights.WledSender(l.Address);
        d.Place = new (int, double)[d.Leds];
        int w = info.W > 1 ? info.W : d.Leds;
        for (int i = 0; i < d.Leds; i++) d.Place[i] = (-1, w < 2 ? .5 : i % w / (double)(w - 1));
        return d;
    }

    /// <summary>Works out which keys of the picture each LED is made of.</summary>
    internal static void BuildMix(HubDevice d, SyncDevice s, KbLayout layout)
    {
        double minX = layout.Keys.Min(k => k.X), maxX = layout.Keys.Max(k => k.X), width = maxX - minX;
        var mix = new (int, double)[d.Leds][];
        for (int i = 0; i < d.Leds; i++)
        {
            int key = d.Place[i].key;
            if (s.Keys.TryGetValue(i, out int vk) && layout.FindPhysical(vk) is { } cal) key = cal.Led;
            if (key >= 0) { mix[i] = new[] { (key, 1.0) }; continue; }
            double x = s.Reverse ? 1 - d.Place[i].x : d.Place[i].x;
            x = s.Side switch { "Left" => x * .4, "Middle" => .3 + x * .4, "Right" => .6 + x * .4, _ => x };
            double at = minX + x * width, reach = Math.Max(40, d.Leds == 1 ? width / 2 : width / d.Leds);
            mix[i] = layout.Keys.Where(k => Math.Abs(k.X - at) <= reach).Select(k => (k.Led, 1.0)).ToArray();
        }
        d.Mix = mix;
    }

    /// <summary>Colours of one device for a picture. A strip LED shows a column of keys: half the average, half the brightest, so a single burst is still clearly visible.</summary>
    internal static byte[] Paint(HubDevice d, (double r, double g, double b)[] pic, double bright)
    {
        var o = new byte[d.Leds * 3];
        for (int i = 0; i < d.Leds; i++)
        {
            var m = d.Mix[i]; if (m.Length == 0) continue;
            double r = 0, g = 0, b = 0, best = -1; (double r, double g, double b) top = default;
            foreach (var (led, _) in m) { var c = pic[led]; r += c.r; g += c.g; b += c.b; double v = Math.Max(c.r, Math.Max(c.g, c.b)); if (v > best) { best = v; top = c; } }
            int n = m.Length;
            o[3 * i] = KeyboardLights.B((r / n + top.r) / 2 * bright); o[3 * i + 1] = KeyboardLights.B((g / n + top.g) / 2 * bright); o[3 * i + 2] = KeyboardLights.B((b / n + top.b) / 2 * bright);
        }
        return o;
    }

    // ---------------------------------------------------------------- work
    void Loop(ManualResetEvent me)
    {
        long nextTry = 0;
        var clock = Stopwatch.StartNew();
        while (!me.WaitOne(0))
        {
            double began = clock.Elapsed.TotalMilliseconds;
            try
            {
                if (relook || (client == null && cfg.OpenRgb && Environment.TickCount64 >= nextTry)) { bool all = relook; relook = false; nextTry = Environment.TickCount64 + 5000; Look(all, me); }
                if (client != null)
                {
                    try
                    {
                        Action<OpenRgbClient>[] jobs; lock (clientJobs) { jobs = clientJobs.ToArray(); clientJobs.Clear(); }
                        foreach (var j in jobs) j(client);
                        client.Drain();
                        if (client.DevicesChanged) { me.WaitOne(300); LoadOpenRgb(client); }
                    }
                    catch (Exception e) { LoseOpenRgb(e.Message); }
                }
                Draw();
            }
            catch (Exception e) { Log.Write("hub: " + e.Message); me.WaitOne(1000); }
            // an idle picture needs no 30 pictures per second
            double rest = (over != null ? 33 : Native.FullScreenGame ? 66 : scene.Moving ? 33 : 120) - (clock.Elapsed.TotalMilliseconds - began);
            me.WaitOne((int)Math.Max(4, rest));
        }
        foreach (var d in Devices) if (d.Taken) try { d.GiveBack?.Invoke(); } catch { }
        LetMouseGo();
        client?.Dispose(); client = null; orgb.Clear();
        lock (gate) devices = new();
        OpenRgbStatus = "off";
    }

    void Look(bool all, ManualResetEvent me)
    {
        if (all)
        {
            var net = cfg.Lights.ToArray().Where(l => !string.IsNullOrWhiteSpace(l.Address)).AsParallel().AsOrdered().WithDegreeOfParallelism(8).Select(l => { try { return FromNet(l); } catch { return null; } }).Where(d => d != null).Select(d => d!).DistinctBy(d => d.Id).ToList();
            Replace(d => !d.Id.StartsWith("orgb:"), net);
        }
        if (!cfg.OpenRgb) { if (client != null) LoseOpenRgb("off"); OpenRgbStatus = "off"; return; }
        if (client != null)
        {
            // no answer means the connection is no longer usable: drop it, and the loop connects again
            if (all) try { LoadOpenRgb(client); } catch (Exception e) { LoseOpenRgb(e.Message); }
            return;
        }
        var c = new OpenRgbClient();
        try
        {
            c.Connect(cfg.OpenRgbHost, cfg.OpenRgbPort);
            client = c;
            LoadOpenRgb(c);
        }
        catch (Exception)
        {
            c.Dispose(); client = null;
            bool here = IsThisPc(cfg.OpenRgbHost);
            if (here && cfg.StartOpenRgb && StartOpenRgb(cfg.OpenRgbPort)) OpenRgbStatus = "starting OpenRGB…";
            else if (here && Process.GetProcessesByName("OpenRGB").Length > 0) OpenRgbStatus = "OpenRGB is open, but its SDK server is off. Close OpenRGB so InputFX can start it, or press Start Server in its SDK Server tab.";
            else OpenRgbStatus = here && FindOpenRgb() == null ? "OpenRGB is not installed" : "waiting for OpenRGB";
        }
    }

    void LoadOpenRgb(OpenRgbClient c)
    {
        var list = new List<HubDevice>(); var seen = new Dictionary<string, int>();
        orgb.Clear();
        foreach (var o in c.GetDevices())
        {
            var id = "orgb:" + o.Name + (o.Serial.Length > 0 ? "|" + o.Serial : "");
            seen[id] = seen.GetValueOrDefault(id) + 1; if (seen[id] > 1) id += "#" + seen[id];
            if (o.ActiveMode != o.LiveMode) ownMode[id] = o.ActiveMode;
            else if (ownMode.TryGetValue(id, out int m) && m < o.Modes.Count) o.ActiveMode = m;
            orgb[id] = o;
            list.Add(FromOpenRgb(o, c, id, scene.Layout, cfg.MouseColors));
        }
        Replace(d => d.Id.StartsWith("orgb:"), list);
        OpenRgbStatus = $"connected, {list.Count} device" + (list.Count == 1 ? "" : "s");
        Log.Write("openrgb: " + OpenRgbStatus);
    }

    void LoseOpenRgb(string why)
    {
        Log.Write("openrgb lost: " + why);
        client?.Dispose(); client = null; orgb.Clear();
        OpenRgbStatus = "connection lost, trying again";
        Replace(d => d.Id.StartsWith("orgb:"), new());
    }

    void Replace(Func<HubDevice, bool> which, List<HubDevice> with)
    {
        foreach (var d in with) if (d.CanSync) BuildMix(d, cfg.For(d.Id), scene.Layout);
        if (mouseHeld && devices.FirstOrDefault(d => which(d) && d.IsOwnMouse) is { } was && !with.Any(d => d.IsOwnMouse && d.CanSync))
        {
            if (was.Taken && client != null) try { was.GiveBack?.Invoke(); } catch { }
            LetMouseGo();
        }
        lock (gate) devices = devices.Where(d => !which(d)).Concat(with).ToList();
        DevicesUpdated?.Invoke();
    }

    // the Galahad mouse has one owner at a time: this hub, InputFX's own live lighting or a save
    bool mouseHeld;
    bool HoldMouse() => mouseHeld || (mouseHeld = HwLab.MouseGate.Wait(0));
    void LetMouseGo() { if (mouseHeld) { mouseHeld = false; HwLab.MouseGate.Release(); } }

    void Draw()
    {
        var list = Devices; bool game = Native.FullScreenGame;
        if (remix) { remix = false; foreach (var d in list) if (d.CanSync) BuildMix(d, cfg.For(d.Id), scene.Layout); }
        (double r, double g, double b)[]? pic = null;
        var ov = over;
        foreach (var d in list)
        {
            if (!d.CanSync) continue;
            var s = cfg.For(d.Id);
            bool shown = ov != null && ov.Item1 == d.Id;
            try
            {
                if (!s.Enabled && !shown)
                {
                    if (d.Taken) { d.GiveBack?.Invoke(); d.Taken = false; d.LastSent = null; if (d.IsOwnMouse) LetMouseGo(); }
                    continue;
                }
                long now = Environment.TickCount64;
                if (now - d.LastSendAt < (game ? Math.Max(d.MinGapMs, d.GameGapMs) : d.MinGapMs)) continue;
                if (d.IsOwnMouse && !HoldMouse()) continue;
                if (!d.Taken) { d.TakeOver?.Invoke(); d.Taken = true; }
                byte[] rgb;
                if (shown && ov!.Item2.Length == d.Leds * 3) rgb = ov.Item2;
                else rgb = Paint(d, pic ??= scene.Frame(), Math.Clamp(s.Brightness, 0, 100) * Math.Clamp(cfg.Brightness, 0, 100) / 10000.0);
                // unchanged colours are repeated once a second (WLED needs a sign of life, others may have been reset)
                if (d.LastSent != null && now - d.LastSendAt < 1000 && rgb.AsSpan().SequenceEqual(d.LastSent)) continue;
                d.Send!(rgb); d.LastSent = rgb; d.LastSendAt = now; d.Errors = 0;
            }
            catch (Exception e)
            {
                d.LastSendAt = Environment.TickCount64 + 2000;
                if (d.Id.StartsWith("orgb:")) { LoseOpenRgb(e.Message); return; }
                if (d.Errors++ == 0) Log.Write($"{d.Name}: {e.Message}");
            }
        }
    }

    public void Dispose() => Enable(false, true);
}
