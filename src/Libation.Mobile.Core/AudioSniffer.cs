namespace Libation.Mobile.Core;

/// <summary>Recognises an audio file by its first bytes, for providers whose file names lack an extension.</summary>
public static class AudioSniffer
{
    /// <summary>The extension matching the content, or null. The stream position is restored.</summary>
    public static string? DetectExtension(Stream? stream)
    {
        if (stream is not { CanSeek: true, CanRead: true }) return null;
        var position = stream.Position;
        try
        {
            stream.Position = 0;
            Span<byte> head = stackalloc byte[12];
            var read = 0;
            while (read < head.Length)
            {
                var n = stream.Read(head[read..]);
                if (n == 0) break;
                read += n;
            }
            return FromHeader(head[..read]);
        }
        catch (IOException) { return null; }
        finally { stream.Position = position; }
    }

    public static string? FromHeader(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 3 && head[..3].SequenceEqual("ID3"u8)) return ".mp3";
        if (head.Length >= 4 && head[..4].SequenceEqual("fLaC"u8)) return ".flac";
        if (head.Length >= 4 && head[..4].SequenceEqual("OggS"u8)) return ".ogg";
        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WAVE"u8)) return ".wav";
        if (head.Length >= 8 && head[4..8].SequenceEqual("ftyp"u8)) return ".m4a";
        if (head.Length >= 2 && head[0] == 0xFF)
        {
            if ((head[1] & 0xF6) == 0xF0) return ".aac";                          // ADTS
            if ((head[1] & 0xE0) == 0xE0 && (head[1] & 0x06) != 0) return ".mp3"; // MPEG audio frame
        }
        return null;
    }
}
