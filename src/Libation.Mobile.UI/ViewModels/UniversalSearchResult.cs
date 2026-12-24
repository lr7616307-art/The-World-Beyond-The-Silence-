using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Libation.Mobile.UI.ViewModels;

/// <summary>A single result from one provider in the shared Universal Search surface.</summary>
public sealed class UniversalSearchResult : INotifyPropertyChanged
{
    private string? _coverPath;
    private string _coverState = "Missing";

    public UniversalSearchResult(
        string source,
        string cacheKey,
        string title,
        string author,
        string narrator,
        string duration,
        string format,
        string subtitle,
        string coverImageUrl,
        object? providerPayload)
    {
        Source = source ?? throw new ArgumentNullException(nameof(source));
        CacheKey = cacheKey ?? string.Empty;
        Title = string.IsNullOrWhiteSpace(title) ? "Untitled audiobook" : title.Trim();
        Author = author?.Trim() ?? string.Empty;
        Narrator = narrator?.Trim() ?? string.Empty;
        Duration = duration?.Trim() ?? string.Empty;
        Format = format?.Trim() ?? string.Empty;
        Subtitle = subtitle?.Trim() ?? string.Empty;
        CoverImageUrl = coverImageUrl?.Trim() ?? string.Empty;
        ProviderPayload = providerPayload;
        _coverState = !string.IsNullOrWhiteSpace(CoverImageUrl) || IsTelegram ? "Loading" : "Missing";
    }

    public string Source { get; }
    public string CacheKey { get; }
    public string Title { get; }
    public string Author { get; }
    public string Narrator { get; }
    public string Duration { get; }
    public string Format { get; }
    public string Subtitle { get; }
    public string CoverImageUrl { get; }
    public object? ProviderPayload { get; }

    public string BadgeText => Source.ToUpperInvariant();
    public bool IsAudible => Source == "Audible";
    public bool IsTelegram => Source == "Telegram";
    public bool IsArchiveOrg => Source == "Archive.org";
    public bool IsAudiobookBay => Source == "Audiobook Bay";
    public bool IsLibriVox => Source == "LibriVox";
    public bool HasAuthor => !string.IsNullOrWhiteSpace(Author);
    public bool HasNarrator => !string.IsNullOrWhiteSpace(Narrator);
    public bool HasCover => !string.IsNullOrWhiteSpace(CoverPath);
    public bool HasNoCover => !HasCover && _coverState == "Missing";
    public bool IsCoverLoading => !HasCover && _coverState == "Loading";
    public bool HasCoverFailed => !HasCover && _coverState == "Failed";

    public void BeginCoverLoad()
    {
        if (HasCover || _coverState == "Loading") return;
        _coverState = "Loading";
        Raise(nameof(HasNoCover));
        Raise(nameof(IsCoverLoading));
        Raise(nameof(HasCoverFailed));
    }

    public void FailCoverLoad()
    {
        if (HasCover || _coverState == "Failed") return;
        _coverState = "Failed";
        Raise(nameof(HasNoCover));
        Raise(nameof(IsCoverLoading));
        Raise(nameof(HasCoverFailed));
    }
    public string MetadataLine => string.Join(" · ", new[] { Duration, Format, Subtitle }
        .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase));
    public bool HasMetadataLine => !string.IsNullOrWhiteSpace(MetadataLine);

    public string? CoverPath
    {
        get => _coverPath;
        set
        {
            if (string.Equals(_coverPath, value, StringComparison.Ordinal)) return;
            _coverPath = value;
            if (!string.IsNullOrWhiteSpace(value)) _coverState = "Available";
            Raise();
            Raise(nameof(HasCover));
            Raise(nameof(HasNoCover));
            Raise(nameof(IsCoverLoading));
            Raise(nameof(HasCoverFailed));
        }
    }

    public bool MatchesSourceFilter(string? filter)
        => string.IsNullOrWhiteSpace(filter)
           || string.Equals(filter, "All", StringComparison.OrdinalIgnoreCase)
           || string.Equals(Source, filter, StringComparison.OrdinalIgnoreCase);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
