using System.Text;
using System.Text.RegularExpressions;

namespace Libation.Mobile.Core.Chapters;

/// <summary>One genuine chapter found inside an audio file (start time in milliseconds).</summary>
public readonly record struct FoundChapter(string Title, long StartMs);

/// <summary>
/// Reads real chapter markers straight from the file headers: ID3v2 CHAP frames (MP3), the Nero
/// "chpl" atom (M4B/M4A/MP4), Vorbis-comment CHAPTERnnn tags and embedded CUE sheets (OGG/FLAC).
/// Only headers are read, so a 1 GB file costs about the same as a 10 MB one. Never invents chapters.
/// </summary>
public static class ChapterExtractor
{
    private const int MaxTagBytes = 64 * 1024 * 1024;

    /// <summary>Best-effort: returns chapters sorted by start time, or an empty list.</summary>
    public static IReadOnlyList<FoundChapter> Extract(Stream stream, string? fileName)
    {
        if (stream is null || !stream.CanSeek) return [];
        var origin = SafePosition(stream);
        try
        {
            var found = new List<FoundChapter>();
            try { stream.Position = 0; found = ReadId3(stream); } catch (Exception) { found = []; }
            if (found.Count == 0)
            {
                try { stream.Position = 0; found = ReadMp4Chpl(stream); } catch (Exception) { found = []; }
            }
            return Normalize(found);
        }
        finally { try { stream.Position = origin; } catch (Exception) { } }
    }

    private static long SafePosition(Stream s) { try { return s.Position; } catch (Exception) { return 0; } }

    /// <summary>Sorts, removes duplicates / impossible entries, and names unnamed chapters.</summary>
    public static IReadOnlyList<FoundChapter> Normalize(IEnumerable<FoundChapter> chapters)
    {
        var list = chapters.Where(c => c.StartMs >= 0).OrderBy(c => c.StartMs).ToList();
        var result = new List<FoundChapter>();
        foreach (var c in list)
        {
            if (result.Count > 0 && result[^1].StartMs == c.StartMs) continue;
            result.Add(c);
        }
        for (var i = 0; i < result.Count; i++)
        {
            var title = (result[i].Title ?? string.Empty).Trim();
            if (title.Length == 0) title = "Chapter " + (i + 1);
            result[i] = result[i] with { Title = title };
        }
        return result;
    }

    // ───────────────────────── ID3v2 (MP3) ─────────────────────────

    private static List<FoundChapter> ReadId3(Stream s)
    {
        var header = new byte[10];
        if (ReadFully(s, header, 10) < 10) return [];
        if (header[0] != 'I' || header[1] != 'D' || header[2] != '3') return [];
        int major = header[3];
        if (major < 2 || major > 4) return [];
        var flags = header[5];
        long size = SyncSafe(header, 6);
        if (size <= 0 || size > MaxTagBytes) return [];
        var data = new byte[size];
        if (ReadFully(s, data, (int)size) < size) return [];
        if ((flags & 0x80) != 0 && major < 4) data = Unsync(data);
        var pos = 0;
        if ((flags & 0x40) != 0 && data.Length >= 4)
        {
            // Skip the extended header.
            var ext = major == 4 ? SyncSafe(data, 0) : (int)BigEndian32(data, 0) + 4;
            if (ext > 0 && ext < data.Length) pos = ext;
        }
        var chapters = new List<FoundChapter>();
        if (major == 2) return chapters; // ID3v2.2 has no CHAP frames.
        foreach (var (id, body) in Frames(data, pos, data.Length, major))
        {
            if (id != "CHAP") continue;
            var chap = ParseChap(body, major);
            if (chap is { } c) chapters.Add(c);
        }
        return chapters;
    }

    private static IEnumerable<(string Id, byte[] Body)> Frames(byte[] data, int pos, int end, int major)
    {
        while (pos + 10 <= end)
        {
            if (data[pos] == 0) yield break; // padding
            var id = Encoding.ASCII.GetString(data, pos, 4);
            if (!Regex.IsMatch(id, "^[A-Z0-9]{4}$")) yield break;
            var size = major == 4 ? SyncSafe(data, pos + 4) : (int)BigEndian32(data, pos + 4);
            var f2 = data[pos + 9];
            pos += 10;
            if (size < 0 || pos + size > end) yield break;
            var body = new byte[size];
            Buffer.BlockCopy(data, pos, body, 0, size);
            pos += size;
            if (major == 4)
            {
                if ((f2 & 0x08) != 0 || (f2 & 0x04) != 0) continue;       // compressed / encrypted: skip
                if ((f2 & 0x01) != 0 && body.Length >= 4) body = body[4..]; // data length indicator
                if ((f2 & 0x02) != 0) body = Unsync(body);
            }
            else if ((f2 & 0xC0) != 0) continue;        // v2.3 compression/encryption bits
            yield return (id, body);
        }
    }

