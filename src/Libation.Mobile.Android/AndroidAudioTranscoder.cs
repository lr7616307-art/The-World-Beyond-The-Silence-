using Android.Media;
using Libation.Mobile.Core;
using Libation.Mobile.Core.Conversion;
using System.Runtime.InteropServices;

namespace Libation.Mobile.Android;

/// <summary>
/// Decodes any audio Android can read (m4b, m4a, mp3, ogg, flac…) to PCM and encodes it again:
/// AAC (M4B/M4A) with Android's own encoder, MP3 with LAME (built by CI) and Opus with a managed encoder.
/// Works the same on ARMv7 and ARM64. Tags, cover and chapters are written afterwards by the caller
/// (Opus writes its own).
/// </summary>
public static class AndroidAudioTranscoder
{
    public static void Install()
    {
        AudioConversion.Transcoder = (job, progress, ct) => Task.Run(() => Run(job, progress, ct), ct);
        AudioConversion.Mp3Available = LameEncoder.IsAvailable;
        AudioConversion.OutputDirectory = () =>
            Path.Combine(global::Android.App.Application.Context.FilesDir!.AbsolutePath, "converted");
        AudioConversion.IsCharging = () =>
        {
            try
            {
                var intent = global::Android.App.Application.Context.RegisterReceiver(null,
                    new global::Android.Content.IntentFilter(global::Android.Content.Intent.ActionBatteryChanged));
                var plugged = intent?.GetIntExtra(global::Android.OS.BatteryManager.ExtraPlugged, 0) ?? 0;
                return plugged != 0;
            }
            catch (Exception) { return true; }
        };
    }

    private static void Run(TranscodeJob job, IProgress<double> progress, CancellationToken ct)
    {
        using var extractor = new MediaExtractor();
        if (AudioPath.IsReference(job.SourcePath))
            extractor.SetDataSource(global::Android.App.Application.Context, global::Android.Net.Uri.Parse(job.SourcePath)!, null);
        else
            extractor.SetDataSource(job.SourcePath);
        var trackIndex = -1; MediaFormat? format = null;
        for (var i = 0; i < extractor.TrackCount; i++)
        {
            var f = extractor.GetTrackFormat(i);
            if (f.GetString(MediaFormat.KeyMime)?.StartsWith("audio/", StringComparison.Ordinal) == true) { trackIndex = i; format = f; break; }
        }
        if (trackIndex < 0 || format is null) throw new IOException("No audio track was found in this file.");
        extractor.SelectTrack(trackIndex);
        var durationUs = format.ContainsKey(MediaFormat.KeyDuration) ? format.GetLong(MediaFormat.KeyDuration) : 0L;
        var mime = format.GetString(MediaFormat.KeyMime)!;

        var decoder = MediaCodec.CreateDecoderByType(mime);
        IPcmSink? sink = null;
        try
        {
            decoder.Configure(format, null, null, MediaCodecConfigFlags.None);
            decoder.Start();
            var info = new MediaCodec.BufferInfo();
            bool inDone = false, outDone = false;
            int rate = format.GetInteger(MediaFormat.KeySampleRate), channels = format.GetInteger(MediaFormat.KeyChannelCount);
            var lastReport = 0L;
            while (!outDone)
            {
                ct.ThrowIfCancellationRequested();
                if (!inDone)
                {
                    var idx = decoder.DequeueInputBuffer(10_000);
                    if (idx >= 0)
                    {
                        var buf = decoder.GetInputBuffer(idx)!;
                        var n = extractor.ReadSampleData(buf, 0);
                        if (n < 0) { decoder.QueueInputBuffer(idx, 0, 0, 0, MediaCodecBufferFlags.EndOfStream); inDone = true; }
                        else { decoder.QueueInputBuffer(idx, 0, n, extractor.SampleTime, MediaCodecBufferFlags.None); extractor.Advance(); }
                    }
                }
                var o = decoder.DequeueOutputBuffer(info, 10_000);
                if (o == (int)MediaCodecInfoState.OutputFormatChanged)
                {
                    var of = decoder.OutputFormat;
                    rate = of.GetInteger(MediaFormat.KeySampleRate); channels = of.GetInteger(MediaFormat.KeyChannelCount);
                }
                else if (o >= 0)
                {
                    if (info.Size > 0)
                    {
                        var ob = decoder.GetOutputBuffer(o)!;
                        ob.Position(info.Offset); ob.Limit(info.Offset + info.Size);
                        var bytes = new byte[info.Size];
                        ob.Get(bytes);
                        var samples = new short[bytes.Length / 2];
                        Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * 2);
                        if (sink is null)
                        {
                            var outChannels = job.Mono ? 1 : Math.Min(channels, 2);
                            sink = CreateSink(job, rate, outChannels);
                        }
                        var mixed = Mix(samples, channels, sink.Channels);
                        sink.Write(mixed, mixed.Length);
                        if (durationUs > 0 && info.PresentationTimeUs - lastReport > 2_000_000)
                        {
                            lastReport = info.PresentationTimeUs;
                            progress.Report(Math.Min(0.99, (double)info.PresentationTimeUs / durationUs));
                        }
                    }
                    decoder.ReleaseOutputBuffer(o, false);
                    if ((info.Flags & MediaCodecBufferFlags.EndOfStream) != 0) outDone = true;
                }
            }
            sink?.Finish();
            sink = null;
            progress.Report(1.0);
        }
        finally
        {
            try { sink?.Dispose(); } catch (Exception) { }
            try { decoder.Stop(); } catch (Exception) { }
            decoder.Release();
        }
    }

    private static IPcmSink CreateSink(TranscodeJob job, int rate, int channels) => job.Format switch
    {
        ConvertFormat.Mp3 => new Mp3Sink(job.OutputPath, rate, channels, job.BitrateKbps),
        ConvertFormat.Opus => new OpusSink(job, rate, channels),
        _ => new AacSink(job.OutputPath, rate, channels, job.BitrateKbps)
    };

    /// <summary>Interleaved samples with <paramref name="from"/> channels to <paramref name="to"/> channels (1 or 2).</summary>
    internal static short[] Mix(short[] data, int from, int to)
    {
        if (from == to) return data;
        var frames = data.Length / Math.Max(1, from);
        var result = new short[frames * to];
        for (var i = 0; i < frames; i++)
        {
            if (to == 1)
            {
                var sum = 0;
                for (var c = 0; c < from; c++) sum += data[i * from + c];
                result[i] = (short)(sum / from);
            }
            else
            {
                result[i * 2] = data[i * from];
                result[i * 2 + 1] = from > 1 ? data[i * from + 1] : data[i * from];
            }
        }
        return result;
    }
}

