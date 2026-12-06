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
    Func<string, long?>? freeSpace = null) : IDownloadTransport
{
    private const long ReserveBytes = 100L * 1024 * 1024;
    private readonly Func<string, long?> _freeSpace = freeSpace ?? extraction?.FreeSpace ?? new ArchiveExtractionOptions().FreeSpace;

    public bool CanHandle(DownloadQueueItem item) => item.Source == AudiobookSource.Telegram;

    public async Task<string> FetchAsync(DownloadQueueItem item, IProgress<DownloadQueueProgress> progress, CancellationToken cancellationToken = default)
    {
        void Report(long bytes, long? total, string stage, double? percent = null)
            => progress.Report(new DownloadQueueProgress(item.AudiobookId, bytes, total, percent, stage));

        Report(0, null, DownloadStages.Resolving);
        var book = await FindBookAsync(item.AudiobookId, cancellationToken);
        var directory = Path.Combine(stagingRoot, Hash(item.AudiobookId));
        var finalDirectory = Path.Combine(directory, "final");
        var marker = Path.Combine(directory, "ready.txt");

        if (TryReadReady(marker, finalDirectory) is { } ready) return ready;
        Directory.CreateDirectory(directory);

        var total = book.TotalBytes;
        var needed = (long)(total * (book.IsArchive ? 2.6 : 1.1)) + ReserveBytes;
        if (_freeSpace(stagingRoot) is { } free && needed > free + AlreadyDownloaded(directory))
            throw new IOException("There is not enough free storage to download this book. Free up space and retry.");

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
            var part = target + ".part";
            try { File.Delete(part); } catch (IOException) { }
            try
            {
                await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
                {
                    var baseline = done;
                    var reporter = new Progress<long>(written =>
                        Report(baseline + written, total, DownloadStages.Downloading, Percent(baseline + written, total)));
                    await files.DownloadAsync(file, output, reporter, cancellationToken);
                    await output.FlushAsync(cancellationToken);
                }
                if (file.SizeBytes > 0 && new FileInfo(part).Length != file.SizeBytes)
                    throw new TelegramDownloadException("The download ended early. Please retry.");
                File.Move(part, target, overwrite: true);
            }
            catch
            {
                try { File.Delete(part); } catch (IOException) { }
                throw;
            }
            done += file.SizeBytes;
            downloaded.Add(target);
            Report(done, total, DownloadStages.Downloading, Percent(done, total));
        }

        // ---- archive ----
        var audio = new List<string>();
        if (book.IsArchive)
        {
            Report(done, total, DownloadStages.Extracting, 0);
            var extractedDirectory = Path.Combine(directory, "extracted");
            if (Directory.Exists(extractedDirectory)) Directory.Delete(extractedDirectory, true);
            var result = await ArchiveExtractor.ExtractAsync(downloaded[0], extractedDirectory,
                extraction ?? new ArchiveExtractionOptions(), cancellationToken);
            audio.AddRange(result.Files.Where(ArchiveRules.IsAudio));
            if (audio.Count == 0)
                throw new InvalidDataException("The archive contains no audio files.");
            audio = AudioTrackTimeline.NaturalOrder(audio, f => Path.GetRelativePath(extractedDirectory, f)).ToList();
            ArchiveHandling(downloaded[0]);
        }
        else
        {
            audio.AddRange(downloaded);
        }

        // ---- final layout: one file, or a directory of numbered tracks ----
        Report(done, total, DownloadStages.Verifying);
        if (Directory.Exists(finalDirectory)) Directory.Delete(finalDirectory, true);
        Directory.CreateDirectory(finalDirectory);
        var finals = new List<string>();
        for (var i = 0; i < audio.Count; i++)
        {
            var dest = Path.Combine(finalDirectory, $"{i + 1:000} - {StripNumberPrefix(Path.GetFileName(audio[i]))}");
            File.Move(audio[i], dest, overwrite: true);
            if (new FileInfo(dest).Length == 0) throw new InvalidDataException("A downloaded audio file is empty.");
            finals.Add(dest);
        }
        TryDelete(Path.Combine(directory, "dl"));
        TryDelete(Path.Combine(directory, "extracted"));
        File.WriteAllLines(marker, finals.Select(f => Path.GetFileName(f)));
        return finals.Count == 1 ? finals[0] : finalDirectory;
    }

    private async Task<TelegramBook> FindBookAsync(string id, CancellationToken token)
    {
        var data = await store.LoadAsync(token);
        foreach (var (chatId, state) in data.Chats)
        {
            if (!id.StartsWith($"{AudiobookIds.TelegramPrefix}{chatId}:", StringComparison.Ordinal)) continue;
            var book = TelegramCatalogueBuilder.Build(chatId, state.Title, state.Items).FirstOrDefault(b => b.Id == id);
            if (book is not null) return book;
        }
        throw new TelegramDownloadException("This Telegram book is no longer in the catalogue. Scan the chat again.");
    }

    private void ArchiveHandling(string archivePath)
    {
        try
        {
            if (deleteArchivesAfterImport()) { File.Delete(archivePath); return; }
            var kept = Path.Combine(stagingRoot, "kept-archives");
            Directory.CreateDirectory(kept);
            File.Move(archivePath, Path.Combine(kept, Path.GetFileName(archivePath)), overwrite: true);
        }
        catch (IOException) { /* leftover staging is cleaned with the book */ }
    }

    private static string? TryReadReady(string marker, string finalDirectory)
    {
        try
        {
            if (!File.Exists(marker) || !Directory.Exists(finalDirectory)) return null;
            var names = File.ReadAllLines(marker).Where(l => l.Length > 0).ToList();
            if (names.Count == 0 || names.Any(n => !File.Exists(Path.Combine(finalDirectory, n)))) return null;
            return names.Count == 1 ? Path.Combine(finalDirectory, names[0]) : finalDirectory;
        }
        catch (IOException) { return null; }
    }

    private static long AlreadyDownloaded(string directory)
    {
        try { return Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) : 0; }
        catch (IOException) { return 0; }
    }

    private static double? Percent(long done, long total) => total > 0 ? Math.Min(100, done * 100.0 / total) : null;
    private static void TryDelete(string directory) { try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch (IOException) { } }
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()[..24];

    private static string StripNumberPrefix(string name)
    {
        // "003 - part.mp3" from earlier staging steps becomes "part.mp3" before the final numbering.
        var idx = name.IndexOf(" - ", StringComparison.Ordinal);
        return idx == 3 && name[..3].All(char.IsDigit) ? name[(idx + 3)..] : name;
    }

    private static string SafeName(string fileName, long messageId)
    {
        var name = string.IsNullOrWhiteSpace(fileName) ? $"message-{messageId}.mp3" : Path.GetFileName(fileName);
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name.Length > 120 ? name[^120..] : name;
    }
}
