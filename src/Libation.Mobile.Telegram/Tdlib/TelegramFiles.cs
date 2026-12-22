using System.Text.Json;
using Libation.Mobile.Core;

namespace Libation.Mobile.Telegram.Tdlib;

/// <summary>Downloads one file through TDLib into its own cache and tells the caller where it is.</summary>
internal static class TelegramFiles
{
    /// <summary>
    /// Starts a Telegram download and returns as soon as TDLib has accepted the request.
    /// The returned session exposes the local path and contiguous downloaded prefix while the
    /// download is still active. Disposing the session detaches its observer; it does not cancel
    /// the TDLib download. Call CancelAsync when the user explicitly cancels the transfer.
    /// </summary>
    public static async Task<TelegramFileDownloadSession> StartProgressiveAsync(
        TelegramAccountService account, TdClient client, int fileId,
        IProgress<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(client);
        if (fileId <= 0) throw new ArgumentOutOfRangeException(nameof(fileId));

        var session = new TelegramFileDownloadSession(account, client, fileId, progress);
        account.RawUpdate += session.HandleUpdate;
        try
        {
            var file = await client.SendAsync(
                Td.Request("downloadFile",
                    ("file_id", fileId),
                    ("priority", 32),
                    ("offset", 0),
                    ("limit", 0),
                    ("synchronous", false)),
                cancellationToken);
            session.Apply(file);
            return session;
        }
        catch
        {
            account.RawUpdate -= session.HandleUpdate;
            await session.DisposeAsync();
            throw;
        }
    }

    /// <summary>Returns the local path of the finished file, or null when Telegram cannot provide it.</summary>
    public static async Task<string?> DownloadAsync(
        TelegramAccountService account, TdClient client, int fileId,
        IProgress<long>? progress, CancellationToken cancellationToken)
    {
        await using var session = await StartProgressiveAsync(account, client, fileId, progress, cancellationToken);
        try
        {
            await session.WaitForCompletionAsync(cancellationToken);
            return session.State.LocalPath;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            try { await session.CancelAsync(CancellationToken.None); } catch (Exception) { }
            throw;
        }
    }

