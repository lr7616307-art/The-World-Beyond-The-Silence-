using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Libation.Mobile.Core;

public enum BookMatchKind
{
    None,
    /// <summary>Same id.</summary>
    ExactId,
    /// <summary>Same total size and number of files.</summary>
    SameFiles,
    /// <summary>Same normalised title, compatible author and duration.</summary>
    Metadata,
    /// <summary>More than one candidate, or too little information. Never merged automatically.</summary>
    Ambiguous
}

public sealed record BookMatch(BookMatchKind Kind, Audiobook? Book, IReadOnlyList<Audiobook> Candidates)
{
    public static BookMatch NoMatch { get; } = new(BookMatchKind.None, null, Array.Empty<Audiobook>());
}

/// <summary>What a source says about the files of a book before download (used for exact file-set matching).</summary>
public sealed record SourceFileSet(long TotalBytes, int FileCount);

/// <summary>
/// Matching order: exact source id, then identical file set, then normalised title/author/duration.
/// Anything that is not clearly one book is Ambiguous and is left for the user.
/// </summary>
public static class BookMatcher
{
    private static readonly Regex Brackets = new(@"[\(\[\{][^\)\]\}]*[\)\]\}]", RegexOptions.Compiled);
    private static readonly Regex Noise = new(@"\b(unabridged|abridged|audiobook|audio book|audio)\b", RegexOptions.Compiled);
    private static readonly Regex Separators = new(@"[^a-z0-9]+", RegexOptions.Compiled);

    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var decomposed = text.Trim().ToLowerInvariant().Replace("&", " and ").Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        var value = Brackets.Replace(sb.ToString(), " ");
        value = Noise.Replace(value, " ");
        value = Separators.Replace(value, " ").Trim();
        if (value.StartsWith("the ", StringComparison.Ordinal)) value = value[4..];
        return value;
    }

    /// <summary>Parses "5h 3m", "12h", "45m" (as shown in the library) into seconds; null when unknown.</summary>
    public static int? ParseLengthSeconds(string? length)
    {
        if (string.IsNullOrWhiteSpace(length)) return null;
        var h = Regex.Match(length, @"(\d+)\s*h", RegexOptions.IgnoreCase);
        var m = Regex.Match(length, @"(\d+)\s*m", RegexOptions.IgnoreCase);
        if (!h.Success && !m.Success) return null;
        var seconds = (h.Success ? int.Parse(h.Groups[1].Value) * 3600 : 0) + (m.Success ? int.Parse(m.Groups[1].Value) * 60 : 0);
        return seconds > 0 ? seconds : null;
    }

    public static bool SimilarDuration(int a, int b)
    {
        var tolerance = Math.Max(120, (int)(Math.Max(a, b) * 0.03));
        return Math.Abs(a - b) <= tolerance;
    }

    /// <param name="card">A Telegram/torrent card without audio.</param>
    /// <param name="locals">Books that already have audio on this device.</param>
    public static BookMatch Find(Audiobook card, IReadOnlyList<Audiobook> locals, SourceFileSet? fileSet = null)
    {
        var exact = locals.FirstOrDefault(b => b.Id == card.Id);
        if (exact is not null) return new BookMatch(BookMatchKind.ExactId, exact, [exact]);

        var pool = locals;
        if (fileSet is { TotalBytes: > 0 })
        {
            var same = locals.Where(b => b.FileSizeBytes == fileSet.TotalBytes
                && (fileSet.FileCount <= 0 || Math.Max(1, b.Tracks.Count) == fileSet.FileCount)).ToList();
            if (same.Count == 1) return new BookMatch(BookMatchKind.SameFiles, same[0], same);
            if (same.Count > 1) pool = same;
        }

        var title = Normalize(card.Title);
        if (title.Length == 0) return BookMatch.NoMatch;
        var cardAuthor = Normalize(card.Author);
        var cardSeconds = ParseLengthSeconds(card.Length);

        var strong = new List<Audiobook>();
        var uncertain = new List<Audiobook>();
        foreach (var local in pool)
        {
            if (Normalize(local.Title) != title) continue;
            var localSeconds = ParseLengthSeconds(local.Length);
            var bothDurations = cardSeconds is not null && localSeconds is not null;
            if (bothDurations && !SimilarDuration(cardSeconds!.Value, localSeconds!.Value)) continue; // another recording
            var localAuthor = Normalize(local.Author);
            if (cardAuthor.Length > 0 && localAuthor.Length > 0)
            {
                if (cardAuthor != localAuthor) continue;
                strong.Add(local);
            }
            else if (bothDurations) strong.Add(local);   // author unknown but the length agrees
            else uncertain.Add(local);
        }
        if (strong.Count == 1 && uncertain.Count == 0) return new BookMatch(BookMatchKind.Metadata, strong[0], strong);
        var all = strong.Concat(uncertain).ToList();
        return all.Count == 0 ? BookMatch.NoMatch : new BookMatch(BookMatchKind.Ambiguous, null, all);
    }
}
