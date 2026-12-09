using System.Collections.ObjectModel;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

/// <summary>One episode line on the podcast episodes page and the details page.</summary>
public sealed class PodcastEpisodeRow(PodcastEpisode episode, string? coverPath = null)
{
    public string? CoverPath { get; } = coverPath;
    public PodcastEpisode Episode { get; } = episode;
    public string Title => Episode.Title;
    public string Meta => string.Join(" • ", new[] { Episode.Released, Episode.Length }.Where(s => !string.IsNullOrWhiteSpace(s)));
}

public sealed partial class MainViewModel
{
    private static readonly HttpClient PodcastHttp = new() { Timeout = TimeSpan.FromSeconds(20) };
    private readonly HashSet<string> _podcastClassified = new(StringComparer.OrdinalIgnoreCase);
    private Audiobook? _podcastParent;
    private bool _podcastBusy;
    private string _podcastStatus = string.Empty;

    public ObservableCollection<PodcastEpisodeRow> PodcastEpisodes { get; } = [];
    public Audiobook? PodcastParent => _podcastParent;
    public bool IsPodcastBusy => _podcastBusy;
    public string PodcastStatus => _podcastStatus;
    public bool HasPodcastStatus => !string.IsNullOrWhiteSpace(_podcastStatus);
    public bool IsPodcastEpisodesPage => _selectedTabIndex == 1 && OverlayFree && _libraryPage == LibraryPage.PodcastEpisodes;
    public bool IsDetailPodcast => _detailBook?.IsPodcast == true;
    public bool HasPodcastEpisodes => PodcastEpisodes.Count > 0;

    /// <summary>Tells podcasts from audiobooks (once per session per title) so the card can offer an episodes page.</summary>
    public async Task ClassifyPodcastsAsync()
    {
        try
        {
            // Do not mark an ASIN as classified until Audible actually returns it.
            // Network failures and marketplace misses must be retried on the next sync/load.
            var todo = _allBooks
                .Where(b => AudiobookIds.IsAudible(b.Id)
                    && (string.IsNullOrEmpty(b.ContentKind) || b.ContentKind == "Book") // "Book" was set by a build that could not see podcasts
                    && string.IsNullOrEmpty(b.ParentAsin)
                    && !_podcastClassified.Contains(b.Id))
                .ToList();
            if (todo.Count == 0) return;
            var asins = todo.Select(b => b.Id[(b.Id.IndexOf(':') + 1)..]).ToList();
            var found = await new AudiblePodcastCatalog(PodcastHttp).ClassifyAsync(asins);
            var changed = false;
            foreach (var book in todo)
            {
                var asin = book.Id[(book.Id.IndexOf(':') + 1)..];
                if (!found.TryGetValue(asin, out var isPodcast)) continue;
                await _repository.UpsertAsync(book with { ContentKind = isPodcast ? "Podcast" : "Audiobook" });
                _podcastClassified.Add(book.Id);
                changed = true;
            }
            if (changed) await ReloadAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Classification is a convenience; the Library keeps working without it.
        }
    }

    private async Task LoadPodcastEpisodesAsync(Audiobook parent)
    {
        _podcastParent = parent;
        PodcastEpisodes.Clear();
        _podcastBusy = true;
        _podcastStatus = string.Empty;
        RaisePodcastState();
        try
        {
            var asin = parent.Id[(parent.Id.IndexOf(':') + 1)..];
            var episodes = await new AudiblePodcastCatalog(PodcastHttp).GetEpisodesAsync(asin);
            if (_podcastParent?.Id != parent.Id) return;
            foreach (var episode in episodes) PodcastEpisodes.Add(new PodcastEpisodeRow(episode, parent.CoverImagePath));
            if (episodes.Count == 0) _podcastStatus = "No episodes were found for this podcast.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _podcastStatus = "Could not load episodes: " + ex.Message;
        }
        finally
        {
            _podcastBusy = false;
            RaisePodcastState();
        }
    }

    public void OpenPodcastEpisodesPage(Audiobook parent)
    {
        _libraryPage = LibraryPage.PodcastEpisodes;
        RaiseNavigationState();
        _ = LoadPodcastEpisodesAsync(parent);
    }