    /// <summary>
    /// Copies TDLib's contiguous downloaded prefix into the caller's persistent staging file
    /// while the Telegram transfer is still running. On cancellation, the caller's partial file
    /// is flushed and retained; TDLib's own cache is left intact for a subsequent retry.
    /// </summary>
    public static async Task DownloadToStreamAsync(
        TelegramAccountService account, TdClient client, int fileId,
        Stream destination, long resumeFrom, IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("The destination stream must be writable.", nameof(destination));
        if (resumeFrom < 0) throw new ArgumentOutOfRangeException(nameof(resumeFrom));

        await using var session = await StartProgressiveAsync(
            account, client, fileId, progress: null, cancellationToken);
        try
        {
            var path = await session.WaitForPathAsync(cancellationToken);
            await using (var input = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[256 * 1024];
                var copied = resumeFrom;
                progress?.Report(copied);

                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var state = session.State;
                    var available = state.DownloadedPrefixSize;

                    if (available > copied)
                    {
                        input.Seek(copied, SeekOrigin.Begin);
                        var remaining = available - copied;
                        while (remaining > 0)
                        {
                            var requested = (int)Math.Min(buffer.Length, remaining);
                            var read = await input.ReadAsync(buffer.AsMemory(0, requested), cancellationToken)
                                .ConfigureAwait(false);
                            if (read == 0)
                                throw new IOException("TDLib reported downloaded bytes that are not yet readable from its cache.");
                            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                                .ConfigureAwait(false);
                            copied += read;
                            remaining -= read;
                            progress?.Report(copied);
                        }
                        continue;
                    }

                    if (state.IsDownloadingCompleted)
                    {
                        var expected = state.Size > 0 ? state.Size : input.Length;
                        if (copied != expected)
                            throw new EndOfStreamException("Telegram completed the file before the staging copy reached its full size.");
                        break;
                    }

                    await session.WaitForPrefixAsync(checked(copied + 1), cancellationToken)
                        .ConfigureAwait(false);
                }

                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            // The staging file now owns the complete verified bytes. Release TDLib's duplicate cache copy.
            try
            {
                await client.SendAsync(
                    Td.Request("deleteFile", ("file_id", fileId)),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception) { /* A stale TDLib cache entry is safe; never discard the completed staging file. */ }
        }
        catch
        {
            // Flush the contiguous bytes already copied before stopping the network transfer.
            try { await destination.FlushAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { /* Preserve the original transfer/cancellation error. */ }
            try { await session.CancelAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { /* TDLib may already have completed or stopped. */ }
            throw;
        }
    }
}

/// <summary>
/// A live view of one TDLib file. DownloadedPrefixSize is the contiguous prefix that can safely
/// be read from byte zero; DownloadedSize alone may include non-contiguous ranges and must not be
/// used as a readable-prefix guarantee.
/// </summary>
internal readonly record struct TelegramFileDownloadState(
    int FileId,
    string? LocalPath,
    long Size,
    long DownloadedSize,
    long DownloadedPrefixSize,
    bool IsDownloadingActive,
    bool IsDownloadingCompleted,
    bool CanBeDownloaded);

/// <summary>
/// Observes TDLib updates for a file and lets progressive consumers wait for a readable prefix
/// without treating a partial file as a completed download.
/// </summary>
internal sealed class TelegramFileDownloadSession : IAsyncDisposable
{
    private readonly TelegramAccountService _account;
    private readonly TdClient _client;
    private readonly int _fileId;
    private readonly IProgress<long>? _progress;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _changed = new(0, 1);
    private readonly TaskCompletionSource<string> _path =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _completed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<Exception> _failed =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TelegramFileDownloadState _state;
    private int _disposed;

    internal TelegramFileDownloadSession(
        TelegramAccountService account, TdClient client, int fileId, IProgress<long>? progress)
    {
        _account = account;
        _client = client;
        _fileId = fileId;
        _progress = progress;
        _state = new TelegramFileDownloadState(fileId, null, 0, 0, 0, false, false, true);
    }

    /// <summary>Raised on TDLib's receive thread. UI subscribers must marshal to their UI thread.</summary>
    public event Action<TelegramFileDownloadState>? ProgressChanged;

    public TelegramFileDownloadState State
    {
        get { lock (_gate) return _state; }
    }

    internal void HandleUpdate(JsonElement update)
    {
        if (Td.Type(update) != "updateFile") return;
        Apply(Td.Get(update, "file"));
    }

    internal void Apply(JsonElement file)
    {
        if (Td.Int(file, "id") != _fileId) return;

        var local = Td.Get(file, "local");
        var state = new TelegramFileDownloadState(
            _fileId,
            NullIfEmpty(Td.Str(local, "path")),
            Td.Long(file, "size"),
            Td.Long(local, "downloaded_size"),
            Td.Long(local, "downloaded_prefix_size"),
            Td.Bool(local, "is_downloading_active"),
            Td.Bool(local, "is_downloading_completed"),
            Td.Bool(local, "can_be_downloaded"));

        lock (_gate) _state = state;

        _progress?.Report(state.DownloadedSize);
        if (state.LocalPath is { } path) _path.TrySetResult(path);

        if (state.IsDownloadingCompleted)
        {
            if (state.LocalPath is null)
                _failed.TrySetResult(new InvalidOperationException("Telegram completed the download without a local file path."));
            else
                _completed.TrySetResult(true);
        }
        else if (!state.IsDownloadingActive && !state.CanBeDownloaded && state.DownloadedSize == 0)
        {
            _failed.TrySetResult(new InvalidOperationException("Telegram cannot make this file available for download."));
        }

        SignalChanged();
        try { ProgressChanged?.Invoke(state); } catch (Exception) { }
    }

    /// <summary>Waits until TDLib exposes the local file path, which may happen before completion.</summary>
    public async Task<string> WaitForPathAsync(CancellationToken cancellationToken = default)
    {
        var winner = await Task.WhenAny(_path.Task, _failed.Task).WaitAsync(cancellationToken);
        if (winner == _failed.Task) throw await _failed.Task;
        return await _path.Task;
    }

    /// <summary>
    /// Waits until every byte in [0, minimumBytes) is present. This is a contiguous-prefix
    /// guarantee suitable for sequential progressive reads, not arbitrary seeking.
    /// </summary>
    public async Task WaitForPrefixAsync(long minimumBytes, CancellationToken cancellationToken = default)
    {
        if (minimumBytes < 0) throw new ArgumentOutOfRangeException(nameof(minimumBytes));

        while (true)
        {
            var state = State;
            if (state.DownloadedPrefixSize >= minimumBytes) return;
            if (_failed.Task.IsCompleted) throw await _failed.Task;
            if (state.IsDownloadingCompleted)
                throw new EndOfStreamException("The completed Telegram file is shorter than the requested byte range.");

            await _changed.WaitAsync(cancellationToken);
        }
    }

    /// <summary>Waits until a sequential reader can safely read the requested byte range.</summary>
    public Task WaitForRangeAsync(long offset, long length, CancellationToken cancellationToken = default)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        return WaitForPrefixAsync(checked(offset + length), cancellationToken);
    }

    /// <summary>Waits for full-file completion. A partial path is not considered completion.</summary>
    public async Task WaitForCompletionAsync(CancellationToken cancellationToken = default)
    {
        var winner = await Task.WhenAny(_completed.Task, _failed.Task).WaitAsync(cancellationToken);
        if (winner == _failed.Task) throw await _failed.Task;
        await _completed.Task;
    }

    /// <summary>Stops the TDLib transfer. Disposing the session alone deliberately does not.</summary>
    public async Task CancelAsync(CancellationToken cancellationToken = default)
    {
        await _client.SendAsync(
            Td.Request("cancelDownloadFile", ("file_id", _fileId), ("only_if_pending", false)),
            cancellationToken);

        // A cancelled transfer will no longer grow its readable prefix. Wake every
        // progressive reader instead of leaving it blocked forever on a missing range.
        _failed.TrySetResult(new OperationCanceledException("The Telegram file download was cancelled."));
        SignalChanged();
    }

    private void SignalChanged()
    {
        try { if (_changed.CurrentCount == 0) _changed.Release(); }
        catch (ObjectDisposedException) { }
        catch (SemaphoreFullException) { }
    }

    private static string? NullIfEmpty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return ValueTask.CompletedTask;

        _account.RawUpdate -= HandleUpdate;

        // Do not dispose the semaphore: a waiter may already be between checking
        // State and awaiting it. Completing the terminal signal safely releases it.
        _failed.TrySetResult(new ObjectDisposedException(
            nameof(TelegramFileDownloadSession),
            "The progressive download session was disposed."));
        SignalChanged();
        return ValueTask.CompletedTask;
    }
}
