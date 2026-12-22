using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Libation.Mobile.Core;

namespace Libation.Mobile.Core.ArchiveOrg;

/// <summary>
/// Downloads only Archive.org files explicitly approved by the shared access service.
/// Returns a file for single-track items and a naturally ordered directory for books
/// with multiple tracks, matching DownloadQueueWorker's existing completion contract.
/// </summary>
public sealed class ArchiveOrgDownloadTransport : IDownloadTransport, IDownloadCacheCleaner
{
    private const long MaximumArchiveExpandedBytes = 2L * 1024 * 1024 * 1024;
    private const int MaximumArchiveEntries = 2000;
    private readonly IArchiveOrgCatalogueService _catalogue;
    private readonly IArchiveOrgAccessService _access;
    private readonly IArchiveOrgFileResolver _resolver;
    private readonly AudioFileDownloader _downloader;
    private readonly string _stagingRoot;

    public ArchiveOrgDownloadTransport(
        IArchiveOrgCatalogueService catalogue,
        IArchiveOrgAccessService access,
        IArchiveOrgFileResolver resolver,
        AudioFileDownloader downloader,
        string stagingDirectory)
    {
        _catalogue = catalogue ?? throw new ArgumentNullException(nameof(catalogue));
        _access = access ?? throw new ArgumentNullException(nameof(access));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingDirectory);
        _stagingRoot = Path.GetFullPath(stagingDirectory);
    }

    public bool CanHandle(DownloadQueueItem item)
        => item is not null && ArchiveOrgIds.IsArchiveOrg(item.AudiobookId);

    public Task RemovePartialCacheAsync(DownloadQueueItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();
        if (!CanHandle(item)) return Task.CompletedTask;
        var directory = Path.Combine(_stagingRoot, StableDirectoryName(item.AudiobookId));
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        return Task.CompletedTask;
    }

    public async Task<string> FetchAsync(
        DownloadQueueItem item,
        IProgress<DownloadQueueProgress> progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(progress);
        if (!CanHandle(item))
            throw new InvalidOperationException("This transport only handles Archive.org audiobook identifiers.");
        if (!ArchiveOrgIds.TryGetIdentifier(item.AudiobookId, out var identifier))
            throw new InvalidDataException("The Archive.org item identifier is invalid.");

        Report(0, null, DownloadStages.Resolving);
        var metadata = await _catalogue.GetMetadataAsync(identifier, cancellationToken).ConfigureAwait(false);
        EnsureIdentity(identifier, metadata);
        await EnsureItemAllowedAsync(metadata, cancellationToken).ConfigureAwait(false);

        var tracks = _resolver.ResolveAudioTracks(metadata)
            .OrderBy(track => track.Order)
            .ThenBy(track => track.FileName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (tracks.Length == 0)
            throw new InvalidDataException("This Archive.org item has no supported audio files.");
        if (tracks.Select(x => x.FileName).Distinct(StringComparer.Ordinal).Count() != tracks.Length)
            throw new InvalidDataException("Archive.org returned duplicate audio file names.");

        var bookDirectory = Path.Combine(_stagingRoot, StableDirectoryName(item.AudiobookId));
        Directory.CreateDirectory(bookDirectory);
        var readyMarker = Path.Combine(bookDirectory, ".archiveorg-ready");
        if (TryReadReady(readyMarker, tracks, out var readyPaths))
            return tracks.Length == 1 ? readyPaths[0] : bookDirectory;

        var completed = new List<string>(tracks.Length);
        long totalBytes = tracks.Where(x => x.SizeBytes > 0).Sum(x => x.SizeBytes!.Value);
        long receivedBefore = 0;
        for (var index = 0; index < tracks.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var track = tracks[index];
            var file = FindFile(metadata, track.FileName);
            await EnsureFileAllowedAsync(metadata, file, cancellationToken).ConfigureAwait(false);

            var destinationName = $"{index + 1:000} - {SafeFileName(Path.GetFileName(track.FileName))}";
            var destination = SafeChildPath(bookDirectory, destinationName);
            if (File.Exists(destination) && IsExpectedSize(destination, track.SizeBytes))
            {
                await VerifyChecksumAsync(destination, file, cancellationToken).ConfigureAwait(false);
                completed.Add(destination);
                receivedBefore += new FileInfo(destination).Length;
                Report(receivedBefore, totalBytes > 0 ? totalBytes : null, DownloadStages.Downloading);
                continue;
            }

            var uri = ResolveCanonicalFileUri(identifier, file.Name);
            var result = await _downloader.DownloadAsync(
                uri,
                destination,
                new ImmediateProgress(value => Report(
                    receivedBefore + value.BytesReceived,
                    totalBytes > 0 ? totalBytes : null,
                    DownloadStages.Downloading)),
                cancellationToken).ConfigureAwait(false);

            if (track.SizeBytes is > 0 && result.BytesReceived != track.SizeBytes.Value)
                throw new InvalidDataException($"Downloaded file size did not match Archive.org metadata: {file.Name}");
            await VerifyChecksumAsync(result.FilePath, file, cancellationToken).ConfigureAwait(false);
            completed.Add(result.FilePath);
            receivedBefore += result.BytesReceived;
        }

        var finalPaths = completed;
        if (tracks.Length == 1 && IsZipFile(finalPaths[0]))
        {
            Report(receivedBefore, totalBytes > 0 ? totalBytes : null, DownloadStages.Extracting);
            finalPaths = await ExtractAudioZipAsync(finalPaths[0], bookDirectory, cancellationToken).ConfigureAwait(false);
            if (finalPaths.Count == 0)
                throw new InvalidDataException("The permitted ZIP archive contains no supported audio tracks.");
        }

        // Marker is written only after all downloads, checksums and optional extraction succeed.
        await File.WriteAllLinesAsync(readyMarker, finalPaths.Select(Path.GetFileName), cancellationToken).ConfigureAwait(false);
        return finalPaths.Count == 1 ? finalPaths[0] : bookDirectory;

        void Report(long bytes, long? total, string stage)
            => progress.Report(new DownloadQueueProgress(item.AudiobookId, bytes, total,
                total is > 0 ? Math.Clamp(bytes * 100d / total.Value, 0, 100) : null, stage));
    }

    internal async Task<ArchiveOrgFile> EnsureFileAllowedAsync(
        ArchiveOrgItemMetadata metadata, ArchiveOrgFile file, CancellationToken cancellationToken)
    {
        if (file.IsPrivate == true || file.IsEncrypted == true)
            throw new UnauthorizedAccessException("This Archive.org file is private or encrypted and cannot enter the normal audio pipeline.");
        var decision = await _access.EvaluateFileAccessAsync(metadata, file, cancellationToken).ConfigureAwait(false);
        EnsureAllowed(decision, $"Archive.org file '{file.Name}'");
        return file;
    }

    internal async Task EnsureItemAllowedAsync(ArchiveOrgItemMetadata metadata, CancellationToken cancellationToken)
    {
        var decision = await _access.EvaluateItemAccessAsync(metadata, cancellationToken).ConfigureAwait(false);
        EnsureAllowed(decision, $"Archive.org item '{metadata.Identifier}'");
    }

    internal enum ArchiveOrgAccessMode { Download, Stream }

    internal static void EnsureAllowed(
        ArchiveOrgAccessDecision decision,
        string subject,
        ArchiveOrgAccessMode mode = ArchiveOrgAccessMode.Download)
    {
        var operationAllowed = mode == ArchiveOrgAccessMode.Download
            ? decision.AllowsDownload
            : decision.AllowsStreaming;
        if (decision.Status is ArchiveOrgAccessStatus.Unknown or ArchiveOrgAccessStatus.Restricted or ArchiveOrgAccessStatus.Unavailable ||
            !operationAllowed)
            throw new UnauthorizedAccessException($"{subject} is not authorized for {mode.ToString().ToLowerInvariant()}. {decision.Reason}".Trim());
        if (decision.AccessUri is { } uri && (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidDataException("Archive.org supplied a non-HTTPS access URL.");
    }

    internal static ArchiveOrgFile FindFile(ArchiveOrgItemMetadata metadata, string name)
        => metadata.Files?.FirstOrDefault(file => string.Equals(file.Name, name, StringComparison.Ordinal))
            ?? throw new FileNotFoundException($"Archive.org file metadata is missing: {name}");

    internal static Uri ResolveCanonicalFileUri(string identifier, string fileName)
    {
        ValidateRelativeFileName(fileName);
        var escapedName = string.Join("/", fileName.Replace('\\', '/').Split('/')
            .Select(Uri.EscapeDataString));
        return new Uri($"https://archive.org/download/{Uri.EscapeDataString(identifier)}/{escapedName}", UriKind.Absolute);
    }

    internal static Uri ResolveCanonicalServeUri(string identifier, string fileName)
    {
        ValidateRelativeFileName(fileName);
        var escapedName = string.Join("/", fileName.Replace('\\', '/').Split('/')
            .Select(Uri.EscapeDataString));
        return new Uri($"https://archive.org/serve/{Uri.EscapeDataString(identifier)}/{escapedName}", UriKind.Absolute);
    }

    internal static void ValidateRelativeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 1024 || name.StartsWith('/') ||
            name.Contains('\\') || name.Split('/').Any(part => part is "" or "." or ".."))
            throw new InvalidDataException("Archive.org returned an unsafe file path.");
    }

    private static void EnsureIdentity(string identifier, ArchiveOrgItemMetadata metadata)
    {
        if (!string.Equals(identifier, metadata.Identifier, StringComparison.Ordinal))
            throw new InvalidDataException("Archive.org returned metadata for a different item.");
    }

    private static bool IsExpectedSize(string path, long? expected)
        => new FileInfo(path).Length > 0 && (expected is null or <= 0 || new FileInfo(path).Length == expected);

    private static bool TryReadReady(string marker, IReadOnlyList<ArchiveOrgAudioTrack> tracks, out List<string> paths)
    {
        paths = [];
        if (!File.Exists(marker)) return false;
        try
        {
            var directory = Path.GetDirectoryName(marker)!;
            var names = File.ReadAllLines(marker);
            if (names.Length == 0 || names.Any(name => Path.GetFileName(name) != name)) return false;
            var candidate = names.Select(name => SafeChildPath(directory, name)).ToList();
            if (candidate.Any(path => !File.Exists(path) || new FileInfo(path).Length == 0)) return false;
            paths = candidate;
            return true;
        }
        catch (IOException) { return false; }
        catch (InvalidDataException) { return false; }
    }

    private static async Task VerifyChecksumAsync(string path, ArchiveOrgFile file, CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(file.Md5))
        {
            var actual = Convert.ToHexString(await MD5.HashDataAsync(File.OpenRead(path), token)).ToLowerInvariant();
            if (!string.Equals(actual, file.Md5.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"MD5 verification failed for '{file.Name}'.");
        }
        if (!string.IsNullOrWhiteSpace(file.Sha1))
        {
            await using var stream = File.OpenRead(path);
            var actual = Convert.ToHexString(await SHA1.HashDataAsync(stream, token)).ToLowerInvariant();
            if (!string.Equals(actual, file.Sha1.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SHA-1 verification failed for '{file.Name}'.");
        }
    }

    private static async Task<List<string>> ExtractAudioZipAsync(string zipPath, string outputDirectory, CancellationToken token)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaximumArchiveEntries)
            throw new InvalidDataException("The Archive.org ZIP contains too many entries.");
        long expanded = 0;
        var result = new List<string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var normalized = entry.FullName.Replace('\\', '/');
            if (normalized.StartsWith('/') || normalized.Split('/').Any(part => part is "." or ".." or ""))
                throw new InvalidDataException("The Archive.org ZIP contains an unsafe path.");
            var fileName = SafeFileName(entry.Name);
            if (!LocalAudioImportService.IsSupportedFileName(fileName)) continue;
            expanded = checked(expanded + entry.Length);
            if (expanded > MaximumArchiveExpandedBytes)
                throw new InvalidDataException("The Archive.org ZIP exceeds the 2 GB extraction safety limit.");
            if (entry.Length > 0 && entry.CompressedLength == 0 ||
                entry.CompressedLength > 0 && entry.Length / (double)entry.CompressedLength > 1000)
                throw new InvalidDataException("The Archive.org ZIP contains an unreasonable compression ratio.");
            var unique = UniqueName(fileName, used);
            var target = SafeChildPath(outputDirectory, unique);
            await using var input = entry.Open();
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            var buffer = new byte[81920];
            long copied = 0;
            while (true)
            {
                var read = await input.ReadAsync(buffer, token).ConfigureAwait(false);
                if (read == 0) break;
                copied = checked(copied + read);
                if (copied > entry.Length || copied > MaximumArchiveExpandedBytes)
                    throw new InvalidDataException("The Archive.org ZIP entry expanded beyond its declared size.");
                await output.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
            }
            if (copied != entry.Length) throw new InvalidDataException("An Archive.org ZIP entry was truncated.");
            result.Add(target);
        }
        return result.OrderBy(Path.GetFileName, NaturalFileComparer.Instance).ToList();
    }

    private static string SafeChildPath(string directory, string fileName)
    {
        var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(directory, fileName));
        if (!full.StartsWith(root, StringComparison.Ordinal))
            throw new InvalidDataException("A staging path escaped its assigned directory.");
        return full;
    }

    private static string SafeFileName(string name)
    {
        var leaf = Path.GetFileName(name);
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var clean = new string(leaf.Select(c => char.IsControl(c) || invalid.Contains(c) ? '_' : c).ToArray()).Trim().Trim('.');
        return string.IsNullOrWhiteSpace(clean) ? "audio-track" : clean.Length > 120 ? clean[..120] : clean;
    }

    private static string UniqueName(string name, HashSet<string> used)
    {
        if (used.Add(name)) return name;
        var extension = Path.GetExtension(name);
        var stem = Path.GetFileNameWithoutExtension(name);
        for (var i = 2; ; i++)
        {
            var candidate = $"{stem} ({i}){extension}";
            if (used.Add(candidate)) return candidate;
        }
    }

    private static bool IsZipFile(string path) => string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase);

    private static string StableDirectoryName(string id)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))).ToLowerInvariant()[..24];

    private sealed class ImmediateProgress(Action<AudioDownloadProgress> report) : IProgress<AudioDownloadProgress>
    {
        public void Report(AudioDownloadProgress value) => report(value);
    }

    private sealed class NaturalFileComparer : IComparer<string>
    {
        public static readonly NaturalFileComparer Instance = new();
        public int Compare(string? x, string? y) => StringComparer.OrdinalIgnoreCase.Compare(x, y);
    }
}

