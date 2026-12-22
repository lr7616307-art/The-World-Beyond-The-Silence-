using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Net;
using System.Text.RegularExpressions;
using Libation.Mobile.Core.ArchiveOrg;

namespace Libation.Mobile.UI.ViewModels;

public sealed class ArchiveOrgViewModel : INotifyPropertyChanged
{
    private readonly IArchiveOrgCatalogueService catalogue;
    private readonly IArchiveOrgAccessService access;
    private readonly IArchiveOrgFileResolver resolver;
    private readonly IArchiveOrgStreamingService streaming;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<ArchiveOrgSearchItem> recent = [];
    private readonly HashSet<string> libraryIdentifiers = new(StringComparer.OrdinalIgnoreCase);
    private int page = 1;
    private bool hasMore, loading, loadingMore, detailsVisible, downloadVisible, evaluating, inLibrary, addingToLibrary;
    private string section = "Discover", searchText = "", category = "Audiobooks", language = "Any language", subject = "Any subject", format = "Any format", media = "Audiobooks", sort = "Relevance", scope = "Complete audiobook", status = "";
    private ArchiveOrgItemMetadata? selected;
    private ArchiveOrgAccessDecision? itemAccess;
    private ArchiveOrgAudioTrack? selectedTrack;
    private ArchiveOrgAccessDecision? trackAccess;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<ArchiveOrgItemMetadata, ArchiveOrgAudioTrack, Uri>? PlayTrackRequested;
    public event Action<ArchiveOrgItemMetadata>? DownloadItemRequested;
    public event Action<ArchiveOrgItemMetadata, ArchiveOrgAudioTrack>? DownloadTrackRequested;
    public event Action<ArchiveOrgItemMetadata, IReadOnlyList<ArchiveOrgAudioTrack>>? DownloadTracksRequested;
    public event Action<ArchiveOrgItemMetadata>? AddToLibraryRequested;
    public event Action<Uri>? OpenOriginalRequested;
    public event Action<string>? ShareRequested;

    public ObservableCollection<ArchiveOrgSearchItem> Results { get; } = [];
    public ObservableCollection<ArchiveOrgSearchItem> RecentlyDiscovered { get; } = [];
    public ObservableCollection<ArchiveOrgAudioTrack> Tracks { get; } = [];
    public ObservableCollection<ArchiveOrgTrackGroup> TrackGroups { get; } = [];
    public ObservableCollection<ArchiveOrgTrackSelection> SelectableTracks { get; } = [];
    public ObservableCollection<string> Formats { get; } = [];

    public ArchiveOrgViewModel(IArchiveOrgCatalogueService catalogue, IArchiveOrgAccessService access, IArchiveOrgFileResolver resolver, IArchiveOrgStreamingService streaming)
    { this.catalogue = catalogue; this.access = access; this.resolver = resolver; this.streaming = streaming; }

    public string SearchText { get => searchText; set => Set(ref searchText, value); }
    public string SelectedCategory => category;
    public string LanguageFilter { get => language; set => Set(ref language, value); }
    public string SubjectFilter { get => subject; set => Set(ref subject, value); }
    public string FormatFilter { get => format; set => Set(ref format, value); }
    public string MediaFilter { get => media; set => Set(ref media, value); }
    public string Sort { get => sort; set => Set(ref sort, value); }
    public string DownloadScope { get => scope; set { if (Set(ref scope, value)) Raise(nameof(DownloadEstimate)); } }
    public bool IsLoading { get => loading; private set { if (Set(ref loading, value)) Raise(nameof(IsBusy)); Raise(nameof(HasNoResults)); } }
    public bool IsLoadingMore { get => loadingMore; private set { if (Set(ref loadingMore, value)) Raise(nameof(IsBusy)); } }
    public bool IsBusy => loading || loadingMore;
    public bool HasMore { get => hasMore; private set => Set(ref hasMore, value); }
    public bool IsDetailsVisible { get => detailsVisible; private set { if (Set(ref detailsVisible, value)) RaiseSectionVisibility(); } }
    public bool IsDownloadSelectionVisible { get => downloadVisible; private set { if (Set(ref downloadVisible, value)) RaiseSectionVisibility(); } }
    public bool IsSearchVisible => !detailsVisible && !downloadVisible;
    public bool IsDiscoverVisible => !detailsVisible && !downloadVisible && section == "Discover";
    public bool IsSearchSectionVisible => !detailsVisible && !downloadVisible && section == "Search";
    public bool IsCatalogueSectionVisible => !detailsVisible && !downloadVisible && section == "Catalogue";

