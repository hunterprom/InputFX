using System.Diagnostics;
using System.IO;
using System.Reflection;
using HidSharp;

namespace InputFX;

/// <summary>Key positions and LED indices of the EXCALIBUR (SINOWEALTH 258A:019D) keyboard, parsed from the vendor's KB.ini.</summary>
public sealed class KbLayout
{
    public sealed record KeyInfo(int Vk, double X, double Y, int Led, double W = 32, double H = 32);
    public List<KeyInfo> Keys { get; } = new();
    public Dictionary<int, KeyInfo> ByVk { get; } = new();
    public const int LedCount = 126;

    // keys this 104-key picture does not have, and the closest key it does have
    static readonly Dictionary<int, int> Near = new() { [0x2C] = 0x2E, [0x91] = 0x2E, [0x13] = 0x2D, [0x24] = 0x2D, [0x21] = 0x23, [0x22] = 0x23, [0xE2] = 0x5A, [0x5D] = 0xA3, [0x5C] = 0xA5 };

    /// <summary>The key for a press on any keyboard and any language layout: by physical place, then by code, then by nearest neighbour.</summary>
    public KeyInfo? Find(InputEvt e) => FindPhysical(PhysicalKey.Of(e.Vk, e.Scan, e.Ext)) ?? FindPhysical(e.Vk);
    public KeyInfo? FindPhysical(int vk) => byPhysical.TryGetValue(vk, out var k) ? k : Near.TryGetValue(vk, out int n) && byPhysical.TryGetValue(n, out k) ? k : null;
    readonly Dictionary<int, KeyInfo> byPhysical = new();

    public static KbLayout Load()
    {
        var l = new KbLayout();
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("layout.csv");
        if (s == null) return l;
        using var r = new StreamReader(s);
        string? line;
        while ((line = r.ReadLine()) != null)
        {
            line = line.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("vk")) continue;
            var f = line.Split(',');
            if (f.Length < 6) continue;
            try
            {
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                int vk = int.Parse(f[0], ci); double x = double.Parse(f[1], ci), y = double.Parse(f[2], ci), w = double.Parse(f[3], ci), h = double.Parse(f[4], ci); int led = int.Parse(f[5], ci);
                if (led < 0 || led >= LedCount) continue;
                var k = new KeyInfo(vk, x, y, led, w, h);
                l.Keys.Add(k);
                l.byPhysical.TryAdd(vk, k);
                if (vk != 0xFA && vk != 0xFD) l.ByVk.TryAdd(vk, k);
            }
            catch { }
        }
        return l;
    }
}

public sealed class KbStatus
{
    public bool Connected;
    public double LastFrameMs;
    public long Frames;
    public string Message = "";
}

/// <summary>
/// The one picture every light shows: background, built-in mode, music, alerts and key bursts, drawn on a virtual keyboard.
/// The keyboard, OpenRGB devices and room lights all take their colours from here at the same moment, which keeps them in step.
/// </summary>
public sealed class Scene
{
    public KbLayout Layout { get; } = KbLayout.Load();
    readonly object gate = new();
    readonly List<(KbLayout.KeyInfo key, long t0, double r, double g, double b, double hue)> bursts = new();
    KeyboardHw cfg = new();
    readonly long start = Stopwatch.GetTimestamp();
    readonly Random rng = new();
    int beatsSeen = -1;
    /// <summary>When set (mini games, tests), every frame comes from here.</summary>
    public volatile Func<(double r, double g, double b)[]>? External;
    /// <summary>Something new to draw.</summary>
    public event Action? Changed;

