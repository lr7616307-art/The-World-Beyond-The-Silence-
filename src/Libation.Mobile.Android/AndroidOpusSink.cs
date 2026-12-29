using Concentus;
using Concentus.Enums;
using Concentus.Oggfile;
using Libation.Mobile.Core.Conversion;

namespace Libation.Mobile.Android;

/// <summary>Opus in an Ogg file (.opus), encoded in managed code. Audio is resampled to 24 kHz (voice) or 48 kHz.</summary>
internal sealed class OpusSink : IPcmSink
{
    private readonly FileStream _file;
    private readonly OpusOggWriteStream _writer;
    private readonly int _inRate, _outRate;
    private double _pos;
    private short[] _carry = Array.Empty<short>();
    public int Channels { get; }

    public OpusSink(TranscodeJob job, int inRate, int channels)
    {
        Channels = channels; _inRate = inRate;
        _outRate = job.BitrateKbps >= 64 ? 48000 : 24000;
        var encoder = OpusCodecFactory.CreateEncoder(_outRate, channels, OpusApplication.OPUS_APPLICATION_AUDIO);
        encoder.Bitrate = job.BitrateKbps * 1000;
        var tags = new OpusTags();
        var t = job.Tags;
        void Set(string k, string v) { if (!string.IsNullOrWhiteSpace(v)) tags.Fields[k] = v; }
        Set("TITLE", t.Title); Set("ALBUM", t.Title); Set("ARTIST", t.Author); Set("ALBUMARTIST", t.Author);
        Set("COMPOSER", t.Narrator); Set("NARRATOR", t.Narrator); Set("SERIES", t.Series);
        Set("DESCRIPTION", t.Description); Set("GENRE", string.IsNullOrWhiteSpace(t.Genre) ? "Audiobook" : t.Genre);
        Set("DATE", t.ReleaseDate); Set("ASIN", t.Asin);
        var n = 0;
        foreach (var c in t.Chapters.Where(c => !c.IsSection).OrderBy(c => c.StartPositionMilliseconds))
        {
            n++;
            var ts = TimeSpan.FromMilliseconds(Math.Max(0, c.StartPositionMilliseconds));
            tags.Fields[$"CHAPTER{n:000}"] = $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds:000}";
            tags.Fields[$"CHAPTER{n:000}NAME"] = c.Title;
        }
        if (t.Cover is { Length: > 0 and < 1_500_000 }) Set("METADATA_BLOCK_PICTURE", PictureBlock(t.Cover));
        _file = File.Create(job.OutputPath);
        _writer = new OpusOggWriteStream(encoder, _file, tags, _outRate);
    }

    private static string PictureBlock(byte[] image)
    {
        var mime = image.Length > 3 && image[0] == 0x89 && image[1] == 0x50 ? "image/png" : "image/jpeg";
        using var m = new MemoryStream();
        void Int(int v) { m.WriteByte((byte)(v >> 24)); m.WriteByte((byte)(v >> 16)); m.WriteByte((byte)(v >> 8)); m.WriteByte((byte)v); }
        Int(3); Int(mime.Length); m.Write(System.Text.Encoding.ASCII.GetBytes(mime));
        Int(0); Int(0); Int(0); Int(0); Int(0); Int(image.Length); m.Write(image);
        return Convert.ToBase64String(m.ToArray());
    }

    public void Write(short[] interleaved, int count)
    {
        // Linear resampling from the source rate to the Opus rate, frame by frame.
        var all = _carry.Length == 0 ? interleaved.AsSpan(0, count).ToArray() : _carry.Concat(interleaved.Take(count)).ToArray();
        var frames = all.Length / Channels;
        var step = (double)_inRate / _outRate;
        var output = new List<short>((int)(frames / step) * Channels + 8);
        while (_pos + 1 < frames)
        {
            var i = (int)_pos; var frac = _pos - i;
            for (var c = 0; c < Channels; c++)
            {
                var a = all[i * Channels + c]; var b = all[(i + 1) * Channels + c];
                output.Add((short)(a + (b - a) * frac));
            }
            _pos += step;
        }
        var consumed = Math.Min(frames, (int)_pos);
        _pos -= consumed;
        _carry = all.AsSpan(consumed * Channels).ToArray();
        if (output.Count > 0) _writer.WriteSamples(output.ToArray(), 0, output.Count);
    }

    public void Finish() { _writer.Finish(); _file.Flush(); }
    public void Dispose() => _file.Dispose();
}
