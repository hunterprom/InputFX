using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace InputFX;

/// <summary>Self-test only: a tiny OpenRGB server and WLED strip on this PC, to check the whole sync path without hardware.</summary>
static class FakeOpenRgb
{
    static byte[] Device(string name, int type, string location, string[] leds, bool direct, int max = 0, int active = 0)
    {
        var ms = new MemoryStream(); var w = new BinaryWriter(ms);
        void S(string s) { var b = Encoding.UTF8.GetBytes(s + "\0"); w.Write((ushort)b.Length); w.Write(b); }
        w.Write(0); w.Write(type); S(name); S("Vendor"); S("desc"); S("1.0"); S(""); S(location);
        var modes = direct ? new[] { "Rainbow", "Direct", "Reactive" } : new[] { "Rainbow" };
        w.Write((ushort)modes.Length); w.Write(active);
        foreach (var m in modes)
        {
            S(m); w.Write(7); w.Write(m == "Direct" ? 32 : 1); w.Write(0); w.Write(5); w.Write(0); w.Write(100); w.Write(0); w.Write(0);
            w.Write(3); w.Write(50); w.Write(0); w.Write(0); w.Write((ushort)1); w.Write(0x00FF00);
        }
        w.Write((ushort)1); S("Zone"); w.Write(1); w.Write(max > 0 ? 0 : leds.Length); w.Write(max > 0 ? max : leds.Length); w.Write(leds.Length); w.Write((ushort)0);
        w.Write((ushort)leds.Length); foreach (var l in leds) { S(l); w.Write(0); }
        w.Write((ushort)leds.Length); foreach (var _ in leds) w.Write(0);
        var r = ms.ToArray(); BitConverter.GetBytes(r.Length).CopyTo(r, 0); return r;
    }

    public static void Run()
    {
        int usual = OpenRgbClient.AnswerMs; OpenRgbClient.AnswerMs = 1500;
        try { Check(); } finally { OpenRgbClient.AnswerMs = usual; }
    }

    static void Check()
    {
        // like the real one, it tells which mode a device is in right now
        var active = new[] { 2, 0, 0, 0 }; int silent = 0;
        var devs = new List<Func<byte[]>>
        {
            () => Device("Test keyboard", 5, "HID: test", new[] { "Key: Q", "Key: A", "Key: Escape" }, true, 0, active[0]),
            () => Device("Test strip", 4, "", Enumerable.Range(0, 10).Select(i => "LED " + i).ToArray(), true, 60, active[1]),
            () => Device("Saves by itself", 2, "", new[] { "LED" }, false),
            () => Device("Own keyboard", 5, @"HID: \\?\hid#VID_258A&PID_019D&MI_01", new[] { "Key: A" }, true),
        };
        var got = new System.Collections.Concurrent.ConcurrentQueue<(int dev, uint id, byte[] body)>();
        var srv = new TcpListener(IPAddress.Loopback, 0); srv.Start();
        int port = ((IPEndPoint)srv.LocalEndpoint).Port, clients = 0;
        TcpClient? live = null;
        new Thread(() =>
        {
            try
            {
                while (true)
                {
                    var c = srv.AcceptTcpClient(); live = c; Interlocked.Increment(ref clients);
                    new Thread(() =>
                    {
                        try
                        {
                            var n = c.GetStream(); var h = new byte[16]; bool told = false;
                            void Reply(int dev, uint id, byte[] body) { var p = new byte[16 + body.Length]; "ORGB"u8.CopyTo(p); BitConverter.GetBytes(dev).CopyTo(p, 4); BitConverter.GetBytes(id).CopyTo(p, 8); BitConverter.GetBytes(body.Length).CopyTo(p, 12); body.CopyTo(p, 16); n.Write(p); }
                            while (true)
                            {
                                n.ReadExactly(h); int dev = BitConverter.ToInt32(h, 4); uint id = BitConverter.ToUInt32(h, 8); var b = new byte[BitConverter.ToInt32(h, 12)]; n.ReadExactly(b);
                                if (id == 40) Reply(0, 40, BitConverter.GetBytes(5));
                                else if (id == 0 && Interlocked.CompareExchange(ref silent, 0, 1) == 1) { } // busy: this question is never answered
                                else if (id == 0) { if (!told) { told = true; Reply(0, 100, Array.Empty<byte>()); } Reply(0, 0, BitConverter.GetBytes(devs.Count)); }
                                else if (id == 1) Reply(dev, 1, devs[dev]());
                                else { if (id == 1101) active[dev] = BitConverter.ToInt32(b, 4); got.Enqueue((dev, id, b)); }
                            }
                        }
                        catch { }
                    }) { IsBackground = true }.Start();
                }
            }
            catch { }
        }) { IsBackground = true }.Start();

        // WLED: web answer on a free port, colours on the fixed UDP port
        var web = new TcpListener(IPAddress.Loopback, 0); web.Start(); int webPort = ((IPEndPoint)web.LocalEndpoint).Port;
        new Thread(() =>
        {
            try
            {
                while (true)
                {
                    using var c = web.AcceptTcpClient(); var s = c.GetStream(); s.Read(new byte[4096]);
                    var body = "{\"name\":\"Desk\",\"leds\":{\"count\":30}}";
                    s.Write(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
                }
            }
            catch { }
        }) { IsBackground = true }.Start();
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 21324)); byte[]? strip = null;
        new Thread(() => { try { while (true) { var ep = new IPEndPoint(IPAddress.Any, 0); strip = udp.Receive(ref ep); } } catch { } }) { IsBackground = true }.Start();

