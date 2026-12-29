using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Libation.Mobile.Core.Conversion;

namespace Libation.Mobile.Android;

internal sealed class WavSink : IPcmSink
{
    private readonly WavFile _file;
    public int Channels { get; }
    public WavSink(string path, int rate, int channels) { Channels = channels; _file = new WavFile(path, rate, channels); }
    public void Write(short[] interleaved, int count) => _file.Write(interleaved, count);
    public void Finish() => _file.Finish();
    public void Dispose() => _file.Dispose();
}

/// <summary>FLAC through libFLAC, built by the CI workflow into libFLAC.so (both ABIs).</summary>
internal sealed unsafe class FlacSink : IPcmSink
{
    private const string Lib = "FLAC";
    private static bool? _available;
    private IntPtr _encoder;
    private int[] _wide = new int[32 * 1024];
    public int Channels { get; }

    public static bool IsAvailable()
    {
        if (_available is { } known) return known;
        try { _available = NativeLibrary.TryLoad("libFLAC.so", out _); } catch (Exception) { _available = false; }
        return _available.Value;
    }

    public FlacSink(string path, int rate, int channels)
    {
        Channels = channels;
        _encoder = FLAC__stream_encoder_new();
        if (_encoder == IntPtr.Zero) throw new IOException("The FLAC encoder could not start.");
        FLAC__stream_encoder_set_channels(_encoder, (uint)channels);
        FLAC__stream_encoder_set_bits_per_sample(_encoder, 16);
        FLAC__stream_encoder_set_sample_rate(_encoder, (uint)rate);
        FLAC__stream_encoder_set_compression_level(_encoder, 4);
        int status;
        fixed (byte* name = System.Text.Encoding.UTF8.GetBytes(path + "\0"))
            status = FLAC__stream_encoder_init_file(_encoder, name, IntPtr.Zero, IntPtr.Zero);
        if (status != 0) { Dispose(); throw new IOException("The FLAC encoder rejected these settings (" + status + ")."); }
    }

    public void Write(short[] interleaved, int count)
    {
        if (_wide.Length < count) _wide = new int[count];
        for (var i = 0; i < count; i++) _wide[i] = interleaved[i];
        fixed (int* samples = _wide)
            if (FLAC__stream_encoder_process_interleaved(_encoder, samples, (uint)(count / Channels)) == 0)
                throw new IOException("FLAC encoding failed.");
    }

    public void Finish()
    {
        if (FLAC__stream_encoder_finish(_encoder) == 0) throw new IOException("The FLAC file could not be completed.");
    }

    public void Dispose()
    {
        if (_encoder == IntPtr.Zero) return;
        FLAC__stream_encoder_delete(_encoder);
        _encoder = IntPtr.Zero;
    }

    [DllImport(Lib)] private static extern IntPtr FLAC__stream_encoder_new();
    [DllImport(Lib)] private static extern int FLAC__stream_encoder_set_channels(IntPtr e, uint value);
    [DllImport(Lib)] private static extern int FLAC__stream_encoder_set_bits_per_sample(IntPtr e, uint value);
    [DllImport(Lib)] private static extern int FLAC__stream_encoder_set_sample_rate(IntPtr e, uint value);
    [DllImport(Lib)] private static extern int FLAC__stream_encoder_set_compression_level(IntPtr e, uint value);
    [DllImport(Lib)] private static extern int FLAC__stream_encoder_init_file(IntPtr e, byte* filename, IntPtr progress, IntPtr clientData);
    [DllImport(Lib)] private static extern int FLAC__stream_encoder_process_interleaved(IntPtr e, int* buffer, uint samples);
    [DllImport(Lib)] private static extern int FLAC__stream_encoder_finish(IntPtr e);
    [DllImport(Lib)] private static extern void FLAC__stream_encoder_delete(IntPtr e);
}

/// <summary>Runs the encoder on its own thread so decoding and encoding happen at the same time.</summary>
internal sealed class PipelinedSink : IPcmSink
{
    private readonly IPcmSink _inner;
    private readonly BlockingCollection<(short[] Data, int Count)> _queue = new(8);
    private readonly Thread _worker;
    private volatile Exception? _error;
    public int Channels => _inner.Channels;

    public PipelinedSink(IPcmSink inner)
    {
        _inner = inner;
        _worker = new Thread(() =>
        {
            foreach (var (data, count) in _queue.GetConsumingEnumerable())
            {
                // After a failure the queue is still emptied, so the decoder never blocks on it.
                try { if (_error is null) _inner.Write(data, count); }
                catch (Exception ex) { _error = ex; }
                finally { ArrayPool<short>.Shared.Return(data); }
            }
        }) { IsBackground = true, Name = "convert-encoder" };
        _worker.Start();
    }

    public void Write(short[] interleaved, int count)
    {
        ThrowIfFailed();
        var copy = ArrayPool<short>.Shared.Rent(count);
        Array.Copy(interleaved, copy, count);
        _queue.Add((copy, count));
    }

    public void Finish()
    {
        Drain();
        ThrowIfFailed();
        _inner.Finish();
    }

    private void Drain()
    {
        if (!_queue.IsAddingCompleted) _queue.CompleteAdding();
        _worker.Join();
    }

    private void ThrowIfFailed()
    {
        if (_error is { } error) throw new IOException(error.Message, error);
    }

    public void Dispose()
    {
        Drain();
        _queue.Dispose();
        _inner.Dispose();
    }
}
