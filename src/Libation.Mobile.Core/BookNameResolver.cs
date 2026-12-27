using System.Net;
using System.Text.RegularExpressions;

namespace Libation.Mobile.Core;

public readonly record struct ResolvedBookName(string Title, string Author);

/// <summary>
/// Decides a book's title and author from embedded tags and the file name. Random or placeholder
/// tag values ("Track 01", "Unknown", hash-like names) are ignored; when tags are unusable the file
/// name is parsed ("Author - Title", "Title - Author", "Title by Author").
/// </summary>
public static class BookNameResolver
{
    private static readonly HashSet<string> JunkWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "unknown", "unknown artist", "unknown album", "untitled", "title", "author", "artist", "album",
        "audio", "audiobook", "audio book", "various artists", "various", "none", "n/a", "na", "<unknown>",
        "no title", "no artist", "track", "recording", "voice", "new recording", "media", "file"
    };

    private static readonly Regex JunkPattern = new(
        @"^(track|audio|audiobook|file|disc|cd|recording|voice|rec|new recording)\s*[-_#.]?\s*\d+$|^\d+$|^[0-9a-f]{16,}$|^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$|^(img|vid|aud|ptt|dsc|mov|pxl)[-_ ]?\d[\w-]*$|^whatsapp",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex GenericPartPattern = new(
        @"^(chapter|part|section|track|disc|cd|book|volume|vol|side)\s*[-_#.]?\s*(\d+|[ivxlc]+|one|two|three|four|five|six|seven|eight|nine|ten)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex NoiseBrackets = new(
        @"[\(\[\{][^\)\]\}]*(unabridged|abridged|audiobook|audio book|kbps|mp3|m4b|m4a|hq|full|complete|narrated|read by|part\s*\d+|\d{2,3}\s*k)[^\)\]\}]*[\)\]\}]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrailingNoise = new(
        @"[\s\-–—_:,]*\b(unabridged|abridged|audiobook|audio book|full audiobook|complete audiobook)\b\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ByPattern = new(@"^(.+?)\s+by\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly string[] Separators = [" - ", " – ", " — ", " | ", " ~ "];

    private static readonly HashSet<string> TitleWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "of", "and", "to", "in", "on", "for", "how", "why", "what", "who", "when", "your",
        "my", "our", "is", "are", "with", "from", "into", "guide", "book", "story", "stories", "secrets",
        "power", "art", "rules", "habits", "life", "day", "days", "week", "year", "years", "way", "world", "part", "chapter"
    };

    private static readonly HashSet<string> NameConnectors = new(StringComparer.OrdinalIgnoreCase)
    { "de", "da", "del", "van", "von", "bin", "ibn", "al", "le", "la", "di", "st", "jr", "sr" };

    public static ResolvedBookName Resolve(
        string? tagTitle, string? album, string? artist, string? albumArtist, string? composer,
        string? fileName, string? folderName = null)
    {
        var title = Pick(tagTitle, album);
        var author = FirstUsable(artist, albumArtist, composer);

        // Tag title that itself reads "Author - Title".
        if (title is not null)
        {
            var parsedTag = Parse(title, author);
            if (parsedTag.Author is not null && author is null) { title = parsedTag.Title; author = parsedTag.Author; }
        }

        if (title is null || author is null)
        {
            foreach (var source in new[] { fileName, folderName })
            {
                var cleaned = CleanName(source);
                if (cleaned is null || IsJunk(cleaned)) continue;
                var parsed = Parse(cleaned, author);
                title ??= parsed.Title;
                author ??= parsed.Author;
                if (title is not null && author is not null) break;
            }
        }

        if (title is null)
        {
            var raw = CleanName(fileName);
            title = !string.IsNullOrWhiteSpace(raw) ? raw : "Untitled audiobook";
        }
        return new ResolvedBookName(title, author ?? string.Empty);
    }

    // ── choices ──

    private static string? Pick(string? tagTitle, string? album)
    {
        var t = Usable(tagTitle);
        var a = Usable(album);
        if (t is not null && GenericPartPattern.IsMatch(t)) t = null; // "Chapter 1" is not the book's title
        if (a is not null && GenericPartPattern.IsMatch(a)) a = null;
        return t ?? a;
    }

    private static string? FirstUsable(params string?[] values)
    {
        foreach (var v in values)
        {
            var u = Usable(v);
            if (u is not null && !GenericPartPattern.IsMatch(u)) return u;
        }
        return null;
    }

    private static string? Usable(string? value)
    {
        var cleaned = CleanName(value);
        return cleaned is null || IsJunk(cleaned) ? null : cleaned;
    }

    // ── junk and cleaning ──

    public static bool IsJunk(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        var v = value.Trim();
        if (v.Length < 2) return true;
        if (JunkWords.Contains(v) || JunkPattern.IsMatch(v)) return true;
        if (!v.Any(char.IsLetter)) return true;
        if (v.Contains("http", StringComparison.OrdinalIgnoreCase) || v.Contains("www.", StringComparison.OrdinalIgnoreCase)) return true;
        if (Regex.IsMatch(v, @"\.(mp3|m4a|m4b|aac|flac|ogg|opus|wav)$", RegexOptions.IgnoreCase)) return true;
        // A long unbroken token mixing letters and digits (hash, id) is not a name.
        if (!v.Contains(' ') && v.Length >= 14 && v.Any(char.IsDigit) && Regex.IsMatch(v, @"^[A-Za-z0-9_\-]+$")) return true;
        return false;
    }

    /// <summary>Removes extension, underscores, track numbers and "(Unabridged)"-style noise.</summary>
    public static string? CleanName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = WebUtility.HtmlDecode(value).Trim();
        v = Regex.Replace(v, @"\.(mp3|m4a|m4b|aac|flac|ogg|opus|wav)$", string.Empty, RegexOptions.IgnoreCase);
        if (!v.Contains(' ')) v = v.Replace('.', ' ');
        v = v.Replace('_', ' ');
        v = Regex.Replace(v, @"^\s*\d{1,3}\s*[-.)]\s+", string.Empty);       // leading track number
        v = NoiseBrackets.Replace(v, " ");
        v = TrailingNoise.Replace(v, string.Empty);
        v = Regex.Replace(v, @"\s{2,}", " ").Trim(' ', '-', '–', '—', '_', '.', ',', ':');
        return v.Length == 0 ? null : v;
    }

    // ── "Author - Title" parsing ──

    private static (string Title, string? Author) Parse(string text, string? knownAuthor)
    {
        var by = ByPattern.Match(text);
        if (by.Success && LooksLikeName(by.Groups[2].Value))
            return (by.Groups[1].Value.Trim(), by.Groups[2].Value.Trim());

        string[]? parts = null;
        foreach (var sep in Separators)
        {
            if (!text.Contains(sep)) continue;
            parts = text.Split(sep, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            break;
        }
        if (parts is null || parts.Length < 2) return (text, null);

        if (knownAuthor is not null)
        {
            if (Matches(parts[0], knownAuthor)) return (string.Join(" - ", parts.Skip(1)), parts[0]);
            if (Matches(parts[^1], knownAuthor)) return (string.Join(" - ", parts.Take(parts.Length - 1)), parts[^1]);
            return (text, null);
        }

        var left = LooksLikeName(parts[0]);
        var right = LooksLikeName(parts[^1]);
        if (left && !right) return (string.Join(" - ", parts.Skip(1)), parts[0]);
        if (right && !left) return (string.Join(" - ", parts.Take(parts.Length - 1)), parts[^1]);
        if (left && right && parts.Length == 2)
        {
            // Prefer the multi-word side as the person ("Dune - Frank Herbert"); otherwise "Author - Title" is the usual order.
            var leftWords = parts[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            var rightWords = parts[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            if (leftWords == 1 && rightWords >= 2) return (parts[0], parts[1]);
            return (parts[1], parts[0]);
        }
        return (text, null);
    }

    private static bool Matches(string a, string b)
    {
        var x = Normalize(a); var y = Normalize(b);
        return x.Length > 0 && y.Length > 0 && (x == y || x.Contains(y) || y.Contains(x));
    }

    private static string Normalize(string s) => Regex.Replace(s.ToLowerInvariant(), @"[^\p{L}\p{N}]+", string.Empty);

    /// <summary>1–4 capitalised words without digits or title-like words ("Brian P. Moran", "Moran, Brian").</summary>
    public static bool LooksLikeName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var v = value.Trim();
        if (v.Any(char.IsDigit) || v.Length > 48) return false;
        var people = v.Split(new[] { ',', ';', '&' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (people.Length == 0) return false;
        // "Last, First" is a single person; otherwise every listed person must look like a name.
        if (people.Length == 2 && people[0].Split(' ').Length == 1 && people[1].Split(' ').Length <= 2)
            return WordsLookLikeName(people[0]) && WordsLookLikeName(people[1]);
        return people.All(WordsLookLikeName);
    }

    private static bool WordsLookLikeName(string person)
    {
        var words = person.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length is < 1 or > 4) return false;
        var capitalised = 0;
        foreach (var word in words)
        {
            var w = word.Trim('.', ',');
            if (TitleWords.Contains(w)) return false;
            if (NameConnectors.Contains(w)) continue;
            if (w.Length == 0 || !char.IsLetter(w[0]) || !char.IsUpper(w[0])) return false;
            capitalised++;
        }
        return capitalised >= 1 && (words.Length >= 2 || capitalised == 1);
    }
}
