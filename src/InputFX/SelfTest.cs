using System.IO;

namespace InputFX;

/// <summary>Headless checks, run with: InputFX.exe --selftest. Writes selftest.txt next to the config.</summary>
public static class SelfTest
{
    /// <summary>All checks, or with <paramref name="only"/> just the named ones whose name contains it.</summary>
    public static void Run(string? only = null)
    {
        var sb = new System.Text.StringBuilder(); var clock = System.Diagnostics.Stopwatch.StartNew();
        if (only != null)
        {
            var some = Checks.Where(c => c.Item1.Contains(only, StringComparison.OrdinalIgnoreCase)).ToList();
            if (some.Count == 0) { sb.AppendLine("FAILED: no check is called " + only); Environment.ExitCode = 1; }
            foreach (var (name, test) in some)
                try { var t = clock.Elapsed; test(); sb.AppendLine($"check {name}: ok ({(clock.Elapsed - t).TotalSeconds:F1} s)"); }
                catch (Exception e) { sb.AppendLine($"FAILED {name}: {e}"); Environment.ExitCode = 1; }
            Directory.CreateDirectory(ConfigStore.Dir); File.WriteAllText(Path.Combine(ConfigStore.Dir, "selftest-some.txt"), sb.ToString());
            return;
        }
        try
        {
            // every game plays by itself on its own core
            foreach (var line in GameRunner.Catalog.AsParallel().AsOrdered().Select(make =>
            {
                var rng = new Random();
                var g = make();
                var grid = new Px[Game.W, Game.H];
                g.Reset();
                int overs = 0, maxScore = 0;
                for (int i = 0; i < 60000; i++)
                {
                    if (rng.Next(3) == 0) g.Press((Btn)rng.Next(5));
                    g.Step(); g.Draw(grid);
                    if (g.Over) { overs++; g.Press(Btn.Action); }
                    maxScore = Math.Max(maxScore, g.Score);
                    foreach (var p in grid) if (double.IsNaN(p.R) || double.IsNaN(p.G) || double.IsNaN(p.B)) throw new Exception(g.Name + " produced NaN");
                }
                return $"game {g.Name}: ok, restarts={overs}, bestScore={maxScore}";
            })) sb.AppendLine(line);
            sb.AppendLine($"games: {clock.Elapsed.TotalSeconds:F1} s");

            var layout = KbLayout.Load();
            sb.AppendLine($"layout keys: {layout.Keys.Count}");
            foreach (var style in KbCompose.BurstStyles)
                foreach (var bg in new[] { "Static", "Rainbow", "Anim:3", "Anim:11" })
                {
                    var cfg = new KeyboardHw { Style = style, Base = bg, RadiusKeys = 10, BurstColorMode = "Fire", AudioEnabled = true, AudioStyle = "Equalizer" };
                    var af = new AudioFrame(); for (int i = 0; i < 19; i++) af.Bands[i] = i / 19.0;
                    double sumLit = 0;
                    foreach (double age in new[] { 0.05, 0.3, 0.6 })
                    {
                        var rgb = KbCompose.Compute(layout, cfg, new[] { (layout.Keys[20], age, 1.0, .5, .1) }, 1.0, af);
                        foreach (var c in rgb) { if (double.IsNaN(c.r + c.g + c.b)) throw new Exception($"NaN in {style}/{bg}"); sumLit += c.r + c.g + c.b; }
                    }
                    if (bg == "Static") sb.AppendLine($"burst {style}: ok (energy {sumLit:F0})");
                }

            foreach (var st in MouseLive.ZoneStyles)
                foreach (var idle in new[] { "Off", "All" })
                {
                    var shape = MouseLive.ZoneShape(new MouseHw { PulseStyle = st.Tag, IdleLight = idle });
                    if (shape.Count == 0 || shape.Any(x => x.ms < 5)) throw new Exception("bad pulse shape " + st.Tag);
                }
            sb.AppendLine($"mouse pulse styles: {MouseLive.ZoneStyles.Length} ok");

            var tm = TypingMeter.Instance; for (int i = 0; i < 20; i++) { tm.Press(); Thread.Sleep(80); tm.Update(); }
            var tcfg = new KeyboardHw { Base = "Typing" };
            var tr = KbCompose.Compute(layout, tcfg, Array.Empty<(KbLayout.KeyInfo, double, double, double, double)>(), 1.0, null);
            sb.AppendLine($"typing rhythm: energy {tm.Energy:F2}, streak {tm.Streak}, lit {tr.Count(c => c.r + c.g + c.b > 0.1)} keys");
            Garden.Instance.Press(layout.Keys[5]); Garden.Instance.Press(layout.Keys[9]);
            var gr = KbCompose.Compute(layout, new KeyboardHw { Base = "Garden" }, Array.Empty<(KbLayout.KeyInfo, double, double, double, double)>(), 1.0, null);
            sb.AppendLine($"garden: ok ({gr.Count(c => c.r + c.g + c.b > 0.05)} cells lit)");

            var guard = new GameGuard();
            sb.AppendLine($"game guard: locked={guard.Check()} {guard.Reason}");

            var before = clock.Elapsed;
            var devs = DeviceCatalog.Scan();
            sb.AppendLine($"device scan: {(clock.Elapsed - before).TotalSeconds:F1} s");
            foreach (var line in DeviceCatalog.AnswerTimes()) sb.AppendLine("  " + line);
            sb.AppendLine("devices: " + string.Join("; ", devs.Select(d => $"{d.Kind} {d.Vid:X4}:{d.Pid:X4} {(d.FullSupport ? "supported" : "generic")}")));

            var a = AudioAnalyzer.Instance;
            a.Acquire();
            Thread.Sleep(1500);
            var fr = a.Snapshot();
            sb.AppendLine($"audio: {a.Status}, level {fr.Level:F3}");
            a.Release();

            sb.AppendLine($"before the checks: {clock.Elapsed.TotalSeconds:F1} s");
            foreach (var (name, test) in Checks) { var t = clock.Elapsed; test(); sb.AppendLine($"check {name}: ok ({(clock.Elapsed - t).TotalSeconds:F1} s)"); }

            var f04 = HwLabTemplate();
            sb.AppendLine("kb template frame ok: " + f04);
        }
        catch (Exception e) { sb.AppendLine("FAILED: " + e); Environment.ExitCode = 1; }
        Directory.CreateDirectory(ConfigStore.Dir);
        File.WriteAllText(Path.Combine(ConfigStore.Dir, "selftest.txt"), sb.ToString());
    }

