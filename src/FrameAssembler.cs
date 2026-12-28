using System.Buffers.Binary;

namespace LumiaView;

/// <summary>Rebuilds whole frames from USB reads.</summary>
/// <remarks>
/// Newer Windows versions can hand over one frame in several reads, or the end of one with the start of the next.
/// Microsoft's viewer expects exactly one frame per read.
/// </remarks>
internal sealed class FrameAssembler
{
    private const int MaxMessage = 8 * 1024 * 1024;
    private byte[] _data = new byte[2 * 1024 * 1024];
    private int _start, _count;

    public void Add(ReadOnlySpan<byte> read)
    {
        // A read that opens with a frame header means the rest of an unfinished frame was lost.
        if (_count > 0 && IsHeader(read)) _count = 0;
        if (_count == 0) _start = 0;
        if (_start + _count + read.Length > _data.Length)
        {
            Buffer.BlockCopy(_data, _start, _data, 0, _count);
            _start = 0;
            if (_count + read.Length > _data.Length) Array.Resize(ref _data, Math.Max(_data.Length * 2, _count + read.Length));
        }
        read.CopyTo(_data.AsSpan(_start + _count));
        _count += read.Length;
    }

    /// <summary>Takes the next complete message, if there is one. The span is valid until the next Add.</summary>
    public bool TryTake(out ReadOnlySpan<byte> message)
    {
        message = default;
        while (_count >= Protocol.HeaderSize)
        {
            var data = _data.AsSpan(_start, _count);
            if (!IsHeader(data)) { Resync(data); continue; }
            int size = BinaryPrimitives.ReadInt32LittleEndian(data[8..]);
            if (_count < size) return false;
            message = data[..size];
            _start += size;
            _count -= size;
            return true;
        }
        return false;
    }

    private void Resync(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> magic = [0x08, 0x56, 0x55, 0x44];
        int skip = data[1..].IndexOf(magic) + 1;
        if (skip == 0) skip = _count - 3; // the magic may be cut off at the very end
        _start += skip;
        _count -= skip;
    }

    private static bool IsHeader(ReadOnlySpan<byte> d) =>
        d.Length >= 12 && BinaryPrimitives.ReadUInt32LittleEndian(d) == Protocol.Magic && BinaryPrimitives.ReadUInt32LittleEndian(d[4..]) == 2
        && BinaryPrimitives.ReadInt32LittleEndian(d[8..]) is > Protocol.HeaderSize and <= MaxMessage;
}
