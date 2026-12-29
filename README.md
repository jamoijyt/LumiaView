# LumiaView

Shows, controls and records a Windows 10 Mobile Lumia on a Windows PC.

Tried with a real Lumia 950 over USB 3. The [other Lumias](#supported-phones) are tested with a simulated phone only.

Download `LumiaView.exe` from the [latest release](https://github.com/jamoijyt/LumiaView/releases/latest), or
[build it yourself](#building). Start it with `--demo` to try it with a simulated
phone, or `--demo 640 XL` for a particular one.

You need 64-bit Windows, the [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0) (the SDK for
building), and ffmpeg on PATH for recording.

## Phone screen (USB)

1. Close Microsoft's Project My Screen app; only one program can use the phone at a time.
2. Plug the phone in, unlock it, and tap **Yes** when it asks to allow screen projection.

| On the PC | On the phone |
|---|---|
| Left mouse button | Touch and drag |
| Right mouse button, Backspace | Back |
| Home / F3 | Start / Search |
| Ctrl+R / Ctrl+S / Ctrl+T | Record / screenshot / rotate |
| F11, Esc | Full screen on, off |

| Mode | Window | Recordings |
|---|---|---|
| Performance | Up to 60 fps | 450x800, 60 fps |
| Quality | Up to 30 fps, smoother colours, sharper scaling | 900x1600, 30 fps |

The phone only sends a picture when its screen changes, and decides the rate itself. The number next to its name
is what is really arriving and being shown.

The phone sends a small picture in 16-bit colour over USB; Quality mode improves that on the PC. The sizes above are for a
Lumia 950, and the others are listed below. There is no sound and no keyboard input over this link; for sound, see below.

## Sound

The USB cable carries no sound, so it has to reach the PC another way:

| From | How |
|---|---|
| Phone | Pair it with the PC over Bluetooth, then press **Play phone sound here** and pick it. The PC becomes its speaker. |
| Phone, without Bluetooth | Connect the headphone socket to the PC's line or microphone input, then choose that input under **Record**. |
| Continuum | Nothing to do; the wireless display plays on the PC. |

The **Record** button under Sound decides what goes into videos: everything the PC plays (the usual choice, which also
includes other programs and notifications), one input, or no sound. If Windows lists the Bluetooth phone as an input of
its own, choose "... only (Bluetooth)" there to leave everything else out.

Bluetooth adds a short delay, so the phone's sound can be slightly behind the picture. Playing phone sound needs
Windows 10 version 2004 or later. Bluetooth sound has been tried with a real Lumia 950.

## Supported phones

Every Lumia that can run Windows 10 Mobile. The phone's own software decides the size of the USB picture.

| Screen | USB picture | Sold with Windows 10 | Official upgrade | Unofficial |
|---|---|---|---|---|
| 480x800 | 480x800 | | 430, 435, 532 | 520, 521, 525, 526, 620, 625, 720, 810, 820, 822 |
| 480x854 | 480x854 | | 635, 636, 638 (1 GB versions) | 530, 630 |
| 540x960 | 450x800 | | 535 | |
| 720x1280 | 450x800 | 550, 650 | 540, 640, 640 XL, 730, 735, 830 | 1320 |
| 768x1280 | 480x800 | | | 920, 925, 928, 1020 |
| 1080x1920 | 450x800 | | 929 (Icon), 930, 1520 | |
| 1440x2560 | 450x800 | 950, 950 XL | | |

"Unofficial" phones weren't on Microsoft's upgrade list, but could get Windows 10 Mobile through the preview program or
Microsoft's later cable updater. Continuum itself needs a phone that supports it, such as the 950 and 950 XL.

## Continuum (wireless)

1. Press **Open wireless display**.
2. On the phone, open Continuum (or Settings > Devices > Connect) and pick this PC.
3. Press **Record Continuum** to record that window, with the sound chosen under [Sound](#sound).

Lumias send Continuum over Miracast or through a dock, never over a plain USB cable to a PC.

## Files

Videos go to `Videos\LumiaView`, screenshots to `Pictures\LumiaView`. Recording needs ffmpeg on PATH.

## Building

    dotnet publish src -c Release -o dist -r win-x64 -p:PublishSingleFile=true -p:SelfContained=false -p:DebugType=none
    dotnet run --project tests -c Release

The USB protocol was worked out by others: evolution124/WinPhoneProjection, fredericGette/Lumia520,
Bebber228/WpMirror and Chinmay-KB/glance. The code here is written from their documentation.

## Licence

[MIT](LICENSE)
