using System.Drawing;
using System.Drawing.Drawing2D;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace InputFX;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Contains("--selftest")) { SelfTest.Run(args.SkipWhile(a => a != "--selftest").Skip(1).FirstOrDefault()); return; }
        if (args.Contains("--fxshow")) { Perf.Show(); return; }
        if (args.Contains("--perf")) { Perf.Run(args.SkipWhile(x => x != "--perf").Skip(1).FirstOrDefault()); return; }
        if (args.Contains("--mouse-restore")) { var res = MouseLive.RestoreNow(ConfigStore.Load().LastMouseVariant); Log.Write("mouse-restore: " + res); return; }
        using var mutex = new Mutex(true, "InputFX.SingleInstance.7c1f", out bool first);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, "InputFX.Show.7c1f");
        if (!first)
        {
            // already running: ask that one to leave background mode and open its window
            if (!args.Contains("--minimized")) { Native.AllowSetForegroundWindow(-1); show.Set(); }
            return;
        }
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Log.Write("exit"); } catch { } };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("unhandled: " + e.ExceptionObject);
        var app = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) => { Log.Write("ui exception: " + e.Exception); e.Handled = true; };
        var host = new AppHost(app, args.Contains("--minimized"));
        // the installer and the uninstaller set this event, so that InputFX closes the normal way and its files are free
        using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, "InputFX.Quit.7c1f");
        var quitWaiter = ThreadPool.RegisterWaitForSingleObject(quit, (_, _) => app.Dispatcher.BeginInvoke(host.Quit), null, Timeout.Infinite, true);
        var waiter = ThreadPool.RegisterWaitForSingleObject(show, (_, _) => app.Dispatcher.BeginInvoke(host.ShowWindow), null, Timeout.Infinite, false);
        app.SessionEnding += (_, _) => { ConfigStore.Save(host.Config); HwLab.WaitForSave(); };
        int ti = Array.IndexOf(args, "--tab");
        if (ti >= 0 && ti + 1 < args.Length && int.TryParse(args[ti + 1], out int tab)) app.Dispatcher.BeginInvoke(() => { host.ShowWindow(); host.SelectTab(tab); }, DispatcherPriority.ApplicationIdle);
        app.Run();
        waiter.Unregister(null);
        quitWaiter.Unregister(null);
        host.Dispose();
        HwLab.WaitForSave();
    }
}

public sealed class AppHost : IDisposable
{
    public AppConfig Config { get; }
    public Engine Engine { get; }
    public FxController Fx { get; }
    public KeyboardLights Lights { get; }
    public GameRunner Games { get; } = new();
    public MouseLive Mouse { get; } = new();
    public GameGuard Guard { get; } = new();
    public AlertHub Alerts { get; private set; } = null!;
    public AutoRunner Auto { get; }
    public RgbHub Hub { get; }

