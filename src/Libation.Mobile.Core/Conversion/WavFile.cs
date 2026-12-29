using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Libation.Mobile.Core.Conversion;

/// <summary>Writes 16-bit PCM into a WAV file. The sizes in the header are filled in by <see cref="Finish"/>.</summary>
public sealed class WavFile : IDisposable
{
    private const int HeaderBytes = 44;
    private const long MaxDataBytes = uint.MaxValue - HeaderBytes;
    private readonly FileStream _file;
    private long _dataBytes;

    public WavFile(string path, int sampleRate, int channels)
    {
        _file = File.Create(path);
        Span<byte> h = stackalloc byte[HeaderBytes];
        "RIFF"u8.CopyTo(h);
        "WAVEfmt "u8.CopyTo(h[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(h[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(h[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(h[22..], (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(h[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(h[28..], sampleRate * channels * 2);
        BinaryPrimitives.WriteInt16LittleEndian(h[32..], (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(h[34..], 16);
        "data"u8.CopyTo(h[36..]);
        _file.Write(h);
    }

    /// <summary>Appends interleaved samples (the phone's CPU is little-endian, like WAV).</summary>
    public void Write(short[] interleaved, int count)
    {
        var bytes = MemoryMarshal.AsBytes(interleaved.AsSpan(0, count));
        if (_dataBytes + bytes.Length > MaxDataBytes)
            throw new IOException("This book is too long for WAV (4 GB limit). Choose FLAC instead.");
        _file.Write(bytes);
        _dataBytes += bytes.Length;
    }

    public void Finish()
    {
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)(_dataBytes + HeaderBytes - 8));
        _file.Position = 4; _file.Write(size);
        BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)_dataBytes);
        _file.Position = 40; _file.Write(size);
        _file.Flush();
    }

    public void Dispose() => _file.Dispose();
}