/// <summary>
/// Downloads one explicitly selected track without creating a second audiobook/queue identity.
/// The caller retains the parent queue item and decides when/how to publish the track.
/// </summary>
public sealed class ArchiveOrgTrackDownloadService
{
    private readonly IArchiveOrgCatalogueService _catalogue;
    private readonly IArchiveOrgAccessService _access;
    private readonly AudioFileDownloader _downloader;
    private readonly string _stagingRoot;

    public ArchiveOrgTrackDownloadService(
        IArchiveOrgCatalogueService catalogue,
        IArchiveOrgAccessService access,
        AudioFileDownloader downloader,
        string stagingDirectory)
    {
        _catalogue = catalogue ?? throw new ArgumentNullException(nameof(catalogue));
        _access = access ?? throw new ArgumentNullException(nameof(access));
        _downloader = downloader ?? throw new ArgumentNullException(nameof(downloader));
        ArgumentException.ThrowIfNullOrWhiteSpace(stagingDirectory);
        _stagingRoot = Path.GetFullPath(stagingDirectory);
    }

    public async Task<string> DownloadAsync(
        DownloadQueueItem parentItem,
        ArchiveOrgAudioTrack selectedTrack,
        IProgress<DownloadQueueProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parentItem);
        ArgumentNullException.ThrowIfNull(selectedTrack);
        if (!ArchiveOrgIds.TryGetIdentifier(parentItem.AudiobookId, out var identifier))
            throw new InvalidOperationException("The parent queue item is not an Archive.org audiobook.");
        var metadata = await _catalogue.GetMetadataAsync(identifier, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(metadata.Identifier, identifier, StringComparison.Ordinal))
            throw new InvalidDataException("Archive.org returned metadata for a different item.");
        var itemDecision = await _access.EvaluateItemAccessAsync(metadata, cancellationToken).ConfigureAwait(false);
        ArchiveOrgDownloadTransport.EnsureAllowed(itemDecision, $"Archive.org item '{identifier}'");
        var file = ArchiveOrgDownloadTransport.FindFile(metadata, selectedTrack.FileName);
        if (file.IsPrivate == true || file.IsEncrypted == true)
            throw new UnauthorizedAccessException("Private or encrypted Archive.org tracks cannot be downloaded.");
        var fileDecision = await _access.EvaluateFileAccessAsync(metadata, file, cancellationToken).ConfigureAwait(false);
        ArchiveOrgDownloadTransport.EnsureAllowed(fileDecision, $"Archive.org file '{file.Name}'");

