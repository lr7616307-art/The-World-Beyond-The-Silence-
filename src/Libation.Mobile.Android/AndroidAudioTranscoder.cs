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

    private static MediaExtractor OpenExtractor(string path)
    {
        var extractor = new MediaExtractor();
        try
        {
            if (AudioPath.IsReference(path))
                extractor.SetDataSource(global::Android.App.Application.Context, global::Android.Net.Uri.Parse(path)!, null);
            else
                extractor.SetDataSource(path);
            return extractor;
        }
        catch (Exception) { extractor.Dispose(); throw; }
    }

    private static int FindAudioTrack(MediaExtractor extractor)
    {
        for (var i = 0; i < extractor.TrackCount; i++)
            if (extractor.GetTrackFormat(i).GetString(MediaFormat.KeyMime)?.StartsWith("audio/", StringComparison.Ordinal) == true) return i;
        return -1;
    }

    /// <summary>Cuts the book into parts (at chapter starts when it has chapters) that are converted side by side.</summary>
    private static List<(long StartUs, long EndUs)> PlanRanges(TranscodeJob job, long durationUs)
    {
        const long OpenEnd = long.MaxValue / 4;
        if (durationUs <= 0 || job.Format == ConvertFormat.Opus) return new() { (0, OpenEnd) };
        var minutes = durationUs / 60_000_000d;
        var parts = (int)Math.Clamp(Math.Ceiling(minutes / 12d), 1, 40);
        if (parts <= 1) return new() { (0, OpenEnd) };
        var starts = job.Tags.Chapters.Where(c => !c.IsSection).Select(c => c.StartPositionMilliseconds * 1000L)
            .Where(u => u > 0 && u < durationUs).OrderBy(u => u).ToList();
        var cuts = new List<long> { 0 };
        for (var i = 1; i < parts; i++)
        {
            var ideal = durationUs * i / parts;
            var snapped = ideal;
            if (starts.Count > 0)
            {
                var nearest = starts.OrderBy(u => Math.Abs(u - ideal)).First();
                if (Math.Abs(nearest - ideal) < durationUs / parts / 2) snapped = nearest;
            }
            if (snapped > cuts[^1]) cuts.Add(snapped);
        }
        var ranges = new List<(long, long)>();
        for (var i = 0; i < cuts.Count; i++) ranges.Add((cuts[i], i + 1 < cuts.Count ? cuts[i + 1] : OpenEnd));
        return ranges;
    }

    private static void Run(TranscodeJob job, IProgress<double> progress, CancellationToken ct)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long durationUs;
        using (var probe = OpenExtractor(job.SourcePath))
        {
            var t = FindAudioTrack(probe);
            if (t < 0) throw new IOException("No audio track was found in this file.");
            var f = probe.GetTrackFormat(t);
            durationUs = f.ContainsKey(MediaFormat.KeyDuration) ? f.GetLong(MediaFormat.KeyDuration) : 0L;
        }
        var ranges = PlanRanges(job, durationUs);
        var workers = job.Format == ConvertFormat.Opus ? 1 : Math.Clamp(Environment.ProcessorCount, 2, 4);
        DiagnosticLog.Write($"convert: start {job.Format} {job.BitrateKbps}k, {durationUs / 60_000_000d:0.0} min of audio, {ranges.Count} part(s), {workers} worker(s)");

        if (ranges.Count == 1)
        {
            ConvertRange(job, ranges[0].StartUs, ranges[0].EndUs, durationUs, progress.Report, ct);
            progress.Report(1.0);
            DiagnosticLog.Write($"convert: encoded in {clock.Elapsed.TotalSeconds:0}s");
            return;
        }

        var temp = Path.Combine(Path.GetDirectoryName(job.OutputPath)!, ".parts-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var ext = job.Format == ConvertFormat.Mp3 ? ".mp3" : ".m4a";
            var files = new string[ranges.Count];
            var fractions = new double[ranges.Count];
            long lastReport = 0;
            void Report()
            {
                double sum; lock (fractions) sum = fractions.Sum();
                var now = Environment.TickCount64;
                if (now - lastReport < 1500) return;
                lastReport = now;
                progress.Report(Math.Min(0.97, sum / ranges.Count));
            }
            try
            {
                Parallel.For(0, ranges.Count, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct }, i =>
                {
                    files[i] = Path.Combine(temp, $"part{i:000}{ext}");
                    var part = job with { OutputPath = files[i] };
                    ConvertRange(part, ranges[i].StartUs, ranges[i].EndUs, ranges[i].EndUs == long.MaxValue / 4 ? durationUs : ranges[i].EndUs,
                        f => { lock (fractions) fractions[i] = f; Report(); }, ct);
                    lock (fractions) fractions[i] = 1;
                });
            }
            catch (AggregateException ae) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ae.Flatten().InnerExceptions[0]).Throw(); }
            DiagnosticLog.Write($"convert: parts encoded in {clock.Elapsed.TotalSeconds:0}s, joining");
            var existing = files.Where(File.Exists).ToList();
            if (job.Format == ConvertFormat.Mp3) JoinMp3(existing, job.OutputPath);
            else JoinAac(existing, job.OutputPath);
            progress.Report(1.0);
            DiagnosticLog.Write($"convert: finished in {clock.Elapsed.TotalSeconds:0}s ({durationUs / 1_000_000d / Math.Max(1, clock.Elapsed.TotalSeconds):0}x real time)");
        }
        finally { try { Directory.Delete(temp, true); } catch (Exception) { } }
    }

    private static void JoinMp3(List<string> parts, string output)
    {
        using var o = File.Create(output);
        foreach (var p in parts) { using var i = File.OpenRead(p); i.CopyTo(o); }
    }

    /// <summary>Copies the already encoded AAC frames of every part, in order, into one MP4 file (no re-encoding).</summary>
    private static void JoinAac(List<string> parts, string output)
    {
        MediaMuxer? muxer = null; var track = -1; long offsetUs = 0;
        try
        {
            foreach (var part in parts)
            {
                using var ex = new MediaExtractor();
                ex.SetDataSource(part);
                var t = FindAudioTrack(ex);
                if (t < 0) continue;
                ex.SelectTrack(t);
                var format = ex.GetTrackFormat(t);
                if (muxer is null)
                {
                    muxer = new MediaMuxer(output, MuxerOutputType.Mpeg4);
                    track = muxer.AddTrack(format);
                    muxer.Start();
                }
                var rate = format.GetInteger(MediaFormat.KeySampleRate);
                var buf = Java.Nio.ByteBuffer.AllocateDirect(256 * 1024)!;
                var info = new MediaCodec.BufferInfo();
                long last = 0;
                while (true)
                {
                    buf.Clear();
                    var n = ex.ReadSampleData(buf, 0);
                    if (n < 0) break;
                    last = ex.SampleTime;
                    info.Set(0, n, last + offsetUs, MediaCodecBufferFlags.KeyFrame);
                    muxer.WriteSampleData(track, buf, info);
                    ex.Advance();
                }
                offsetUs += last + 1024L * 1_000_000L / rate;
            }
            muxer?.Stop();
        }
        finally { try { muxer?.Release(); } catch (Exception) { } }
    }

    /// <summary>Decodes [startUs, endUs) of the source and encodes it into <paramref name="job"/>.OutputPath.</summary>
    private static void ConvertRange(TranscodeJob job, long startUs, long endUs, long totalUs, Action<double> report, CancellationToken ct)
    {
        using var extractor = OpenExtractor(job.SourcePath);
        var trackIndex = FindAudioTrack(extractor);
        if (trackIndex < 0) throw new IOException("No audio track was found in this file.");
        var format = extractor.GetTrackFormat(trackIndex);
        extractor.SelectTrack(trackIndex);
        if (startUs > 0) extractor.SeekTo(startUs, MediaExtractorSeekTo.PreviousSync);
        var mime = format.GetString(MediaFormat.KeyMime)!;
        var spanUs = Math.Max(1, (endUs >= long.MaxValue / 4 ? totalUs : endUs) - startUs);
        var decoder = MediaCodec.CreateDecoderByType(mime);
        IPcmSink? sink = null;
        try
        {
            decoder.Configure(format, null, null, MediaCodecConfigFlags.None);
            decoder.Start();
            var info = new MediaCodec.BufferInfo();
            bool inDone = false, outDone = false;
            int rate = format.GetInteger(MediaFormat.KeySampleRate), channels = format.GetInteger(MediaFormat.KeyChannelCount);
            long lastReport = 0;
            byte[] bytes = new byte[64 * 1024];
            while (!outDone)
            {
                ct.ThrowIfCancellationRequested();
                var fed = false;
                if (!inDone)
                {
                    var idx = decoder.DequeueInputBuffer(0);
                    if (idx >= 0)
                    {
                        var buf = decoder.GetInputBuffer(idx)!;
                        var n = extractor.ReadSampleData(buf, 0);
                        if (n < 0 || extractor.SampleTime >= endUs) { decoder.QueueInputBuffer(idx, 0, 0, 0, MediaCodecBufferFlags.EndOfStream); inDone = true; }
                        else { decoder.QueueInputBuffer(idx, 0, n, extractor.SampleTime, MediaCodecBufferFlags.None); extractor.Advance(); }
                        fed = true;
                    }
                }
                var o = decoder.DequeueOutputBuffer(info, fed ? 0 : 4_000);
                if (o == (int)MediaCodecInfoState.OutputFormatChanged)
                {
                    var of = decoder.OutputFormat;
                    rate = of.GetInteger(MediaFormat.KeySampleRate); channels = of.GetInteger(MediaFormat.KeyChannelCount);
                }
                else if (o >= 0)
                {
                    if (info.Size > 0)
                    {
                        var frames = info.Size / (2 * Math.Max(1, channels));
                        var bufStart = info.PresentationTimeUs;
                        var bufEnd = bufStart + frames * 1_000_000L / rate;
                        if (bufStart >= endUs) outDone = true;
                        else if (bufEnd > startUs)
                        {
                            var skip = bufStart < startUs ? (int)((startUs - bufStart) * rate / 1_000_000L) : 0;
                            var keep = bufEnd > endUs ? frames - (int)((bufEnd - endUs) * rate / 1_000_000L) : frames;
                            keep = Math.Min(keep, frames);
                            if (keep > skip)
                            {
                                var ob = decoder.GetOutputBuffer(o)!;
                                ob.Position(info.Offset); ob.Limit(info.Offset + info.Size);
                                if (bytes.Length < info.Size) bytes = new byte[info.Size];
                                ob.Get(bytes, 0, info.Size);
                                var all = new short[frames * channels];
                                Buffer.BlockCopy(bytes, 0, all, 0, all.Length * 2);
                                var samples = skip == 0 && keep == frames ? all : all.AsSpan(skip * channels, (keep - skip) * channels).ToArray();
                                sink ??= CreateSink(job, rate, job.Mono ? 1 : Math.Min(channels, 2));
                                var mixed = Mix(samples, channels, sink.Channels);
                                sink.Write(mixed, mixed.Length);
                            }
                            if (bufEnd >= endUs) outDone = true;
                        }
                        if (bufStart - startUs > lastReport + 3_000_000) { lastReport = bufStart - startUs; report(Math.Min(0.99, (double)(bufStart - startUs) / spanUs)); }
                    }
                    decoder.ReleaseOutputBuffer(o, false);
                    if ((info.Flags & MediaCodecBufferFlags.EndOfStream) != 0) outDone = true;
                }
            }
            sink?.Finish();
        }
        finally
        {
            // The output file must be closed before anything else reads it.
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
            var idx = _encoder.DequeueInputBuffer(5_000);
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
