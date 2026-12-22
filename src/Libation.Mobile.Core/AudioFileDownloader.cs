using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Libation.Mobile.Core;

/// <summary>
/// Streams an authorized HTTPS media object to app-private storage. A stable .part
/// file and validator metadata are retained across interruption. Resume is allowed
/// only when the provider proves that the saved bytes still belong to the same resource.
/// </summary>
public sealed class AudioFileDownloader
{
    private sealed record PartialDownloadMetadata(
        string ResourceKey,
        string? StrongETag,
        DateTimeOffset? LastModified,
        long? TotalBytes);

    private readonly HttpClient _httpClient;
    private readonly long _maximumBytes;
    private readonly long _segmentedMinimumBytes;

    public AudioFileDownloader(HttpClient httpClient, long maximumBytes = 4L * 1024 * 1024 * 1024,
        long segmentedMinimumBytes = SegmentedHttpDownload.DefaultMinimumBytes)
    {
        _segmentedMinimumBytes = segmentedMinimumBytes;
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        if (maximumBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        _maximumBytes = maximumBytes;
    }

    private static string MetadataPath(string partialPath) => partialPath + ".meta.json";
    private static string ResourceKey(Uri uri) => uri.GetLeftPart(UriPartial.Path);

    private static PartialDownloadMetadata? ReadMetadata(string path)
    {
        try { return JsonSerializer.Deserialize<PartialDownloadMetadata>(File.ReadAllText(path)); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private static void WriteMetadata(string path, PartialDownloadMetadata metadata)
    {
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(metadata));
        File.Move(temporary, path, overwrite: true);
    }

    private static bool HasValidator(PartialDownloadMetadata? metadata)
        => metadata is { StrongETag.Length: > 0 } || metadata?.LastModified is not null;

    private static bool MatchesValidator(HttpResponseMessage response, PartialDownloadMetadata metadata)
    {
        if (!string.IsNullOrWhiteSpace(metadata.StrongETag))
            return string.Equals(response.Headers.ETag?.ToString(), metadata.StrongETag, StringComparison.Ordinal);
        return metadata.LastModified is { } modified && response.Content.Headers.LastModified == modified;
    }

    private static void ApplyIfRange(HttpRequestMessage request, PartialDownloadMetadata metadata)
    {
        if (!string.IsNullOrWhiteSpace(metadata.StrongETag))
            request.Headers.IfRange = new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(metadata.StrongETag));
        else if (metadata.LastModified is { } modified)
            request.Headers.IfRange = new RangeConditionHeaderValue(modified);
    }

    public async Task<AudioDownloadResult> DownloadAsync(
        Uri authorizedDownloadUri,
        string destinationPath,
        IProgress<AudioDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? requestHeaders = null)
    {
        ArgumentNullException.ThrowIfNull(authorizedDownloadUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        if (!authorizedDownloadUri.IsAbsoluteUri ||
            !string.Equals(authorizedDownloadUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only absolute HTTPS download URLs are accepted.", nameof(authorizedDownloadUri));

        var fullPath = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new ArgumentException("Destination must include a parent directory.", nameof(destinationPath));
        Directory.CreateDirectory(directory);
        var partialPath = fullPath + ".part";
        var metadataPath = MetadataPath(partialPath);
        var marker = SegmentedHttpDownload.MarkerPath(partialPath);

        // Recover only the gap-free prefix if a segmented transfer was killed.
        if (File.Exists(marker))
        {
            try
            {
                if (File.Exists(partialPath) &&
                    long.TryParse(File.ReadAllText(marker).Trim(), out var safe) &&
                    safe >= 0 && new FileInfo(partialPath).Length > safe)
                {
                    using var trim = new FileStream(partialPath, FileMode.Open, FileAccess.Write, FileShare.None);
                    trim.SetLength(safe);
                }
                File.Delete(marker);
            }
            catch (IOException)
            {
                TryDelete(partialPath);
                TryDelete(metadataPath);
            }
        }

        var existingBytes = File.Exists(partialPath) ? new FileInfo(partialPath).Length : 0L;
        var metadata = existingBytes > 0 ? ReadMetadata(metadataPath) : null;

        // No stable validator, changed resource identity, or impossible size means
        // the fragment is untrusted. Restart from byte zero rather than risk a bad merge.
        if (existingBytes > 0 &&
            (metadata is null || !HasValidator(metadata) ||
             !string.Equals(metadata.ResourceKey, ResourceKey(authorizedDownloadUri), StringComparison.Ordinal) ||
             (metadata.TotalBytes is { } oldTotal && existingBytes > oldTotal)))
        {
            TryDelete(partialPath);
            TryDelete(metadataPath);
            existingBytes = 0;
            metadata = null;
        }

        if (existingBytes > _maximumBytes)
        {
            TryDelete(partialPath);
            TryDelete(metadataPath);
            existingBytes = 0;
            metadata = null;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, authorizedDownloadUri);
        if (requestHeaders is not null)
        {
            foreach (var header in requestHeaders)
            {
                if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value))
                    throw new ArgumentException($"The download request header '{header.Key}' is invalid.", nameof(requestHeaders));
            }
        }
        if (existingBytes > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existingBytes, null);
            ApplyIfRange(request, metadata!);
        }

        using var response = await _httpClient.SendAsync(
            request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

        if (response.RequestMessage?.RequestUri is { } finalUri &&
            !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new HttpRequestException("The download redirected to a non-HTTPS address.");

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && existingBytes > 0)
        {
            var resourceLength = response.Content.Headers.ContentRange?.Length;
            if (resourceLength == existingBytes &&
                (metadata!.TotalBytes is null || metadata.TotalBytes == resourceLength) &&
                MatchesValidator(response, metadata))
            {
                File.Move(partialPath, fullPath, overwrite: true);
                DeleteSidecars(partialPath);
                return new AudioDownloadResult(fullPath, existingBytes);
            }

            TryDelete(partialPath);
            TryDelete(metadataPath);
            throw new HttpRequestException(
                "The saved partial download could not be validated. Its cache was discarded; retry to download it again.",
                null, response.StatusCode);
        }

        var isRangeResponse = response.StatusCode == HttpStatusCode.PartialContent;
        if (isRangeResponse)
        {
            var range = response.Content.Headers.ContentRange;
            if (existingBytes == 0 || range?.From != existingBytes ||
                metadata is null || !MatchesValidator(response, metadata) ||
                (metadata.TotalBytes is { } previousTotal && range?.Length != previousTotal))
            {
                TryDelete(partialPath);
                TryDelete(metadataPath);
                throw new InvalidDataException(
                    "The provider could not validate the saved partial download. Its cache was discarded; retry to download it again.");
            }
        }
        else
        {
            response.EnsureSuccessStatusCode();
            // HTTP 200 after If-Range means the old representation cannot be resumed,
            // or the server ignores Range. Replace the old fragment with this full response.
            existingBytes = 0;
            metadata = null;
        }

        var totalBytes = isRangeResponse
            ? response.Content.Headers.ContentRange?.Length
            : response.Content.Headers.ContentLength;
        if (totalBytes is null && response.Content.Headers.ContentLength is { } responseLength)
            totalBytes = existingBytes + responseLength;

        if (!isRangeResponse)
        {
            var etag = response.Headers.ETag;
            var strongETag = etag is { IsWeak: false } ? etag.ToString() : null;
            var lastModified = response.Content.Headers.LastModified;
            metadata = new PartialDownloadMetadata(ResourceKey(authorizedDownloadUri),
                strongETag, lastModified, totalBytes);
            if (HasValidator(metadata)) WriteMetadata(metadataPath, metadata);
            else TryDelete(metadataPath);
        }
        else if (metadata is not null && metadata.TotalBytes is null && totalBytes is not null)
        {
            metadata = metadata with { TotalBytes = totalBytes };
            WriteMetadata(metadataPath, metadata);
        }

        if (totalBytes > _maximumBytes)
        {
            TryDelete(partialPath);
            TryDelete(metadataPath);
            throw new InvalidDataException("The audiobook exceeds the configured download size limit.");
        }
        if (totalBytes is { } knownLength && knownLength < existingBytes)
        {
            TryDelete(partialPath);
            TryDelete(metadataPath);
            throw new InvalidDataException("The saved partial download is larger than the provider resource.");
        }

        // Keep the parallel-range optimization, but only when every request can be
        // pinned to a strong validator or Last-Modified timestamp.
        if (metadata is not null && HasValidator(metadata) &&
            totalBytes is { } wholeSize && wholeSize - existingBytes >= _segmentedMinimumBytes &&
            (isRangeResponse || response.Headers.AcceptRanges.Contains("bytes")))
        {
            var validatorHeaders = new Dictionary<string, string>(
                requestHeaders ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
            if (metadata.StrongETag is { Length: > 0 } strongTag)
                validatorHeaders["If-Range"] = strongTag;
            else if (metadata.LastModified is { } modified)
                validatorHeaders["If-Range"] = modified.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

            var probed = await SegmentedHttpDownload.ProbeAsync(
                _httpClient, authorizedDownloadUri, validatorHeaders, existingBytes, cancellationToken,
                metadata.StrongETag, metadata.LastModified).ConfigureAwait(false);
            if (probed == wholeSize)
            {
                await SegmentedHttpDownload.RunAsync(
                    _httpClient, authorizedDownloadUri, validatorHeaders, partialPath,
                    existingBytes, wholeSize, progress, cancellationToken,
                    metadata.StrongETag, metadata.LastModified).ConfigureAwait(false);
                File.Move(partialPath, fullPath, overwrite: true);
                DeleteSidecars(partialPath);
                return new AudioDownloadResult(fullPath, wholeSize);
            }
        }

        long received = existingBytes;
        progress?.Report(new AudioDownloadProgress(received, totalBytes));
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var output = new FileStream(
            partialPath,
            isRangeResponse ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 128 * 1024,
            useAsync: true);

        var buffer = new byte[128 * 1024];
        while (true)
        {
            int read;
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                idle.CancelAfter(SegmentedHttpDownload.StallTimeout);
                try { read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), idle.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new IOException("The download stalled. Partial data has been retained for resume.");
                }
            }
            if (read == 0) break;
            if (read > _maximumBytes - received)
                throw new InvalidDataException("The audiobook exceeds the configured download size limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            received += read;
            progress?.Report(new AudioDownloadProgress(received, totalBytes));
        }

        if (received == 0)
        {
            TryDelete(partialPath);
            TryDelete(metadataPath);
            throw new InvalidDataException("The provider returned an empty audiobook download.");
        }
        if (totalBytes is { } expectedBytes && received != expectedBytes)
            throw new InvalidDataException("The downloaded audiobook is incomplete. Its partial data has been retained for resume.");

        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        output.Close();
        File.Move(partialPath, fullPath, overwrite: true);
        DeleteSidecars(partialPath);
        return new AudioDownloadResult(fullPath, received);
    }

    /// <summary>Deletes a staged destination and all resumable HTTP sidecar files.</summary>
    public static bool DeleteCachedFiles(string destinationPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        var partialPath = destinationPath + ".part";
        return DeleteSidecars(partialPath, destinationPath);
    }

    private static bool DeleteSidecars(string partialPath, string? destinationPath = null)
    {
        var success = true;
        foreach (var path in new[]
        {
            destinationPath,
            partialPath,
            MetadataPath(partialPath),
            MetadataPath(partialPath) + ".tmp",
            SegmentedHttpDownload.MarkerPath(partialPath)
        })
        {
            if (path is null) continue;
            try { if (File.Exists(path)) File.Delete(path); }
            catch (IOException) { success = false; }
            catch (UnauthorizedAccessException) { success = false; }
        }
        return success;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

public sealed record AudioDownloadProgress(long BytesReceived, long? TotalBytes)
{
    public double? Percentage => TotalBytes is > 0
        ? Math.Clamp(BytesReceived * 100d / TotalBytes.Value, 0d, 100d)
        : null;
}

public sealed record AudioDownloadResult(string FilePath, long BytesReceived);
