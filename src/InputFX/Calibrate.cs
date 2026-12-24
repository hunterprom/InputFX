using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace InputFX;

/// <summary>What the key calibration needs from a keyboard: light one LED, and where to keep the answers.</summary>
public sealed class LedProbe
{
    public string Id = "", Name = "";
    /// <summary>LED numbers in the order they are asked.</summary>
    public int[] Order = Array.Empty<int>();
    /// <summary>Lights exactly one LED; -1 = all off.</summary>
    public Action<int> Light = _ => { };
    public Action End = () => { };
    /// <summary>Physical key the driver believes an LED belongs to (0 = no idea).</summary>
    public Func<int, int> Guess = _ => 0;
}

/// <summary>The answers of a running calibration. Kept apart from the window so it can be tested.</summary>
public sealed class KeyAnswers
{
    readonly LedProbe probe;
    public Dictionary<int, int> Keys { get; } = new();
    public int Step { get; private set; }
    public KeyAnswers(LedProbe p) { probe = p; }
    public bool Done => Step >= probe.Order.Length;
    public int Led => Done ? -1 : probe.Order[Step];
    public void Answer(int physicalKey) { if (Done) return; foreach (var k in Keys.Where(k => k.Value == physicalKey).Select(k => k.Key).ToArray()) Keys.Remove(k); Keys[Led] = physicalKey; Step++; }
    public void Skip() { if (Done) return; Keys.Remove(Led); Step++; }
    public void Back() { if (Step > 0) { Step--; Keys.Remove(Led); } }
}

/// <summary>Lights one LED after the other and learns which key it is from the key you press. Works for any keyboard whose lights InputFX can reach.</summary>
public sealed class KeyCalibration : Window
{
    readonly AppHost host;
    readonly LedProbe probe;
    readonly KeyAnswers answers;
    readonly TextBlock big = Make.Text("", 22, true), small = Make.Hint(""), last = Make.Text("", 13);
    readonly ProgressBar bar = new() { Height = 6, Margin = new Thickness(0, 14, 0, 0) };
    readonly DispatcherTimer blink = new() { Interval = TimeSpan.FromMilliseconds(450) };
    bool on = true, saved;

    public static LedProbe ForNative(AppHost h) => new()
    {
        Id = AppHost.NativeKeyboardId, Name = "EXCALIBUR keyboard",
        Order = h.Lights.Layout.Keys.OrderBy(k => k.Y).ThenBy(k => k.X).Select(k => k.Led).Distinct().ToArray(),
        Light = led => h.Lights.SetRaw(() => { var f = new (double r, double g, double b)[KbLayout.LedCount]; if (led >= 0) f[led] = (1, 1, 1); return f; }),
        End = () => h.Lights.SetRaw(null),
        Guess = led => h.Lights.Layout.Keys.FirstOrDefault(k => k.Led == led)?.Vk ?? 0,
    };

    public static LedProbe ForHub(AppHost h, HubDevice d) => new()
    {
        Id = d.Id, Name = d.Name, Order = Enumerable.Range(0, d.Leds).ToArray(),
        Light = led => { var f = new byte[d.Leds * 3]; if (led >= 0) f[3 * led] = f[3 * led + 1] = f[3 * led + 2] = 255; h.Hub.Show(d.Id, f); },
        End = () => h.Hub.Show(d.Id, null),
        Guess = led => led < d.LedNames.Count ? RgbHub.KeyOfLedName(d.LedNames[led]) : 0,
    };