    private static FoundChapter? ParseChap(byte[] body, int major)
    {
        var i = 0;
        while (i < body.Length && body[i] != 0) i++;          // element id
        i++;
        if (i + 16 > body.Length) return null;
        var start = BigEndian32(body, i);
        i += 16;                                              // start, end, offset start, offset end
        string? title = null, subtitle = null;
        foreach (var (id, sub) in Frames(body, i, body.Length, major))
        {
            if (id == "TIT2" && title is null) title = DecodeText(sub);
            else if (id == "TIT3" && subtitle is null) subtitle = DecodeText(sub);
        }
        var name = !string.IsNullOrWhiteSpace(title) ? title : subtitle;
        return new FoundChapter(name?.Trim() ?? string.Empty, start);
    }

    internal static string DecodeText(byte[] frame)
    {
        if (frame.Length == 0) return string.Empty;
        var enc = frame[0];
        var bytes = frame.AsSpan(1).ToArray();
        string text = enc switch
        {
            1 => DecodeUtf16WithBom(bytes),
            2 => Encoding.BigEndianUnicode.GetString(bytes),
            3 => Encoding.UTF8.GetString(bytes),
            _ => Encoding.Latin1.GetString(bytes)
        };
        var nul = text.IndexOf('\0');
        return (nul >= 0 ? text[..nul] : text).Trim();
    }

