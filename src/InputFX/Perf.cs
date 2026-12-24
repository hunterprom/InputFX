using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using System.Windows.Threading;

namespace InputFX;

/// <summary>Speed measurements, run with: InputFX.exe --perf. Writes perf.txt next to the config. Touches no device and draws outside the visible screen.</summary>
public static class Perf
{
    static readonly System.Text.StringBuilder sb = new();

    static void Time(string name, int n, Action a)
    {
        a(); // first call compiles
        long bytes = GC.GetAllocatedBytesForCurrentThread(); var sw = Stopwatch.StartNew(); double worst = 0;
        for (int i = 0; i < n; i++) { double t = sw.Elapsed.TotalMilliseconds; a(); worst = Math.Max(worst, sw.Elapsed.TotalMilliseconds - t); }
        sb.AppendLine($"{name}: {sw.Elapsed.TotalMilliseconds / n:F3} ms each, worst {worst:F2} ms, {(GC.GetAllocatedBytesForCurrentThread() - bytes) / n / 1024.0:F1} KB");
    }

    static void Pump(double seconds, Action? each = null, double everyMs = 100)
    {
        var f = new DispatcherFrame(); var sw = Stopwatch.StartNew();
        var t = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(everyMs) };
        t.Tick += (_, _) => { if (sw.Elapsed.TotalSeconds > seconds) { t.Stop(); f.Continue = false; } else each?.Invoke(); };
        t.Start(); Dispatcher.PushFrame(f);
    }

    static void Effects(string name, ScreenFx fx, double everyMs)
    {
        var c = new FxController(); var rng = new Random(5);
        // same size as the screen, but outside of it: the test never covers what you are doing
        var area = new System.Drawing.Rectangle(-20000, -20000, 2560, 1440); FxController.TestArea = area;
        void Go() => c.Spawn(fx, area.Left + 300 + rng.Next(area.Width - 600), area.Top + 300 + rng.Next(area.Height - 600), false);
        Pump(1, Go, everyMs);
        var me = Process.GetCurrentProcess(); var cpu = me.TotalProcessorTime; var sw = Stopwatch.StartNew();
        // how long the window thread is busy at a time: this is what a click or a key would wait for
        double stall = 0, sum = 0; int n = 0; bool stop = false; var ui = Dispatcher.CurrentDispatcher;
        var probe = new Thread(() => { while (!stop) { var s = Stopwatch.StartNew(); ui.Invoke(() => { }, DispatcherPriority.Input); double d = s.Elapsed.TotalMilliseconds; stall = Math.Max(stall, d); sum += d; n++; Thread.Sleep(5); } }) { IsBackground = true };
        FxController.Frames = new(); probe.Start();
        Pump(3, Go, everyMs);
        stop = true; var seen = FxController.Frames!; FxController.Frames = null; Pump(0.05);
        var gaps = seen.Zip(seen.Skip(1), (a, b) => (b - a) * 1000.0 / Stopwatch.Frequency).OrderBy(x => x).ToList(); me.Refresh();
        sb.AppendLine($"{name}: {gaps.Count / sw.Elapsed.TotalSeconds:F0} pictures/s, gap median {gaps[gaps.Count / 2]:F1} ms, slowest 5% over {gaps[(int)(gaps.Count * .95)]:F1} ms, worst {gaps[^1]:F0} ms; CPU {(me.TotalProcessorTime - cpu).TotalSeconds / sw.Elapsed.TotalSeconds * 100:F0}% of a core; window thread wait avg {sum / Math.Max(1, n):F1} ms, worst {stall:F0} ms");
        c.Shutdown(); Pump(0.2);
    }

    /// <summary>One explosion in the middle of the real screen (InputFX.exe --fxshow), to see that it blends in properly.</summary>
    public static void Show()
    {
        var c = new FxController(); var a = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        c.Spawn(new ScreenFx { Sound = false, DurationMs = 1200 }, a.Left + a.Width / 2, a.Top + a.Height / 2, false);
        Pump(2);
    }

    public static void Run(string? settings)
    {
        try
        {
            var cfg = settings != null ? System.Text.Json.JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(settings))! : ConfigStore.Load(); var k = cfg.Profiles[0].Keyboard;
            var g = new GameGuard(); Time("game check", 5, () => { Thread.Sleep(710); var s = Stopwatch.StartNew(); g.Check(); check = Math.Max(check, s.Elapsed.TotalMilliseconds); });
            sb.AppendLine($"  of which the check itself, worst: {check:F1} ms");
            Time("other RGB programs check", 5, () => SyncView.Conflicts());
            Time("own process info", 20, () => { var p = Process.GetCurrentProcess(); _ = p.WorkingSet64; });
            Time("find keyboard", 5, () => KeyboardLights.FindDevices());
            var json = new System.Text.Json.JsonSerializerOptions(); Time("settings compare", 50, () => System.Text.Json.JsonSerializer.Serialize(cfg, json));
            foreach (var (b, st) in new[] { ("Garden", "Key"), ("Anim:13", "Ripple"), ("Off", "Explosion"), ("Typing", "Fireworks") })
            {
                var s = new Scene(); s.Set(new KeyboardHw { Enabled = true, Base = b, Style = st, RadiusKeys = 20, DurationMs = 60000 });
                foreach (var key in s.Layout.Keys.Take(24)) s.Press(new InputEvt(InputKind.Key, key.Vk, "", false, 0, 0));
                Time($"lights picture {b} + 24 bursts {st}", 200, () => s.Frame());
            }
            var pv = new KbPreview { UseStream = true, Stream = k }; pv.Measure(new System.Windows.Size(860, 250)); pv.Arrange(new System.Windows.Rect(0, 0, 860, 250));
            Time("keyboard preview, one picture", 200, () => pv.Animate());
            var fx = cfg.Profiles[0].Screen;
            Effects("effects, your settings, 10 per second", fx, 100);
            Effects("effects, explosion, 10 per second", new ScreenFx { Style = "Explosion", Particles = 60, DurationMs = 900, SizePercent = 150, Sound = false }, 100);
        }
        catch (Exception e) { sb.AppendLine("FAILED: " + e); Environment.ExitCode = 1; }
        File.WriteAllText(Path.Combine(ConfigStore.Dir, "perf.txt"), sb.ToString());
    }
    static double check;
}
