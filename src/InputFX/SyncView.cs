using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;

namespace InputFX;

/// <summary>Small building blocks for the windows that are made in code.</summary>
static class Make
{
    public static readonly Brush Line = new SolidColorBrush(Color.FromRgb(216, 220, 225)), Ink = new SolidColorBrush(Color.FromRgb(27, 31, 36)), Muted = new SolidColorBrush(Color.FromRgb(95, 104, 114)), Accent = new SolidColorBrush(Color.FromRgb(232, 89, 12)), Page = new SolidColorBrush(Color.FromRgb(244, 245, 247));

    public static TextBlock Text(string t, double size = 13, bool bold = false, Brush? color = null) => new() { Text = t, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, Foreground = color ?? Ink, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    public static TextBlock Hint(string t) => Text(t, 12, false, Muted);
    public static Border Card(UIElement child, double width = double.NaN) => new() { Background = Brushes.White, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(16), Margin = new Thickness(0, 0, 12, 12), Child = child, Width = width };
    public static Button Button(string t, Action a, bool primary = false)
    {
        var b = new Button { Content = t, Height = 30, Padding = new Thickness(14, 0, 14, 0), Margin = new Thickness(0, 0, 8, 6), Background = primary ? Accent : Brushes.White, BorderBrush = primary ? Accent : Line, Foreground = primary ? Brushes.White : Ink };
        if (primary) b.FontWeight = FontWeights.SemiBold;
        b.Click += (_, _) => a();
        return b;
    }
    public static CheckBox Check(string t, bool on, Action<bool> set)
    {
        var c = new CheckBox { Content = t, IsChecked = on, Margin = new Thickness(0, 3, 14, 3), VerticalContentAlignment = VerticalAlignment.Center };
        c.Click += (_, _) => set(c.IsChecked == true);
        return c;
    }
    public static UIElement Slider(string label, int value, Action<int> set, int min = 0, int max = 100, string unit = "%")
    {
        var p = new DockPanel { Margin = new Thickness(0, 4, 0, 4) };
        var l = Text(label); l.Width = 90; DockPanel.SetDock(l, Dock.Left); p.Children.Add(l);
        var v = Text(value + unit); v.Width = 48; v.TextAlignment = TextAlignment.Right; DockPanel.SetDock(v, Dock.Right); p.Children.Add(v);
        var s = new Slider { Minimum = min, Maximum = max, Value = value, VerticalAlignment = VerticalAlignment.Center };
        s.ValueChanged += (_, _) => { v.Text = (int)s.Value + unit; set((int)s.Value); };
        p.Children.Add(s);
        return p;
    }
    public static ComboBox Combo((string Tag, string Name)[] items, string selected, Action<string> set, double width = 170)
    {
        var c = new ComboBox { Width = width, Height = 28, Margin = new Thickness(0, 0, 8, 6), VerticalContentAlignment = VerticalAlignment.Center };
        foreach (var (tag, name) in items) c.Items.Add(new ComboBoxItem { Tag = tag, Content = name, IsSelected = tag == selected });
        c.SelectionChanged += (_, _) => { if (c.SelectedItem is ComboBoxItem i) set((string)i.Tag); };
        return c;
    }
}

/// <summary>The "RGB sync" tab: one switch, the list of connected lights, and room lights.</summary>
public sealed class SyncView : StackPanel
{
    readonly AppHost host;
    readonly TextBlock status = Make.Hint(""), service = Make.Text("", 12), findNote = Make.Hint("");
    readonly StackPanel list = new(), rooms = new();
    readonly CheckBox master;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer rebuild = new() { Interval = TimeSpan.FromMilliseconds(150) };
    SyncCfg Cfg => host.Config.Sync;

