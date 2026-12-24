using System.IO;
using System.Reflection;
using HidSharp;

namespace InputFX;

/// <summary>
/// Writes the keyboard/mouse's own stored lighting mode, by replaying frames captured from the vendor apps
/// with a single value changed. These are flash writes inside the device, so they are only done on request, never per key press.
/// </summary>
public static class HwLab
{
    static byte[] Res(string name)
    {
        var asm = Assembly.GetExecutingAssembly();
        using var s = asm.GetManifestResourceStream(name) ?? throw new FileNotFoundException(name);
        using var ms = new MemoryStream(); s.CopyTo(ms); return ms.ToArray();
    }

    /// <summary>Only one thing talks to the mouse at a time: live lighting or a full save.</summary>
    public static readonly SemaphoreSlim MouseGate = new(1, 1);
    /// <summary>A save into a device's memory is running; InputFX must not quit now.</summary>
    public static bool Saving => saving > 0;
    static int saving;
    /// <summary>Held around each keyboard transfer, so live colours never land in the middle of a mode save.</summary>
    public static readonly object KeyboardGate = new();
    /// <summary>Blocks until a running save is complete (at most 20 seconds).</summary>
    public static void WaitForSave() { for (int i = 0; i < 200 && Saving; i++) Thread.Sleep(100); }

    // ---------------- keyboard ----------------
    public static readonly byte[] BrightLevels = { 1, 5, 10, 15, 20 };

    /// <summary>Effects that have a colour palette slot in the keyboard (the vendor lists none for 6, 14, 18-21).</summary>
    public static bool HasColorSlot(int id) => id is >= 1 and <= 5 or >= 7 and <= 13 or >= 15 and <= 17;

    public static string ApplyKeyboardMode(int effectId, int speed = -1, int brightness = -1, string? color = null, bool? colourful = null)
    {
        if (effectId is < 0 or > 21) return "Mode must be 0-21.";
        try
        {
            var devs = KeyboardLights.FindDevices();
            if (devs.Count == 0) return "Keyboard not found.";
            var f84 = Res("kb_cfg84.bin"); var f04 = Res("kb_cfg04.bin");
            f04[18] = (byte)effectId;
            // per-effect slot: byte 64+2*id = brightness level (1/5/10/15/20), byte 65+2*id = speed (high nibble 0-4) | colour flags (low nibble)
            if (effectId > 0 && effectId <= 21)
            {
                if (brightness is >= 0 and <= 4) f04[64 + 2 * effectId] = BrightLevels[brightness];
                if (speed is >= 0 and <= 4) f04[65 + 2 * effectId] = (byte)((speed << 4) | (f04[65 + 2 * effectId] & 0x0F));
            }
            byte[]? f0a = null;
            // colour: 0A frame, slot = 8 + 21*id, first 3 bytes = main colour (the other 18 are the 6 palette colours)
            if (color != null && HasColorSlot(effectId))
            {
                f0a = Res("kb_cfg0a.bin");
                var c = System.Windows.Media.ColorConverter.ConvertFromString(color) is System.Windows.Media.Color cc ? cc : System.Windows.Media.Colors.Red;
                int o = 8 + 21 * effectId;
                f0a[o] = c.R; f0a[o + 1] = c.G; f0a[o + 2] = c.B;
            }
            if (colourful != null && HasColorSlot(effectId))
                f04[65 + 2 * effectId] = (byte)((f04[65 + 2 * effectId] & 0xF0) | (colourful.Value ? 7 : 0));
            Exception? last = null;
            Interlocked.Increment(ref saving);
            try
            {
                // the cable first; when that one does not answer, the wireless dongle
                foreach (var dev in devs)
                    try
                    {
                        using var s = dev.Open();
                        lock (KeyboardGate)
                        {
                            if (f0a != null) s.SetFeature(f0a);
                            s.SetFeature(f84);
                            s.SetFeature(f04);
                        }
                        return $"Keyboard hardware mode {effectId} written.";
                    }
                    catch (Exception e) { last = e; Log.Write($"kb mode {dev.ProductID:X4}: {e.Message}"); }
            }
            finally { Interlocked.Decrement(ref saving); }
            return "Failed: " + last?.Message;
        }
        catch (Exception e) { Log.Write("kb mode: " + e.Message); return "Failed: " + e.Message; }
    }

    // ---------------- mouse ----------------
    public static HidDevice? FindMouse() =>
        DeviceList.Local.GetHidDevices().FirstOrDefault(d => d.VendorID == 0x30FA && d.ProductID == 0x1440 && d.GetMaxFeatureReportLength() == 8);

