# LumiaView

Shows, controls and records a Lumia 950 on a Windows PC.

Tried with a Lumia 950 over USB 3. Other Windows Phone 8.1 and Windows 10 Mobile phones use the same protocol, but are untested.

Download `LumiaView.exe` from the [latest release](https://github.com/jamoijyt/LumiaView/releases/latest), or
[build it yourself](#building). Start it with `--demo` to try it with a simulated phone.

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

The phone sends 450x800 in 16-bit colour over USB, whatever its screen size; Quality mode improves that on the PC. There is no sound and no keyboard input over this link.

## Continuum (wireless)

1. Press **Open wireless display**.
2. On the phone, open Continuum (or Settings > Devices > Connect) and pick this PC.
3. Press **Record Continuum** to record that window. Recordings have no sound.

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