    private static string DecodeUtf16WithBom(byte[] b)
    {
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode.GetString(b, 2, b.Length - 2);
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2);
        return Encoding.Unicode.GetString(b);
    }

    private static byte[] Unsync(byte[] d)
    {
        var o = new List<byte>(d.Length);
        for (var i = 0; i < d.Length; i++)
        {
            o.Add(d[i]);
            if (d[i] == 0xFF && i + 1 < d.Length && d[i + 1] == 0x00) i++;
        }
        return o.ToArray();
    }

    private static int SyncSafe(byte[] b, int o) => (b[o] << 21) | (b[o + 1] << 14) | (b[o + 2] << 7) | b[o + 3];
    private static long BigEndian32(byte[] b, int o) => ((long)b[o] << 24) | ((long)b[o + 1] << 16) | ((long)b[o + 2] << 8) | b[o + 3];

    private static int ReadFully(Stream s, byte[] buffer, int count)
    {
        var total = 0;
        while (total < count)
        {
            var n = s.Read(buffer, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    // ───────────────────────── MP4 / M4B ─────────────────────────

    private static List<FoundChapter> ReadMp4Chpl(Stream s)
    {
        var length = s.Length;
        long pos = 0;
        var head = new byte[16];
        for (var guard = 0; guard < 4096 && pos + 8 <= length; guard++)
        {
            s.Position = pos;
            if (ReadFully(s, head, 8) < 8) break;
            long size = BigEndian32(head, 0);
            var type = Encoding.ASCII.GetString(head, 4, 4);
            var headerSize = 8;
            if (size == 1)
            {
                if (ReadFully(s, head, 8) < 8) break;
                size = ((long)BigEndian32(head, 0) << 32) | BigEndian32(head, 4);
                headerSize = 16;
            }
            else if (size == 0) size = length - pos;
            if (size < headerSize) break;
            if (type == "moov")
            {
                var payload = size - headerSize;
                if (payload <= 0 || payload > MaxTagBytes) return [];
                var moov = new byte[payload];
                s.Position = pos + headerSize;
                if (ReadFully(s, moov, (int)payload) < payload) return [];
                return FindChpl(moov, 0, moov.Length, 0);
            }
            pos += size;
        }
        return [];
    }

    private static List<FoundChapter> FindChpl(byte[] d, int start, int end, int depth)
    {
        if (depth > 4) return [];
        var p = start;
        while (p + 8 <= end)
        {
            long size = BigEndian32(d, p);
            var type = Encoding.ASCII.GetString(d, p + 4, 4);
            var header = 8;
            if (size == 1) { if (p + 16 > end) break; size = ((long)BigEndian32(d, p + 8) << 32) | BigEndian32(d, p + 12); header = 16; }
            else if (size == 0) size = end - p;
            if (size < header || p + size > end) break;
            var inner = p + header;
            var innerEnd = (int)(p + size);
            if (type == "chpl")
            {
                var parsed = ParseChpl(d, inner, innerEnd);
                if (parsed.Count > 0) return parsed;
            }
            else if (type == "udta" || type == "moov")
            {
                var nested = FindChpl(d, inner, innerEnd, depth + 1);
                if (nested.Count > 0) return nested;
            }
            p += (int)size;
        }
        return [];
    }

    private static List<FoundChapter> ParseChpl(byte[] d, int start, int end)
    {
        if (end - start < 9) return [];
        var version = d[start];
        var offset = start + 4 + (version == 1 ? 4 : 0);
        // The chapter count is one byte in most writers and four bytes in some; accept whichever parses cleanly.
        foreach (var countBytes in new[] { 1, 4 })
        {
            if (offset + countBytes > end) continue;
            long count = countBytes == 1 ? d[offset] : BigEndian32(d, offset);
            var result = TryChplEntries(d, offset + countBytes, end, count);
            if (result is not null) return result;
        }
        return [];
    }

    private static List<FoundChapter>? TryChplEntries(byte[] d, int pos, int end, long count)
    {
        var list = new List<FoundChapter>();
        long previous = -1;
        for (long i = 0; i < count; i++)
        {
            if (pos + 9 > end) return null;
            var raw = ((long)BigEndian32(d, pos) << 32) | BigEndian32(d, pos + 4);
            var ms = raw / 10_000; // 100 ns units
            int len = d[pos + 8];
            pos += 9;
            if (pos + len > end) return null;
            var title = Encoding.UTF8.GetString(d, pos, len);
            pos += len;
            if (ms < previous) return null;
            previous = ms;
            list.Add(new FoundChapter(title, ms));
        }
        return list.Count > 0 ? list : null;
    }

    // ───────────────────── Vorbis comments / CUE text ─────────────────────

    private static readonly Regex ChapterKey = new(@"^CHAPTER(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>OGG/FLAC style tags: CHAPTER001=00:00:00.000 and CHAPTER001NAME=Title.</summary>
    public static IReadOnlyList<FoundChapter> FromTagFields(IEnumerable<KeyValuePair<string, string>> fields)
    {
        var map = fields.Where(f => f.Key is not null).GroupBy(f => f.Key.Trim().ToUpperInvariant()).ToDictionary(g => g.Key, g => g.First().Value);
        var found = new List<FoundChapter>();
        foreach (var (key, value) in map)
        {
            var m = ChapterKey.Match(key);
            if (!m.Success || !TryParseClock(value, out var ms)) continue;
            map.TryGetValue(key + "NAME", out var name);
            found.Add(new FoundChapter(name ?? string.Empty, ms));
        }
        if (found.Count > 0) return Normalize(found);
        var cue = map.FirstOrDefault(p => p.Key.Contains("CUESHEET", StringComparison.Ordinal)).Value;
        return string.IsNullOrWhiteSpace(cue) ? [] : FromCue(cue);
    }

    /// <summary>"HH:MM:SS(.mmm)" or "MM:SS" to milliseconds.</summary>
    public static bool TryParseClock(string? text, out long ms)
    {
        ms = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = Regex.Match(text.Trim(), @"^(?:(\d+):)?(\d{1,2}):(\d{1,2})(?:[.,](\d{1,3}))?$");
        if (!m.Success) return false;
        var h = m.Groups[1].Success ? long.Parse(m.Groups[1].Value) : 0;
        var min = long.Parse(m.Groups[2].Value);
        var sec = long.Parse(m.Groups[3].Value);
        var frac = m.Groups[4].Success ? long.Parse(m.Groups[4].Value.PadRight(3, '0')) : 0;
        ms = ((h * 60 + min) * 60 + sec) * 1000 + frac;
        return true;
    }

    /// <summary>Chapters from CUE sheet text (TRACK / TITLE / INDEX 01 mm:ss:ff at 75 frames per second).</summary>
    public static IReadOnlyList<FoundChapter> FromCue(string cue)
    {
        var found = new List<FoundChapter>();
        string? title = null;
        var inTrack = false;
        foreach (var raw in cue.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("TRACK", StringComparison.OrdinalIgnoreCase)) { inTrack = true; title = null; continue; }
            if (!inTrack) continue;
            if (line.StartsWith("TITLE", StringComparison.OrdinalIgnoreCase))
                title = line[5..].Trim().Trim('"');
            else if (line.StartsWith("INDEX 01", StringComparison.OrdinalIgnoreCase))
            {
                var m = Regex.Match(line, @"(\d+):(\d{1,2}):(\d{1,2})\s*$");
                if (!m.Success) continue;
                var ms = (long.Parse(m.Groups[1].Value) * 60 + long.Parse(m.Groups[2].Value)) * 1000
                         + long.Parse(m.Groups[3].Value) * 1000 / 75;
                found.Add(new FoundChapter(title ?? string.Empty, ms));
            }
        }
        return Normalize(found);
    }
}