    public void OpenSearchSection()
    {
        section = "Search";
        Results.Clear();
        page = 1;
        HasMore = false;
        TotalResults = 0;
        StatusMessage = "";
        Raise(nameof(TotalResults));
        Raise(nameof(HasNoResults));
        RaiseSectionVisibility();
    }

    public async Task OpenCatalogueSectionAsync()
    {
        section = "Catalogue";
        searchText = "";
        category = "Audiobooks";
        sort = "Newest";
        media = "Audiobooks";
        Raise(nameof(MediaFilter));
        Raise(nameof(SearchText));
        Raise(nameof(SelectedCategory));
        Raise(nameof(Sort));
        RaiseSectionVisibility();
        await SearchAsync();
    }

    public void OpenDiscoverSection()
    {
        section = "Discover";
        RaiseSectionVisibility();
    }

    private void RaiseSectionVisibility()
    {
        Raise(nameof(IsDiscoverVisible));
        Raise(nameof(IsSearchSectionVisible));
        Raise(nameof(IsCatalogueSectionVisible));
        Raise(nameof(IsSearchVisible));
    }
    public bool IsEvaluatingAccess { get => evaluating; private set => Set(ref evaluating, value); }
    public string StatusMessage { get => status; private set { if (Set(ref status, value)) Raise(nameof(HasNoResults)); } }
    public bool HasNoResults => !IsLoading && Results.Count == 0 && !string.IsNullOrWhiteSpace(StatusMessage);
    public long TotalResults { get; private set; }
    public ArchiveOrgItemMetadata? SelectedItem { get => selected; private set => Set(ref selected, value); }
    public ArchiveOrgAccessDecision? ItemAccess { get => itemAccess; private set => Set(ref itemAccess, value); }
    public ArchiveOrgAudioTrack? SelectedTrack { get => selectedTrack; private set { if (Set(ref selectedTrack, value)) Raise(nameof(SelectedTrackDisplay)); } }
    public string SelectedTrackDisplay => SelectedTrack is null ? "No version selected" : $"{SelectedTrack.Format ?? "Audio"} · {SelectedTrack.Version ?? "Original"}";
    public int SelectedVersionCount => SelectableTracks.Count(entry => entry.IsSelected);
    public ArchiveOrgAccessDecision? SelectedTrackAccess { get => trackAccess; private set => Set(ref trackAccess, value); }
    public string ItemTitle => selected?.Title ?? selected?.Identifier ?? "Archive.org item";
    public string ItemAuthor => Join(selected?.Creators);
    public string ItemNarrator => Meta("narrator", "narrators", "contributor");
    public string ItemDescription => CleanDescription(selected?.Description);
    public string ItemLanguage => Join(selected?.Languages);
    public string ItemYear => Join(selected?.Dates);
    public string ItemSubjects => Join(selected?.Subjects);
    public string ItemRights => Join(selected?.Rights);
    public string ItemIdentifier => selected?.Identifier ?? "";
    public string AccessLabel => ItemAccess?.Status switch { ArchiveOrgAccessStatus.Public => "Public access", ArchiveOrgAccessStatus.Authenticated => "Authentication required", ArchiveOrgAccessStatus.Restricted => "Restricted access", ArchiveOrgAccessStatus.Unavailable => "Unavailable", _ => "Access unknown" };
    public string AccessExplanation => ItemAccess?.Reason ?? "Access is checked before playback and download.";
    public bool CanListen => ItemAccess?.AllowsStreaming == true && Tracks.Count > 0;
    public bool CanDownload => ItemAccess?.AllowsDownload == true && Tracks.Count > 0;
    public bool CanAddToLibrary => selected is not null && ItemAccess?.IsAllowed == true && !inLibrary && !addingToLibrary;
    public bool IsInLibrary => inLibrary;
    public bool IsAddingToLibrary => addingToLibrary;
    public string AddToLibraryButtonLabel => inLibrary ? "✓ In Library" : addingToLibrary ? "Saving…" : "Save to library";
    public string TrackCountLabel => $"{TrackGroups.Count} chapters · {Tracks.Count} audio versions";
    public string DownloadEstimate
    {
        get
        {
            if (scope == "Individual track")
                return SelectedTrack?.SizeBytes is long individualSize
                    ? SizeLabel(individualSize)
                    : "Select a version to estimate its size";

            var selected = SelectableTracks.Where(entry => entry.IsSelected).Select(entry => entry.Track).ToArray();
            if (selected.Length == 0) return "Select audio files to calculate the total";
            var knownSizes = selected.Where(track => track.SizeBytes is >= 0).Sum(track => track.SizeBytes!.Value);
            return selected.Any(track => track.SizeBytes is null)
                ? $"At least {SizeLabel(knownSizes)} · some file sizes unavailable"
                : SizeLabel(knownSizes);
        }
    }
    public string DownloadRestriction => ItemAccess?.IsAllowed == true ? "Only access-approved audio files can be downloaded." : AccessExplanation;