    readonly System.Windows.Application app;
    readonly WinForms.NotifyIcon tray;
    MainWindow? window;
    readonly DispatcherTimer saveTimer = new() { Interval = TimeSpan.FromMilliseconds(800) };
    string lastJson = "", lastProfileJson = "", lastTools = "";
    static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public AppHost(System.Windows.Application a, bool startMinimized)
    {
        app = a;
        Config = ConfigStore.Load();
        Engine = new Engine(Config);
        Fx = new FxController();
        Lights = new KeyboardLights();
        Hub = new RgbHub(Config.Sync, Lights.Scene);
        ApplyCalibration();
        Fx.SetupSound(Engine.Active.Screen);
        ApplyKeyboard(Engine.Active);

        Auto = new AutoRunner(Guard);
        Guard.Extra = Config.ExtraGameApps;
        Auto.SetSource(() => Engine.Active.AutoTools);
        Auto.Notice += m => app.Dispatcher.BeginInvoke(() => tray?.ShowBalloonTip(1200, "InputFX", m, WinForms.ToolTipIcon.Info));
        Auto.Post = Engine.Post;
        Engine.Paused += Auto.StopAll;
        Engine.EnabledChanged += _ => UpdateTray();
        Engine.Resumed += () => { ApplyKeyboard(Engine.Active); ApplyMouse(Engine.Active); Hub.Reconnect(); };
        Engine.AutoKeyFilter = Auto.Key;
        Engine.MacroGuard = () => Guard.Check();
        Garden.Instance.Load(Config.Garden); Config.Garden = Garden.Instance.Growth;
        Alerts = new AlertHub { Config = () => Config.Alerts };
        Alerts.Raised += (title, color) => app.Dispatcher.BeginInvoke(() =>
        {
            tray?.ShowBalloonTip(2500, "InputFX", title, WinForms.ToolTipIcon.Info);
            if (Engine.Active.Mouse.ClickPulse && !Config.Resting) Mouse.Pulse();
        });
        Engine.GameKeyFilter = Games.Key;
        Mouse.RestoreVariant = () => Config.LastMouseVariant;
        ApplyMouse(Engine.Active);
        Games.SaveScore = (name, score) => { if (!Config.HighScores.TryGetValue(name, out int best) || score > best) Config.HighScores[name] = score; };
        Games.Stopped += () => { Lights.SetExternal(null); Config.LastKbSig = ""; ApplyKeyboard(Engine.Active); };
        Engine.Pressed += OnInput;
        Engine.ProfileChanged += p =>
        {
            Fx.SetupSound(p.Screen);
            Auto.StopAll();
            ApplyKeyboard(p);
            ApplyMouse(p);
            UpdateTray();
            Remember();
        };
        Engine.Notice += msg => tray?.ShowBalloonTip(1500, "InputFX", msg, WinForms.ToolTipIcon.Info);

        tray = new WinForms.NotifyIcon { Icon = MakeIcon(), Visible = true, Text = "InputFX" };
        tray.MouseClick += (_, e) => { if (e.Button == WinForms.MouseButtons.Left) ShowWindow(); };
        tray.ContextMenuStrip = new WinForms.ContextMenuStrip();
        tray.ContextMenuStrip.Opening += (_, _) => BuildMenu();
        UpdateTray();

        lastJson = JsonSerializer.Serialize(Config, Json);
        Remember();
        saveTimer.Tick += (_, _) => SaveIfChanged();
        saveTimer.Start();

        if (!startMinimized) app.Dispatcher.BeginInvoke(ShowWindow, DispatcherPriority.ApplicationIdle);
        if (!Config.WizardDone) app.Dispatcher.BeginInvoke(ShowDevices, DispatcherPriority.ApplicationIdle);
    }

    void OnInput(InputEvt e)
    {
        var p = Engine.Active;
        try
        {
            window?.NotePress(e);
            if (Config.Resting || !Engine.Enabled) return;
            Fx.Handle(p, e);
            if (Config.CrossRipples) Cross(e);
            if (p.Mouse.ClickPulse && e.Kind == InputKind.Mouse) Mouse.Pulse();
            if (Lights.Active || Hub.Running)
            {
                if (e.Kind == InputKind.Key && !e.Repeat) Lights.Scene.Press(e);
                else if (e.Kind == InputKind.Mouse) Lights.Scene.MousePress();
            }
        }
        catch (Exception ex) { Log.Write("fx: " + ex.Message); }
    }

    string? writingSig;
    Action? queuedWrite;

    /// <summary>Loads what calibration found into the light drivers.</summary>
    public void ApplyCalibration()
    {
        var keys = Config.Sync.For(NativeKeyboardId).Keys;
        int[]? map = null;
        if (keys.Count > 0)
        {
            map = Enumerable.Range(0, KbLayout.LedCount).ToArray();
            foreach (var kv in keys) if (kv.Key >= 0 && kv.Key < map.Length && Lights.Layout.FindPhysical(kv.Value) is { } k) map[kv.Key] = k.Led;
        }
        Lights.Map = map;
        MouseLive.LeftMask = (byte)Config.MouseMaskLeft; MouseLive.RightMask = (byte)Config.MouseMaskRight;
        Hub.Refresh();
    }
    public const string NativeKeyboardId = "native:excalibur";

