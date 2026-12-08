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
    string MagnetLink = "");

public interface IAudiobookBayCatalogue
{
    Task<IReadOnlyList<AudiobookBayBook>> SearchAsync(string query, CancellationToken cancellationToken = default);
    Task<AudiobookBayBook> GetDetailsAsync(AudiobookBayBook book, CancellationToken cancellationToken = default);
}
