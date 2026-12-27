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

    /// <summary>Stable source-listing identifier, used to restore source search state after app restart.</summary>
    public string SourceReferenceId { get; init; } = string.Empty;

    /// <summary>Provider-reported playability/download state. Null means the provider did not report it.</summary>
    public bool? IsPlayableOnAudible { get; init; }
    public bool? IsDownloadedOnAudible { get; init; }

    /// <summary>True when the provider-encrypted Widevine DASH media and offline licence are cached privately by VØRATH.</summary>
    public bool IsWidevineOfflineAvailable { get; init; }

    [JsonIgnore]
    public string AudibleAvailabilityLabel => !IsProviderCatalogueEntry
        ? string.Empty
        : IsWidevineOfflineAvailable
            ? "An Audible-protected offline copy is cached. Protected Audible playback is currently disabled in VØRATH."
            : !string.IsNullOrWhiteSpace(ProtectedAudioFileName)
                ? "An encrypted AAX/AAXC backup exists. It remains protected; it is not playable in a normal audio app or in VØRATH."
                : !string.IsNullOrWhiteSpace(AudioFilePath)
                    ? "Downloaded to VØRATH and ready to play"
                    : IsPlayableOnAudible == true
                        ? (IsDownloadedOnAudible == true
                            ? "Audible reports this title downloaded"
                            : "Available to download in VØRATH")
                        : IsPlayableOnAudible == false
                            ? "Not currently playable in Audible"
                            : "Availability not reported by Audible";

    [JsonIgnore]
    public string AudibleAvailabilityShortLabel => !IsProviderCatalogueEntry
        ? string.Empty
        : IsPlayableOnAudible == true ? "AVAILABLE"
        : IsPlayableOnAudible == false ? "UNAVAILABLE"
        : "STATUS UNKNOWN";

    [JsonIgnore]
    public bool HasNoCoverArt => string.IsNullOrWhiteSpace(CoverImagePath);

    [JsonIgnore]
    public string SourceStateLabel => Source is AudiobookSource.Torrent or AudiobookSource.ArchiveOrg ? "Added" : string.Empty;

    [JsonIgnore]
    public bool HasSourceStateLabel => !string.IsNullOrWhiteSpace(SourceStateLabel);

    [JsonIgnore]
    public string DownloadActionIcon => Source is AudiobookSource.Telegram or AudiobookSource.Torrent or AudiobookSource.LibriVox
        ? (string.IsNullOrWhiteSpace(AudioFilePath) ? "⇩" : "▶")
        : Source == AudiobookSource.ArchiveOrg
            ? (!string.IsNullOrWhiteSpace(AudioFilePath) || !string.IsNullOrWhiteSpace(StreamingAudioUri) ? "▶" : "⇩")
        : !IsProviderCatalogueEntry
        ? "＋"
        : !string.IsNullOrWhiteSpace(AudioFilePath) ? "▶"
            : !string.IsNullOrWhiteSpace(ProtectedAudioFileName) ? "✓"
            : "⇩";

    /// <summary>True when the round action button plays the book (drawn as a vector icon, never an emoji).</summary>
    [JsonIgnore]
    public bool DownloadActionIsPlay => DownloadActionIcon == "▶";

    [JsonIgnore]
    public bool DownloadActionIsNotPlay => !DownloadActionIsPlay;

    [JsonIgnore]
    public string DownloadActionLabel => IsProviderCatalogueEntry
        ? !string.IsNullOrWhiteSpace(AudioFilePath) ? "▶  Play"
            : !string.IsNullOrWhiteSpace(ProtectedAudioFileName) ? "Protected backup already saved"
            : "Download protected Audible audio"
        : "Add to queue";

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

    /// <summary>Last permitted Archive.org HTTPS stream used for this item; local audio remains in AudioFilePath.</summary>
    public string? StreamingAudioUri { get; init; }
    public string? StreamingTrackTitle { get; init; }

    /// <summary>
    /// Ordered audio files when the book is made of several. Empty for ordinary single-file books,
    /// which keep using <see cref="AudioFilePath"/> only. For multi-track books AudioFilePath is the first track.
    /// </summary>
    public IReadOnlyList<AudioTrack> Tracks
    {
        get => _tracks;
        // An empty list always becomes the shared empty array so record equality
        // still holds after a JSON round trip.
        init => _tracks = value is null || value.Count == 0 ? Array.Empty<AudioTrack>() : value;
    }
    private readonly IReadOnlyList<AudioTrack> _tracks = Array.Empty<AudioTrack>();

    [JsonIgnore]
    public bool IsMultiTrack => Tracks.Count > 1;

    /// <summary>Exact length of the audio in milliseconds when known (0 when unknown).</summary>
    public long DurationMilliseconds { get; init; }

    /// <summary>Last known playback position in milliseconds for resuming local audio. For multi-track books this is the position on the whole-book timeline.</summary>
    public long PlaybackPositionMilliseconds { get; init; }

    /// <summary>UTC ticks of the last time this book was played; 0 when unknown (older data).</summary>
    public long LastPlayedUtcTicks { get; init; }

    /// <summary>"Podcast" for an Audible podcast parent, "Book" for an ordinary title, empty until checked.</summary>
    public string ContentKind { get; init; } = string.Empty;
    public string Language { get; init; } = string.Empty;
    /// <summary>Free-text release date shown and edited as typed (empty = unknown).</summary>
    public string ReleaseDate { get; init; } = string.Empty;

    /// <summary>For a downloaded podcast episode: the ASIN of the podcast it belongs to.</summary>
    public string ParentAsin { get; init; } = string.Empty;

    [JsonIgnore] public bool IsPodcast => ContentKind == "Podcast";
    [JsonIgnore] public bool IsNotPodcast => !IsPodcast;
    /// <summary>A podcast or one of its episodes: both are labelled "Podcast" on cards.</summary>
    [JsonIgnore] public bool IsPodcastItem => ContentKind is "Podcast" or "Episode";

    /// <summary>When the audio was downloaded (UTC ticks); 0 when unknown. Newest downloads are listed first.</summary>
    public long DownloadedUtcTicks { get; init; }
    /// <summary>When the book first entered the library (scan, import, sync or download). 0 = before this was tracked.</summary>
    public long AddedUtcTicks { get; init; }
    /// <summary>Sort key for "newest added first".</summary>
    [JsonIgnore] public long NewestFirstTicks => Math.Max(AddedUtcTicks, DownloadedUtcTicks);

    /// <summary>Local listening state: Not started, In progress, or Finished.</summary>
    public string ListeningStatus { get; init; } = "Not started";

    /// <summary>Original imported or downloaded file size in bytes, when available.</summary>
    public long FileSizeBytes { get; init; }

    /// <summary>For a Telegram file not yet downloaded: what it is (ZIP, M4B, MP3…). Shown before the size until the audio is on the device.</summary>
    public string SourceFileType { get; init; } = string.Empty;

    [JsonIgnore]
    public string FileSizeLabel
    {
        get
        {
            if (FileSizeBytes <= 0) return string.Empty;
            var size = FileSizeBytes < 1024L * 1024 * 1024
                ? $"{FileSizeBytes / (1024d * 1024):0.0} MB"
                : $"{FileSizeBytes / (1024d * 1024 * 1024):0.00} GB";
            return string.IsNullOrWhiteSpace(SourceFileType) || !string.IsNullOrWhiteSpace(AudioFilePath)
                ? size
                : $"{SourceFileType} · {size}";
        }
    }

    /// <summary>
    /// Name and destination folder of an Audible file saved with provider DRM.
    /// These fields describe an encrypted backup only; they are never used as
    /// the local player's AudioFilePath.
    /// </summary>
    public string? ProtectedAudioFileName { get; init; }
    public string? ProtectedAudioFolderName { get; init; }
    public string? ProtectedAudioProtection { get; init; }

    /// <summary>Transient bulk-selection state; never persisted in the catalogue backup.</summary>
    [JsonIgnore]
    public bool IsSelectedForBulkAction { get; init; }

    /// <summary>Provider catalogue entries are metadata-only in VØRATH; protected Audible audio is not downloaded here.</summary>
    [JsonIgnore]
    public bool IsProviderCatalogueEntry => AudiobookIds.IsAudible(Id);

    /// <summary>Origin of this entry, derived from the id (see <see cref="AudiobookIds"/>).</summary>
    [JsonIgnore]
    public AudiobookSource Source => AudiobookIds.SourceOf(Id);

    /// <summary>UTC ticks of the last Audible add or metadata update.</summary>
    public long LastSyncedOrUpdatedUtcTicks { get; init; }

    [JsonIgnore]
    public bool IsAudioFileAvailable
    {
        get
        {
            if (string.IsNullOrWhiteSpace(AudioFilePath)) return false;
            try { return AudioPath.CanRead(AudioFilePath); }
            catch (Exception) { return false; }
        }
    }

    [JsonIgnore]
    public bool HasPlayableAudio => IsAudioFileAvailable;

    public bool CanQueueDownload => !IsProviderCatalogueEntry;

    [JsonIgnore]
    public bool CanDelete => !IsProviderCatalogueEntry && !string.Equals(Status, "Demo", StringComparison.Ordinal);
}