    public SyncView(AppHost h)
    {
        host = h;
        Width = 900; HorizontalAlignment = HorizontalAlignment.Left;

        var top = new StackPanel();
        top.Children.Add(Make.Text("Everything as one", 15, true));
        master = Make.Check("Sync all my RGB devices", Cfg.Enabled, on => { Cfg.Enabled = on; host.ApplySync(); Rebuild(); });
        master.FontWeight = FontWeights.SemiBold; master.Margin = new Thickness(0, 10, 0, 4);
        top.Children.Add(master);
        top.Children.Add(Make.Hint("Every light shows the same picture at the same moment: the background, music and key bursts you chose in the Keyboard & mouse lights tab. A burst starts under your key and shows up on the fans, the graphics card and the strip at the same place."));
        top.Children.Add(Make.Slider("Brightness", Cfg.Brightness, v => Cfg.Brightness = v));
        Children.Add(Make.Card(top));

        var o = new StackPanel();
        o.Children.Add(Make.Text("PC parts and other brands (through OpenRGB)", 15, true));
        o.Children.Add(Make.Hint("InputFX reaches motherboards, fans, memory, graphics cards, keyboards, mice and headsets of most brands through OpenRGB, a free open-source program. Close the makers' own RGB apps, because two programs cannot control one light."));
        var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        row.Children.Add(Make.Check("Use OpenRGB", Cfg.OpenRgb, on => { Cfg.OpenRgb = on; host.ApplySync(); }));
        row.Children.Add(Make.Check("Start it for me", Cfg.StartOpenRgb, on => Cfg.StartOpenRgb = on));
        row.Children.Add(Make.Button("Look again", () => host.Hub.Reconnect()));
        row.Children.Add(Make.Button("Get OpenRGB", () => Process.Start(new ProcessStartInfo("https://openrgb.org/") { UseShellExecute = true })));
        o.Children.Add(row);
        o.Children.Add(status);
        service.Foreground = Brushes.DarkRed; service.Margin = new Thickness(0, 6, 0, 0); o.Children.Add(service);
        Children.Add(Make.Card(o));

        var r = new StackPanel();
        r.Children.Add(Make.Text("Room lights", 15, true));
        r.Children.Add(Make.Hint("WLED strips work right away. For Govee, switch on \"LAN Control\" for the light in the Govee Home app first. Hue, LIFX, Yeelight and Nanoleaf can be added inside OpenRGB (Settings) and then appear in the list below. InputFX only talks to lights on your own network."));
        var rr = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var kind = "WLED";
        var addr = new TextBox { Width = 170, Height = 28, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 6), ToolTip = "Address of the light, for example 192.168.1.50" };
        rr.Children.Add(Make.Button("Find lights", Find, true));
        rr.Children.Add(Make.Combo(new[] { ("WLED", "WLED"), ("Govee", "Govee") }, "WLED", k => kind = k, 90));
        rr.Children.Add(addr);
        rr.Children.Add(Make.Button("Add", () => { if (addr.Text.Trim().Length == 0) { findNote.Text = "Type the address of the light first, for example 192.168.1.50."; return; } Add(new NetLight { Kind = kind, Address = addr.Text.Trim() }); addr.Text = ""; }));
        r.Children.Add(rr); r.Children.Add(findNote); r.Children.Add(rooms);
        Children.Add(Make.Card(r));