    public Task InitializeAsync() { section = "Discover"; return SearchAsync(); }
    public async Task SearchAsync(bool reset = true)
    {
        if (reset) { page = 1; Results.Clear(); HasMore = false; Raise(nameof(HasNoResults)); }
        if (!await gate.WaitAsync(0)) return;
        try
        {
            if (reset) IsLoading = true; else IsLoadingMore = true;
            StatusMessage = "";
            var terms = new List<string> { "mediatype:audio" };
            if (section == "Search" && !string.IsNullOrWhiteSpace(SearchText))
                terms.Add("(" + Clean(SearchText) + ")");
            if (section == "Catalogue")
            {
                var cat = category switch
                {
                    "Audiobooks" => "collection:(audio_bookspoetry OR librivoxaudio)",
                    "Classic Literature" => "subject:(classic literature)",
                    "Science Fiction" => "subject:(science fiction)",
                    "Poetry and Stories" => "subject:(poetry OR short stories)",
                    "Radio and Drama" => "subject:(radio OR drama)",
                    "Educational Audio" => "subject:(education OR lecture)",
                    "Hindi" => "language:(Hindi OR hin)",
                    "English" => "language:(English OR eng)",
                    _ => ""
                };
                if (cat.Length > 0) terms.Add(cat);
            }
            if (language != "Any language") terms.Add("language:" + Clean(language));
            if (subject != "Any subject") terms.Add("subject:" + Clean(subject));
            if (format != "Any format") terms.Add("format:" + Clean(format));
            if (media == "Audiobooks") terms.Add("collection:(audio_bookspoetry OR librivoxaudio)");
            if (media == "Other audio") terms.Add("-collection:(audio_bookspoetry OR librivoxaudio)");
            var order = sort switch { "Newest" => "date desc", "Most downloaded" => "downloads desc", _ => null };
            var query = new ArchiveOrgSearchQuery(string.Join(" AND ", terms), page, 12, order,
                new[] { "identifier", "title", "description", "creator", "subject", "mediatype", "date", "collection", "narrator", "language", "format" });
            var result = await catalogue.SearchAsync(query);
            var ids = Results.Select(x => x.Identifier).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // Advanced Search indexes item metadata, not a reliable playable-file manifest.
            // Validate each candidate against the Metadata API and the same resolver used by
            // the details/download flow before advertising it as an audiobook.
            using var validationGate = new SemaphoreSlim(3, 3);
            var validated = await Task.WhenAll(result.Items
                .Where(x => !string.IsNullOrWhiteSpace(x.Identifier))
                .Select(async item =>
                {
                    await validationGate.WaitAsync();
                    try
                    {
                        if (string.IsNullOrWhiteSpace(item.Title) ||
                            item.Title.Trim().Equals(item.Identifier, StringComparison.OrdinalIgnoreCase))
                            return null;
                        var metadata = await catalogue.GetMetadataAsync(item.Identifier);
                        if (string.IsNullOrWhiteSpace(metadata.Title) ||
                            metadata.Title.Trim().Equals(metadata.Identifier, StringComparison.OrdinalIgnoreCase) ||
                            resolver.ResolveAudioTracks(metadata).Count == 0)
                            return null;
                        return item with
                        {
                            Title = metadata.Title,
                            Creators = metadata.Creators?.Count > 0 ? metadata.Creators : item.Creators,
                            Description = metadata.Description ?? item.Description
                        };
                    }
                    catch (Exception) { return null; }
                    finally { validationGate.Release(); }
                }));
            foreach (var item in validated.Where(x => x is not null).Cast<ArchiveOrgSearchItem>()
                         .Where(x => ids.Add(x.Identifier)))
            {
                Results.Add(item);
                recent.RemoveAll(x => x.Identifier.Equals(item.Identifier, StringComparison.OrdinalIgnoreCase));
                recent.Insert(0, item);
            }
            while (recent.Count > 12) recent.RemoveAt(recent.Count - 1);
            RecentlyDiscovered.Clear();
            foreach (var item in recent) RecentlyDiscovered.Add(item);
            TotalResults = result.TotalResults;
            Raise(nameof(TotalResults));
            HasMore = Results.Count < result.TotalResults && result.Items.Count > 0;
            page++;
            if (Results.Count == 0) StatusMessage = HasMore ? "No playable audiobooks were found on this page. Load more results to continue." : "No playable audiobooks found. Try another title, author or subject.";
            Raise(nameof(HasNoResults));
        }
        catch (Exception ex) { StatusMessage = "Archive.org results could not be loaded. " + ex.Message; }
        finally { IsLoading = false; IsLoadingMore = false; gate.Release(); }
    }