    void Remember()
    {
        lastProfileJson = JsonSerializer.Serialize(Engine.Active, Json);
        lastTools = JsonSerializer.Serialize(Engine.Active.AutoTools, Json);
    }

    bool audioHeld;
    /// <summary>Listens to the PC's sound only while something shows it.</summary>
    void UpdateAudio()
    {
        var k = Engine.Active.Keyboard;
        bool want = !Config.Resting && k.AudioEnabled && !k.UseHwMode && (k.Enabled || Hub.Running || window?.IsVisible == true);
        if (want == audioHeld) return;
        audioHeld = want;
        if (want) AudioAnalyzer.Instance.Acquire(); else AudioAnalyzer.Instance.Release();
    }

    public void ApplyKeyboardNow() => ApplyKeyboard(Engine.Active);

    DeviceWizard? wizard;
    public void ShowDevices()
    {
        if (wizard == null || !wizard.IsLoaded) { wizard = new DeviceWizard(this); wizard.Closed += (_, _) => wizard = null; }
        wizard.Show(); wizard.Activate();
    }

    KeyCalibration? keyCal; MouseCalibration? mouseCal;
    public void CalibrateKeyboard()
    {
        if (keyCal != null) { keyCal.Activate(); return; }
        LedProbe? p = KeyboardLights.FindDevices().Count > 0 ? KeyCalibration.ForNative(this) : Hub.Devices.FirstOrDefault(d => d.IsKeyboard && d.CanSync) is { } d ? KeyCalibration.ForHub(this, d) : null;
        if (p == null) { System.Windows.MessageBox.Show("No keyboard with lights InputFX can control was found. Turn on RGB sync first if your keyboard works with OpenRGB.\n\nRemaps, macros and screen effects need no calibration: they work on every keyboard.", "InputFX"); return; }
        keyCal = new KeyCalibration(this, p); keyCal.Closed += (_, _) => keyCal = null; keyCal.Show();
    }
    public void CalibrateMouse()
    {
        if (mouseCal != null) { mouseCal.Activate(); return; }
        mouseCal = new MouseCalibration(this); mouseCal.Closed += (_, _) => mouseCal = null; mouseCal.Show();
    }

    /// <summary>True while the mouse takes its colours from the sync; InputFX's own mouse lighting must stay off then.</summary>
    public bool MouseJoins => Config.Sync.Enabled && Config.Sync.OpenRgb && Config.Sync.MouseColors && !Config.Resting;

    /// <summary>The sync was switched on or off, or its set of devices changed.</summary>
    public void ApplySync()
    {
        ApplyMouse(Engine.Active); // first take our own hands off the mouse
        Hub.Enable(Config.Sync.Enabled && !Config.Resting);
        Hub.Reconnect();
        UpdateAudio();
    }

    public void ApplyMouseNow() => ApplyMouse(Engine.Active);

    void ApplyMouse(Profile p)
    {
        if (Config.Resting || MouseJoins) { Mouse.Enable(false); return; }
        Mouse.AudioReactive = p.Mouse.AudioReactive;
        Mouse.AudioSensitivity = p.Mouse.AudioSensitivity;
        Mouse.Settings = p.Mouse;
        Mouse.Enable(p.Mouse.ClickPulse || p.Mouse.AudioReactive);
    }