        Children.Add(list);
        host.Hub.DevicesUpdated += OnDevices;
        rebuild.Tick += (_, _) => { rebuild.Stop(); Rebuild(); };
        timer.Tick += (_, _) => Tick();
        IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) { master.IsChecked = Cfg.Enabled; Rebuild(); Tick(); timer.Start(); } else timer.Stop(); };
    }

    public void Detach() { host.Hub.DevicesUpdated -= OnDevices; timer.Stop(); rebuild.Stop(); }
    void OnDevices() => Dispatcher.BeginInvoke(() => { rebuild.Stop(); rebuild.Start(); });

    bool looking; long nextLook;
    async void Tick()
    {
        status.Text = !Cfg.Enabled ? "Sync is off." : "OpenRGB: " + host.Hub.OpenRgbStatus;
        if (looking || Environment.TickCount64 < nextLook) return;
        looking = true;
        var clash = await Task.Run(Conflicts);
        looking = false; nextLook = Environment.TickCount64 + 5000;
        service.Text = clash.Count == 0 ? "" : "Also running and may fight over the same lights: " + string.Join(", ", clash) + ". Close or uninstall it if colors flicker or stay wrong.";
    }

    /// <summary>Other lighting programs that hold devices.</summary>
    internal static List<string> Conflicts()
    {
        var known = new[] { ("SignalRgb", "SignalRGB"), ("SignalRgbService", "SignalRGB service"), ("iCUE", "Corsair iCUE"), ("LightingService", "ASUS Aura"), ("RGBFusion", "Gigabyte RGB Fusion"), ("MysticLight_Service", "MSI Mystic Light"), ("NZXT CAM", "NZXT CAM"), ("Razer Synapse 3", "Razer Synapse"), ("RazerAppEngine", "Razer Synapse") };
        var res = new List<string>();
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // one look at the list of programs instead of one per name
        foreach (var p in Process.GetProcesses()) using (p) try { running.Add(p.ProcessName); } catch { }
        foreach (var (proc, name) in known) if (running.Contains(proc) && !res.Contains(name)) res.Add(name);
        return res;
    }

    async void Find()
    {
        findNote.Text = "Looking on your network…";
        var found = await Task.Run(NetLights.Find);
        int added = 0;
        foreach (var l in found) if (Cfg.Lights.All(x => x.Address != l.Address)) { Cfg.Lights.Add(l); added++; }
        findNote.Text = found.Count == 0 ? "No lights answered. You can still add one by its address." : $"Found {found.Count}, added {added}.";
        if (added > 0) { host.Hub.Reconnect(); Rebuild(); }
    }

    void Add(NetLight l) { if (Cfg.Lights.Any(x => x.Address == l.Address)) { findNote.Text = "That light is already in the list."; return; } Cfg.Lights.Add(l); findNote.Text = "Added."; host.Hub.Reconnect(); Rebuild(); }

    void Rebuild()
    {
        rooms.Children.Clear();
        foreach (var l in Cfg.Lights.ToArray())
        {
            var p = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            var t = Make.Text($"{l.Kind}  {(l.Name.Length > 0 ? l.Name + "  " : "")}{l.Address}"); t.Width = 340; p.Children.Add(t);
            p.Children.Add(Make.Button("Remove", () => { Cfg.Lights.Remove(l); host.Hub.Reconnect(); Rebuild(); }));
            rooms.Children.Add(p);
        }
        list.Children.Clear();
        var devs = host.Hub.Devices;
        if (devs.Count == 0) { list.Children.Add(Make.Card(Make.Hint(Cfg.Enabled ? "No extra lights connected yet. Your supported keyboard keeps showing the picture by itself." : "Turn on the sync above to see your lights here."))); return; }
        foreach (var d in devs) list.Children.Add(Make.Card(Row(d)));
    }

    UIElement Row(HubDevice d)
    {
        var s = Cfg.For(d.Id);
        var sp = new StackPanel();
        var head = new WrapPanel();
        if (d.CanSync) { var c = Make.Check(d.Name, s.Enabled, on => s.Enabled = on); c.FontWeight = FontWeights.SemiBold; c.FontSize = 14; head.Children.Add(c); }
        else head.Children.Add(Make.Text(d.Name, 14, true));
        head.Children.Add(Make.Hint($"   {d.Kind} · {d.Leds} light{(d.Leds == 1 ? "" : "s")}"));
        sp.Children.Add(head);
        if (d.Note.Length > 0) sp.Children.Add(Make.Hint(d.Note));
        foreach (var (zone, name, now, max) in d.Headers)
        {
            var hp = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            var l = Make.Text($"{name}: lights connected"); l.Margin = new Thickness(0, 0, 8, 6); hp.Children.Add(l);
            var box = new TextBox { Text = now.ToString(), Width = 60, Height = 28, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 6) }; hp.Children.Add(box);
            hp.Children.Add(Make.Button("Set", () => { if (int.TryParse(box.Text, out int n)) host.Hub.Resize(d, zone, Math.Clamp(n, 0, max)); }));
            if (now == 0) hp.Children.Add(Make.Hint($"Fans and strips cannot tell their size. Add up the lights on this header (a fan often has 8 to 20, at most {max} here)."));
            sp.Children.Add(hp);
        }
        if (d.IsOwnMouse) sp.Children.Add(Make.Check("Let this mouse join in full color (experimental)", Cfg.MouseColors, on => { Cfg.MouseColors = on; host.ApplySync(); }));
        if (!d.CanSync) return sp;
        sp.Children.Add(Make.Slider("Brightness", s.Brightness, v => s.Brightness = v));
        var row = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        row.Children.Add(Make.Button("Which one is it?", () => Blink(d)));
        if (d.IsKeyboard) row.Children.Add(Make.Button(s.Keys.Count > 0 ? "Calibrate again" : "Calibrate keys", () => new KeyCalibration(host, KeyCalibration.ForHub(host, d)).Show()));
        else
        {
            row.Children.Add(Make.Combo(new[] { ("Whole", "Shows the whole picture"), ("Left", "Sits on the left"), ("Middle", "Sits in the middle"), ("Right", "Sits on the right") }, s.Side, v => { s.Side = v; host.Hub.Refresh(); }, 190));
            row.Children.Add(Make.Check("Runs the other way round", s.Reverse, on => { s.Reverse = on; host.Hub.Refresh(); }));
        }
        sp.Children.Add(row);
        return sp;
    }

    void Blink(HubDevice d)
    {
        int n = 0; var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        t.Tick += (_, _) =>
        {
            if (n >= 8) { t.Stop(); host.Hub.Show(d.Id, null); return; }
            var f = new byte[d.Leds * 3]; if (n++ % 2 == 0) Array.Fill(f, (byte)255);
            host.Hub.Show(d.Id, f);
        };
        t.Start();
    }
}