    /// <summary>Called when the details of a podcast open, so its episodes sit just below About.</summary>
    private void LoadDetailPodcastEpisodes()
    {
        OnPropertyChanged(nameof(IsDetailPodcast));
        _ = FillMissingDescriptionAsync();
        if (_detailBook is { IsPodcast: true } book) _ = LoadPodcastEpisodesAsync(book);
    }

    private void RaisePodcastState()
    {
        OnPropertyChanged(nameof(PodcastParent));
        OnPropertyChanged(nameof(IsPodcastBusy));
        OnPropertyChanged(nameof(PodcastStatus));
        OnPropertyChanged(nameof(HasPodcastStatus));
        OnPropertyChanged(nameof(HasPodcastEpisodes));
    }

    /// <summary>Creates (or reuses) the library card for one episode so it downloads like any Audible title.</summary>
    public async Task<Audiobook> EnsureEpisodeCardAsync(PodcastEpisodeRow row)
    {
        var parent = _podcastParent;
        var id = AudiobookIds.ForAudible(row.Episode.Asin);
        var parentAsin = parent is null ? string.Empty : parent.Id[(parent.Id.IndexOf(':') + 1)..];
        var existing = _allBooks.FirstOrDefault(b => b.Id == id);
        if (existing is not null)
        {
            // An episode can already exist as a generic Audible catalogue item.
            // Promote it to an episode card so sync keeps it and the UI treats it correctly.
            var episodeCard = existing with
            {
                ParentAsin = parentAsin,
                ContentKind = "Episode",
                Series = string.IsNullOrWhiteSpace(existing.Series) ? parent?.Title ?? string.Empty : existing.Series,
                CoverImagePath = string.IsNullOrWhiteSpace(existing.CoverImagePath) ? parent?.CoverImagePath : existing.CoverImagePath,
                CoverImageUrl = string.IsNullOrWhiteSpace(existing.CoverImageUrl) ? parent?.CoverImageUrl ?? string.Empty : existing.CoverImageUrl
            };
            if (episodeCard != existing)
            {
                await _repository.UpsertAsync(episodeCard);
                await ReloadAsync();
                return _allBooks.FirstOrDefault(b => b.Id == id) ?? episodeCard;
            }
            return existing;
        }

        var card = new Audiobook(id, row.Title, parent?.Author ?? string.Empty, parent?.Narrator ?? string.Empty,
            row.Episode.Length, "Podcast episode")
        {
            ParentAsin = parentAsin,
            ContentKind = "Episode",
            CoverImagePath = parent?.CoverImagePath,
            CoverImageUrl = parent?.CoverImageUrl ?? string.Empty,
            Series = parent?.Title ?? string.Empty
        };
        await _repository.UpsertAsync(card);
        await ReloadAsync();
        return _allBooks.FirstOrDefault(b => b.Id == id) ?? card;
    }

    /// <summary>
    /// Universal info rule: the account's own library data is used when it has it; whatever is missing
    /// (description, series, narrator) is then taken straight from Audible's public catalogue.
    /// </summary>
    private async Task FillMissingDescriptionAsync()
    {
        var book = _detailBook;
        if (book is null || !AudiobookIds.IsAudible(book.Id) || !string.IsNullOrWhiteSpace(book.Description)) return;
        try
        {
            var asin = book.Id[(book.Id.IndexOf(':') + 1)..];
            var info = await new AudibleCatalogLookup(PodcastHttp).GetByAsinAsync(asin);
            if (info is null || string.IsNullOrWhiteSpace(info.Description)) return;
            var current = _allBooks.FirstOrDefault(b => b.Id == book.Id) ?? book;
            await _repository.UpsertAsync(current with
            {
                Description = info.Description,
                Series = string.IsNullOrWhiteSpace(current.Series) ? info.Series : current.Series,
                Narrator = string.IsNullOrWhiteSpace(current.Narrator) ? info.Narrator : current.Narrator
            });
            await ReloadAsync();
            if (_detailBook?.Id == book.Id)
            {
                _detailBook = _allBooks.FirstOrDefault(b => b.Id == book.Id) ?? _detailBook;
                OnPropertyChanged(nameof(DetailBook));
                OnPropertyChanged(nameof(DetailBookDescription));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }
}
