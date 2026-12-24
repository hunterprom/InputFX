using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Text;

namespace InputFX;

public sealed class OrgbZone { public string Name = ""; public int Type, Min, Max, Count; public int W, H; public uint[] Matrix = Array.Empty<uint>(); }

public sealed class OrgbDevice
{
    public int Index, Type, ActiveMode;
    public string Name = "", Vendor = "", Location = "", Serial = "";
    public List<(string Name, uint Flags, byte[] Raw)> Modes = new();
    public List<OrgbZone> Zones = new();
    public List<string> Leds = new();
    /// <summary>The mode that takes live colours without saving anything into the device, or -1.</summary>
    public int LiveMode = -1;

    public const uint PerLed = 1 << 5, AutoSave = 1 << 9;

    public static readonly string[] TypeNames = { "Motherboard", "Memory", "Graphics card", "Cooler", "LED strip", "Keyboard", "Mouse", "Mouse mat", "Headset", "Headset stand", "Gamepad", "Light", "Speaker", "Virtual", "Storage", "Case", "Microphone", "Accessory", "Keypad", "Laptop", "Monitor" };
    public string TypeName => Type >= 0 && Type < TypeNames.Length ? TypeNames[Type] : "Device";

    /// <summary>The keyboard and mouse InputFX drives itself; two programs must not send to them at once.</summary>
    public bool IsOwnKeyboard { get { var l = Location.ToLowerInvariant(); return l.Contains("vid_258a&pid_019d") || l.Contains("vid_258a&pid_0150"); } }
    public bool IsOwnMouse => Location.Contains("vid_30fa&pid_1440", StringComparison.OrdinalIgnoreCase);
    /// <summary>Reached over the slow I2C bus (graphics cards, memory).</summary>
    public bool SlowBus => Location.StartsWith("I2C", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Client for the OpenRGB SDK server, a documented TCP protocol. One connection, used from one thread.</summary>
public sealed class OpenRgbClient : IDisposable
{
    const uint Count = 0, Data = 1, Version = 40, ClientName = 50, ListChanged = 100, ResizeZone = 1000, UpdateLeds = 1050, CustomMode = 1100, UpdateMode = 1101;
    /// <summary>Version 3 has everything needed here; newer servers answer in the version a client asks for.</summary>
    const uint MyVersion = 3;

    readonly TcpClient tcp = new();
    NetworkStream net = null!;
    uint version;
    public bool DevicesChanged { get; private set; }
    /// <summary>How long OpenRGB may take to answer. Only the self-test changes it.</summary>
    internal static int AnswerMs = 5000;

    public void Connect(string host, int port)
    {
        if (!tcp.ConnectAsync(host, port).Wait(1500)) throw new IOException("OpenRGB does not answer");
        tcp.NoDelay = true;
        net = tcp.GetStream(); net.ReadTimeout = AnswerMs; net.WriteTimeout = 3000;
        Send(0, ClientName, Encoding.UTF8.GetBytes("InputFX\0"));
        Send(0, Version, U32(MyVersion));
        net.ReadTimeout = 1500;
        try { version = Math.Min(MyVersion, BinaryPrimitives.ReadUInt32LittleEndian(Wait(Version))); }
        catch (IOException) { throw new IOException("This OpenRGB is too old. Please update it."); }
        net.ReadTimeout = AnswerMs;
    }

    static byte[] U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); return b; }