internal interface IPcmSink : IDisposable
{
    int Channels { get; }
    void Write(short[] interleaved, int count);
    void Finish();
}

internal sealed class AacSink : IPcmSink
{
    private readonly MediaCodec _encoder;
    private readonly MediaMuxer _muxer;
    private readonly MediaCodec.BufferInfo _info = new();
    private readonly int _rate;
    private int _track = -1;
    private bool _muxing, _finished;
    private long _frames;
    public int Channels { get; }

    public AacSink(string path, int rate, int channels, int kbps)
    {
        _rate = rate; Channels = channels;
        var format = MediaFormat.CreateAudioFormat("audio/mp4a-latm", rate, channels);
        format.SetInteger(MediaFormat.KeyAacProfile, (int)MediaCodecProfileType.Aacobjectlc);
        format.SetInteger(MediaFormat.KeyBitRate, kbps * 1000);
        format.SetInteger(MediaFormat.KeyMaxInputSize, 65536);
        _encoder = MediaCodec.CreateEncoderByType("audio/mp4a-latm");
        _encoder.Configure(format, null, null, MediaCodecConfigFlags.Encode);
        _encoder.Start();
        _muxer = new MediaMuxer(path, MuxerOutputType.Mpeg4);
    }

    public void Write(short[] data, int count)
    {
        var bytes = new byte[count * 2];
        Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
        var offset = 0;
        while (offset < bytes.Length)
        {
            var idx = _encoder.DequeueInputBuffer(10_000);
            if (idx >= 0)
            {
                var buf = _encoder.GetInputBuffer(idx)!;
                buf.Clear();
                var n = Math.Min(buf.Capacity(), bytes.Length - offset);
                n -= n % (2 * Channels);
                if (n <= 0) n = Math.Min(buf.Capacity(), bytes.Length - offset);
                buf.Put(bytes, offset, n);
                var pts = _frames * 1_000_000L / _rate;
                _encoder.QueueInputBuffer(idx, 0, n, pts, MediaCodecBufferFlags.None);
                _frames += n / (2 * Channels);
                offset += n;
            }
            Drain(false);
        }
    }

    private void Drain(bool end)
    {
        while (true)
        {
            var o = _encoder.DequeueOutputBuffer(_info, end ? 10_000 : 0);
            if (o == (int)MediaCodecInfoState.TryAgainLater) { if (!end) return; continue; }
            if (o == (int)MediaCodecInfoState.OutputFormatChanged)
            {
                _track = _muxer.AddTrack(_encoder.OutputFormat); _muxer.Start(); _muxing = true; continue;
            }
            if (o < 0) continue;
            var buf = _encoder.GetOutputBuffer(o)!;
            if ((_info.Flags & MediaCodecBufferFlags.CodecConfig) != 0) _info.Size = 0;
            if (_info.Size > 0 && _muxing)
            {
                buf.Position(_info.Offset); buf.Limit(_info.Offset + _info.Size);
                _muxer.WriteSampleData(_track, buf, _info);
            }
            _encoder.ReleaseOutputBuffer(o, false);
            if ((_info.Flags & MediaCodecBufferFlags.EndOfStream) != 0) return;
        }
    }

