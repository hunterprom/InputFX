using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace InputFX;

public static class KbModes
{
    public sealed record Mode(int Id, string Name, string Note, bool Reactive = false)
    {
        public string Title => (Note.Length > 0 ? $"{Name}   ({Note})" : Name);
        public override string ToString() => Title;
    }

    // Exact names and numbers, captured from the vendor app (click an effect, press Save, read the byte the keyboard receives).
    public static readonly Mode[] All =
    {
        new(1, "Fixed on", "one solid color"),
        new(2, "Respire", "breathing"),
        new(3, "Rainbow", ""),
        new(4, "Flash away", "key flashes when pressed", true),
        new(5, "Raindrops", ""),
        new(7, "Ripples shining", "ripples from pressed key", true),
        new(8, "Stars twinkle", ""),
        new(9, "Shadow disappear", ""),
        new(10, "Retro snake", ""),
        new(11, "Neon stream", ""),
        new(12, "Reaction", "pressed key lights up", true),
        new(13, "Sine wave", ""),
        new(15, "Rotating windmill", ""),
        new(16, "Colorful waterfall", ""),
        new(17, "Blossoming", ""),
        new(21, "Self-define", "your own per-key colors"),
        new(0, "OFF", "lights off"),
    };

    public static int IndexOf(int id) { for (int i = 0; i < All.Length; i++) if (All[i].Id == id) return i; return 0; }
}

/// <summary>Imitates the keyboard's own built-in modes, for the preview and for lights that follow the keyboard.</summary>
public static class HwSim
{
    public static readonly double[] SpeedFactor = { 0.35, 0.6, 1.0, 1.5, 2.2 };

    public static (double r, double g, double b)[] Frame(int mode, double t, KbLayout layout, IEnumerable<(KbLayout.KeyInfo key, double age, double hue)> presses)
    {
        var res = new (double r, double g, double b)[KbLayout.LedCount];
        if (KbAnims.Fill(mode, t, layout, res)) return res;
        var live = presses.ToList();
        // press-reactive modes are simulated from real key presses
        foreach (var k in layout.Keys)
        {
            double sum = 0, hue = 0;
            foreach (var p in live)
            {
                if (p.age < 0) continue;
                double d = Math.Sqrt((k.X - p.key.X) * (k.X - p.key.X) + (k.Y - p.key.Y) * (k.Y - p.key.Y));
                double v = mode switch
                {
                    12 => d < 8 ? Math.Max(0, 1 - p.age / 1.2) : 0,                                       // Reaction: the pressed key only
                    4 => d < 8 ? Math.Max(0, 1 - p.age / 0.45) : 0,                                       // Flash away: quick flash
                    7 => Math.Exp(-Math.Pow((d - p.age * 190) / 26, 2)) * Math.Max(0, 1 - p.age / 1.3),   // Ripples
                    _ => 0
                };
                if (v > sum) { sum = v; hue = p.hue; }
            }
            if (sum > 0.01) { var c = Col.Hsv(hue, .85, 1); res[k.Led] = (c.r * sum, c.g * sum, c.b * sum); }
        }
        return res;
    }
}

/// <summary>Draws the keyboard and animates an approximation of a lighting mode, or of the custom stream burst.</summary>
public sealed class KbPreview : FrameworkElement
{
    readonly KbLayout layout = KbLayout.Load();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    readonly long t0 = Stopwatch.GetTimestamp();
    readonly Random rng = new(3);
    readonly List<(KbLayout.KeyInfo key, double at, bool real)> presses = new();
    double lastDemo;
    // the picture is drawn once; every frame only changes the colours that are different
    readonly SolidColorBrush[] fill, glowing;

    public int HwMode { get; set; } = 7;
    public bool UseStream { get; set; }
    /// <summary>Playback speed of the recorded animation (1 = as recorded).</summary>
    public double HwSpeedFactor { get; set; } = 1;
    public KeyboardHw Stream { get; set; } = new();
    public Color Tint { get; set; } = Color.FromRgb(60, 140, 255);

