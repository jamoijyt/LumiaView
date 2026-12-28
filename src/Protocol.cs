using System.Buffers.Binary;

namespace LumiaView;

/// <summary>Class requests understood by the phone's projection driver (sent on the control endpoint).</summary>
internal static class Request
{
    public const byte Stop = 1;    // viewer closed
    public const byte Start = 2;   // phone shows "Allow screen projection?"
    public const byte Ready = 3;   // sent before every frame, refused once the phone has stopped
}

internal enum PhoneButton { Back = 0, Start = 1, Search = 2 }

internal enum ContactState { Up = 0, Hover = 1, Down = 2 }

/// <param name="Width">Size of the picture sent over USB (450x800 for a Lumia 950).</param>
/// <param name="ScreenWidth">Screen size the phone reports (720x1280 as reported by a Lumia 950). Touch uses these pixels.</param>
internal readonly record struct FrameInfo(int Width, int Height, int ScreenWidth, int ScreenHeight, int Orientation, int BytesPerPixel = 2)
{
    /// <summary>Clockwise degrees needed to show the (always portrait) image upright.</summary>
    public int UprightRotation => Orientation switch { 2 => 270, 4 => 180, 8 => 90, _ => 0 };
}

internal static class Protocol
{
    public const uint Magic = 0x44555608;
    public const int HeaderSize = 512; // at least; see TryParse
    public const int InputSize = 192;

    /// <summary>Size of one USB read: a 480x854, 16 bpp frame plus header, rounded up to whole packets.</summary>
    public const int ReadSize = (854 * 480 * 2 + HeaderSize + 1023) / 1024 * 1024;

    public static bool TryParse(ReadOnlySpan<byte> data, out FrameInfo info, out int stride, out int offset)
    {
        info = default;
        stride = offset = 0;
        if (data.Length < HeaderSize || U32(data, 0) != Magic || U32(data, 4) != 2 ) return false;
        int bpp = (int)U32(data, 0x18) / 8;
        if (bpp is not (2 or 4)) return false; // 16 by default; a registry value on the phone can make it 32

        int w = U16(data, 0x24), h = U16(data, 0x26);
        if (w == 0 && h == 0) (w, h) = GuessSize(data.Length, bpp);
        if (w is 0 or > 4096 || h is 0 or > 4096) return false;
        uint pitch = U32(data, 0x1C);
        stride = pitch >= w * bpp && pitch <= 16384 ? (int)pitch : w * bpp;
        // The picture ends the message. Its header is padded to a whole USB packet: 512 bytes on USB 2, 1024 on USB 3.
        long start = data.Length - (long)stride * h;
        if (start < HeaderSize) return false;
        offset = (int)start;

        int sw = U16(data, 0x20), sh = U16(data, 0x22);
        info = new FrameInfo(w, h, sw == 0 ? w : sw, sh == 0 ? h : sh, U16(data, 0x28), bpp);
        return true;
    }

    /// <summary>For headers without sizes: these are the only pictures phones send. Microsoft's viewer guesses the same way.</summary>
    private static (int, int) GuessSize(int length, int bpp)
    {
        foreach (var (w, h) in new[] { (480, 800), (480, 854), (450, 800), (480, 640) })
            if (length - w * h * bpp is HeaderSize or 2 * HeaderSize) return (w, h);
        return default;
    }

    public static byte[] Touch(ushort id, ContactState now, ContactState before, int x, int y)
    {
        var m = InputHeader(0);
        BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(0x1C), 1); // one contact
        var c = m.AsSpan(0x20, 16);
        BinaryPrimitives.WriteUInt16LittleEndian(c, id);
        BinaryPrimitives.WriteUInt32LittleEndian(c[4..], (uint)now);
        BinaryPrimitives.WriteUInt32LittleEndian(c[8..], (uint)before);
        BinaryPrimitives.WriteUInt16LittleEndian(c[12..], (ushort)x);
        BinaryPrimitives.WriteUInt16LittleEndian(c[14..], (ushort)y);
        return m;
    }

    public static byte[] Button(PhoneButton button, bool pressed)
    {
        var m = InputHeader(1);
        BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(0x1C), (uint)button);
        m[0x20] = pressed ? (byte)1 : (byte)0;
        return m;
    }

    private static byte[] InputHeader(uint kind)
    {
        var m = new byte[InputSize];
        BinaryPrimitives.WriteUInt32LittleEndian(m, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(4), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(8), InputSize);
        BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(0x18), kind);
        return m;
    }

    private static uint U32(ReadOnlySpan<byte> d, int o) => BinaryPrimitives.ReadUInt32LittleEndian(d[o..]);
    private static int U16(ReadOnlySpan<byte> d, int o) => BinaryPrimitives.ReadUInt16LittleEndian(d[o..]);
}