    void Send(int dev, uint id, ReadOnlySpan<byte> body)
    {
        var p = new byte[16 + body.Length];
        "ORGB"u8.CopyTo(p);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(4), (uint)dev);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(8), id);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(12), (uint)body.Length);
        body.CopyTo(p.AsSpan(16));
        net.Write(p);
    }

    (uint id, byte[] body) Receive()
    {
        var h = new byte[16]; net.ReadExactly(h);
        if (!h.AsSpan(0, 4).SequenceEqual("ORGB"u8)) throw new IOException("Not an OpenRGB server");
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(12));
        if (size > 8_000_000) throw new IOException("Bad OpenRGB answer");
        var b = new byte[size]; net.ReadExactly(b);
        return (BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(8)), b);
    }

    byte[] Wait(uint id)
    {
        while (true)
        {
            var (got, body) = Receive();
            if (got == id) return body;
            if (got == ListChanged) DevicesChanged = true;
        }
    }

    /// <summary>Reads messages the server sent on its own (device list changes).</summary>
    public void Drain()
    {
        while (net.DataAvailable) if (Receive().id == ListChanged) DevicesChanged = true;
        if (tcp.Client.Poll(0, SelectMode.SelectRead) && tcp.Client.Available == 0) throw new IOException("OpenRGB closed the connection");
    }

    public List<OrgbDevice> GetDevices()
    {
        DevicesChanged = false;
        Send(0, Count, default);
        int n = (int)BinaryPrimitives.ReadUInt32LittleEndian(Wait(Count));
        var res = new List<OrgbDevice>();
        for (int i = 0; i < Math.Min(n, 256); i++)
        {
            Send(i, Data, U32(version));
            var body = Wait(Data);
            try { res.Add(Parse(i, body, version)); } catch (Exception e) { Log.Write($"openrgb device {i}: {e.Message}"); }
        }
        return res;
    }

    internal static OrgbDevice Parse(int index, byte[] b, uint ver)
    {
        int o = 4; // total size
        int I32() { var v = BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(o)); o += 4; return v; }
        int U16() { var v = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o)); o += 2; return v; }
        string Str() { int n = U16(); var s = Encoding.UTF8.GetString(b, o, n).TrimEnd('\0'); o += n; return s; }
        var d = new OrgbDevice { Index = index, Type = I32(), Name = Str() };
        if (ver >= 1) d.Vendor = Str();
        Str(); Str(); // description, firmware version
        if (d.Name.Trim().Length == 0) d.Name = d.Vendor.Length > 0 ? d.Vendor : d.TypeName;
        d.Serial = Str(); d.Location = Str();
        int modes = U16(); d.ActiveMode = I32();
        for (int m = 0; m < modes; m++)
        {
            int start = o;
            var name = Str(); I32(); uint flags = (uint)I32();
            o += 8; if (ver >= 3) o += 8;   // speed, brightness limits
            o += 8;                         // colour count limits
            o += 4; if (ver >= 3) o += 4;   // speed, brightness
            o += 8;                         // direction, colour mode
            int nc = U16(); o += 4 * nc;
            if (o > b.Length) throw new IOException("short mode data");
            d.Modes.Add((name, flags, b[start..o]));
        }
        int zones = U16();
        for (int z = 0; z < zones; z++)
        {
            var zone = new OrgbZone { Name = Str(), Type = I32(), Min = I32(), Max = I32(), Count = I32() };
            int ml = U16(), end = o + ml;
            if (ml >= 8) { zone.H = I32(); zone.W = I32(); int cells = Math.Min(zone.W * zone.H, (end - o) / 4); zone.Matrix = new uint[cells]; for (int c = 0; c < cells; c++) zone.Matrix[c] = (uint)I32(); }
            o = end;
            d.Zones.Add(zone);
        }
        int leds = U16();
        for (int l = 0; l < leds; l++) { d.Leds.Add(Str()); o += 4; }
        // "Direct" is OpenRGB's name for live colours that are not saved. Anything that saves by itself would wear out the device's memory.
        d.LiveMode = d.Modes.FindIndex(m => m.Name.Equals("Direct", StringComparison.OrdinalIgnoreCase) && (m.Flags & OrgbDevice.AutoSave) == 0);
        return d;
    }

    void SetMode(OrgbDevice d, int mode)
    {
        var raw = d.Modes[mode].Raw;
        var p = new byte[8 + raw.Length];
        BinaryPrimitives.WriteInt32LittleEndian(p, p.Length);
        BinaryPrimitives.WriteInt32LittleEndian(p.AsSpan(4), mode);
        raw.CopyTo(p, 8);
        Send(d.Index, UpdateMode, p);
    }

    /// <summary>Switches the device to live colours. Nothing is saved into it.</summary>
    public void TakeOver(OrgbDevice d) { if (d.LiveMode >= 0) SetMode(d, d.LiveMode); }

    static readonly string[] Calm = { "Spectrum Cycle", "Color Cycle", "Rainbow Wave", "Rainbow", "Breathing" };

    /// <summary>The mode a device returns to: the one it was in, or when that was live colours (which would freeze on the last picture) one of its own animations.</summary>
    internal static int ReturnMode(OrgbDevice d)
    {
        if (d.ActiveMode >= 0 && d.ActiveMode < d.Modes.Count && d.ActiveMode != d.LiveMode) return d.ActiveMode;
        foreach (var n in Calm) { int i = d.Modes.FindIndex(m => m.Name.Equals(n, StringComparison.OrdinalIgnoreCase) && (m.Flags & OrgbDevice.AutoSave) == 0); if (i >= 0) return i; }
        return -1;
    }

    public void GiveBack(OrgbDevice d) { int m = ReturnMode(d); if (m >= 0) SetMode(d, m); }

    public void SetColors(OrgbDevice d, byte[] rgb)
    {
        int n = rgb.Length / 3;
        var p = new byte[6 + 4 * n];
        BinaryPrimitives.WriteInt32LittleEndian(p, p.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), (ushort)n);
        for (int i = 0; i < n; i++) { p[6 + 4 * i] = rgb[3 * i]; p[7 + 4 * i] = rgb[3 * i + 1]; p[8 + 4 * i] = rgb[3 * i + 2]; }
        Send(d.Index, UpdateLeds, p);
    }

    /// <summary>Tells OpenRGB how many lights hang on a header (fans and strips cannot report it themselves).</summary>
    public void Resize(OrgbDevice d, int zone, int count)
    {
        var p = new byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(p, zone); BinaryPrimitives.WriteInt32LittleEndian(p.AsSpan(4), count);
        Send(d.Index, ResizeZone, p);
        DevicesChanged = true;
    }

    public void Dispose() { try { tcp.Dispose(); } catch { } }
}
