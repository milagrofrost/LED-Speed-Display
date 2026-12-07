# LED Speed Display with TURBO!

## Powered by C# and an ESP32

> **This is v2, a ground-up revision.** The PC side is now a lightweight C# Windows service and tray app, and the ESP32 firmware has been rewritten. Looking for the original PowerShell + Arduino version? It lives on the [`v1` branch](https://github.com/milagrofrost/LED-Speed-Display/tree/v1).

# What

![Faceplate](https://raw.githubusercontent.com/milagrofrost/LED-Speed-Display/main/pics/The%20product.jpg)
<img src="https://raw.githubusercontent.com/milagrofrost/LED-Speed-Display/main/pics/IRL-wiring.jpg" width="290">
<img src="https://raw.githubusercontent.com/milagrofrost/LED-Speed-Display/main/pics/systray.png" width="200">

https://www.youtube.com/watch?v=LzP6FxHc00o

This is replicating the gimmicky TURBO button and CPU and displays of the old 486-ish machines of yesteryear.  But this is build is for those who'd like to have the same retro feel and gimmicks for their modern machine!

There are two main components of this build.  An ESP32 microcontroller and then your Windows PC.  These two talk over USB serial: the PC sends its stats and the ESP32 shows them on a 3-digit 7-segment display.  

Unlike those retro LED displays, this modern display shows 4 PC stats in real-ish time.
- CPU clock speed
- GPU utilization (%)
- Network usage in Mbps
- Memory utilization (%)

On top of that, we can set our PC to TURBO MODE.  Kind of.  Using the latching button on the left, we can switch Power Plans on the Windows machine.  From Balanced power plan to the TURBO power plan.  Recommended to copy the High Performance power plan and just name it 'TURBO'. If you don't make one, High performance is used instead.

TURBO can also light things up: point it at a [WLED](https://kno.wled.ge/) controller and it loads a WLED preset when TURBO turns on (and optionally another when it turns off).

And one more thing, the key lock will turn your network on and off. Pick which network connection it controls from the tray icon's "Key lock turns off" menu.

On the PC, a small Windows service reads the stats and handles the buttons. It runs as SYSTEM, since switching power plans and network adapters needs admin rights. A tray icon lets you change settings. See [Software](#software-v2) below.

# Why

Why not?

# Where

The components needed to replicate my build are as such

* Evercool BOX-MK-SL (or BOX-MK-SL) Internal Storage Box 5.25" 
 - https://www.microcenter.com/product/298576/evercool-box-mk-sl-internal-storage-box-525-drive-bay-insert-silver

* ESP32 D1 Mini ESP-WROOM-32 
 - https://a.co/d/eGtrExP

* MAX7219 0.56″ 3 or 4-Digit 7-Segment Display Board
 - https://protosupplies.com/product/max7219-0-56-3-or-4-digit-7-segment-display-board/
 
* LED 7-Segment 0.56″ CC 3-Digit
 - https://protosupplies.com/product/led-7-segment-0-56-cc-3-digit/?attribute_color=Green

* Metal Pushbutton - Momentary (16mm, Green)
 - https://www.sparkfun.com/products/11968

* Metal Pushbutton - Latching (16mm, Green)
 - https://www.sparkfun.com/products/11973

* Philmore 5/8" On/Off Key Switch Lock 
 - https://a.co/d/fJIEtMo
 
* 10k and 300 Ohm resistors
 - https://a.co/d/4EwxWpH

* Some jumper wires
 - https://a.co/d/0lW7d1C
 
* A couple headers for the LED display board
 - https://a.co/d/fkqCiV5
 
* Heat Shrink tubing
 - https://a.co/d/5dCLtir
 
* Internal USB header adapters so you can plug-in USB inside your machine for your microcontroller
 - https://a.co/d/4qWnlwN (USB 3.0)
 - or
 - https://a.co/d/0eBvKCO (USB 2.0)

* 3D printed faceplate to replace the one for the Evercool box.  
 - https://www.thingiverse.com/thing:5575163/files
 


# How?

Oh boy.  Where to start?

How about hardware?

## Hardware

Grab the components listed above and a soldering iron and a lighter (to light it on fire if it gets to be too much and/or for the heat shrink tubing). 

I've included a wiring diagram for this project in the git repo, plus a pin-by-pin list in [`wiring/pinout.md`](wiring/pinout.md).  As well as the diagram file that can be opened with Cirkit Designer if you really need to blow stuff up. In the diagram I'm showing a different ESP32 than what I recommended in the parts list, but the GPIO pin numbers are the same between the two. On the D1 Mini style board (MH-ET LIVE MiniKit), GPIO12 is labelled **TDI**, and it's on the outer pin row. [`wiring/minikit-turbo-pins.png`](wiring/minikit-turbo-pins.png) marks where the TURBO and lock wires go.  

Please don't negelct the resistors.  The 10k Ohm resistors for the switches keeps the board from shorting out and the 300 Ohm resistors for the LED wires helps prolong the life of the LED by reducing power to it.  Don't worry, they'll still be bright!  

Also don't neglect the heat shrink tubing.  Cover all solder connections and exposed wires with the tubing.  Shorting the board sucks.  I did once and only once.  

I soldered short pin headers onto the MAX7219 0.56″ 3 or 4-Digit 7-Segment Display Board and used male to female wire jumpers to connect the board to the display. 

Green wires are not used on the two buttons.

Jumper wires can be loose and not make good connections.  

## Software (v2)

v2 is a ground-up rewrite. v1 (PowerShell + NSSM + Arduino IDE) is on the [`v1` branch](https://github.com/milagrofrost/LED-Speed-Display/tree/v1).

What changed:

- **Lightweight.** One small C# Windows service instead of PowerShell loops. It reuses one performance-counter query and reads only the stat that's on the display. The GPU counters, which were the expensive part, are read only in GPU mode. Expect well under 1% CPU.
- **Switches only act when flipped.** v1 re-checked the power plan and re-enabled the network adapter every second. v2 does it only when the TURBO button or key lock actually changes.
- **Quiet firmware.** The ESP32 sends a message only when a button changes, not 10 status lines a second. Nothing in the firmware blocks, so buttons stay responsive during the TURBO animation.
- **No setup prompts.** The service finds the display on its own: any USB-serial port that answers `HELLO` with `HELLO LSD`. No NSSM, no Chocolatey, no picking COM ports.

### Microcontroller

Uses [PlatformIO](https://platformio.org/) (the VS Code extension or the `pio` CLI). The display is driven directly, so the LedControl library and its ESP32 patch are no longer needed.

```
cd firmware
pio run -t upload
```

Wiring and pins are the same as v1. If your TURBO or lock switch reads backwards, flip `TURBO_ON_LEVEL` / `LOCK_ON_LEVEL` near the top of [`firmware/src/main.cpp`](firmware/src/main.cpp).

### Windows

Needs the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (`winget install Microsoft.DotNet.SDK.8`). Plug in the display, then from PowerShell opened as Administrator:

```
powershell -ExecutionPolicy Bypass -File .\install.ps1
```

This builds and installs the `LedSpeedDisplay` service and a tray icon that starts at sign-in. If v1 is installed, the script removes it first and carries over your brightness and network adapter settings. No restart needed.

Right-click the tray icon to set:

- **Brightness** (0–15)
- **TURBO power plan**: defaults to a plan named `TURBO`, falling back to High performance if there isn't one. **Normal power plan**: defaults to Balanced.
- **Key lock turns off**: the network connection to disable while locked
- **WLED on TURBO**: WLED address, plus the preset to load when TURBO turns on and off, and a test option
- **Serial port**: automatic by default

Settings are saved in `C:\ProgramData\LedSpeedDisplay\config.json`, and the log in `service.log` next to it.

To remove: `powershell -ExecutionPolicy Bypass -File .\uninstall.ps1` (add `-RemoveSettings` to delete settings too).

### What the display shows

| Mode | Shows | Example |
|------|-------|---------|
| `CPu` | Current CPU clock in GHz (like Task Manager's "Speed") | `4.05` |
| `GPu` | Busiest GPU's 3D engine load, % | `37` |
| `nEt` | All network traffic in megabits/s | `0.04`, `12.5`, `940` |
| `rAm` | Memory in use, % | `56` |

Press the toggle button to cycle modes. If the PC stops sending for 5 seconds, the display shows dashes with a moving dot.

### Development

```
cd pc
dotnet test                                                   # unit tests
dotnet run --project src/LedSpeedDisplay.Service              # run in a console (as admin for power plans and network)
dotnet run --project src/LedSpeedDisplay.Service -- --stats   # print live stats and own CPU use, no display needed
```

Serial protocol (115200 baud, one line per message):

| PC → ESP32 | Meaning | ESP32 → PC | Meaning |
|---|---|---|---|
| `HELLO` | handshake | `HELLO LSD <version>` | then its TURBO, LOCK and MODE state |
| `VAL <text>` | show text, e.g. `3.96` | `TURBO 0` / `TURBO 1` | TURBO button changed |
| `BRI <0-15>` | brightness | `LOCK 0` / `LOCK 1` | key lock changed |
| `PING` | keepalive | `MODE CPU` (or `GPU`, `NET`, `RAM`) | toggle button pressed |
| | | `PONG`, `ERR <line>` | replies |


# Who
I'm just a guy who dabbles in powershell and C++.  Don't hurt me for making bad code.  I'm trying my best here!
