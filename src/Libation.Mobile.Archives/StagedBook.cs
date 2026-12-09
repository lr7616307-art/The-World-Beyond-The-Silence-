using Libation.Mobile.Core;

namespace Libation.Mobile.Archives;

/// <summary>
/// Shared last step of every file-based transport (Telegram, torrent): turns downloaded files
/// (audio and/or archives) into a "final" folder of numbered audio tracks plus a ready marker,
/// so a retry after the work was done returns immediately.
/// </summary>
public static class StagedBook
{
    /// <summary>The finished result of an earlier run, or null.</summary>
    public static string? TryReadReady(string directory)
    {
        var marker = Path.Combine(directory, "ready.txt");
        var finalDirectory = Path.Combine(directory, "final");
        try
        {
            if (!File.Exists(marker) || !Directory.Exists(finalDirectory)) return null;
            var names = File.ReadAllLines(marker).Where(l => l.Length > 0).ToList();
            if (names.Count == 0 || names.Any(n => !File.Exists(Path.Combine(finalDirectory, n)))) return null;
            return names.Count == 1 ? Path.Combine(finalDirectory, names[0]) : finalDirectory;
        }
        catch (IOException) { return null; }
    }

    /// <param name="directory">Per-book staging folder; "extracted", "final" and "ready.txt" are created inside it.</param>
    /// <param name="downloaded">Files fetched by the transport, in order (audio files and/or archives).</param>
    /// <param name="keptArchivesDirectory">Where archives go when they are not deleted.</param>
    /// <param name="onStage">Called with <see cref="DownloadStages.Extracting"/> / <see cref="DownloadStages.Verifying"/>.</param>
    public static async Task<string> FinalizeAsync(
        string directory,
        IReadOnlyList<string> downloaded,
        ArchiveExtractionOptions? extraction,
        bool deleteArchives,
        string keptArchivesDirectory,
        Action<string> onStage,
        CancellationToken cancellationToken)
    {
        var audio = new List<string>();
        var extras = new List<(string Path, string Relative)>();
        var archives = downloaded.Where(ArchiveRules.IsArchive).ToList();
        audio.AddRange(downloaded.Where(f => !ArchiveRules.IsArchive(f) && ArchiveRules.IsTrack(f)));
        // Covers, info files, samples and anything else that came with the book are kept, never dropped.
        extras.AddRange(downloaded.Where(f => !ArchiveRules.IsArchive(f) && !ArchiveRules.IsTrack(f) && !ArchiveRules.IsJunk(f))
            .Select(f => (f, Path.GetFileName(f))));

        if (archives.Count > 0)
        {
            onStage(DownloadStages.Extracting);
            var extractedRoot = Path.Combine(directory, "extracted");
            if (Directory.Exists(extractedRoot)) Directory.Delete(extractedRoot, true);
            var fromArchives = new List<string>();
            for (var i = 0; i < archives.Count; i++)
            {
                var target = Path.Combine(extractedRoot, i.ToString());
                var result = await ArchiveExtractor.ExtractAsync(archives[i], target, extraction ?? new ArchiveExtractionOptions(), cancellationToken);
                fromArchives.AddRange(result.Files.Where(ArchiveRules.IsTrack));
                extras.AddRange(result.Files.Where(f => !ArchiveRules.IsTrack(f)).Select(f => (f, Path.GetRelativePath(target, f))));
            }
            fromArchives = AudioTrackTimeline.NaturalOrder(fromArchives, f => Path.GetRelativePath(extractedRoot, f)).ToList();
            audio = AudioTrackTimeline.NaturalOrder(audio, Path.GetFileName).Concat(fromArchives).ToList();
            foreach (var archive in archives) HandleArchive(archive, deleteArchives, keptArchivesDirectory);
        }
        else
        {
            audio = AudioTrackTimeline.NaturalOrder(audio, f => Path.GetFileName(f)).ToList();
        }
        if (audio.Count == 0) throw new InvalidDataException("The download contains no audio files.");

        onStage(DownloadStages.Verifying);
        var finalDirectory = Path.Combine(directory, "final");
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
        MoveExtras(extras, Path.Combine(finalDirectory, ExtrasFolder));
        TryDelete(Path.Combine(directory, "dl"));
        TryDelete(Path.Combine(directory, "extracted"));
        File.WriteAllLines(Path.Combine(directory, "ready.txt"), finals.Select(f => Path.GetFileName(f)));
        return finals.Count == 1 ? finals[0] : finalDirectory;
    }

    /// <summary>Folder (inside the finished book folder) that holds covers, info files and other extras.</summary>
    public const string ExtrasFolder = "extras";

    private static void MoveExtras(List<(string Path, string Relative)> extras, string extrasDirectory)
    {
        if (extras.Count == 0) return;
        try
        {
            Directory.CreateDirectory(extrasDirectory);
            foreach (var (path, relative) in extras)
            {
                if (!File.Exists(path)) continue;
                // Flatten, keeping the folder name in front when two files share a name.
                var name = Path.GetFileName(path);
                var destination = Path.Combine(extrasDirectory, name);
                if (File.Exists(destination))
                {
                    var parent = Path.GetDirectoryName(relative.Replace('\\', '/'))?.Replace('/', ' ').Trim();
                    destination = Path.Combine(extrasDirectory, string.IsNullOrEmpty(parent) ? $"{Guid.NewGuid():N}-{name}" : $"{parent} - {name}");
                    if (File.Exists(destination)) destination = Path.Combine(extrasDirectory, $"{Guid.NewGuid():N}-{name}");
                }
                File.Move(path, destination, overwrite: false);
            }
        }
        catch (IOException) { /* extras are a bonus; the audio is already safe */ }
    }

    private static void HandleArchive(string archivePath, bool delete, string keptDirectory)
    {
        try
        {
            if (delete) { File.Delete(archivePath); return; }
            Directory.CreateDirectory(keptDirectory);
            File.Move(archivePath, Path.Combine(keptDirectory, Path.GetFileName(archivePath)), overwrite: true);
        }
        catch (IOException) { /* leftover staging is cleaned with the book */ }
    }

    public static void TryDelete(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); } catch (IOException) { }
    }

    private static string StripNumberPrefix(string name)
    {
        var idx = name.IndexOf(" - ", StringComparison.Ordinal);
        return idx == 3 && name[..3].All(char.IsDigit) ? name[(idx + 3)..] : name;
    }
}
