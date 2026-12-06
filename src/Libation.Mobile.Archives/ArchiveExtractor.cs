using System.Security.Cryptography;
using SharpCompress.Readers;

namespace Libation.Mobile.Archives;

public sealed class ArchiveExtractionOptions
{
    /// <summary>Archives inside archives are opened up to this depth (the outer archive is depth 0).</summary>
    public int MaxNestedDepth { get; init; } = 2;
    /// <summary>Hard cap on bytes written in total, a guard against decompression bombs.</summary>
    public long MaxTotalBytes { get; init; } = 20L * 1024 * 1024 * 1024;
    /// <summary>Free space always left on the device. Extraction stops with an error rather than fill the storage.</summary>
    public long ReserveFreeBytes { get; init; } = 100L * 1024 * 1024;
    /// <summary>Returns free bytes for a directory; replaceable in tests. Null result means unknown (no check).</summary>
    public Func<string, long?> FreeSpace { get; init; } = DefaultFreeSpace;

    private static long? DefaultFreeSpace(string directory)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception) { return null; }
    }
}

public sealed record ArchiveExtractionResult(IReadOnlyList<string> Files, int IgnoredEntries);

/// <summary>
/// Extracts the audiobook-relevant files (audio, covers) of an archive into a directory.
/// The archive itself is never modified or deleted; the caller decides when it is safe to remove.
/// </summary>
public static class ArchiveExtractor
{
    public static Task<ArchiveExtractionResult> ExtractAsync(
        string archivePath, string destinationDirectory, ArchiveExtractionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        options ??= new ArchiveExtractionOptions();
        return Task.Run(() => Extract(archivePath, destinationDirectory, options, cancellationToken), cancellationToken);
    }

    private sealed class State { public long Written; public int Ignored; public List<string> Files = []; }

    private static ArchiveExtractionResult Extract(
        string archivePath, string destination, ArchiveExtractionOptions options, CancellationToken token)
    {
        if (!File.Exists(archivePath)) throw new FileNotFoundException("Archive not found.", archivePath);
        Directory.CreateDirectory(destination);
        var state = new State();
        var created = new List<string>();
        try
        {
            ExtractOne(archivePath, destination, options, state, created, depth: 0, token);
        }
        catch (Exception)
        {
            // Never leave half an archive behind.
            foreach (var file in created) { try { File.Delete(file); } catch (Exception) { } }
            throw;
        }
        return new ArchiveExtractionResult(state.Files, state.Ignored);
    }

    private static void ExtractOne(
        string archivePath, string destination, ArchiveExtractionOptions options, State state,
        List<string> created, int depth, CancellationToken token)
    {
        var nested = new List<string>();
        try
        {
            using var stream = new System.IO.FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = ReaderFactory.OpenReader(stream);
            while (reader.MoveToNextEntry())
            {
                token.ThrowIfCancellationRequested();
                var entry = reader.Entry;
                if (entry.IsDirectory) continue;
                var key = entry.Key ?? string.Empty;

                // Safety first: a hostile path rejects the whole archive, wanted or not.
                var target = ArchiveRules.ResolveSafePath(destination, key)
                    ?? throw new ArchiveUnsafeEntryException(key);
                if (!ArchiveRules.IsWanted(key)) { state.Ignored++; continue; }
                if (entry.IsEncrypted) throw new ArchivePasswordRequiredException();

                var isNestedArchive = ArchiveRules.IsArchive(key);
                if (isNestedArchive && depth >= options.MaxNestedDepth) { state.Ignored++; continue; }

                EnsureRoom(destination, entry.Size, options, state);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                target = UniquePath(target);
                created.Add(target);
                using (var source = reader.OpenEntryStream())
                using (var output = new System.IO.FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    CopyLimited(source, output, options, state, token);

                if (isNestedArchive) nested.Add(target); else state.Files.Add(target);
            }
        }
        catch (CryptographicException)
        {
            throw new ArchivePasswordRequiredException();
        }
        catch (ArchiveException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (IOException ex) when (ex is not DirectoryNotFoundException && IsDiskFull(ex)) { throw; }
        catch (Exception ex) when (ex is not UnauthorizedAccessException)
        {
            if (ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("encrypted", StringComparison.OrdinalIgnoreCase))
                throw new ArchivePasswordRequiredException();
            throw new ArchiveCorruptException(ex);
        }

        // Nested archives are unpacked into the same destination and then removed.
        foreach (var inner in nested)
        {
            token.ThrowIfCancellationRequested();
            try { ExtractOne(inner, destination, options, state, created, depth + 1, token); }
            finally { try { File.Delete(inner); } catch (Exception) { } created.Remove(inner); }
        }
    }

    private static bool IsDiskFull(IOException ex) => ex.Message.Contains("space", StringComparison.OrdinalIgnoreCase);

    private static void EnsureRoom(string destination, long declaredSize, ArchiveExtractionOptions options, State state)
    {
        var size = Math.Max(0, declaredSize);
        if (state.Written + size > options.MaxTotalBytes)
            throw new ArchiveTooLargeException("The archive expands to more than the allowed size.");
        var free = options.FreeSpace(destination);
        if (free is { } available && size + options.ReserveFreeBytes > available)
            throw new ArchiveTooLargeException("There is not enough free storage to unpack this archive.");
    }

    private static void CopyLimited(Stream source, Stream output, ArchiveExtractionOptions options, State state, CancellationToken token)
    {
        var buffer = new byte[81920];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            state.Written += read;
            // Declared sizes can lie; the real byte count is what is enforced.
            if (state.Written > options.MaxTotalBytes)
                throw new ArchiveTooLargeException("The archive expands to more than the allowed size.");
            output.Write(buffer, 0, read);
        }
    }

    private static string UniquePath(string path)
    {
        if (!File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }
}

/// <summary>The archive is kept until the import finished; deleting it afterwards is a user setting.</summary>
public static class ArchiveCleanup
{
    public static bool TryDeleteAfterImport(string archivePath, bool deleteSetting, bool importSucceeded)
    {
        if (!deleteSetting || !importSucceeded) return false;
        try { if (File.Exists(archivePath)) File.Delete(archivePath); return true; }
        catch (Exception) { return false; }
    }
}