    /// <summary>Cross-device ripples: a click sends a wave down the screen to the keyboard; a key press sends one up from the keyboard to the pointer.</summary>
    void Cross(InputEvt e)
    {
        double speed = Math.Max(300, Config.CrossSpeed);
        Native.GetCursorPos(out var cur);
        var sb = WinForms.Screen.FromPoint(new System.Drawing.Point(cur.X, cur.Y)).Bounds;
        if (e.Kind == InputKind.Mouse)
        {
            double dist = Math.Max(60, sb.Bottom - e.Y);
            int ms = (int)(dist / speed * 1000);
            double frac = (e.X - sb.Left) / (double)Math.Max(1, sb.Width);
            Fx.SpawnRing(e.X, e.Y, dist, ms, "Ice", "#6CC4FF");
            Delay(ms, () => Lights.Scene.BurstAtX(frac));
        }
        else if (e.Kind == InputKind.Key && !e.Repeat && Lights.Layout.Find(e) is { } k)
        {
            double minX = Lights.Layout.Keys.Min(x => x.X), maxX = Lights.Layout.Keys.Max(x => x.X);
            int sx = sb.Left + (int)((k.X - minX) / Math.Max(1, maxX - minX) * sb.Width), sy = sb.Bottom - 10;
            double dist = Math.Max(60, Math.Sqrt((cur.X - sx) * (double)(cur.X - sx) + (cur.Y - sy) * (double)(cur.Y - sy)));
            int ms = (int)(dist / speed * 1000);
            Fx.SpawnRing(sx, sy, dist, ms, "Fire");
            Delay(ms, () => { Fx.Spawn(new ScreenFx { Style = "Sparks", Particles = 14, Flash = true, Shockwave = false, DurationMs = 450, SizePercent = 70 }, cur.X, cur.Y, false); if (Engine.Active.Mouse.ClickPulse) Mouse.Pulse(); });
        }
    }