    public KeyCalibration(AppHost h, LedProbe p)
    {
        host = h; probe = p; answers = new KeyAnswers(p);
        Title = "Calibrate: " + p.Name; Width = 560; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize; Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; Background = Make.Page; FontFamily = new FontFamily("Segoe UI"); FontSize = 13;
        var sp = new StackPanel();
        sp.Children.Add(big);
        small.Margin = new Thickness(0, 6, 0, 0); sp.Children.Add(small);
        last.Margin = new Thickness(0, 10, 0, 0); sp.Children.Add(last);
        bar.Maximum = p.Order.Length; sp.Children.Add(bar);
        var row = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        row.Children.Add(Make.Button("No key is lit", () => { answers.Skip(); last.Text = ""; Next(); }));
        row.Children.Add(Make.Button("Back", () => { answers.Back(); last.Text = ""; Next(); }));
        row.Children.Add(Make.Button("Save and finish", () => { Save(); Close(); }, true));
        row.Children.Add(Make.Button("Back to standard", () => { host.Config.Sync.For(probe.Id).Keys = new(); host.ApplyCalibration(); saved = true; Close(); }));
        foreach (UIElement b in row.Children) b.Focusable = false; // Space and Enter are answers here, not button presses
        sp.Children.Add(row);
        Content = new Border { Padding = new Thickness(20), Child = sp };
        blink.Tick += (_, _) => { on = !on; probe.Light(on ? answers.Led : -1); };
        Loaded += (_, _) => { host.Engine.Capture = Take; blink.Start(); Next(); };
        Closed += (_, _) => { blink.Stop(); host.Engine.Capture = null; probe.End(); };
    }

    bool Take(InputEvt e)
    {
        if (!e.Repeat) Dispatcher.BeginInvoke(() =>
        {
            if (answers.Done) return;
            int key = PhysicalKey.Of(e.Vk, e.Scan, e.Ext), led = answers.Led;
            answers.Answer(key);
            last.Text = $"Light {led} is {Keys.NameOf(key)}." + (host.Lights.Layout.FindPhysical(key) == null ? " (InputFX has no place for this key, it will light with the nearest one.)" : "");
            Next();
        });
        return true;
    }

    void Next()
    {
        bar.Value = answers.Step;
        if (answers.Done) { big.Text = "That's all of them"; small.Text = "Press Save and finish to use it."; probe.Light(-1); blink.Stop(); return; }
        if (!blink.IsEnabled) blink.Start();
        on = true; probe.Light(answers.Led);
        int g = probe.Guess(answers.Led);
        big.Text = "Press the key that is blinking";
        small.Text = $"Light {answers.Step + 1} of {probe.Order.Length}." + (g != 0 ? $" It should be {(g == PhysicalKey.NumEnter ? "the number pad Enter" : g == 0xFA ? "Fn" : Keys.NameOf(g))}." : "") + " Keys you press here do nothing else. You can stop at any time; keys you did not reach keep their standard place.";
    }

    void Save()
    {
        if (saved) return;
        saved = true;
        var dev = host.Config.Sync.For(probe.Id);
        var merged = new Dictionary<int, int>(dev.Keys);
        foreach (var kv in answers.Keys) merged[kv.Key] = kv.Value;
        dev.Keys = merged;
        host.ApplyCalibration(); ConfigStore.Save(host.Config);
    }
}

/// <summary>Mouse calibration: checks that every button arrives (any mouse), then finds out which light zone is where (mice InputFX can light).</summary>
public sealed class MouseCalibration : Window
{
    readonly AppHost host;
    readonly Dictionary<string, Border> chips = new();
    readonly TextBlock note = Make.Hint(""), title = Make.Text("", 18, true);
    readonly WrapPanel answersRow = new() { Margin = new Thickness(0, 10, 0, 0) };
    readonly int[] side = new int[8]; // 0 unknown, 1 left, 2 middle, 3 right, 4 not lit
    int zone = -1;
    readonly DispatcherTimer wait = new() { Interval = TimeSpan.FromMilliseconds(300) };