    public KeyboardHw Settings => cfg;
    double Now => (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;

    public void Set(KeyboardHw c) { lock (gate) cfg = c; Changed?.Invoke(); }

    public void Press(InputEvt e)
    {
        if (External != null) return;
        TypingMeter.Instance.Press();
        // keys that sit nowhere on this picture (media keys, macro keys) still react, from the middle
        var key = Layout.Find(e) ?? Centre;
        Garden.Instance.Press(key);
        AddBurst(key);
    }

    KbLayout.KeyInfo? centre;
    KbLayout.KeyInfo Centre => centre ??= Layout.Keys.OrderBy(k => Math.Abs(k.X - 300) + Math.Abs(k.Y - 150)).First();

    /// <summary>A burst on the bottom row of keys at a horizontal fraction (0 = left edge, 1 = right edge). Used by cross-device ripples.</summary>
    public void BurstAtX(double frac)
    {
        if (External != null) return;
        double minX = Layout.Keys.Min(k => k.X), maxX = Layout.Keys.Max(k => k.X), maxY = Layout.Keys.Max(k => k.Y);
        double tx = minX + Math.Clamp(frac, 0, 1) * (maxX - minX);
        AddBurst(Layout.Keys.Where(k => k.Y > maxY - 40).OrderBy(k => Math.Abs(k.X - tx)).First());
    }

    public void MousePress() { if (cfg.OnMouse && External == null) AddBurst(Centre); }

    void AddBurst(KbLayout.KeyInfo key)
    {
        lock (gate)
        {
            double r, g, b;
            switch (cfg.BurstColorMode)
            {
                case "Random": (r, g, b) = Col.Hsv(rng.NextDouble() * 360, .9, 1); break;
                case "Rainbow": (r, g, b) = Col.Hsv(Now * 120, .9, 1); break;
                default:
                    if (cfg.RainbowBurst) (r, g, b) = Col.Hsv(rng.NextDouble() * 360, .9, 1);
                    else { var c = Col.Parse(cfg.BurstColor, System.Windows.Media.Color.FromRgb(255, 106, 0)); (r, g, b) = (c.R / 255.0, c.G / 255.0, c.B / 255.0); }
                    break;
            }
            bursts.Add((key, Stopwatch.GetTimestamp(), r, g, b, Now * 70 % 360));
            if (bursts.Count > 24) bursts.RemoveAt(0);
        }
        Changed?.Invoke();
    }

    /// <summary>True while the picture is changing by itself.</summary>
    public bool Moving
    {
        get
        {
            if (External != null) return true;
            lock (gate)
            {
                Expire();
                var c = cfg;
                return bursts.Count > 0 || c.UseHwMode || c.AudioEnabled || c.Base is "Rainbow" or "Breathing" or "Typing" or "Garden" || c.Base.StartsWith("Anim:") || AlertHub.Busy;
            }
        }
    }

    void Expire()
    {
        double life = cfg.UseHwMode ? 2 : Math.Max(150, cfg.DurationMs) / 1000.0 * 100 / Math.Clamp(cfg.BurstSpeedPercent, 25, 400);
        long now = Stopwatch.GetTimestamp();
        bursts.RemoveAll(x => now - x.t0 > life * Stopwatch.Frequency);
    }

    /// <summary>Colours of the whole picture right now, brightness included.</summary>
    public (double r, double g, double b)[] Frame()
    {
        var ext = External;
        if (ext != null) return ext();
        KeyboardHw c; List<(KbLayout.KeyInfo key, double age, double r, double g, double b, double hue)> live;
        AudioFrame? audio = null;
        c = cfg;
        if (c.AudioEnabled && !c.UseHwMode)
        {
            audio = AudioAnalyzer.Instance.Snapshot();
            bool beat; lock (gate) { beat = beatsSeen >= 0 && audio.Beats != beatsSeen; beatsSeen = audio.Beats; }
            if (beat && c.AudioStyle == "Bass") AddBurst(Layout.Keys[rng.Next(Layout.Keys.Count)]);
        }
        lock (gate)
        {
            Expire();
            long now = Stopwatch.GetTimestamp();
            live = bursts.Select(b => (b.key, (now - b.t0) / (double)Stopwatch.Frequency, b.r, b.g, b.b, b.hue)).ToList();
        }
        double bright;
        (double r, double g, double b)[] rgb;
        if (c.UseHwMode)
        {
            rgb = HwSim.Frame(c.HwMode, Now * HwSim.SpeedFactor[Math.Clamp(c.HwSpeed, 0, 4)], Layout, live.Select(b => (b.key, b.age, b.hue)));
            AlertHub.Apply(rgb, Layout, Now);
            bright = 0.2 + 0.2 * Math.Clamp(c.HwBrightness, 0, 4);
        }
        else
        {
            rgb = KbCompose.Compute(Layout, c, live.Select(b => (b.key, b.age, b.r, b.g, b.b)), Now, audio);
            bright = Math.Clamp(c.Brightness, 0, 100) / 100.0;
        }
        for (int i = 0; i < rgb.Length; i++) rgb[i] = (rgb[i].r * bright, rgb[i].g * bright, rgb[i].b * bright);
        return rgb;
    }
}

/// <summary>
/// Streams per-key colours to the keyboard (vendor command 0x08, feature report 9, 520 bytes).
/// The keyboard accepts about 7 frames per second, so bursts are rendered from wall-clock time at each send.
/// </summary>
public sealed class KeyboardLights : IDisposable
{
    public Scene Scene { get; } = new();
    public KbLayout Layout => Scene.Layout;
    public KbStatus Status { get; } = new();

    readonly object ctl = new();
    Thread? worker;
    volatile Session? session;
    bool enabled;
    readonly AutoResetEvent wake = new(false);
    /// <summary>Calibration: for each light of the keyboard, the light of the standard layout it stands for. null = standard.</summary>
    public volatile int[]? Map;
    /// <summary>Calibration: raw light colours, sent as they are.</summary>
    volatile Func<(double r, double g, double b)[]>? raw;

    sealed class Session { public readonly ManualResetEvent Stop = new(false); }

    public KeyboardLights() { Scene.Changed += () => wake.Set(); }

    public bool Active => session != null;

    public void Configure(KeyboardHw c)
    {
        Scene.Set(c);
        lock (ctl) { enabled = c.Enabled && !c.UseHwMode; Update(); }
    }