    public KbPreview()
    {
        Height = 250; MinWidth = 520;
        fill = layout.Keys.Select(_ => new SolidColorBrush(Colors.Black)).ToArray();
        glowing = layout.Keys.Select(_ => new SolidColorBrush(Colors.Transparent)).ToArray();
        timer.Tick += (_, _) => { if (OnScreen.Sees(this)) Animate(); };
        IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) timer.Start(); else timer.Stop(); };
    }

    double Now => (Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency;

    public void Press(InputEvt e)
    {
        if (!IsVisible) return;
        if (layout.Find(e) is not { } k) return;
        presses.Add((k, Now, true));
        if (presses.Count > 30) presses.RemoveAt(0);
    }

    protected override Size MeasureOverride(Size a) => new(double.IsInfinity(a.Width) ? 600 : a.Width, Height);

    static readonly Brush Case = Frozen(Color.FromRgb(18, 20, 24));
    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRoundedRectangle(Case, null, new Rect(0, 0, ActualWidth, ActualHeight), 8, 8);
        const double lw = 740, lh = 262; // layout extents with margin
        double s = Math.Min((ActualWidth - 20) / lw, (ActualHeight - 12) / lh);
        double ox = (ActualWidth - lw * s) / 2 - 20 * s, oy = (ActualHeight - lh * s) / 2 + 2 * s;
        for (int i = 0; i < layout.Keys.Count; i++)
        {
            var k = layout.Keys[i];
            var rect = new Rect(ox + (k.X - k.W / 2) * s + 1, oy + (k.Y - k.H / 2) * s + 1, Math.Max(3, k.W * s - 2), Math.Max(3, k.H * s - 2));
            dc.DrawRoundedRectangle(glowing[i], null, Rect.Inflate(rect, 2.5, 2.5), 5, 5);
            dc.DrawRoundedRectangle(fill[i], null, rect, 3, 3);
        }
    }

    internal void Animate()
    {
        double now = Now;
        presses.RemoveAll(p => now - p.at > 3);

        // automatic demo presses so Reaction / bursts are visible without typing
        bool wantsPresses = UseStream || HwMode is 4 or 7 or 12;
        if (wantsPresses && now - lastDemo > 1.3 && !presses.Any(p => p.real && now - p.at < 4))
        {
            lastDemo = now;
            presses.Add((layout.Keys[rng.Next(layout.Keys.Count)], now, false));
        }

        (double r, double g, double b)[] col;
        if (UseStream)
        {
            var c = Burst();
            col = KbCompose.Compute(layout, Stream, presses.Select(p => (p.key, now - p.at, c.r, c.g, c.b)), now, Stream.AudioEnabled ? AudioAnalyzer.Instance.Snapshot() : null);
            double br = Math.Clamp(Stream.Brightness, 0, 100) / 100.0;
            for (int i = 0; i < col.Length; i++) col[i] = (col[i].r * br, col[i].g * br, col[i].b * br);
        }
        else col = HwColors(now);

        for (int i = 0; i < layout.Keys.Count; i++)
        {
            var c = col[layout.Keys[i].Led];
            double glow = Math.Max(c.r, Math.Max(c.g, c.b));
            OnScreen.Set(fill[i], Color.FromRgb(B(0.10 + c.r * .9), B(0.10 + c.g * .9), B(0.11 + c.b * .9)));
            OnScreen.Set(glowing[i], glow > .35 ? Color.FromArgb((byte)(40 * Math.Min(1, glow)), B(c.r), B(c.g), B(c.b)) : Colors.Transparent);
        }
    }

    (double r, double g, double b) Burst()
    {
        if (Stream.RainbowBurst) return Col.Hsv(Now * 90, .9, 1);
        var c = Col.Parse(Stream.BurstColor, Color.FromRgb(255, 106, 0));
        return (c.R / 255.0, c.G / 255.0, c.B / 255.0);
    }

    static byte B(double v) => (byte)(Math.Clamp(v, 0, 1) * 255);

    (double r, double g, double b)[] HwColors(double t) =>
        HwSim.Frame(HwMode, t * HwSpeedFactor, layout, presses.Select(p => (p.key, t - p.at, (p.at * 70) % 360)));
}

/// <summary>Helpers for the live pictures in the settings window.</summary>
static class OnScreen
{
    /// <summary>False when the element is hidden, scrolled out of sight or in a minimized window: then there is nothing to animate.</summary>
    public static bool Sees(FrameworkElement e)
    {
        if (!e.IsVisible || Window.GetWindow(e) is { WindowState: WindowState.Minimized }) return false;
        for (DependencyObject? d = VisualTreeHelper.GetParent(e); d != null; d = VisualTreeHelper.GetParent(d))
            if (d is System.Windows.Controls.ScrollViewer sv)
            {
                var r = e.TransformToAncestor(sv).TransformBounds(new Rect(e.RenderSize));
                return r.Bottom > 0 && r.Top < sv.ActualHeight;
            }
        return true;
    }

    public static void Set(SolidColorBrush b, Color c) { if (b.Color != c) b.Color = c; }
}
