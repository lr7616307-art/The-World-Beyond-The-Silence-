using Android.Media;

namespace Libation.Mobile.Android;

/// <summary>
/// Media3-facing adapter for the TDLib progressive stream. ExoPlayer calls ReadAt on
/// its loader thread; waiting for the next contiguous TDLib prefix therefore never blocks
/// the Android UI thread.
/// </summary>
internal sealed class TelegramProgressiveMediaDataSource : MediaDataSource
{
    private readonly Stream _stream;
    private readonly object _gate = new();
    private int _closed;

    public TelegramProgressiveMediaDataSource(Stream stream)
        => _stream = stream ?? throw new ArgumentNullException(nameof(stream));

    public override long Size
    {
        get
        {
            ThrowIfClosed();
            try { return _stream.Length; }
            catch (NotSupportedException) { return -1; }
        }
    }

    public override int ReadAt(long position, byte[] buffer, int offset, int size)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (position < 0 || offset < 0 || size < 0 || offset > buffer.Length - size)
            throw new ArgumentOutOfRangeException(nameof(position));
        ThrowIfClosed();
        if (size == 0) return 0;

        lock (_gate)
        {
            ThrowIfClosed();
            _stream.Seek(position, SeekOrigin.Begin);
            return _stream.Read(buffer, offset, size);
        }
    }

    public override void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;
        // Do not wait for the read lock here: ReadAt may be waiting for TDLib's next
        // contiguous prefix. Disposing the stream cancels that pending read and lets it exit.
        _stream.Dispose();
    }

    private void ThrowIfClosed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
    }
}
