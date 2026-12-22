using System.Net;
using System.Net.Http.Headers;

namespace Libation.Mobile.Core;

/// <summary>
/// Downloads one large HTTPS file as a few parallel byte ranges written at their own offsets.
/// It is only used after <see cref="ProbeAsync"/> has seen a correct HTTP 206; otherwise the ordinary
/// single stream is kept. After any failure or cancellation the partial file is cut back to the part
/// that has no gaps, so the ordinary resume logic can continue from it safely.
/// </summary>
public static class SegmentedHttpDownload
{
    public const long DefaultMinimumBytes = 24L * 1024 * 1024;
    public static readonly TimeSpan HeaderTimeout = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan StallTimeout = TimeSpan.FromMinutes(5);
    private const int ReadBuffer = 128 * 1024;
    private const int Attempts = 4;

    public static string MarkerPath(string partialPath) => partialPath + ".progress";

    /// <summary>More connections are not always faster, so the count stays small.</summary>
    public static int SegmentCount(long remaining) => remaining >= 256L * 1024 * 1024 ? 4 : remaining >= 96L * 1024 * 1024 ? 3 : 2;

    /// <summary>Contiguous, non-overlapping inclusive ranges that cover [start, total) exactly once.</summary>
    public static IReadOnlyList<(long From, long To)> Split(long start, long total, int count)
    {
        var ranges = new List<(long, long)>();
        if (total <= start || count <= 0) return ranges;
        var size = (total - start + count - 1) / count;
        for (var from = start; from < total;)
        {
            var to = Math.Min(from + size, total) - 1;
            ranges.Add((from, to));
            from = to + 1;
        }
        return ranges;
    }

    private static HttpRequestMessage RangeRequest(Uri uri, IReadOnlyDictionary<string, string>? headers, long from, long to)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (headers is not null)
            foreach (var header in headers)
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        request.Headers.Range = new RangeHeaderValue(from, to);
        return request;
    }

    private static bool MatchesValidator(HttpResponseMessage response, string? strongETag, DateTimeOffset? lastModified)
    {
        if (!string.IsNullOrWhiteSpace(strongETag))
            return string.Equals(response.Headers.ETag?.ToString(), strongETag, StringComparison.Ordinal);
        return lastModified is { } modified && response.Content.Headers.LastModified == modified;
    }

    /// <summary>The resource size, only if the server proves range support and the validator matches.</summary>
    public static async Task<long?> ProbeAsync(HttpClient client, Uri uri, IReadOnlyDictionary<string, string>? headers,
        long at, CancellationToken token, string? strongETag = null, DateTimeOffset? lastModified = null)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(HeaderTimeout);
            using var request = RangeRequest(uri, headers, at, at);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.PartialContent) return null;
            if (response.RequestMessage?.RequestUri is { } final && final.Scheme != Uri.UriSchemeHttps) return null;
            if (!MatchesValidator(response, strongETag, lastModified)) return null;
            var range = response.Content.Headers.ContentRange;
            if (range is { From: { } from, To: { } to, Length: { } length } && from == at && to == at && length > at)
                return length;
            return null;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            return null;
        }
    }

    public static async Task RunAsync(
        HttpClient client,
        Uri uri,
        IReadOnlyDictionary<string, string>? headers,
        string partialPath,
        long start,
        long total,
        IProgress<AudioDownloadProgress>? progress,
        CancellationToken token,
        string? strongETag = null,
        DateTimeOffset? lastModified = null)
    {
        var ranges = Split(start, total, SegmentCount(total - start));
        var done = new long[ranges.Count];
        using var handle = File.OpenHandle(partialPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, FileOptions.Asynchronous);
        RandomAccess.SetLength(handle, total);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);

        long Contiguous()
        {
            var sum = start;
            for (var i = 0; i < ranges.Count; i++)
            {
                var length = ranges[i].To - ranges[i].From + 1;
                var written = Math.Min(Interlocked.Read(ref done[i]), length);
                sum += written;
                if (written < length) break;
            }
            return sum;
        }
        long Written() { long sum = start; for (var i = 0; i < done.Length; i++) sum += Interlocked.Read(ref done[i]); return sum; }

        var tasks = new List<Task>();
        for (var i = 0; i < ranges.Count; i++)
        {
            var index = i;
            tasks.Add(Task.Run(() => RunSegmentAsync(client, uri, headers, handle, ranges[index].From,
                ranges[index].To, done, index, stop.Token, strongETag, lastModified), stop.Token));
        }
        var all = Task.WhenAll(tasks);
        var marker = MarkerPath(partialPath);
        Exception? failure = null;
        try
        {
            while (!all.IsCompleted)
            {
                await Task.WhenAny(all, Task.Delay(500, token)).ConfigureAwait(false);
                // The marker is written first: if the app dies now, a later resume still trusts only the gap-free part.
                try { File.WriteAllText(marker, Contiguous().ToString()); } catch (IOException) { }
                progress?.Report(new AudioDownloadProgress(Written(), total));
            }
            await all.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
            stop.Cancel();
            try { await all.ConfigureAwait(false); } catch (Exception) { /* already captured */ }
        }

        if (failure is null && Written() == total)
        {
            try { File.Delete(marker); } catch (IOException) { }
            progress?.Report(new AudioDownloadProgress(total, total));
            return;
        }

        RandomAccess.SetLength(handle, Contiguous());
        try { File.Delete(marker); } catch (IOException) { }
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        throw new InvalidDataException("The parallel download did not receive every byte. Partial data has been retained for resume.");
    }

    private static async Task RunSegmentAsync(
        HttpClient client, Uri uri, IReadOnlyDictionary<string, string>? headers, Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        long from, long to, long[] done, int index, CancellationToken token,
        string? strongETag, DateTimeOffset? lastModified)
    {
        var length = to - from + 1;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var already = Interlocked.Read(ref done[index]);
                if (already >= length) return;
                using var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                headerTimeout.CancelAfter(HeaderTimeout);
                using var request = RangeRequest(uri, headers, from + already, to);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.PartialContent)
                    throw new HttpRequestException($"Unexpected HTTP {(int)response.StatusCode} for a range request.", null, response.StatusCode);
                var range = response.Content.Headers.ContentRange;
                if (range?.From != from + already || range?.To != to ||
                    !MatchesValidator(response, strongETag, lastModified))
                    throw new InvalidDataException("The server returned a different resource or the wrong part of the file.");
                await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var buffer = new byte[ReadBuffer];
                while (true)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                    idle.CancelAfter(StallTimeout);
                    int read;
                    try { read = await input.ReadAsync(buffer.AsMemory(), idle.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new IOException("The download stalled."); }
                    if (read == 0) break;
                    var written = Interlocked.Read(ref done[index]);
                    if (written + read > length) throw new InvalidDataException("The server sent more data than requested.");
                    await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), from + written, token).ConfigureAwait(false);
                    Interlocked.Add(ref done[index], read);
                }
                if (Interlocked.Read(ref done[index]) != length)
                    throw new IOException("The connection closed before the end of this part.");
                return;
            }
            catch (Exception) when (!token.IsCancellationRequested && attempt < Attempts)
            {
                await Task.Delay(TimeSpan.FromSeconds(1 << attempt), token).ConfigureAwait(false);
            }
        }
    }
}