        var scene = new Scene(); scene.Set(new KeyboardHw { Enabled = true, Base = "Off", Style = "Key", BurstColor = "#FF0000", DurationMs = 60000, Brightness = 100 });
        var cfg = new SyncCfg { OpenRgbPort = port, StartOpenRgb = false, Lights = { new NetLight { Kind = "WLED", Address = "127.0.0.1:" + webPort } } };
        using var hub = new RgbHub(cfg, scene);
        void Wait(Func<bool> ok, string what) { for (int i = 0; i < 120 && !ok(); i++) Thread.Sleep(50); if (!ok()) throw new Exception(what + " (OpenRGB: " + hub.OpenRgbStatus + ")"); }
        hub.Enable(true);
        Wait(() => hub.Devices.Count == 5, "devices listed");
        Wait(() => got.Any(g => g.dev == 0 && g.id == 1050), "colours sent");
        if (!got.Any(g => g.dev == 0 && g.id == 1101 && BitConverter.ToInt32(g.body, 4) == 1)) throw new Exception("live mode not selected");
        scene.Press(new InputEvt(InputKind.Key, 'A', "", false, 0, 0, 0x1E));
        Wait(() => got.Any(g => g.dev == 0 && g.id == 1050 && g.body.Length == 18 && g.body[10] > 200 && g.body[6] == 0 && g.body[14] == 0), "the pressed key lights, its neighbours do not");
        Wait(() => got.Any(g => g.dev == 1 && g.id == 1050 && g.body[6 + 4] > 50 && g.body[6 + 36] == 0), "the strip lights at the same place");
        Wait(() => strip is { Length: 92 } && strip[0] == 2 && strip.Skip(2).Any(v => v > 50), "WLED strip");
        if (got.Any(g => g.dev is 2 or 3)) throw new Exception("a device that must be left alone got data");
        hub.Resize(hub.Devices.First(d => d.Name == "Test strip"), 0, 24);
        Wait(() => got.Any(g => g.dev == 1 && g.id == 1000 && BitConverter.ToInt32(g.body, 4) == 24), "resize");
        live!.Close(); // OpenRGB is closed and opened again
        Wait(() => clients >= 2 && hub.Devices.Count == 5, "reconnect");
        got.Clear();
        Wait(() => got.Any(g => g.dev == 0 && g.id == 1050), "colours after the reconnect");
        // OpenRGB is too busy to answer while the list is refreshed: connect again, with everything back
        int had = clients;
        Thread.Sleep(800); // let the reload after connecting finish, so that the unanswered question is the one from Reconnect
        silent = 1; hub.Reconnect();
        Wait(() => silent == 0, "refresh asked");
        Wait(() => clients > had && hub.Devices.Count == 5, "reconnect after a refresh without an answer");
        got.Clear();
        Wait(() => got.Any(g => g.dev == 0 && g.id == 1050), "colours after the failed refresh");
        got.Clear(); hub.Enable(false); Thread.Sleep(200);
        if (!got.Any(g => g.dev == 0 && g.id == 1101 && BitConverter.ToInt32(g.body, 4) == 2)) throw new Exception("the device was not given back its own mode");
        srv.Stop(); web.Stop();
    }
}