    public MouseCalibration(AppHost h)
    {
        host = h;
        Title = "Calibrate the mouse"; Width = 600; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen; Background = Make.Page; FontFamily = new FontFamily("Segoe UI"); FontSize = 13;
        var sp = new StackPanel();
        var b = new StackPanel();
        b.Children.Add(Make.Text("1. Buttons", 15, true));
        b.Children.Add(Make.Hint("Press every button and turn the wheel. Each one turns green when it arrives. Works with any mouse. A side button that stays grey is set to something else inside the mouse, in the maker's app."));
        var w = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var (tag, name) in new[] { ("Left", "Left"), ("Right", "Right"), ("Middle", "Wheel click"), ("X1", "Side back"), ("X2", "Side forward"), ("Wheel", "Wheel turn") })
        {
            var chip = new Border { Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 6), CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Color.FromRgb(233, 236, 239)), Child = Make.Text(name) };
            chips[tag] = chip; w.Children.Add(chip);
        }
        b.Children.Add(w); sp.Children.Add(Make.Card(b));

        var z = new StackPanel();
        z.Children.Add(Make.Text("2. Lights", 15, true));
        if (HwLab.FindMouse() == null) z.Children.Add(Make.Hint("InputFX cannot light this mouse by itself. If OpenRGB knows it, it is in the RGB sync tab, where you choose which side it sits on."));
        else if (host.MouseJoins) z.Children.Add(Make.Hint("The mouse gets its colors from the RGB sync right now, so there are no zones to set. Choose its side in the RGB sync tab."));
        else
        {
            z.Children.Add(Make.Hint("One light zone after the other blinks. Say where you see it, so left and right effects land on the right side."));
            title.Margin = new Thickness(0, 10, 0, 0); z.Children.Add(title);
            z.Children.Add(note); z.Children.Add(answersRow);
            answersRow.Children.Add(Make.Button("Start", Begin, true));
        }
        sp.Children.Add(Make.Card(z));
        Content = new Border { Padding = new Thickness(18, 18, 6, 6), Child = sp };
        host.Engine.Pressed += OnPress;
        wait.Tick += (_, _) => { if (host.Mouse.Live) { wait.Stop(); Ask(); } else note.Text = "Mouse: " + host.Mouse.Status; };
        Closed += (_, _) => { host.Engine.Pressed -= OnPress; wait.Stop(); if (zone >= 0) End(); };
    }

    void OnPress(InputEvt e) { if (e.Kind != InputKind.Key && chips.TryGetValue(e.Button, out var c)) c.Background = new SolidColorBrush(Color.FromRgb(178, 226, 190)); }

    void Begin()
    {
        zone = 0; answersRow.Children.Clear();
        title.Text = "Getting the mouse ready…";
        host.Mouse.Probe(1);
        wait.Start();
    }

    void Ask()
    {
        answersRow.Children.Clear();
        if (zone > 7) { Finish(); return; }
        host.Mouse.Probe(1 << zone);
        title.Text = $"Zone {zone + 1} of 8: where does it blink?"; note.Text = "";
        foreach (var (v, name) in new[] { (1, "Left"), (2, "Middle"), (3, "Right"), (4, "Nothing blinks") })
            answersRow.Children.Add(Make.Button(name, () => { side[zone++] = v; Ask(); }));
        if (zone > 0) answersRow.Children.Add(Make.Button("Back", () => { zone--; Ask(); }));
    }

    /// <summary>Left and right masks from the answers; the middle belongs to both. Null when a side was never seen.</summary>
    public static (int left, int right)? Masks(int[] side)
    {
        int l = 0, r = 0;
        for (int i = 0; i < 8; i++) { if (side[i] is 1 or 2) l |= 1 << i; if (side[i] is 2 or 3) r |= 1 << i; }
        return side.Contains(1) && side.Contains(3) ? (l, r) : null;
    }

    void Finish()
    {
        End();
        if (Masks(side) is { } m)
        {
            host.Config.MouseMaskLeft = m.left; host.Config.MouseMaskRight = m.right;
            host.ApplyCalibration(); ConfigStore.Save(host.Config);
            title.Text = "Saved";
            note.Text = "Group A is now the left side and group B the right side in the pulse settings.";
        }
        else { title.Text = "Nothing changed"; note.Text = "InputFX needs at least one zone on the left and one on the right to tell the sides apart. The standard sides stay in use."; }
        answersRow.Children.Add(Make.Button("Start again", Begin));
    }

    void End() { zone = -1; host.Mouse.Probe(-1); host.ApplyMouseNow(); }
}
