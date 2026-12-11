using System.Text.RegularExpressions;

namespace Libation.Mobile.Core;

/// <summary>A chat. <see cref="HasAudio"/>: it holds audio or archive files. <see cref="CanPost"/>: the user owns or administers it (or it is Saved Messages).</summary>
public sealed record TelegramChatInfo(long Id, string Title, string Kind, bool HasAudio = true, bool CanPost = false,
    string Preview = "", long LastDateUnix = 0, int Unread = 0, bool IsPinned = false);

/// <summary>One audio or archive file posted in a chat. Metadata only; nothing is downloaded by a scan.</summary>
public sealed record TelegramMediaItem(
    long ChatId,
    long MessageId,
    long GroupedId,
    DateTimeOffset Date,
    string FileName,
    string MimeType,
    long SizeBytes,
    int DurationSeconds,
    string AudioTitle,
    string Performer,
    string Caption,
    bool IsProtected,
    bool HasThumbnail = false,
    string MediaKind = "",
    int Width = 0,
    int Height = 0)
{
    /// <summary>Video, GIF or round video: shown with a picture and a play button.</summary>
    public bool IsVideo => MediaKind is "video" or "animation" or "videonote";
    public bool IsVoice => MediaKind == "voice";
    public bool IsArchive => ArchiveNames.IsArchive(FileName, MimeType);
    public bool IsAudio => !IsArchive && (MimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
        || new[] { ".mp3", ".m4b", ".m4a", ".aac", ".flac", ".ogg", ".opus", ".wav" }
            .Contains(Path.GetExtension(FileName), StringComparer.OrdinalIgnoreCase));
}

internal static class ArchiveNames
{
    private static readonly string[] Extensions = [".zip", ".rar", ".7z"];
    public static bool IsArchive(string fileName, string mime)
        => Extensions.Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase)
           || mime is "application/zip" or "application/x-rar-compressed" or "application/vnd.rar" or "application/x-7z-compressed"
           || IsPartOfMultiVolume(fileName);

    public static bool IsPartOfMultiVolume(string fileName)
        => Regex.IsMatch(fileName, @"\.(part\d+\.rar|r\d{2}|z\d{2}|\d{3})$", RegexOptions.IgnoreCase);
}

/// <summary>A book as the catalogue sees it before it becomes a library card.</summary>
public sealed record TelegramBook(
    long ChatId,
    string ChatTitle,
    string Title,
    string Author,
    string Description,
    bool NeedsReview,
    string? ReviewReason,
    IReadOnlyList<TelegramMediaItem> Files)
{
    public string Id => AudiobookIds.ForTelegram(ChatId, Files.Min(f => f.MessageId));
    public bool IsArchive => Files.Count == 1 && Files[0].IsArchive;
    public long TotalBytes => Files.Sum(f => f.SizeBytes);
    public int DurationSeconds => Files.Sum(f => f.DurationSeconds);
}

/// <summary>
/// Turns raw chat files into books. Several files become ONE book only on strong evidence
/// (same Telegram media group, or a clean unbroken numbered series); anything uncertain
/// stays separate and is flagged "Needs review". Files Telegram marks as protected are never listed.
/// </summary>
public static partial class TelegramCatalogueBuilder
{
    public const string ReviewStatus = "Needs review";
    public const string SourceStatus = "Telegram";

