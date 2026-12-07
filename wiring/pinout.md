# LED Speed Display wiring: ESP32 MiniKit (MH-ET LIVE)

Taken from `Wiring Diagram.png` and the firmware pin list in `firmware/src/main.cpp`.

```mermaid
flowchart LR
    subgraph ESP["ESP32 MiniKit"]
        IO23["IO23"]
        IO18["IO18"]
        IO5["IO5"]
        V5["VCC / 5V"]
        GNDp["GND"]
        IO12["TDI = IO12"]
        IO32["IO32"]
        IO16["IO16"]
        IO17["IO17"]
        IO27["IO27"]
    end

    subgraph DISP["MAX7219 display board"]
        DIN["DIN"]
        CLK["CLK"]
        CS["CS"]
        DVCC["VCC"]
        DGND["GND"]
    end

    subgraph TURBO["TURBO button (latching)"]
        TSW["switch"]
        TLED["LED +"]
    end

    subgraph MODE["Mode button (momentary)"]
        MSW["switch"]
        MLED["LED +"]
    end

    LOCK["Key lock"]
    R1["330 ohm"]
    R2["330 ohm"]
    R10["10k resistors"]

    IO23 --> DIN
    IO18 --> CLK
    IO5 --> CS
    V5 --> DVCC
    GNDp --> DGND

    IO12 --- TSW
    IO32 --> R1 --> TLED
    IO16 --- MSW
    IO17 --> R2 --> MLED
    IO27 --- LOCK

    TSW & MSW & LOCK --- R10 --- GNDp
```

## Pin list

| ESP32 pin | Connects to | What it does |
|---|---|---|
| IO23 | Display DIN | display data |
| IO18 | Display CLK | display clock |
| IO5 | Display CS | display chip select |
| VCC (5V) | Display VCC | display power |
| GND | Display GND, and the shared ground for both buttons and the key lock | ground |
| TDI (IO12) | TURBO button, switch | TURBO on/off |
| IO32 | 330 ohm resistor, then TURBO button LED + | TURBO light |
| IO16 | Mode button, switch | cycles CPU / GPU / NET / RAM (tested working) |
| IO17 | 330 ohm resistor, then mode button LED + | mode light |
| IO27 | Key lock | lock on/off |

The button LEDs' negative legs, the switches' other legs and the key lock's other leg all go to GND. Each switch also has a 10k resistor to ground.

## Where the pins are on the board

Hold the board with the antenna end at the top, the USB port at the bottom and the chip facing up. Count pins from the top.

Left side, the row that starts with RST:
- 4th: IO18, display CLK
- 6th: IO23, display DIN
- 7th: IO5, display CS

Right side, the row that starts with GND:
- 1st: GND
- 2nd: IO27, key lock
- 4th: IO32, TURBO LED
- 5th: TDI (IO12), TURBO switch

Right side, the row that starts with TXD:
- 5th: IO17, mode LED
- 6th: IO16, mode switch
- 7th: GND
- 8th: VCC (5V), display power

`minikit-turbo-pins.png` is marked up from the MH-ET LIVE MiniKit pinout in the [RIOT OS board docs](https://doc.riot-os.org/group__boards__esp32__mh-et-live-minikit.html).
