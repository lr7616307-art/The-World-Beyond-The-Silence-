using System.Text.Json.Serialization;

namespace Libation.Mobile.Core;

public sealed record Audiobook(
    string Id,
    string Title,
    string Author,
    string Narrator,
    string Length,
    string Status)
{
    /// <summary>Optional catalogue metadata; added as init-only fields for backward-compatible local JSON data.</summary>
    public string Series { get; init; } = string.Empty;
    public string Genre { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;

    /// <summary>HTTPS cover-art URL supplied by the catalogue provider; local imported artwork remains separate.</summary>
    public string CoverImageUrl { get; init; } = string.Empty;

    /// <summary>Chapter markers in playback order. Existing catalogues without this field load as an empty list.</summary>
    public IReadOnlyList<AudiobookChapter> Chapters { get; init; } = Array.Empty<AudiobookChapter>();

    /// <summary>Absolute path to app-managed local cover artwork, if present.</summary>
    public string? CoverImagePath { get; init; }

    [JsonIgnore]
    public bool HasSeries => !string.IsNullOrWhiteSpace(Series);

    [JsonIgnore]
    public bool HasGenre => !string.IsNullOrWhiteSpace(Genre);

    /// <summary>Absolute path to an imported, app-managed local audio file, if present.</summary>
    public string? AudioFilePath { get; init; }

    /// <summary>Last known playback position in milliseconds for resuming local audio.</summary>
    public long PlaybackPositionMilliseconds { get; init; }

    /// <summary>Local listening state: Not started, In progress, or Finished.</summary>
    public string ListeningStatus { get; init; } = "Not started";

    /// <summary>Original imported file size in bytes, when available.</summary>
    public long FileSizeBytes { get; init; }

    /// <summary>Transient bulk-selection state; never persisted in the catalogue backup.</summary>
    [JsonIgnore]
    public bool IsSelectedForBulkAction { get; init; }

    /// <summary>Entries synced from the Audible account; they can be downloaded once, then play locally.</summary>
    [JsonIgnore]
    public bool IsProviderCatalogueEntry => Id.StartsWith("provider:", StringComparison.Ordinal);

    [JsonIgnore]
    public bool CanQueueDownload => !HasLocalAudio;

    [JsonIgnore]
    public bool HasLocalAudio => !string.IsNullOrWhiteSpace(AudioFilePath);

    [JsonIgnore]
    public string DownloadActionLabel => !IsProviderCatalogueEntry
        ? "Add to queue"
        : HasLocalAudio ? "Downloaded" : "Download";

    [JsonIgnore]
    public bool CanDelete => !string.Equals(Status, "Demo", StringComparison.Ordinal);
}
