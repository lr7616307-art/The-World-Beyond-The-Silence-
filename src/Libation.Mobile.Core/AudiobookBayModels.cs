using System.Text.Json.Serialization;

namespace Libation.Mobile.Core;

/// <summary>Catalogue metadata returned by AudioBook Bay. It contains no downloaded audio.</summary>
public sealed record AudiobookBayBook(
    string Id,
    string Title,
    string Author,
    string DetailsUrl,
    string CoverImageUrl = "",
    string Category = "",
    string Language = "",
    string Uploader = "",
    string Posted = "",
    string Format = "",
    string Bitrate = "",
    long FileSizeBytes = 0,
    string Description = "",
    string InfoHash = "",
    string MagnetLink = "")
{
    /// <summary>Read-by narrator text extracted from the listing's details page.</summary>
    public string Narrator { get; init; } = string.Empty;
    public string? CoverPath { get; init; }

    [JsonIgnore] public bool IsAdded { get; init; }
    [JsonIgnore] public bool IsAdding { get; init; }
    [JsonIgnore] public bool IsActionEnabled => !IsAdding;
    [JsonIgnore] public string ActionLabel => IsAdding ? "Adding…" : IsAdded ? "Download" : "Add";
    [JsonIgnore] public bool HasAdded => IsAdded;
    [JsonIgnore] public string StateLabel => IsAdded ? "Added" : string.Empty;

    public bool HasCover => !string.IsNullOrWhiteSpace(CoverPath) || !string.IsNullOrWhiteSpace(CoverImageUrl);
    public bool HasLocalCover => !string.IsNullOrWhiteSpace(CoverPath);
    public bool HasNoLocalCover => !HasLocalCover;
    public bool HasNarrator => !string.IsNullOrWhiteSpace(Narrator);
    public bool HasLanguage => !string.IsNullOrWhiteSpace(Language);
    public bool HasPosted => !string.IsNullOrWhiteSpace(Posted);
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public string DescriptionPreview
    {
        get
        {
            var text = System.Text.RegularExpressions.Regex.Replace(Description ?? string.Empty, @"\s+", " ").Trim();
            return text.Length > 240 ? text[..240].TrimEnd() + "…" : text;
        }
    }
    public string DescriptionLabel => string.IsNullOrWhiteSpace(Description) ? "No description was provided with this listing." : Description;
    public string FileSizeLabel => FileSizeBytes > 0 ? FormatSize(FileSizeBytes) : "File size not provided";
    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }
}

public sealed record AudiobookBaySearchPage(
    IReadOnlyList<AudiobookBayBook> Books,
    int PageNumber,
    int? NextPageNumber,
    int? LastPageNumber = null);

public interface IAudiobookBayCatalogue
{
    Task<IReadOnlyList<AudiobookBayBook>> SearchAsync(string query, CancellationToken cancellationToken = default);
    async Task<AudiobookBaySearchPage> SearchPageAsync(string query, int pageNumber, CancellationToken cancellationToken = default)
        => new(await SearchAsync(query, cancellationToken), pageNumber, null);
    Task<AudiobookBayBook> GetDetailsAsync(AudiobookBayBook book, CancellationToken cancellationToken = default);
}
