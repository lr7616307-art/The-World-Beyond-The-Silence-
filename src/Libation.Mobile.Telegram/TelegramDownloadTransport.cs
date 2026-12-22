using System.Security.Cryptography;
using System.Text;
using Libation.Mobile.Archives;
using Libation.Mobile.Core;

namespace Libation.Mobile.Telegram;

/// <summary>
/// Downloads one Telegram book (single audio file, several files, or an archive) into app-private
/// staging and returns either a single audio file or a directory of ordered tracks.
/// Resumes at file level: finished files are kept, so a retry only fetches what is missing.
/// </summary>
public sealed class TelegramDownloadTransport(
    ITelegramCatalogueStore store,
    ITelegramFileSource files,
    string stagingRoot,
    Func<bool> deleteArchivesAfterImport,
    ArchiveExtractionOptions? extraction = null,
    Func<string, long?>? freeSpace = null) : IDownloadTransport, IDownloadCacheCleaner
{
    private const long ReserveBytes = 100L * 1024 * 1024;
    private readonly Func<string, long?> _freeSpace = freeSpace ?? extraction?.FreeSpace ?? new ArchiveExtractionOptions().FreeSpace;

    public bool CanHandle(DownloadQueueItem item) => item.Source == AudiobookSource.Telegram;

    public async Task RemovePartialCacheAsync(DownloadQueueItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!CanHandle(item)) return;

        try
        {
            var book = await FindBookAsync(item.AudiobookId, cancellationToken).ConfigureAwait(false);
            foreach (var file in book.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try { await files.RemoveCachedFileAsync(file, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex) { DiagnosticLog.Write("telegram cached file removal failed: " + ex.GetType().Name); }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { DiagnosticLog.Write("telegram cache lookup skipped during removal: " + ex.GetType().Name); }

        var directory = Path.Combine(stagingRoot, Hash(item.AudiobookId));
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    public async Task<string> FetchAsync(DownloadQueueItem item, IProgress<DownloadQueueProgress> progress, CancellationToken cancellationToken = default)
    {
        void Report(long bytes, long? total, string stage, double? percent = null)
            => progress.Report(new DownloadQueueProgress(item.AudiobookId, bytes, total, percent, stage));

        Report(0, null, DownloadStages.Resolving);
        var book = await FindBookAsync(item.AudiobookId, cancellationToken);
        var directory = Path.Combine(stagingRoot, Hash(item.AudiobookId));

        if (StagedBook.TryReadReady(directory) is { } ready) return ready;
        Directory.CreateDirectory(directory);

        var total = book.TotalBytes;
        var needed = (long)(total * (book.IsArchive ? 2.6 : 1.1)) + ReserveBytes;
        if (_freeSpace(stagingRoot) is { } free && needed > free + AlreadyDownloaded(directory))
        {
            long cachedBytes = 0;
            foreach (var file in book.Files)
                cachedBytes += await files.GetCachedBytesAsync(file, cancellationToken);
            if (needed > free + AlreadyDownloaded(directory) + cachedBytes)
                throw new TelegramDownloadException("There is not enough free storage to download this book. Free up space and retry.");
        }

        // ---- download ----
        var downloadDirectory = Path.Combine(directory, "dl");
        Directory.CreateDirectory(downloadDirectory);
        long done = 0;
        var downloaded = new List<string>();
        for (var i = 0; i < book.Files.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = book.Files[i];
            var name = $"{i + 1:000} - {SafeName(file.FileName, file.MessageId)}";
            var target = Path.Combine(downloadDirectory, name);
            if (File.Exists(target) && (file.SizeBytes <= 0 || new FileInfo(target).Length == file.SizeBytes))
            {
                done += file.SizeBytes;
                downloaded.Add(target);
                Report(done, total, DownloadStages.Downloading, Percent(done, total));
                continue;
            }
            var baseline = done;
            var reporter = new ImmediateProgress(written =>
                Report(baseline + written, total, DownloadStages.Downloading, Percent(baseline + written, total)));
            try
            {
                var cachedPath = await files.DownloadToCacheAsync(file, reporter, cancellationToken);
                if (!string.IsNullOrWhiteSpace(cachedPath))
                {
                    if (!File.Exists(cachedPath))
                        throw new TelegramDownloadException("Telegram's completed cache file is missing. Please retry.");
                    var cachedLength = new FileInfo(cachedPath).Length;
                    if (file.SizeBytes > 0 && cachedLength != file.SizeBytes)
                        throw new TelegramDownloadException("Telegram's cached file has an unexpected size. Please retry.");

                    // Both paths are app-private on the same Android volume, so this is a rename,
                    // not a second full-file write during or after the transfer.
                    File.Move(cachedPath, target, overwrite: true);
                    try { await files.ReleaseCachedFileAsync(file, CancellationToken.None); }
                    catch (Exception ex) { DiagnosticLog.Write("telegram completed cache metadata cleanup failed: " + ex.GetType().Name); }
                }
                else
                {
                    var part = target + ".part";
                    long resumeFrom = 0;
                    if (File.Exists(part))
                    {
                        var length = new FileInfo(part).Length;
                        resumeFrom = file.SizeBytes > 0 && length > file.SizeBytes
                            ? 0
                            : length / ITelegramFileSource.ChunkSize * ITelegramFileSource.ChunkSize;
                    }
                    await using (var output = new FileStream(part, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 256 * 1024, useAsync: true))
                    {
                        output.SetLength(resumeFrom);
                        output.Seek(resumeFrom, SeekOrigin.Begin);
                        reporter.Report(resumeFrom);
                        await files.DownloadAsync(file, output, resumeFrom, reporter, cancellationToken);
                        await output.FlushAsync(cancellationToken);
                    }
                    if (file.SizeBytes > 0 && new FileInfo(part).Length != file.SizeBytes)
                        throw new TelegramDownloadException("The download ended early. Please retry.");
                    File.Move(part, target, overwrite: true);
                }
            }
            catch (TelegramDownloadException)
            {
                throw;
            }
            done += file.SizeBytes;
            downloaded.Add(target);
            Report(done, total, DownloadStages.Downloading, Percent(done, total));
        }

        // ---- archive extraction and final layout (shared with the torrent transport) ----
        try
        {
            return await StagedBook.FinalizeAsync(directory, downloaded, extraction, deleteArchivesAfterImport(),
                Path.Combine(stagingRoot, "kept-archives"),
                stage => Report(done, total, stage, stage == DownloadStages.Extracting ? 0 : null), cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException && ex is not TelegramDownloadException)
        {
            // Archive and layout problems have clear messages; show them instead of a generic failure.
            throw new TelegramDownloadException(ex.Message, ex);
        }
    }

    // Progress<T> posts to a captured context; the worker already runs off the UI thread, so call directly.
    private sealed class ImmediateProgress(Action<long> action) : IProgress<long>
    {
        public void Report(long value) => action(value);
    }

    private async Task<TelegramBook> FindBookAsync(string id, CancellationToken token)
    {
        var data = await store.LoadAsync(token);
        foreach (var (chatId, state) in data.Chats)
        {
            if (!id.StartsWith($"{AudiobookIds.TelegramPrefix}{chatId}:", StringComparison.Ordinal)) continue;
            var book = TelegramCatalogueBuilder.Build(chatId, state.Title, state.Items, state.ManualGroups).FirstOrDefault(b => b.Id == id);
            if (book is not null) return book;
        }
        throw new TelegramDownloadException("This Telegram book is no longer in the catalogue. Scan the chat again.");
    }



    private static long AlreadyDownloaded(string directory)
    {
        try { return Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0; }
        catch (IOException) { return 0; }
    }

    private static double? Percent(long done, long total) => total > 0 ? Math.Min(100, done * 100.0 / total) : null;
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..24];


    private static string SafeName(string fileName, long messageId)
    {
        var name = string.IsNullOrWhiteSpace(fileName) ? $"message-{messageId}.mp3" : Path.GetFileName(fileName);
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name.Length > 120 ? name[^120..] : name;
    }
}