    static void Must(bool ok, string what) { if (!ok) throw new Exception(what); }

    static readonly (string, Action)[] Checks =
    {
        ("background mode is never saved", () =>
        {
            var c = AppConfig.CreateDefault(); c.Background = true;
            var j = System.Text.Json.JsonSerializer.Serialize(c);
            Must(!j.Contains("\"Background\""), "background state is in the settings file");
            // a settings file from the version that did save it
            var old = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(j.Replace("\"Version\":1", "\"Version\":1,\"EcoMode\":true"))!;
            Must(!old.Background && !old.Resting, "an old settings file still starts in the background");
            c.RestLightsInBackground = false; Must(!c.Resting, "background mode must keep the lights running by default");
        }),
        ("remap release", () =>
        {
            var c = AppConfig.CreateDefault(); using var e = new Engine(c, false);
            var block = new RemapRule { Source = "A", Action = "Block" };
            Must(e.HandleRemap(block, "k1", true, false) && e.HandleRemap(null, "k1", false, false), "release after the rule was removed must be swallowed");
            Must(!e.HandleRemap(block, "k2", false, false), "release without a swallowed press must pass");
            Must(!e.HandleRemap(new RemapRule { Source = "A", Action = "Key", Target = "" }, "k3", true, false) && !e.HandleRemap(null, "k3", false, false), "an unfinished rule must not eat the release");
        }),
        ("profile choice", () =>
        {
            var c = AppConfig.CreateDefault(); c.Profiles.Add(new Profile { Name = "X" }); var was = c.ActiveProfile;
            var e = new Engine(c, false); e.SetActive("X", false); Must(e.Active.Name == "X" && c.ActiveProfile == was, "an automatic switch must not replace the chosen profile"); e.Dispose();
        }),
        ("physical keys", () =>
        {
            var l = KbLayout.Load();
            Must(l.Find(new InputEvt(InputKind.Key, 'Y', "", false, 0, 0, 0x2C, false))!.Vk == 'Z', "German layout: the key left of X");
            Must(l.Find(new InputEvt(InputKind.Key, 13, "", false, 0, 0, 0x1C, true))!.Led == 112, "number pad Enter");
            Must(l.Find(new InputEvt(InputKind.Key, 0x24, "", false, 0, 0, 0x47, false))!.Vk == 0x67, "Num 7 with Num Lock off");
            Must(l.Find(new InputEvt(InputKind.Key, 0xE2, "", false, 0, 0, 0x56, false)) != null, "ISO key");
        }),
        ("LED names", () =>
        {
            foreach (var (n, vk) in new[] { ("Key: A", (int)'A'), ("Key: 5", '5'), ("Key: Left Shift", 0xA0), ("Key: Number Pad 7", 0x67), ("Key: Number Pad +", 0x6B), ("Key: Number Pad Enter", 0xFD), ("Key: \\ (ANSI)", 0xDC), ("Key: \\ (ISO)", 0xE2), ("Key: ;", 0xBA), ("Key: F12", 0x7B), ("Key: Up Arrow", 0x26), ("Logo", 0) })
                Must(RgbHub.KeyOfLedName(n) == vk, $"{n} gave {RgbHub.KeyOfLedName(n):X}");
        }),
        ("screen effects let clicks through", () =>
        {
            FxController.TestArea = new System.Drawing.Rectangle(-20000, -20000, 400, 300);
            using var under = new System.Windows.Forms.Form { FormBorderStyle = System.Windows.Forms.FormBorderStyle.None, StartPosition = System.Windows.Forms.FormStartPosition.Manual, Bounds = FxController.TestArea.Value, ShowInTaskbar = false };
            Native.SetWindowPos(under.Handle, IntPtr.Zero, -20000, -20000, 400, 300, Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
            var p = new Native.POINT { X = -19800, Y = -19850 };
            Must(Native.WindowFromPoint(p) == under.Handle, "the test itself does not work here");
            using var c = new FxController();
            for (int round = 0; round < 2; round++) // the second time the window is shown again after hiding
            {
                c.Spawn(new ScreenFx { Sound = false, DurationMs = 400 }, p.X, p.Y, false);
                for (int i = 0; i < 15; i++) { Thread.Sleep(20); System.Windows.Forms.Application.DoEvents(); }
                var h = c.TestWindow(); long ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
                Must(Native.IsWindowVisible(h), "effect window not shown");
                Must((ex & 0x80020) == 0x80020, $"click-through flags missing: {ex:X}");
                Must(Native.WindowFromPoint(p) == under.Handle, "a click would hit the effect window");
                for (int i = 0; i < 130; i++) { Thread.Sleep(20); System.Windows.Forms.Application.DoEvents(); }
                Must(!Native.IsWindowVisible(h), "effect window still open after the effect");
            }
            FxController.TestArea = null;
        }),
        ("switching lights off does not wait", () =>
        {
            var l = new KeyboardLights(); var hub = new RgbHub(new SyncCfg { OpenRgb = false }, l.Scene); hub.Enable(true); Thread.Sleep(100);
            var sw = System.Diagnostics.Stopwatch.StartNew(); hub.Enable(false); hub.Enable(true); hub.Enable(false); Must(sw.ElapsedMilliseconds < 30, $"took {sw.ElapsedMilliseconds} ms");
            hub.Dispose();
        }),
        ("settings are never overwritten by older ones", () =>
        {
            var c = AppConfig.CreateDefault(); var keep = File.Exists(ConfigStore.FilePath) ? File.ReadAllBytes(ConfigStore.FilePath) : null;
            try
            {
                c.CrossSpeed = 1111; var older = ConfigStore.Snapshot(c); c.CrossSpeed = 2222; var newer = ConfigStore.Snapshot(c); newer(); older();
                Must(ConfigStore.Load().CrossSpeed == 2222, "older settings won");
            }
            finally { if (keep != null) File.WriteAllBytes(ConfigStore.FilePath, keep); else File.Delete(ConfigStore.FilePath); }
        }),
        ("return to own mode", () =>
        {
            var d = new OrgbDevice { LiveMode = 0, ActiveMode = 0, Modes = { ("Direct", 32, Array.Empty<byte>()), ("Breathing", 1, Array.Empty<byte>()), ("Color Cycle", 1, Array.Empty<byte>()) } };
            Must(OpenRgbClient.ReturnMode(d) == 2, "live colours must not stay frozen"); d.ActiveMode = 1; Must(OpenRgbClient.ReturnMode(d) == 1, "previous mode");
        }),
        ("calibration", () =>
        {
            var a = new KeyAnswers(new LedProbe { Order = new[] { 5, 6, 7 } });
            a.Answer('A'); a.Answer('B'); a.Back(); a.Answer('A'); a.Skip();
            Must(a.Done && a.Keys.Count == 1 && a.Keys[6] == 'A', "answers");
            var pic = new (double r, double g, double b)[KbLayout.LedCount]; pic[3] = (1, 0, 0);
            var map = Enumerable.Range(0, KbLayout.LedCount).ToArray(); map[10] = 3; map[3] = 10;
            var f = new byte[520]; KeyboardLights.Pack(f, pic, map); Must(f[8 + 30] == 255 && f[8 + 9] == 0, "light map");
            Must(MouseCalibration.Masks(new[] { 1, 1, 2, 3, 3, 4, 4, 4 }) == (0b00111, 0b11100), "mouse sides");
            Must(MouseCalibration.Masks(new[] { 1, 1, 1, 1, 4, 4, 4, 4 }) == null, "mouse without a right side");
        }),
        ("mouse save", () =>
        {
            var plain = HwLab.MouseFrames(new Dictionary<int, byte>()); var one = HwLab.MouseFrames(new Dictionary<int, byte> { [0x1C] = 0x55 });
            Must(plain.Count == 867 && plain.Zip(one).Count(p => !p.First.AsSpan().SequenceEqual(p.Second)) >= 1, "patch");
            Must(plain.Zip(one).All(p => p.First[2] == p.Second[2] && p.First[3] == p.Second[3] && p.First[4] == p.Second[4]), "only values may change");
        }),
        ("WLED and Govee packets", () =>
        {
            var p = NetLights.WledPackets(new byte[600 * 3]); Must(p.Count == 2 && p[1][2] == 1 && p[1][3] == 0xE9 && p[1].Length == 4 + 111 * 3, "long strip");
            using var d = System.Text.Json.JsonDocument.Parse(NetLights.GoveeColor(1, 2, 3)); Must(d.RootElement.GetProperty("msg").GetProperty("data").GetProperty("color").GetProperty("b").GetInt32() == 3, "govee");
            Must(!NetLights.IsLocal(System.Net.IPAddress.Parse("8.8.8.8")) && NetLights.IsLocal(System.Net.IPAddress.Parse("192.168.1.9")), "home network only");
        }),
        ("RGB sync with a simulated OpenRGB and WLED", FakeOpenRgb.Run),
    };

    static string HwLabTemplate()
    {
        var asm = System.Reflection.Assembly.GetExecutingAssembly();
        using var s = asm.GetManifestResourceStream("kb_cfg04.bin")!;
        var b = new byte[520]; s.ReadExactly(b);
        return $"effect byte {b[18]}, slot7 {b[78]:x2} {b[79]:x2}";
    }
}
