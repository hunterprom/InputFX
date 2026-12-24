# InputFX

A small Windows tray app that makes your keyboard and mouse feel alive: particle explosions on screen for every key press and click, lighting on the keyboard and mouse themselves, key remapping, macros, per-app profiles, music-reactive lights and a few tiny games played on the keyboard's LEDs.

InputFX has no account, no telemetry and never checks for updates. It only uses the network when you turn on **RGB sync**: then it talks to OpenRGB on your own PC and to the room lights you add on your own home network, never to the internet.

## Download and install

### [⬇ Download InputFX for Windows](https://github.com/hunterprom/InputFX/releases/latest/download/InputFX-Setup.exe)

For Windows 10 and 11 (64-bit). Everything it needs is inside, so there is nothing else to install.

1. **Open `InputFX-Setup.exe`** from your Downloads folder.
2. **If Windows says "Windows protected your PC"**, press **More info**, then **Run anyway**. Windows shows this for every small app that has no paid signing certificate. Only continue if you downloaded it from this page.
3. **Press Next, then Install.** You don't need to be an administrator.
4. **Press Finish.** InputFX opens and shows what your keyboard and mouse can do. Next time, open it with the **InputFX icon on your desktop**.

Closing the window doesn't stop InputFX: it keeps running as an icon near the clock, at the bottom right of the screen (press the small **^** arrow if you don't see it). Right-click the icon and choose **Quit InputFX** to stop it.

**Try this first:** open the **Screen explosion** tab, pick a burst style, then press any key.

<details>
<summary><b>Update, uninstall, portable version, other RGB lights</b></summary>