    public static IReadOnlyList<TelegramBook> Build(long chatId, string chatTitle, IEnumerable<TelegramMediaItem> items,
        IReadOnlyList<List<long>>? manualGroups = null, bool manualOnly = false)
    {
        var usable = items
            .Where(i => !i.IsProtected && (i.IsAudio || i.IsArchive))
            .GroupBy(i => i.MessageId).Select(g => g.First())
            .OrderBy(i => i.MessageId).ToList();
        var books = new List<TelegramBook>();
        var consumed = new HashSet<long>();

        // 0. Books the user assembled by hand always win over automatic grouping.
        foreach (var manual in manualGroups ?? [])
        {
            // Hand-made books keep exactly the order the user selected the files in.
            var byId = usable.ToDictionary(i => i.MessageId);
            var files = manual.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
            if (files.Count == 0) continue;
            foreach (var f in files) consumed.Add(f.MessageId);
            books.Add(Make(chatId, chatTitle, files, needsReview: false, reason: null));
        }
        if (manualOnly) return books.OrderBy(b => b.Files.Min(f => f.MessageId)).ToList();

        // 1. Strong evidence: a Telegram media group (album) of audio files.
        foreach (var group in usable.Where(i => i.GroupedId != 0 && i.IsAudio).GroupBy(i => i.GroupedId))
        {
            var files = Order(group.ToList());
            foreach (var f in files) consumed.Add(f.MessageId);
            books.Add(Make(chatId, chatTitle, files, needsReview: false, reason: null));
        }

        // 2. Archives are always one book each; split volumes need a human look.
        foreach (var archive in usable.Where(i => i.IsArchive))
        {
            consumed.Add(archive.MessageId);
            var split = ArchiveNames.IsPartOfMultiVolume(archive.FileName);
            books.Add(Make(chatId, chatTitle, [archive], split,
                split ? "Part of a multi-volume archive. Download all volumes first." : null));
        }

        // 3. Numbered series without an album: group only when the numbers are clean.
        var loose = usable.Where(i => !consumed.Contains(i.MessageId) && i.IsAudio).ToList();
        var candidates = loose
            .Select(i => (Item: i, Key: SeriesKey(i), Number: TrailingNumber(i.FileName)))
            .Where(x => x.Key is not null && x.Number is not null)
            .GroupBy(x => x.Key!);
        var flagged = new HashSet<long>();
        foreach (var series in candidates)
        {
            var runs = SplitByTime(series.OrderBy(x => x.Item.MessageId).ToList(), TimeSpan.FromHours(24));
            foreach (var run in runs)
            {
                if (run.Count < 2) continue;
                var numbers = run.Select(x => x.Number!.Value).OrderBy(n => n).ToList();
                var clean = numbers.Distinct().Count() == numbers.Count && numbers[^1] - numbers[0] + 1 == numbers.Count;
                if (clean && run.Count >= 3)
                {
                    var files = run.OrderBy(x => x.Number).Select(x => x.Item).ToList();
                    foreach (var f in files) consumed.Add(f.MessageId);
                    books.Add(Make(chatId, chatTitle, files, false, null));
                }
                else
                {
                    foreach (var x in run) flagged.Add(x.Item.MessageId);
                }
            }
        }

        // 4. Everything else is its own book; numbered look-alikes are flagged instead of guessed.
        foreach (var item in loose.Where(i => !consumed.Contains(i.MessageId)))
        {
            var review = flagged.Contains(item.MessageId);
            books.Add(Make(chatId, chatTitle, [item], review,
                review ? "Looks like part of a numbered series, but the parts are incomplete or out of order." : null));
        }

        return books.OrderBy(b => b.Files.Min(f => f.MessageId)).ToList();
    }

    private static List<TelegramMediaItem> Order(List<TelegramMediaItem> files)
    {
        var numbers = files.Select(f => TrailingNumber(f.FileName) ?? LeadingNumber(f.FileName)).ToList();
        return numbers.All(n => n is not null)
            ? files.Zip(numbers, (f, n) => (f, n)).OrderBy(x => x.n).Select(x => x.f).ToList()
            : files.OrderBy(f => f.MessageId).ToList();
    }

    private static List<List<(TelegramMediaItem Item, string? Key, int? Number)>> SplitByTime(
        List<(TelegramMediaItem Item, string? Key, int? Number)> sorted, TimeSpan gap)
    {
        var runs = new List<List<(TelegramMediaItem, string?, int?)>>();
        foreach (var x in sorted)
        {
            if (runs.Count == 0 || x.Item.Date - runs[^1][^1].Item1.Date > gap) runs.Add([]);
            runs[^1].Add(x);
        }
        return runs;
    }