    public Task LoadMoreAsync() => HasMore && !IsBusy ? SearchAsync(false) : Task.CompletedTask;
    public async Task SelectCategoryAsync(string value)
    {
        category = value;
        media = value == "All Audio" ? "All audio" : "Audiobooks";
        Raise(nameof(SelectedCategory));
        Raise(nameof(MediaFilter));
        await SearchAsync();
    }

    public async Task OpenDetailsAsync(ArchiveOrgSearchItem item)
    {
        IsLoading = true; StatusMessage = "";
        try
        {
            var metadata = await catalogue.GetMetadataAsync(item.Identifier);
            var decision = await access.EvaluateItemAccessAsync(metadata);
            var tracks = resolver.ResolveAudioTracks(metadata)
                .OrderBy(x => x.Order)
                .ThenBy(x => ReadBitrate(x.Version ?? x.FileName) ?? int.MaxValue)
                .ThenBy(x => x.SizeBytes ?? long.MaxValue)
                .ThenBy(x => x.Format, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.FileName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            SelectedItem = metadata; ItemAccess = decision;
            inLibrary = libraryIdentifiers.Contains(metadata.Identifier);
            addingToLibrary = false;
            Raise(nameof(IsInLibrary));
            Raise(nameof(IsAddingToLibrary));
            Raise(nameof(AddToLibraryButtonLabel));
            Raise(nameof(CanAddToLibrary));
            Tracks.Clear(); foreach (var track in tracks) Tracks.Add(track);
            SelectableTracks.Clear();
            foreach (var track in tracks)
            {
                var entry = new ArchiveOrgTrackSelection(track);
                entry.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(ArchiveOrgTrackSelection.IsSelected))
                    {
                        Raise(nameof(SelectedVersionCount));
                        Raise(nameof(DownloadEstimate));
                    }
                };
                SelectableTracks.Add(entry);
            }
            TrackGroups.Clear();
            foreach (var group in tracks.GroupBy(track => track.Order).OrderBy(group => group.Key))
            {
                var versions = group
                    .OrderBy(track => ReadBitrate(track.Version ?? track.FileName) ?? int.MaxValue)
                    .ThenBy(track => track.SizeBytes ?? long.MaxValue)
                    .ThenBy(track => track.Format, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                TrackGroups.Add(new ArchiveOrgTrackGroup(group.Key, versions));
            }
            SelectRecommendedQuality();
            Formats.Clear(); foreach (var f in tracks.Select(x => x.Format).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase)) Formats.Add(f!);
            SelectedTrack = Tracks.FirstOrDefault(); SelectedTrackAccess = null;
            IsDownloadSelectionVisible = false; IsDetailsVisible = true; RaiseDetails();
        }
        catch (Exception ex) { StatusMessage = "Could not load item details. " + ex.Message; }
        finally { IsLoading = false; }
    }

    public void BackFromDetails() { IsDetailsVisible = false; IsDownloadSelectionVisible = false; SelectedItem = null; ItemAccess = null; Tracks.Clear(); RaiseDetails(); }
    public void ShowDownloadSelection()
    {
        if (!CanDownload) return;
        scope = "Selected files";
        SelectRecommendedQuality();
        SelectedTrack = Tracks.FirstOrDefault();
        IsDetailsVisible = false;
        IsDownloadSelectionVisible = true;
        RaiseDetails();
    }

    public void SelectRecommendedQuality()
    {
        foreach (var entry in SelectableTracks) entry.IsSelected = false;
        foreach (var group in SelectableTracks.GroupBy(entry => entry.Track.Order))
        {
            var preferred = group
                .OrderByDescending(entry => ReadBitrate(entry.Track.Version ?? entry.Track.FileName) ?? 0)
                .ThenByDescending(entry => entry.Track.SizeBytes ?? 0)
                .FirstOrDefault();
            if (preferred is not null) preferred.IsSelected = true;
        }
        Raise(nameof(SelectedVersionCount));
    }

    public void ClearSelectedTracks()
    {
        foreach (var entry in SelectableTracks) entry.IsSelected = false;
        Raise(nameof(SelectedVersionCount));
    }

    private static int? ReadBitrate(string value)
    {
        var match = Regex.Match(value, @"(?i)(?<rate>\d{2,4})\s*(?:kbps|kb|kbit(?:/s)?|k)");
        return match.Success && int.TryParse(match.Groups["rate"].Value, out var rate) ? rate : null;
    }

    public void BackFromDownloadSelection() { IsDownloadSelectionVisible = false; IsDetailsVisible = true; }
    public void SelectTrack(ArchiveOrgAudioTrack track)
    {
        SelectedTrack = track;
        SelectedTrackAccess = null;
        foreach (var entry in SelectableTracks.Where(entry => entry.Track.Order == track.Order))
            entry.IsSelected = ReferenceEquals(entry.Track, track) || entry.Track == track;
        Raise(nameof(SelectedVersionCount));
        Raise(nameof(DownloadEstimate));
        RaiseDetails();
    }

    public async Task PlayTrackAsync(ArchiveOrgAudioTrack? track = null)
    {
        if (SelectedItem is null || ItemAccess?.AllowsStreaming != true) return;
        track ??= SelectedTrack; if (track is null) return;
        IsEvaluatingAccess = true;
        try
        {
            var file = FileFor(track);
            var decision = await access.EvaluateFileAccessAsync(SelectedItem, file);
            SelectedTrackAccess = decision;
            if (!decision.AllowsStreaming) { StatusMessage = decision.Reason ?? "Track streaming is not authorized."; return; }
            var uri = await streaming.ResolveStreamUriAsync(SelectedItem, track);
            PlayTrackRequested?.Invoke(SelectedItem, track, uri);
        }
        catch (Exception ex) { StatusMessage = "Playback could not be prepared. " + ex.Message; }
        finally { IsEvaluatingAccess = false; }
    }

    public async Task DownloadSelectedAsync()
    {
        if (SelectedItem is null || ItemAccess?.AllowsDownload != true) return;
        IsEvaluatingAccess = true;
        try
        {
            if (scope == "Individual track")
            {
                if (SelectedTrack is null) { StatusMessage = "Select one audio version first."; return; }
                var decision = await access.EvaluateFileAccessAsync(SelectedItem, FileFor(SelectedTrack));
                SelectedTrackAccess = decision;
                if (!decision.AllowsDownload) { StatusMessage = decision.Reason ?? "Track download is not authorized."; return; }
                DownloadTrackRequested?.Invoke(SelectedItem, SelectedTrack);
            }
            else if (scope == "Selected files" || scope == "Complete audiobook")
            {
                var selected = SelectableTracks.Where(entry => entry.IsSelected).Select(entry => entry.Track).ToArray();
                if (selected.Length == 0) { StatusMessage = "Select at least one audio version to download."; return; }
                var duplicateChapters = selected.GroupBy(track => track.Order).Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
                if (duplicateChapters.Length > 0)
                {
                    StatusMessage = "Choose only one quality version for each chapter. Multiple versions of the same chapter are selected.";
                    return;
                }
                foreach (var track in selected)
                {
                    var decision = await access.EvaluateFileAccessAsync(SelectedItem, FileFor(track));
                    if (!decision.AllowsDownload)
                    {
                        SelectedTrackAccess = decision;
                        StatusMessage = decision.Reason ?? $"Track '{track.Title ?? track.FileName}' is not authorized for download.";
                        return;
                    }
                }
                DownloadTracksRequested?.Invoke(SelectedItem, selected);
                StatusMessage = $"{selected.Length} selected audio file(s) sent to Downloads.";
            }
            else
            {
                foreach (var track in Tracks)
                {
                    var decision = await access.EvaluateFileAccessAsync(SelectedItem, FileFor(track));
                    if (!decision.AllowsDownload) { StatusMessage = decision.Reason ?? "At least one track is restricted; the complete audiobook cannot be downloaded."; return; }
                }
                if (Tracks.Count > 0) DownloadItemRequested?.Invoke(SelectedItem);
            }
        }
        catch (Exception ex) { StatusMessage = "Download could not be prepared. " + ex.Message; }
        finally { IsEvaluatingAccess = false; }
    }

    public void AddToLibrary()
    {
        if (SelectedItem is null || ItemAccess?.IsAllowed != true || inLibrary || addingToLibrary) return;
        addingToLibrary = true;
        StatusMessage = "Adding audiobook to your library…";
        Raise(nameof(IsAddingToLibrary));
        Raise(nameof(AddToLibraryButtonLabel));
        Raise(nameof(CanAddToLibrary));
        AddToLibraryRequested?.Invoke(SelectedItem);
    }

    public void MarkAddedToLibrary(string identifier)
    {
        if (SelectedItem?.Identifier != identifier) return;
        libraryIdentifiers.Add(identifier);
        inLibrary = true;
        addingToLibrary = false;
        StatusMessage = "Successfully added to Free Library.";
        Raise(nameof(IsInLibrary));
        Raise(nameof(IsAddingToLibrary));
        Raise(nameof(AddToLibraryButtonLabel));
        Raise(nameof(CanAddToLibrary));
    }

    public void MarkAddToLibraryFailed(string identifier, string message)
    {
        if (SelectedItem?.Identifier != identifier) return;
        addingToLibrary = false;
        StatusMessage = "Could not add to library: " + message;
        Raise(nameof(IsAddingToLibrary));
        Raise(nameof(AddToLibraryButtonLabel));
        Raise(nameof(CanAddToLibrary));
    }
    public void OpenOriginal() { if (SelectedItem is not null) OpenOriginalRequested?.Invoke(new Uri("https://archive.org/details/" + Uri.EscapeDataString(SelectedItem.Identifier))); }
    public void ShareItem() { if (SelectedItem is not null) ShareRequested?.Invoke("https://archive.org/details/" + Uri.EscapeDataString(SelectedItem.Identifier)); }
    private ArchiveOrgFile FileFor(ArchiveOrgAudioTrack t) => SelectedItem?.Files?.FirstOrDefault(f => f.Name == t.FileName) ?? new ArchiveOrgFile(t.FileName, Format: t.Format, SizeBytes: t.SizeBytes);
    private string Meta(params string[] keys) { foreach (var key in keys) if (SelectedItem?.AdditionalMetadata?.TryGetValue(key, out var value) == true && !string.IsNullOrWhiteSpace(value)) return value; return ""; }
    private static string Clean(string value) => value.Replace(":", " ").Replace("(", " ").Replace(")", " ").Replace("\"", " ").Trim();
    private static string CleanDescription(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "No description was supplied for this item.";
        var text = Regex.Replace(value, @"(?is)<(script|style)\b.*?</\1>", " ");
        text = Regex.Replace(text, @"(?i)<br\s*/?>|</(p|div|li|h[1-6])>", Environment.NewLine);
        text = Regex.Replace(text, @"<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"[ \t]+", " ");
        text = Regex.Replace(text, @" *\r?\n *", Environment.NewLine);
        return text.Trim();
    }
    private static string Join(IEnumerable<string>? values) => values is null ? "" : string.Join(", ", values.Where(x => !string.IsNullOrWhiteSpace(x)));
    private static string SizeLabel(long n)
    {
        if (n < 0) return "Size unavailable";
        if (n < 1024) return $"{n} B";
        if (n < 1024L * 1024) return $"{n / 1024d:0.##} KB";
        if (n < 1024L * 1024 * 1024) return $"{n / (1024d * 1024):0.##} MB";
        return $"{n / (1024d * 1024 * 1024):0.##} GB";
    }
    private void RaiseDetails() { foreach (var p in new[] { nameof(ItemTitle), nameof(ItemAuthor), nameof(ItemNarrator), nameof(ItemDescription), nameof(ItemLanguage), nameof(ItemYear), nameof(ItemSubjects), nameof(ItemRights), nameof(ItemIdentifier), nameof(AccessLabel), nameof(AccessExplanation), nameof(CanListen), nameof(CanDownload), nameof(CanAddToLibrary), nameof(IsInLibrary), nameof(IsAddingToLibrary), nameof(AddToLibraryButtonLabel), nameof(TrackCountLabel), nameof(DownloadEstimate), nameof(DownloadRestriction) }) Raise(p); }
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null) { if (EqualityComparer<T>.Default.Equals(field, value)) return false; field = value; Raise(name); return true; }
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>One independently selectable encoding of an Archive.org chapter.</summary>
public sealed class ArchiveOrgTrackSelection : INotifyPropertyChanged
{
    private bool isSelected;
    public ArchiveOrgTrackSelection(ArchiveOrgAudioTrack track) => Track = track;
    public ArchiveOrgAudioTrack Track { get; }
    public string Label => $"{Track.Title ?? Track.FileName} · {Track.Format ?? "Audio"} · {Track.Version ?? "Original"} · {Track.DisplaySize}";
    public string ChapterLabel => $"Chapter {Track.Order:D2}";
    public bool IsSelected
    {
        get => isSelected;
        set
        {
            if (isSelected == value) return;
            isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// A chapter (or logical track) with its alternative encodings grouped together.
/// Each version remains independently playable and downloadable.
/// </summary>
public sealed class ArchiveOrgTrackGroup
{
    public ArchiveOrgTrackGroup(int order, IReadOnlyList<ArchiveOrgAudioTrack> versions)
    {
        Order = order;
        Versions = new ObservableCollection<ArchiveOrgAudioTrack>(versions);
        Title = versions.FirstOrDefault()?.Title ?? $"Chapter {order}";
        var firstFile = versions.FirstOrDefault()?.FileName ?? string.Empty;
        var chapterNumber = Regex.Match(Path.GetFileNameWithoutExtension(firstFile), @"(?:^|[\s._-])(?<number>\d{1,3})(?=[\s._-])");
        ChapterLabel = chapterNumber.Success && int.TryParse(chapterNumber.Groups["number"].Value, out var number)
            ? $"Chapter {number:D2}" : $"Chapter {order:D2}";
        VersionCountLabel = versions.Count == 1 ? "1 version" : $"{versions.Count} versions";
    }

    public int Order { get; }
    public string ChapterLabel { get; }
    public string Title { get; }
    public string VersionCountLabel { get; }
    public ObservableCollection<ArchiveOrgAudioTrack> Versions { get; }
}
