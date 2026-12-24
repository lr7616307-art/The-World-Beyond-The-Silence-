namespace Libation.Mobile.Core.ArchiveOrg;

/// <summary>Search criteria for the Internet Archive advanced-search catalogue.</summary>
public sealed record ArchiveOrgSearchQuery(
    string Query,
    int Page = 1,
    int Rows = 50,
    string? Sort = null,
    IReadOnlyList<string>? Fields = null);

/// <summary>A possibly sparse search result. Archive.org may omit fields for some records.</summary>
public sealed record ArchiveOrgSearchItem(
    string Identifier,
    string? Title = null,
    string? Description = null,
    IReadOnlyList<string>? Creators = null,
    IReadOnlyList<string>? Subjects = null,
    string? Mediatype = null,
    string? Date = null,
    string? Collection = null)
{
    public string DisplayTitle => !string.IsNullOrWhiteSpace(Title) &&
        !string.Equals(Title.Trim(), Identifier, StringComparison.OrdinalIgnoreCase)
        ? Title.Trim() : "Untitled audiobook";
    public string DisplayCreator => Creators?.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "Author not listed";
    public string DisplayNarrator => string.IsNullOrWhiteSpace(Narrator) ? string.Empty : "Narrator · " + Narrator;
    public string DisplayLanguageFormat => string.Join(" · ", new[] { Language }.Concat(AudioFormats(Format))
        .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!.Trim())
        .Distinct(StringComparer.OrdinalIgnoreCase));

    /// <summary>Archive.org lists every derivative file type; only real audio formats are shown to the user.</summary>
    public static IEnumerable<string> AudioFormats(string? formats)
    {
        if (string.IsNullOrWhiteSpace(formats)) yield break;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in formats.Split(','))
        {
            var value = raw.Trim().ToLowerInvariant();
            string? label =
                value.Contains("m4b") ? "M4B" :
                value.Contains("mp3") ? "MP3" :
                value.Contains("m4a") ? "M4A" :
                value.Contains("ogg") ? "Ogg" :
                value.Contains("flac") ? "FLAC" :
                value.Contains("wav") ? "WAV" :
                value.Contains("aac") ? "AAC" : null;
            if (label is not null && seen.Add(label)) yield return label;
        }
    }
    public string? Narrator { get; init; }
    public string? Language { get; init; }
    public string? Format { get; init; }
}

/// <summary>One page of catalogue results and the server-reported total hit count.</summary>
public sealed record ArchiveOrgSearchPage(
    IReadOnlyList<ArchiveOrgSearchItem> Items,
    int Page,
    int Rows,
    long TotalResults);

/// <summary>Full item metadata. All catalogue fields are optional except the stable identifier.</summary>
public sealed record ArchiveOrgItemMetadata(
    string Identifier,
    string? Title = null,
    string? Description = null,
    IReadOnlyList<string>? Creators = null,
    IReadOnlyList<string>? Subjects = null,
    IReadOnlyList<string>? Languages = null,
    IReadOnlyList<string>? Publishers = null,
    IReadOnlyList<string>? Dates = null,
    IReadOnlyList<string>? Collections = null,
    IReadOnlyList<string>? Mediatypes = null,
    IReadOnlyList<string>? Rights = null,
    IReadOnlyDictionary<string, string>? AdditionalMetadata = null,
    IReadOnlyList<ArchiveOrgFile>? Files = null,
    ArchiveOrgAccessStatus AccessStatus = ArchiveOrgAccessStatus.Unknown);

/// <summary>Archive.org file metadata, including revision/version information when supplied.</summary>
public sealed record ArchiveOrgFile(
    string Name,
    string? Source = null,
    string? Format = null,
    long? SizeBytes = null,
    string? Md5 = null,
    string? Sha1 = null,
    long? ModifiedUnixTime = null,
    string? Version = null,
    string? OriginalName = null,
    bool? IsPrivate = null,
    bool? IsEncrypted = null,
    IReadOnlyDictionary<string, string>? AdditionalMetadata = null);

/// <summary>An ordered playable audio resource resolved from an item's file metadata.</summary>
public sealed record ArchiveOrgAudioTrack(
    string FileName,
    string? Title = null,
    int Order = 0,
    long? DurationMilliseconds = null,
    long? SizeBytes = null,
    string? Format = null,
    string? Version = null,
    IReadOnlyList<ArchiveOrgChapter>? Chapters = null)
{
    public string DisplaySize => SizeBytes is long bytes ? FormatSize(bytes) : "Size unavailable";

    private static string FormatSize(long bytes)
    {
        if (bytes < 0) return "Size unavailable";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024d:0.##} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024):0.##} MB";
        return $"{bytes / (1024d * 1024 * 1024):0.##} GB";
    }
}

/// <summary>Optional chapter timing supplied by a catalogue or embedded track manifest.</summary>
public sealed record ArchiveOrgChapter(string? Title, long? StartPositionMilliseconds, int Order = 0);

/// <summary>Access state reported or inferred for an Archive.org item or file.</summary>
public enum ArchiveOrgAccessStatus
{
    Unknown = 0,
    Public = 1,
    Restricted = 2,
    Authenticated = 3,
    Unavailable = 4
}

/// <summary>Explicit result of evaluating whether an item or file can be accessed.</summary>
public sealed record ArchiveOrgAccessDecision(
    ArchiveOrgAccessStatus Status,
    bool IsAllowed,
    string? Reason = null,
    bool RequiresAuthentication = false,
    Uri? AccessUri = null)
{
    /// <summary>Explicit operation-specific grants. Null preserves compatibility with simple custom providers.</summary>
    public bool? CanDownload { get; init; }
    public bool? CanStream { get; init; }

    public bool AllowsDownload => IsAllowed && (CanDownload ?? true);
    public bool AllowsStreaming => IsAllowed && (CanStream ?? true);
}

/// <summary>Stable Archive.org identifiers used by VØRATH. Does not modify AudiobookSource.</summary>
public static class ArchiveOrgIds
{
    public const string Prefix = "archiveorg:";

    public static bool IsArchiveOrg(string? id)
        => id is not null && id.StartsWith(Prefix, StringComparison.Ordinal);

    public static string ForItem(string identifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        var normalized = identifier.Trim();
        if (normalized.StartsWith(Prefix, StringComparison.Ordinal))
            normalized = normalized[Prefix.Length..];
        if (normalized.Length == 0 || normalized.Contains(':'))
            throw new ArgumentException("A valid Archive.org item identifier is required.", nameof(identifier));
        return Prefix + normalized;
    }

    public static bool TryGetIdentifier(string? id, out string identifier)
    {
        identifier = string.Empty;
        if (!IsArchiveOrg(id)) return false;
        var value = id![Prefix.Length..].Trim();
        if (value.Length == 0 || value.Contains(':')) return false;
        identifier = value;
        return true;
    }
}