    public void Finish()
    {
        var idx = -1;
        while (idx < 0) idx = _encoder.DequeueInputBuffer(10_000);
        _encoder.QueueInputBuffer(idx, 0, 0, _frames * 1_000_000L / _rate, MediaCodecBufferFlags.EndOfStream);
        Drain(true);
        _finished = true;
        if (_muxing) _muxer.Stop();
    }

    public void Dispose()
    {
        try { _encoder.Stop(); } catch (Exception) { }
        _encoder.Release();
        try { if (_muxing && !_finished) _muxer.Stop(); } catch (Exception) { }
        _muxer.Release();
    }
}

internal sealed class Mp3Sink : IPcmSink
{
    private readonly IntPtr _lame;
    private readonly FileStream _out;
    public int Channels { get; }

    public Mp3Sink(string path, int rate, int channels, int kbps)
    {
        Channels = channels;
        _lame = LameEncoder.lame_init();
        if (_lame == IntPtr.Zero) throw new IOException("The MP3 encoder could not start.");
        LameEncoder.lame_set_in_samplerate(_lame, rate);
        LameEncoder.lame_set_num_channels(_lame, channels);
        LameEncoder.lame_set_mode(_lame, channels == 1 ? 3 : 1);
        LameEncoder.lame_set_brate(_lame, kbps);
        LameEncoder.lame_set_quality(_lame, 5);
        LameEncoder.lame_set_write_id3tag_automatic(_lame, 0);
        if (LameEncoder.lame_init_params(_lame) < 0) throw new IOException("The MP3 encoder rejected these settings.");
        _out = File.Create(path);
    }

    public unsafe void Write(short[] data, int count)
    {
        var frames = count / Channels;
        var buffer = new byte[(int)(1.25 * frames + 7200)];
        fixed (short* pcm = data)
        fixed (byte* mp3 = buffer)
        {
            var written = Channels == 1
                ? LameEncoder.lame_encode_buffer(_lame, pcm, pcm, frames, mp3, buffer.Length)
                : LameEncoder.lame_encode_buffer_interleaved(_lame, pcm, frames, mp3, buffer.Length);
            if (written < 0) throw new IOException("MP3 encoding failed (" + written + ").");
            if (written > 0) _out.Write(buffer, 0, written);
        }
    }

    public unsafe void Finish()
    {
        var buffer = new byte[7200];
        fixed (byte* mp3 = buffer)
        {
            var written = LameEncoder.lame_encode_flush(_lame, mp3, buffer.Length);
            if (written > 0) _out.Write(buffer, 0, written);
        }
        _out.Flush();
    }

    public void Dispose() { try { LameEncoder.lame_close(_lame); } catch (Exception) { } _out.Dispose(); }
}

/// <summary>LAME, built by the CI workflow into libmp3lame.so (both ABIs).</summary>
internal static unsafe class LameEncoder
{
    private const string Lib = "mp3lame";
    private static bool? _available;
    public static bool IsAvailable()
    {
        if (_available is { } known) return known;
        try { _available = NativeLibrary.TryLoad("libmp3lame.so", out _); } catch (Exception) { _available = false; }
        return _available.Value;
    }

    [DllImport(Lib)] public static extern IntPtr lame_init();
    [DllImport(Lib)] public static extern int lame_set_in_samplerate(IntPtr gfp, int rate);
    [DllImport(Lib)] public static extern int lame_set_num_channels(IntPtr gfp, int channels);
    [DllImport(Lib)] public static extern int lame_set_mode(IntPtr gfp, int mode);
    [DllImport(Lib)] public static extern int lame_set_brate(IntPtr gfp, int brate);
    [DllImport(Lib)] public static extern int lame_set_quality(IntPtr gfp, int quality);
    [DllImport(Lib)] public static extern int lame_set_write_id3tag_automatic(IntPtr gfp, int value);
    [DllImport(Lib)] public static extern int lame_init_params(IntPtr gfp);
    [DllImport(Lib)] public static extern int lame_encode_buffer(IntPtr gfp, short* left, short* right, int nsamples, byte* mp3buf, int size);
    [DllImport(Lib)] public static extern int lame_encode_buffer_interleaved(IntPtr gfp, short* pcm, int nsamples, byte* mp3buf, int size);
    [DllImport(Lib)] public static extern int lame_encode_flush(IntPtr gfp, byte* mp3buf, int size);
    [DllImport(Lib)] public static extern int lame_close(IntPtr gfp);
}
