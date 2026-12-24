using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace InputFX;

/// <summary>
/// Room lights on the home network: WLED strips (every light separately) and Govee lamps with "LAN control" switched on (one colour).
/// Nothing here leaves the local network, and nothing is sent until the user adds a light.
/// </summary>
public static class NetLights
{
    static readonly HttpClient http = new(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(2) }) { Timeout = TimeSpan.FromSeconds(3) };
    const int WledPort = 21324, GoveePort = 4003;

    /// <summary>Only addresses on the home network are allowed: private ranges, link-local and this PC.</summary>
    public static bool IsLocal(IPAddress a)
    {
        if (IPAddress.IsLoopback(a)) return true;
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (a.AddressFamily == AddressFamily.InterNetworkV6) return a.IsIPv6LinkLocal || a.IsIPv6UniqueLocal;
        var b = a.GetAddressBytes();
        return b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 169 && b[1] == 254;
    }

    static (IPAddress ip, int port)? Resolve(string address)
    {
        var host = address.Trim().Replace("http://", "").TrimEnd('/'); int port = 80;
        int c = host.LastIndexOf(':');
        if (c > 0 && host.IndexOf(':') == c && int.TryParse(host[(c + 1)..], out int p)) { port = p; host = host[..c]; }
        try
        {
            var ip = IPAddress.TryParse(host, out var direct) ? direct : Dns.GetHostAddresses(host).FirstOrDefault(x => x.AddressFamily == AddressFamily.InterNetwork);
            return ip != null && IsLocal(ip) ? (ip, port) : null;
        }
        catch { return null; }
    }

    public sealed record WledInfo(string Name, int Leds, int W, int H);

    public static WledInfo? AskWled(string address)
    {
        if (Resolve(address) is not { } r) return null;
        try
        {
            using var doc = JsonDocument.Parse(http.GetStringAsync($"http://{r.ip}:{r.port}/json/info").GetAwaiter().GetResult());
            var leds = doc.RootElement.GetProperty("leds");
            int w = 0, h = 0;
            if (leds.TryGetProperty("matrix", out var m)) { w = m.GetProperty("w").GetInt32(); h = m.GetProperty("h").GetInt32(); }
            var name = doc.RootElement.TryGetProperty("name", out var nm) ? nm.GetString() ?? "WLED" : "WLED";
            return new WledInfo(name, Math.Clamp(leds.GetProperty("count").GetInt32(), 1, 4096), w, h);
        }
        catch { return null; }
    }

    /// <summary>WLED realtime packets. The 2 second timeout means the strip returns to its own effect by itself when InputFX stops.</summary>
    public static List<byte[]> WledPackets(byte[] rgb)
    {
        var res = new List<byte[]>();
        int n = rgb.Length / 3;
        if (n <= 490) { var p = new byte[2 + rgb.Length]; p[0] = 2; p[1] = 2; rgb.CopyTo(p, 2); res.Add(p); return res; }
        for (int s = 0; s < n; s += 489)
        {
            int c = Math.Min(489, n - s);
            var p = new byte[4 + 3 * c]; p[0] = 4; p[1] = 2; p[2] = (byte)(s >> 8); p[3] = (byte)s;
            Array.Copy(rgb, 3 * s, p, 4, 3 * c); res.Add(p);
        }
        return res;
    }

    public static Action<byte[]>? WledSender(string address)
    {
        if (Resolve(address) is not { } r) return null;
        var udp = new UdpClient(r.ip.AddressFamily); var ep = new IPEndPoint(r.ip, WledPort);
        return rgb => { foreach (var p in WledPackets(rgb)) udp.Send(p, p.Length, ep); };
    }

    public static string GoveeColor(byte r, byte g, byte b) =>
        "{\"msg\":{\"cmd\":\"colorwc\",\"data\":{\"color\":{\"r\":" + r + ",\"g\":" + g + ",\"b\":" + b + "},\"colorTemInKelvin\":0}}}";

    public static Action<byte[]>? GoveeSender(string address)
    {
        if (Resolve(address) is not { } r) return null;
        var udp = new UdpClient(r.ip.AddressFamily); var ep = new IPEndPoint(r.ip, GoveePort);
        return rgb => { var m = Encoding.UTF8.GetBytes(GoveeColor(rgb[0], rgb[1], rgb[2])); udp.Send(m, m.Length, ep); };
    }

    /// <summary>Looks for WLED and Govee lights on the home network (about 3 seconds).</summary>
    public static List<NetLight> Find()
    {
        var res = new List<NetLight>();
        // Govee: ask the group address, lamps answer on port 4002
        try
        {
            using var u = new UdpClient(); u.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            u.Client.Bind(new IPEndPoint(IPAddress.Any, 4002));
            var q = Encoding.UTF8.GetBytes("{\"msg\":{\"cmd\":\"scan\",\"data\":{\"account_topic\":\"reserve\"}}}");
            u.Send(q, q.Length, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 4001));
            foreach (var (_, body) in Listen(u, 1300))
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    var d = doc.RootElement.GetProperty("msg").GetProperty("data");
                    var ip = d.GetProperty("ip").GetString() ?? "";
                    if (IPAddress.TryParse(ip, out var a) && IsLocal(a) && res.All(x => x.Address != ip)) res.Add(new NetLight { Kind = "Govee", Address = ip, Name = "Govee " + (d.TryGetProperty("sku", out var sku) ? sku.GetString() : "light") });
                }
                catch { }
        }
        catch (Exception e) { Log.Write("govee scan: " + e.Message); }
        // WLED: announces itself as _wled._tcp by multicast DNS
        try
        {
            using var u = new UdpClient(0, AddressFamily.InterNetwork);
            var q = new MemoryStream(); q.Write(new byte[] { 0, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 });
            foreach (var part in new[] { "_wled", "_tcp", "local" }) { q.WriteByte((byte)part.Length); q.Write(Encoding.ASCII.GetBytes(part)); }
            q.Write(new byte[] { 0, 0, 12, 0, 1 });
            u.Send(q.ToArray(), (int)q.Length, new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353));
            foreach (var ip in Listen(u, 1500).Select(x => x.from).Distinct().Where(IsLocal))
                if (AskWled(ip.ToString()) is { } info) res.Add(new NetLight { Kind = "WLED", Address = ip.ToString(), Name = info.Name });
        }
        catch (Exception e) { Log.Write("wled scan: " + e.Message); }
        return res;
    }

    static List<(IPAddress from, byte[] body)> Listen(UdpClient u, int ms)
    {
        var res = new List<(IPAddress, byte[])>(); var until = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < until)
        {
            if (u.Available == 0) { Thread.Sleep(20); continue; }
            var ep = new IPEndPoint(IPAddress.Any, 0);
            try { var b = u.Receive(ref ep); res.Add((ep.Address, b)); } catch (SocketException) { }
        }
        return res;
    }
}