- **Update:** download the installer again and open it. Your settings stay. If you have version 1.1.2 or older open, quit it first.
- **Uninstall:** Windows Settings → Apps → Installed apps → InputFX → Uninstall. It asks whether to delete your settings too.
- **Without installing:** download [InputFX-Portable.zip](https://github.com/hunterprom/InputFX/releases/latest/download/InputFX-Portable.zip), unzip it and open `InputFX.exe`.
- **Fans, graphics card, memory and other RGB lights:** these need the free program [OpenRGB](https://openrgb.org/). InputFX works without it. If you want it, open the **RGB sync** tab and press **Get OpenRGB**.
- **Something doesn't work?** [Tell us here](https://github.com/hunterprom/InputFX/issues).

</details>

![Screen explosion settings](docs/screenshots/screen-explosion.png)

| Keyboard and mouse lighting | Games on the keyboard LEDs |
| --- | --- |
| ![Keyboard and mouse lighting](docs/screenshots/keyboard-mouse-lights.png) | ![Keyboard games](docs/screenshots/keyboard-games.png) |

## Features

- **Screen explosions**: six burst styles (Explosion, Fireworks, Sparks, Confetti, Shockwave, Pixels) and six color modes, at the cursor, the text caret, the window center or a random spot, with an optional synthesized sound.
- **Keyboard lighting** (supported keyboards): per-key bursts from the key you press, calm backgrounds, typing-rhythm glow, a slowly growing "garden", music-reactive bars, and the keyboard's own 21 built-in modes with speed and brightness.
- **Mouse lighting** (supported mice): the mouse's 14 built-in backlight modes, plus a live click pulse in 14 shapes (Flash, Glow, Double, Strobe, Heartbeat and more) and music breathing.
- **RGB sync**: fans, strips, motherboard, graphics card, memory, other keyboards, mice and headsets (through [OpenRGB](https://openrgb.org/)) plus WLED and Govee room lights show the same picture as the keyboard at the same moment. A burst starts under your key and appears at the same place on every other light.
- **Calibration**: InputFX blinks one light after the other and you press the key that is lit, so effects land on the right key on any keyboard whose lights it can reach. The mouse check shows which buttons arrive and learns which light zone is left and right.
- **Remapping and macros**: remap any key or the mouse's middle and side buttons to another key, text, a program, a macro or a profile switch. Macros are short scripts (press, down, up, text, delay, click, run) that run once, while held, or toggled.
- **Per-app profiles**: every profile has its own effects, lighting, remaps and macros, and switches automatically when a listed app comes to the front.
- **Alerts as light**: a flashing taskbar button, low battery or a CPU running hot pulses the keyboard in a color you recognize.
- **Cross-device ripples**: a click sends a wave down to the keyboard, a key press sends one up to the cursor.
- **Seven mini-games on the keyboard LEDs**: Snake, Flappy Bird, Pong, Breakout, Dino Run, Pac-Man and Doom-lite, mirrored in a larger window on screen.
- **Auto tools**: an auto clicker and auto key with a hotkey, speed and limit, protected by the game safety lock below.
- **Background mode**: one click closes the window and keeps everything running: lights, music, effects, remaps and macros. Resting the lights meanwhile is an option in Settings. InputFX always opens its window the next time you start it.
- **Light on your PC**: screen effects are drawn by the graphics card on their own thread. While a full-screen game runs, InputFX draws no screen effects and updates graphics card lights only every two seconds.
- **Panic key**: Ctrl+Alt+Shift+F12 instantly pauses everything.

## Supported devices

Every keyboard and mouse works with the screen effects, remapping, macros, profiles, auto tools and the on-screen game view. Lighting on the device itself needs a device whose protocol InputFX knows, or one that OpenRGB supports:

| Device | USB ID | On-device lighting |
| --- | --- | --- |
| EXCALIBUR / White Shark K916 keyboard (SINOWEALTH) | 258A:019D | Yes: per-key streaming, built-in modes, games |
| EXCALIBUR keyboard, wireless dongle (SINOWEALTH) | 258A:0150 | Detected as supported |
| Galahad GM-5007 "USB GAMING MOUSE" | 30FA:1440 | Yes: built-in modes, live click pulse |
| Anything OpenRGB can set live (its "Direct" mode) | | Yes, with RGB sync: same picture, calibration for keyboards |
| WLED strips, Govee lights with "LAN Control" on | | Yes, with RGB sync |
| Any other keyboard or mouse | | No: screen effects, remaps, macros, auto tools, games on screen |

InputFX skips OpenRGB devices that can only change color by saving to their own memory, because live effects would wear that memory out. Fan and strip headers cannot report their size: enter the number of lights once in the RGB sync tab.

**Your device isn't listed?** Open InputFX, go to **My devices**, press **Copy device report**, then [open a device support request](../../issues/new?template=device-support.yml) and paste it in. The report holds only the device names, USB IDs and your Windows version.

Close the vendor apps (EXCALIBUR Software, Gaming Mouse 3.0) before using the lights: only one program can control a device at a time.

## Automation safety policy

The auto clicker, turbo, key repeater and repeating macros switch off and refuse to start while any of these is running:

- a known online game (Valorant, CS2, Fortnite, Apex, League of Legends and many more),
- a program inside a game library folder (Steam, Epic, Riot, Ubisoft, GOG, Battle.net, EA),
- an anti-cheat service (Easy Anti-Cheat, BattlEye, Vanguard, FACEIT and others),
- any full-screen game.

These built-in rules cannot be turned off. You can only add more programs to the list. InputFX does not and will not include aim assistance, recoil control, trigger bots, randomized "human-like" timing, anti-AFK tools or anything else that gives an unfair edge in online games.

## Settings and command line

Settings are stored in `%APPDATA%\InputFX\config.json`, with a log in `inputfx.log` next to it.

Command-line options:

- `--minimized` starts in the tray.
- `--tab N` opens the settings window on tab N.
- `--perf` measures the speed of effects, lights and checks, outside the visible screen, and writes `perf.txt` next to the settings.
- `--selftest` runs headless checks (games, burst styles, mouse pulse shapes, audio, device scan, remaps, calibration, and RGB sync against a simulated OpenRGB server and WLED strip) and writes `selftest.txt` next to the settings. Add part of a name to run only those checks, for example `--selftest calibration`.

## Build from source

Requires Windows 10 or 11 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
git clone https://github.com/hunterprom/InputFX.git
cd InputFX\src\InputFX
dotnet build -c Release
dotnet publish -c Release -o ..\..\dist --self-contained false
..\..\dist\InputFX.exe --selftest
```

The installer is made and tested by [the build workflow](.github/workflows/build.yml) on every push. A tag such as `v1.2.0` that matches the version in `InputFX.csproj` publishes a release with it.

Quit a running InputFX first, or the publish step can't replace the locked exe.

## Device protocol

[docs/PROTOCOL.md](docs/PROTOCOL.md) describes what InputFX sends to the supported keyboard and mouse. InputFX only sends commands that were captured from the vendors' own apps, or replays of them with one documented value changed. It never invents writes to device memory.

`src/InputFX/Assets/kb_cfg04.bin`, `kb_cfg84.bin` and `mouse_replay.bin` are captured device configuration frames. They are included only so InputFX can talk to the hardware (interoperability) and contain no vendor program code. The key layout and the lighting animations are InputFX's own work.

## Disclaimer

Changing a mode on a supported keyboard or mouse writes to the device's own memory. This works on the hardware it was tested on, but you use it **at your own risk**: the authors are not responsible for damage to your device, lost settings or voided warranties. Keep these writes rare; InputFX only makes them when you ask for a mode or a profile changes.

InputFX is not affiliated with or endorsed by SINOWEALTH, EXCALIBUR, White Shark, Galahad or any other vendor. Product names are trademarks of their owners.

## License

[MIT](LICENSE)
