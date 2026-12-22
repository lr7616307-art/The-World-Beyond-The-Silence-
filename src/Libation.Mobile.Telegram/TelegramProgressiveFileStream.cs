using Libation.Mobile.Telegram.Tdlib;

namespace Libation.Mobile.Telegram;

/// <summary>
/// Read-only view over a TDLib file that is still downloading. Reads are limited to TDLib's
/// contiguous downloaded prefix; readers wait asynchronously when they reach its current end.
/// Seeking is supported, but a seek waits until the bytes before the target become contiguous.
/// </summary>
public sealed class TelegramProgressiveFileStream : Stream
{
    private readonly TelegramFileDownloadSession _session;
    private readonly FileStream _file;
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private long _position;
    private int _disposed;

    internal TelegramProgressiveFileStream(TelegramFileDownloadSession session, string path)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _file = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
    }

    public override bool CanRead => Volatile.Read(ref _disposed) == 0;
    public override bool CanSeek => Volatile.Read(ref _disposed) == 0;
    public override bool CanWrite => false;

    /// <summary>TDLib's declared file size, or zero while it is not yet known.</summary>
    public override long Length => _session.State.Size;

    public override long Position
    {
        get => Interlocked.Read(ref _position);
        set
        {
            ThrowIfDisposed();
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
            var length = Length;
            if (length > 0 && value > length) throw new ArgumentOutOfRangeException(nameof(value));
            Interlocked.Exchange(ref _position, value);
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if (buffer.Length == 0) return 0;

        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        var readToken = linkedCancellation.Token;
        await _readGate.WaitAsync(readToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                readToken.ThrowIfCancellationRequested();
                var state = _session.State;
                var position = Interlocked.Read(ref _position);

                if (state.Size > 0 && position >= state.Size) return 0;
                if (position >= state.DownloadedPrefixSize)
                {
                    if (state.IsDownloadingCompleted) return 0;
                    await _session.WaitForPrefixAsync(checked(position + 1), readToken).ConfigureAwait(false);
                    continue;
                }

                var available = state.DownloadedPrefixSize - position;
                var count = (int)Math.Min(buffer.Length, available);
                _file.Position = position;
                var read = await _file.ReadAsync(buffer[..count], readToken).ConfigureAwait(false);
                if (read <= 0)
                    throw new IOException("TDLib reported downloaded bytes that are not yet readable from its cache file.");

                Interlocked.Add(ref _position, read);
                return read;
            }
        }
        finally
        {
            _readGate.Release();
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        ThrowIfDisposed();
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(Interlocked.Read(ref _position) + offset),
            SeekOrigin.End when Length > 0 => checked(Length + offset),
            SeekOrigin.End => throw new NotSupportedException("The Telegram file size is not known yet."),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        Position = target;
        return target;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException("The progressive Telegram stream is read-only.");
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("The progressive Telegram stream is read-only.");

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _disposeCts.Cancel();
            _readGate.Wait();
            try
            {
                _file.Dispose();
                _session.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            finally
            {
                _readGate.Release();
                _disposeCts.Dispose();
            }
        }
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _disposeCts.Cancel();
            await _readGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await _file.DisposeAsync().ConfigureAwait(false);
                await _session.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _readGate.Release();
                _disposeCts.Dispose();
            }
        }
        GC.SuppressFinalize(this);
    }
}