    private static string? SeriesKey(TelegramMediaItem item)
    {
        var stem = TrailingStem(item.FileName);
        return string.IsNullOrWhiteSpace(stem) ? null : stem.ToLowerInvariant() + "|" + item.Performer.Trim().ToLowerInvariant();
    }

    private static TelegramBook Make(long chatId, string chatTitle, List<TelegramMediaItem> files, bool needsReview, string? reason)
    {
        var first = files[0];
        var author = files.Select(f => f.Performer.Trim()).FirstOrDefault(p => p.Length > 0) ?? string.Empty;
        string title;
        if (files.Count == 1)
        {
            title = Pick(first.AudioTitle, FirstLine(first.Caption), CleanName(first.FileName));
            if (author.Length == 0 && SplitAuthorTitle(CleanName(first.FileName)) is { } at && string.IsNullOrWhiteSpace(first.AudioTitle))
            {
                author = at.Author;
                if (string.IsNullOrWhiteSpace(FirstLine(first.Caption))) title = at.Title;
            }
        }
        else
        {
            var caption = files.Select(f => FirstLine(f.Caption)).FirstOrDefault(c => c.Length > 0) ?? string.Empty;
            var stem = TrailingStem(first.FileName);
            title = Pick(caption, CleanName(stem ?? string.Empty), CleanName(first.FileName));
            if (author.Length == 0 && SplitAuthorTitle(title) is { } at2) { author = at2.Author; title = at2.Title; }
        }
        var description = files.Select(f => f.Caption.Trim()).FirstOrDefault(c => c.Length > 0) ?? string.Empty;
        return new TelegramBook(chatId, chatTitle, title, author, description, needsReview, reason, files);
    }

    private static string Pick(params string[] options)
        => options.Select(o => o.Trim()).FirstOrDefault(o => o.Length > 0 && !IsGeneric(o)) ?? options.FirstOrDefault(o => o.Trim().Length > 0)?.Trim() ?? "Untitled";

    private static bool IsGeneric(string title)
        => Regex.IsMatch(title, @"^(track|audio|part|chapter|file|untitled)\s*\d*$", RegexOptions.IgnoreCase);

    private static string FirstLine(string text)
        => text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).FirstOrDefault() ?? string.Empty;

    public static string CleanName(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName).Replace('_', ' ').Replace('.', ' ');
        return Regex.Replace(stem, @"\s+", " ").Trim();
    }

    public static (string Author, string Title)? SplitAuthorTitle(string text)
    {
        var parts = text.Split(" - ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 ? (parts[0], parts[1]) : null;
    }

    public static int? TrailingNumber(string fileName)
    {
        var m = TrailingPattern().Match(CleanName(fileName));
        return m.Success && int.TryParse(m.Groups["n"].Value, out var n) ? n : null;
    }

    public static int? LeadingNumber(string fileName)
    {
        var m = LeadingPattern().Match(CleanName(fileName));
        return m.Success && int.TryParse(m.Groups["n"].Value, out var n) ? n : null;
    }

    public static string? TrailingStem(string fileName)
    {
        var m = TrailingPattern().Match(CleanName(fileName));
        return m.Success ? m.Groups["stem"].Value.Trim() : null;
    }

    [GeneratedRegex(@"^(?<stem>.*?)[\s-]*(?:(?:part|pt|track|chapter|ch|cd|disc|file)[\s-]*)?(?<n>\d{1,3})(?:\s*(?:of|/)\s*\d{1,3})?$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingPattern();

    [GeneratedRegex(@"^(?:(?:part|track|chapter|ch|cd|disc)[\s-]*)?(?<n>\d{1,3})[\s-]+", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingPattern();
}