    void Delay(int ms, Action a)
    {
        var tm = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(1, ms)) };
        tm.Tick += (_, _) => { tm.Stop(); try { a(); } catch { } };
        tm.Start();
    }

    /// <summary>
    /// Background mode: the window closes and gives its memory back, everything else keeps running (lights, music, effects, remaps, macros,
    /// synced devices). Only when the user ticked "rest the lights" do the devices go back to their own animations meanwhile.
    /// </summary>
    public void SetBackground(bool on)
    {
        if (Config.Background == on) return;
        Config.Background = on;
        if (on)
        {
            if (window != null) { window.ForceClose = true; window.Close(); window = null; }
            wizard?.Close();
        }
        if (Config.RestLightsInBackground)
        {
            if (on) { if (Games.Running) Games.Stop(); Fx.Shutdown(); }
            Config.LastKbSig = "";
            ApplyKeyboard(Engine.Active);
            ApplyMouse(Engine.Active);
        }
        UpdateAudio();
        if (on)
        {
            tray.ShowBalloonTip(2500, "InputFX", Config.RestLightsInBackground ? "Running in the background. Lights are resting, remaps and macros keep working." : "Running in the background. Everything keeps working. Click the tray icon to open InputFX.", WinForms.ToolTipIcon.Info);
            Delay(1500, () => { if (Config.Background) Native.TrimMemory(); });
        }
        ConfigStore.Save(Config);
        UpdateTray();
    }

    public void StartGame(Game g)
    {
        if (Games.Running) Games.Stop();
        Games.Start(g);
        Lights.SetExternal(Games.LedFrame);
    }


    /// <summary>Applies the profile's keyboard lighting choice: the keyboard's own mode, or our custom stream.</summary>
    public void ApplyKeyboard(Profile p)
    {
        var k = p.Keyboard;
        bool rest = Config.Resting;
        if (rest) Lights.Stop(); else Lights.Configure(k);
        if (rest || k.UseHwMode)
        {
            // nobody asked for a built-in mode on a keyboard InputFX has no driver for
            if (rest && !k.Enabled && !k.UseHwMode) { }
            else
            {
                int mode = rest ? Config.EcoKbMode : k.HwMode;
                WriteKeyboardMode(mode, k.HwSpeed, k.HwBrightness, k.HwColorChosen ? k.HwColor : null, k.HwColorChosen ? k.HwColourful : null);
            }
        }
        else if (k.Enabled) { Config.LastKbSig = ""; queuedWrite = null; } // streaming overrides the stored mode
        Hub.Enable(Config.Sync.Enabled && !rest);
        UpdateAudio();
    }

    /// <summary>Saves a built-in mode into the keyboard. Does nothing when that is what it already has; the newest request always wins.</summary>
    public async void WriteKeyboardMode(int mode, int speed = -1, int bright = -1, string? color = null, bool? colourful = null, bool force = false)
    {
        var sig = $"{mode}|{speed}|{bright}|{color}{colourful}";
        if (writingSig != null) { queuedWrite = writingSig == sig ? null : () => WriteKeyboardMode(mode, speed, bright, color, colourful, force); return; }
        if (!force && Config.LastKbSig == sig) return;
        writingSig = sig;
        var msg = await Task.Run(() => System.Diagnostics.Process.GetProcessesByName("OemDrv").Length > 0 ? "Close the EXCALIBUR Software app first." : HwLab.ApplyKeyboardMode(mode, speed, bright, color, colourful));
        writingSig = null;
        if (msg.Contains("written")) Config.LastKbSig = sig;
        window?.SetLabStatus(msg);
        if (!msg.Contains("written")) Engine_Notice(msg);
        var next = queuedWrite; queuedWrite = null;
        if (next != null) next();
        else if (Lights.Active) Config.LastKbSig = ""; // went back to streaming meanwhile
    }

    /// <summary>Full save of a mouse lighting mode. Live lighting is stopped first so nothing can mix into the save.</summary>
    public async Task<string> WriteMouse(int variant, int speed, IProgress<int>? progress)
    {
        Mouse.Enable(false);
        if (MouseJoins) await Task.Run(() => Hub.Enable(false, true));
        var res = await HwLab.ApplyMouseVariant(variant, progress, speed);
        Hub.Enable(Config.Sync.Enabled && !Config.Resting);
        if (res.Contains("written")) Config.LastMouseVariant = variant;
        ApplyMouse(Engine.Active);
        return res;
    }

    void Engine_Notice(string m) { try { tray.ShowBalloonTip(2000, "InputFX", m, WinForms.ToolTipIcon.Info); } catch { } window?.SetLabStatus(m); }

    void SaveIfChanged()
    {
        try
        {
            var j = JsonSerializer.Serialize(Config, Json);
            if (j == lastJson) return;
            lastJson = j;
            Engine.Post(ConfigStore.Snapshot(Config)); // a slow disk must not hold up the window
            Hub.Refresh();
            Hub.Enable(Config.Sync.Enabled && !Config.Resting);
            UpdateAudio();
            // only a real edit of the profile touches the devices; the growing garden, high scores and so on are just saved
            var oldProfile = lastProfileJson; var oldTools = lastTools;
            Remember();
            if (oldProfile == lastProfileJson) return;
            if (oldTools != lastTools) Auto.StopAll();
            Engine.ProfileEdited();
            Fx.SetupSound(Engine.Active.Screen);
            ApplyKeyboard(Engine.Active);
            ApplyMouse(Engine.Active);
        }
        catch (Exception e) { Log.Write("save: " + e.Message); }
    }

    public void SelectTab(int i) => window?.SelectTab(i);

    public void ShowWindow()
    {
        SetBackground(false);
        if (window == null) { window = new MainWindow(this); window.IsVisibleChanged += (_, _) => UpdateAudio(); }
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        Native.SetForegroundWindow(new System.Windows.Interop.WindowInteropHelper(window).Handle);
    }

    void UpdateTray()
    {
        tray.Text = ("InputFX · " + Engine.Active.Name + (Engine.Enabled ? "" : " (paused)") + (Config.Background ? " · background" : ""));
        if (tray.Text.Length > 63) tray.Text = tray.Text[..63];
    }

    void BuildMenu()
    {
        var m = tray.ContextMenuStrip!;
        m.Items.Clear();
        m.Items.Add("Open settings", null, (_, _) => ShowWindow());
        m.Items.Add("My devices", null, (_, _) => ShowDevices());
        var eco = new WinForms.ToolStripMenuItem("Background mode") { Checked = Config.Background };
        eco.Click += (_, _) => { if (Config.Background) ShowWindow(); else SetBackground(true); };
        m.Items.Add(eco);
        var en = new WinForms.ToolStripMenuItem("Effects and remaps on") { Checked = Engine.Enabled, CheckOnClick = false };
        en.Click += (_, _) => { Engine.Enabled = !Engine.Enabled; UpdateTray(); };
        m.Items.Add(en);
        var sy = new WinForms.ToolStripMenuItem("Sync all RGB devices") { Checked = Config.Sync.Enabled };
        sy.Click += (_, _) => { Config.Sync.Enabled = !Config.Sync.Enabled; ApplySync(); };
        m.Items.Add(sy);
        var pm = new WinForms.ToolStripMenuItem("Profile");
        foreach (var p in Config.Profiles)
        {
            var name = p.Name;
            var it = new WinForms.ToolStripMenuItem(name) { Checked = p == Engine.Active };
            it.Click += (_, _) => Engine.SetActive(name);
            pm.DropDownItems.Add(it);
        }
        m.Items.Add(pm);
        if (Games.Running) m.Items.Add("Stop game", null, (_, _) => Games.Stop());
        m.Items.Add(new WinForms.ToolStripSeparator());
        m.Items.Add("Quit InputFX", null, (_, _) => Quit());
    }

    internal async void Quit()
    {
        ConfigStore.Save(Config);
        if (HwLab.Saving) { tray.ShowBalloonTip(3000, "InputFX", "Finishing the save into your device, then closing.", WinForms.ToolTipIcon.Info); while (HwLab.Saving) await Task.Delay(100); }
        if (window != null) { window.ForceClose = true; window.Close(); }
        tray.Visible = false;
        app.Shutdown();
    }

    // ---------------------------------------------------------------- startup registration
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public bool IsAutoStart()
    {
        try { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue("InputFX") != null; } catch { return false; }
    }

    public void SetAutoStart(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey); // a new Windows account may not have it yet
            if (on) k.SetValue("InputFX", $"\"{Environment.ProcessPath}\" --minimized");
            else k.DeleteValue("InputFX", false);
            Config.StartWithWindows = on;
        }
        catch (Exception e) { Log.Write("autostart: " + e.Message); }
    }

    // ---------------------------------------------------------------- icon
    static Icon MakeIcon()
    {
        var res = typeof(AppHost).Assembly.GetManifestResourceStream("InputFX.ico");
        if (res != null) using (res) return new Icon(res, WinForms.SystemInformation.SmallIconSize);
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);
            var pts = new List<PointF>();
            for (int i = 0; i < 16; i++)
            {
                double a = i * Math.PI / 8 - Math.PI / 2, r = i % 2 == 0 ? 15 : 7;
                pts.Add(new PointF((float)(16 + Math.Cos(a) * r), (float)(16 + Math.Sin(a) * r)));
            }
            using var outer = new SolidBrush(Color.FromArgb(232, 89, 12));
            using var inner = new SolidBrush(Color.FromArgb(255, 212, 59));
            g.FillPolygon(outer, pts.ToArray());
            g.FillEllipse(inner, 9, 9, 14, 14);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    public void Dispose()
    {
        saveTimer.Stop();
        Fx.Dispose();
        Hub.Dispose();
        Lights.Dispose();
        Auto.StopAll();
        Alerts.Dispose();
        Mouse.Dispose();
        Engine.Dispose();
        tray.Dispose();
    }
}