        var directory = Path.Combine(_stagingRoot, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(parentItem.AudiobookId))).ToLowerInvariant()[..24], "selected-tracks");
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, $"{Math.Max(0, selectedTrack.Order) + 1:000} - {SafeLeaf(file.Name)}");
        var uri = ArchiveOrgDownloadTransport.ResolveCanonicalFileUri(identifier, file.Name);
        var result = await _downloader.DownloadAsync(uri, destination,
            progress is null ? null : new ImmediateProgress(value => progress.Report(new DownloadQueueProgress(
                parentItem.AudiobookId, value.BytesReceived, value.TotalBytes, value.Percentage, DownloadStages.Downloading))),
            cancellationToken).ConfigureAwait(false);
        if (selectedTrack.SizeBytes is > 0 && result.BytesReceived != selectedTrack.SizeBytes.Value)
            throw new InvalidDataException("The selected Archive.org track has an unexpected file size.");
        await VerifyChecksumAsync(result.FilePath, file, cancellationToken).ConfigureAwait(false);
        return result.FilePath;
    }

    private static string SafeLeaf(string value)
    {
        var leaf = Path.GetFileName(value);
        var clean = new string(leaf.Select(c => char.IsControl(c) || Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(clean) ? "track.audio" : clean;
    }

    private static async Task VerifyChecksumAsync(string path, ArchiveOrgFile file, CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(file.Md5))
        {
            await using var stream = File.OpenRead(path);
            var hash = Convert.ToHexString(await MD5.HashDataAsync(stream, token)).ToLowerInvariant();
            if (!string.Equals(hash, file.Md5.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Archive.org track MD5 checksum verification failed.");
        }
        if (!string.IsNullOrWhiteSpace(file.Sha1))
        {
            await using var stream = File.OpenRead(path);
            var hash = Convert.ToHexString(await SHA1.HashDataAsync(stream, token)).ToLowerInvariant();
            if (!string.Equals(hash, file.Sha1.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Archive.org track SHA-1 checksum verification failed.");
        }
    }

    private sealed class ImmediateProgress(Action<AudioDownloadProgress> report) : IProgress<AudioDownloadProgress>
    {
        public void Report(AudioDownloadProgress value) => report(value);
    }
}

/// <summary>
/// Resolves only canonical Archive.org HTTPS download URLs after both item and file access
/// decisions have explicitly allowed the requested track. The local player is not modified.
/// </summary>
public sealed class ArchiveOrgStreamingService : IArchiveOrgStreamingService
{
    private readonly IArchiveOrgCatalogueService _catalogue;
    private readonly IArchiveOrgAccessService _access;

    public ArchiveOrgStreamingService(IArchiveOrgCatalogueService catalogue, IArchiveOrgAccessService access)
    {
        _catalogue = catalogue ?? throw new ArgumentNullException(nameof(catalogue));
        _access = access ?? throw new ArgumentNullException(nameof(access));
    }

    public async Task<Uri> ResolveStreamUriAsync(
        ArchiveOrgItemMetadata metadata,
        ArchiveOrgAudioTrack track,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(track);
        cancellationToken.ThrowIfCancellationRequested();
        var fresh = await _catalogue.GetMetadataAsync(metadata.Identifier, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(fresh.Identifier, metadata.Identifier, StringComparison.Ordinal))
            throw new InvalidDataException("Archive.org returned metadata for a different item.");
        var itemDecision = await _access.EvaluateItemAccessAsync(fresh, cancellationToken).ConfigureAwait(false);
        ArchiveOrgDownloadTransport.EnsureAllowed(
            itemDecision, $"Archive.org item '{fresh.Identifier}'",
            ArchiveOrgDownloadTransport.ArchiveOrgAccessMode.Stream);
        var file = ArchiveOrgDownloadTransport.FindFile(fresh, track.FileName);
        if (file.IsPrivate == true || file.IsEncrypted == true)
            throw new UnauthorizedAccessException("Private or encrypted Archive.org tracks cannot be streamed.");
        var fileDecision = await _access.EvaluateFileAccessAsync(fresh, file, cancellationToken).ConfigureAwait(false);
        ArchiveOrgDownloadTransport.EnsureAllowed(
            fileDecision, $"Archive.org file '{file.Name}'",
            ArchiveOrgDownloadTransport.ArchiveOrgAccessMode.Stream);
        cancellationToken.ThrowIfCancellationRequested();
        var streamOnly = fresh.Collections?.Any(collection =>
            collection.Equals("stream_only", StringComparison.OrdinalIgnoreCase)) == true;
        return streamOnly
            ? ArchiveOrgDownloadTransport.ResolveCanonicalServeUri(fresh.Identifier, file.Name)
            : ArchiveOrgDownloadTransport.ResolveCanonicalFileUri(fresh.Identifier, file.Name);
    }
}