    /// <summary>Takes over the picture (used by the games and light tests). Pass null to give it back.</summary>
    public void SetExternal(Func<(double r, double g, double b)[]>? source) { Scene.External = source; lock (ctl) Update(); wake.Set(); }
    /// <summary>Shows raw light numbers, ignoring the calibration. Pass null to stop.</summary>
    public void SetRaw(Func<(double r, double g, double b)[]>? source) { raw = source; lock (ctl) Update(); wake.Set(); }

    void Update()
    {
        bool want = enabled || Scene.External != null || raw != null;
        if (want && session == null)
        {
            var s = session = new Session();
            worker = new Thread(() => Loop(s)) { IsBackground = true, Name = "kb-lights" };
            worker.Start();
        }
        else if (!want) StopSession();
        wake.Set();
    }

    // Does not wait for the picture that is on its way (that takes 0.14 s). Nothing can follow it: the loop looks at Stop again
    // inside KeyboardGate, which a mode save also holds.
    void StopSession()
    {
        var s = session; if (s == null) return;
        session = null;
        s.Stop.Set();
    }

    /// <summary>Stops sending to the keyboard until the next Configure.</summary>
    public void Stop() { lock (ctl) { enabled = false; StopSession(); } }

    /// <summary>Every connected EXCALIBUR keyboard interface, the cable first. With the cable and the wireless dongle both plugged in, the dongle has no keyboard behind it.</summary>
    public static List<HidDevice> FindDevices()
    {
        var res = new List<HidDevice>();
        foreach (var d in DeviceList.Local.GetHidDevices(0x258A))
            try { if (d.ProductID is 0x019D or 0x0150 && d.GetMaxFeatureReportLength() == 520) res.Add(d); } catch { }
        return res.OrderBy(d => d.ProductID == 0x019D ? 0 : 1).ToList();
    }

    void Loop(Session me)
    {
        var frame = new byte[520];
        HidStream? stream = null;
        int failures = 0, pick = 0;
        long lastSend = 0;
        bool lastWasMoving = true;
        var waits = new WaitHandle[] { me.Stop, wake };
        string lastError = "";
        while (!me.Stop.WaitOne(0))
        {
            bool moving = raw != null || Scene.Moving;
            // a still picture is sent once, then repeated every 2 seconds to keep the software lighting alive
            if (!moving && !lastWasMoving && stream != null && WaitHandle.WaitAny(waits, 500) == WaitHandle.WaitTimeout && Stopwatch.GetTimestamp() - lastSend < 2 * Stopwatch.Frequency) continue;
            if (me.Stop.WaitOne(0)) break;
            try
            {
                if (stream == null)
                {
                    var found = FindDevices();
                    if (found.Count == 0) throw new IOException("EXCALIBUR keyboard not found");
                    var dev = found[pick % found.Count];
                    stream = dev.Open();
                    Log.Write($"keyboard stream opened ({dev.ProductID:X4})");
                }
                Header(frame);
                var r = raw;
                Pack(frame, r != null ? r() : Scene.Frame(), r != null ? null : Map);
                var sw = Stopwatch.StartNew();
                lock (HwLab.KeyboardGate)
                {
                    if (me.Stop.WaitOne(0)) break;
                    stream.SetFeature(frame);
                }
                Status.Connected = true; Status.Message = "connected";
                Status.LastFrameMs = sw.Elapsed.TotalMilliseconds; Status.Frames++;
                lastSend = Stopwatch.GetTimestamp();
                lastWasMoving = moving;
                failures = 0; lastError = "";
            }
            catch (Exception e)
            {
                try { stream?.Dispose(); } catch { }
                stream = null; pick++; failures++;
                Status.Connected = false; Status.Message = e.Message;
                if (e.Message != lastError) { lastError = e.Message; Log.Write("kb send: " + e.Message); }
                me.Stop.WaitOne(Math.Min(4000, 150 << Math.Min(failures, 5))); // wait on Stop only: key presses must not turn this into a flood of retries
            }
        }
        try { stream?.Dispose(); } catch { }
        if (session == null) Status.Connected = false;
    }

    static void Header(byte[] f) { Array.Clear(f); f[0] = 9; f[1] = 8; f[4] = 1; f[6] = 0x7A; f[7] = 0x01; }

    internal static void Pack(byte[] f, (double r, double g, double b)[] rgb, int[]? map)
    {
        for (int i = 0; i < KbLayout.LedCount; i++)
        {
            int src = map != null && i < map.Length ? map[i] : i;
            var c = src >= 0 && src < rgb.Length ? rgb[src] : default;
            f[8 + i * 3] = B(c.r); f[9 + i * 3] = B(c.g); f[10 + i * 3] = B(c.b);
        }
    }

    internal static byte B(double v) => (byte)(Math.Clamp(v, 0, 1) * 255);

    public void Dispose() { raw = null; Stop(); worker?.Join(1500); }
}