    /// <summary>Replays the full captured configuration with the given (address,value) patches applied.</summary>
    public static async Task<string> ApplyMouse(IReadOnlyDictionary<int, byte> patches, IProgress<int>? progress = null)
    {
        return await Task.Run(() =>
        {
            if (!MouseGate.Wait(6000)) return "Failed: the mouse is busy. Try again in a moment.";
            Interlocked.Increment(ref saving);
            try
            {
                // the save is one long list of absolute writes, so after a hiccup it is safe (and needed) to run it again from the start
                string problem = ""; int at = 0;
                for (int attempt = 1; attempt <= 3; attempt++)
                    try
                    {
                        var dev = FindMouse();
                        if (dev == null) { problem = "Mouse not found."; if (attempt == 1) return problem; Thread.Sleep(1500); continue; }
                        using var s = dev.Open();
                        var frames = MouseFrames(patches);
                        for (int i = 0; i < frames.Count; i++)
                        {
                            at = i;
                            s.SetFeature(frames[i]);
                            if (i % 40 == 0) progress?.Report(i * 100 / frames.Count);
                        }
                        progress?.Report(100);
                        return "Mouse configuration written.";
                    }
                    catch (Exception e) { problem = e.Message; Log.Write($"mouse write, try {attempt}, frame {at}: {e.Message}"); Thread.Sleep(700); }
                return "Failed: " + problem + " The mouse settings may be incomplete. Plug the mouse in directly and press Repair mouse buttons.";
            }
            finally { Interlocked.Decrement(ref saving); MouseGate.Release(); }
        });
    }

    /// <summary>The captured save with the given (address, value) patches applied.</summary>
    public static List<byte[]> MouseFrames(IReadOnlyDictionary<int, byte> patches)
    {
        var all = Res("mouse_replay.bin");
        var res = new List<byte[]>(all.Length / 8);
        for (int i = 0; i + 8 <= all.Length; i += 8)
        {
            var f = all[i..(i + 8)];
            if (f[2] == 3 && patches.TryGetValue((f[4] | f[5] << 8) + f[3], out var v)) f[6] = v;
            res.Add(f);
        }
        return res;
    }

    // Exact modes of the Gaming Mouse app's Backlight list. Captured by applying each one and diffing the mouse's memory:
    // only byte 0x1C (mode/effect) and bit 7 of byte 0x33 change.
    public static readonly (string Name, byte Reg1C, byte Reg33, string Note)[] MouseVariants =
    {
        ("Button Response", 0x9C, 0x3F, "reacts to clicks"),
        ("Ripple", 0xA4, 0xBF, ""),
        ("Flicker", 0x84, 0xBF, ""),
        ("Star Trek", 0x94, 0xBF, ""),
        ("Enraptured", 0xB4, 0xBF, ""),
        ("DPI Breathing Effect", 0x84, 0x3F, ""),
        ("Cycle Breathing Effect", 0x94, 0x3F, ""),
        ("Light On", 0xA4, 0x3F, "solid"),
        ("Flowing Water Effect", 0xB4, 0x3F, ""),
        ("Mono Water Effect", 0xC4, 0x3F, ""),
        ("Comet Streak", 0xD4, 0x3F, ""),
        ("Neon", 0xE4, 0x3F, ""),
        ("Ambilight", 0xF4, 0x3F, ""),
        ("LED Off", 0x97, 0x3F, "lights off"),
    };

    /// <summary>The 8 bytes of mouse memory at 0x18-0x1F (the lighting block) for a variant: from the captured image with that variant's mode byte.</summary>
    public static byte[] MouseBlock18(int variantIndex)
    {
        var all = Res("mouse_replay.bin");
        var blk = new byte[8];
        for (int i = 0; i + 8 <= all.Length; i += 8)
            if (all[i + 2] == 3)
            {
                int addr = (all[i + 4] | all[i + 5] << 8) + all[i + 3];
                if (addr >= 0x18 && addr <= 0x1F) blk[addr - 0x18] = all[i + 6];
            }
        if (variantIndex >= 0 && variantIndex < MouseVariants.Length) blk[4] = MouseVariants[variantIndex].Reg1C;
        return blk;
    }

    /// <summary>Writes a mouse lighting mode. speed (0-5) goes into the low 3 bits of byte 0x1C (seen in the mouse app: slider left = 0, right = 5). LED Off keeps its value.</summary>
    public static Task<string> ApplyMouseVariant(int index, IProgress<int>? progress = null, int speed = -1)
    {
        var v = MouseVariants[index];
        byte b1c = v.Reg1C;
        if (speed is >= 0 and <= 5 && v.Name != "LED Off") b1c = (byte)((b1c & 0xF8) | speed);
        return ApplyMouse(new Dictionary<int, byte> { [0x1C] = b1c, [0x33] = v.Reg33 }, progress);
    }
}
