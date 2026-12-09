using Libation.Mobile.Archives;
using Libation.Mobile.Core;

namespace Libation.Mobile.Torrent;

/// <summary>Chooses which files of a torrent are worth downloading: audio first, archives only when there is no audio.</summary>
public static class TorrentFileSelection
{
    public static IReadOnlyList<int> Select(IReadOnlyList<TorrentFileInfo> files)
    {
        var audio = Indexes(files, f => ArchiveRules.IsAudio(f.Path));
        if (audio.Count > 0) return WithExtras(files, audio);
        var archives = Indexes(files, f => ArchiveRules.IsArchive(f.Path));
        if (archives.Count > 0) return WithExtras(files, archives);
        throw new TorrentException("This torrent has no audio files or archives.");
    }

    private static readonly HashSet<string> ExtraExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp", ".nfo", ".txt", ".pdf", ".cue", ".md", ".html", ".htm", ".rtf" };
    private const long MaxExtraBytes = 25L * 1024 * 1024;

    /// <summary>The covers and info files that come with the book are fetched too (they are small), then kept with it.</summary>
    private static IReadOnlyList<int> WithExtras(IReadOnlyList<TorrentFileInfo> files, List<int> main)
    {
        var chosen = new HashSet<int>(main);
        for (var i = 0; i < files.Count; i++)
        {
            var f = files[i];
            if (f.Size <= 0 || f.Size > MaxExtraBytes || ArchiveRules.IsJunk(f.Path) || ArchiveRules.IsSample(f.Path)) continue;
            if (ExtraExtensions.Contains(Path.GetExtension(f.Path))) chosen.Add(i);
        }
        return chosen.OrderBy(i => i).ToList();
    }

    private static List<int> Indexes(IReadOnlyList<TorrentFileInfo> files, Func<TorrentFileInfo, bool> match)
    {
        var result = new List<int>();
        for (var i = 0; i < files.Count; i++)
            if (!ArchiveRules.IsIgnored(files[i].Path) && files[i].Size > 0 && match(files[i])) result.Add(i);
        return result;
    }
}
