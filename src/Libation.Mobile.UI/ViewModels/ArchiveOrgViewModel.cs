using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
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
    private int page = 1;
    private bool hasMore, loading, loadingMore, detailsVisible, downloadVisible, evaluating;
    private string searchText = "", category = "All Audio", language = "Any language", subject = "Any subject", format = "Any format", media = "Audiobooks", sort = "Relevance", scope = "Complete audiobook", status = "";
    private ArchiveOrgItemMetadata? selected;
    private ArchiveOrgAccessDecision? itemAccess;
    private ArchiveOrgAudioTrack? selectedTrack;
    private ArchiveOrgAccessDecision? trackAccess;

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action<ArchiveOrgItemMetadata, ArchiveOrgAudioTrack, Uri>? PlayTrackRequested;
    public event Action<ArchiveOrgItemMetadata>? DownloadItemRequested;
    public event Action<ArchiveOrgItemMetadata, ArchiveOrgAudioTrack>? DownloadTrackRequested;
    public event Action<ArchiveOrgItemMetadata>? AddToLibraryRequested;
    public event Action<Uri>? OpenOriginalRequested;
    public event Action<string>? ShareRequested;

    public ObservableCollection<ArchiveOrgSearchItem> Results { get; } = [];
    public ObservableCollection<ArchiveOrgSearchItem> RecentlyDiscovered { get; } = [];
    public ObservableCollection<ArchiveOrgAudioTrack> Tracks { get; } = [];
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
    public string DownloadScope { get => scope; set => Set(ref scope, value); }
    public bool IsLoading { get => loading; private set { if (Set(ref loading, value)) Raise(nameof(IsBusy)); Raise(nameof(HasNoResults)); } }
    public bool IsLoadingMore { get => loadingMore; private set { if (Set(ref loadingMore, value)) Raise(nameof(IsBusy)); } }
    public bool IsBusy => loading || loadingMore;
    public bool HasMore { get => hasMore; private set => Set(ref hasMore, value); }
    public bool IsDetailsVisible { get => detailsVisible; private set { if (Set(ref detailsVisible, value)) Raise(nameof(IsSearchVisible)); } }
    public bool IsDownloadSelectionVisible { get => downloadVisible; private set { if (Set(ref downloadVisible, value)) Raise(nameof(IsSearchVisible)); } }
    public bool IsSearchVisible => !detailsVisible && !downloadVisible;
    public bool IsEvaluatingAccess { get => evaluating; private set => Set(ref evaluating, value); }
    public string StatusMessage { get => status; private set { if (Set(ref status, value)) Raise(nameof(HasNoResults)); } }
    public bool HasNoResults => !IsLoading && Results.Count == 0 && !string.IsNullOrWhiteSpace(StatusMessage);
    public long TotalResults { get; private set; }
    public ArchiveOrgItemMetadata? SelectedItem { get => selected; private set => Set(ref selected, value); }
    public ArchiveOrgAccessDecision? ItemAccess { get => itemAccess; private set => Set(ref itemAccess, value); }
    public ArchiveOrgAudioTrack? SelectedTrack { get => selectedTrack; private set => Set(ref selectedTrack, value); }
    public ArchiveOrgAccessDecision? SelectedTrackAccess { get => trackAccess; private set => Set(ref trackAccess, value); }
    public string ItemTitle => selected?.Title ?? selected?.Identifier ?? "Archive.org item";
    public string ItemAuthor => Join(selected?.Creators);
    public string ItemNarrator => Meta("narrator", "narrators", "contributor");
    public string ItemDescription => selected?.Description ?? "No description was supplied for this item.";
    public string ItemLanguage => Join(selected?.Languages);
    public string ItemYear => Join(selected?.Dates);
    public string ItemSubjects => Join(selected?.Subjects);
    public string ItemRights => Join(selected?.Rights);
    public string ItemIdentifier => selected?.Identifier ?? "";
    public string AccessLabel => ItemAccess?.Status switch { ArchiveOrgAccessStatus.Public => "Public access", ArchiveOrgAccessStatus.Authenticated => "Authentication required", ArchiveOrgAccessStatus.Restricted => "Restricted access", ArchiveOrgAccessStatus.Unavailable => "Unavailable", _ => "Access unknown" };
    public string AccessExplanation => ItemAccess?.Reason ?? "Access is checked before playback and download.";
    public bool CanListen => ItemAccess?.AllowsStreaming == true && Tracks.Count > 0;
    public bool CanDownload => ItemAccess?.AllowsDownload == true && Tracks.Count > 0;
    public bool CanAddToLibrary => selected is not null && ItemAccess?.IsAllowed == true;
    public string TrackCountLabel => $"{Tracks.Count} audio tracks";
    public string DownloadEstimate => SelectedTrack?.SizeBytes is long n ? SizeLabel(n) : "Size not reported";
    public string DownloadRestriction => ItemAccess?.IsAllowed == true ? "Only access-approved audio files can be downloaded." : AccessExplanation;

    public Task InitializeAsync() => SearchAsync();
    public async Task SearchAsync(bool reset = true)
    {
        if (reset) { page = 1; Results.Clear(); HasMore = false; Raise(nameof(HasNoResults)); }
        if (!await gate.WaitAsync(0)) return;
        try
        {
            if (reset) IsLoading = true; else IsLoadingMore = true;
            StatusMessage = "";
            var terms = new List<string> { "mediatype:audio" };
            if (!string.IsNullOrWhiteSpace(SearchText)) terms.Add("(" + Clean(SearchText) + ")");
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
            if (language != "Any language") terms.Add("language:" + Clean(language));
            if (subject != "Any subject") terms.Add("subject:" + Clean(subject));
            if (format != "Any format") terms.Add("format:" + Clean(format));
            if (media == "Audiobooks") terms.Add("collection:(audio_bookspoetry OR librivoxaudio)");
            if (media == "Other audio") terms.Add("-collection:(audio_bookspoetry OR librivoxaudio)");
            var order = sort switch { "Newest" => "date desc", "Most downloaded" => "downloads desc", _ => null };
            var query = new ArchiveOrgSearchQuery(string.Join(" AND ", terms), page, 30, order,
                new[] { "identifier", "title", "description", "creator", "subject", "mediatype", "date", "collection" });
            var result = await catalogue.SearchAsync(query);
            var ids = Results.Select(x => x.Identifier).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var item in result.Items.Where(x => !string.IsNullOrWhiteSpace(x.Identifier) && ids.Add(x.Identifier)))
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
            if (Results.Count == 0) StatusMessage = "No matching audio found. Try another title, author or subject.";
            Raise(nameof(HasNoResults));
        }
        catch (Exception ex) { StatusMessage = "Archive.org results could not be loaded. " + ex.Message; }
        finally { IsLoading = false; IsLoadingMore = false; gate.Release(); }
    }

    public Task LoadMoreAsync() => HasMore && !IsBusy ? SearchAsync(false) : Task.CompletedTask;
    public async Task SelectCategoryAsync(string value) { category = value; Raise(nameof(SelectedCategory)); await SearchAsync(); }

    public async Task OpenDetailsAsync(ArchiveOrgSearchItem item)
    {
        IsLoading = true; StatusMessage = "";
        try
        {
            var metadata = await catalogue.GetMetadataAsync(item.Identifier);
            var decision = await access.EvaluateItemAccessAsync(metadata);
            var tracks = resolver.ResolveAudioTracks(metadata).OrderBy(x => x.Order).ThenBy(x => x.FileName, StringComparer.OrdinalIgnoreCase).ToArray();
            SelectedItem = metadata; ItemAccess = decision;
            Tracks.Clear(); foreach (var track in tracks) Tracks.Add(track);
            Formats.Clear(); foreach (var f in tracks.Select(x => x.Format).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase)) Formats.Add(f!);
            SelectedTrack = Tracks.FirstOrDefault(); SelectedTrackAccess = null;
            IsDownloadSelectionVisible = false; IsDetailsVisible = true; RaiseDetails();
        }
        catch (Exception ex) { StatusMessage = "Could not load item details. " + ex.Message; }
        finally { IsLoading = false; }
    }

    public void BackFromDetails() { IsDetailsVisible = false; IsDownloadSelectionVisible = false; SelectedItem = null; ItemAccess = null; Tracks.Clear(); RaiseDetails(); }
    public void ShowDownloadSelection() { if (!CanDownload) return; scope = "Complete audiobook"; SelectedTrack = Tracks.FirstOrDefault(); IsDetailsVisible = false; IsDownloadSelectionVisible = true; RaiseDetails(); }
    public void BackFromDownloadSelection() { IsDownloadSelectionVisible = false; IsDetailsVisible = true; }
    public void SelectTrack(ArchiveOrgAudioTrack track) { SelectedTrack = track; SelectedTrackAccess = null; RaiseDetails(); }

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
                if (SelectedTrack is null) return;
                var decision = await access.EvaluateFileAccessAsync(SelectedItem, FileFor(SelectedTrack));
                SelectedTrackAccess = decision;
                if (!decision.AllowsDownload) { StatusMessage = decision.Reason ?? "Track download is not authorized."; return; }
                DownloadTrackRequested?.Invoke(SelectedItem, SelectedTrack);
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

    public void AddToLibrary() { if (CanAddToLibrary && SelectedItem is not null) AddToLibraryRequested?.Invoke(SelectedItem); }
    public void OpenOriginal() { if (SelectedItem is not null) OpenOriginalRequested?.Invoke(new Uri("https://archive.org/details/" + Uri.EscapeDataString(SelectedItem.Identifier))); }
    public void ShareItem() { if (SelectedItem is not null) ShareRequested?.Invoke("https://archive.org/details/" + Uri.EscapeDataString(SelectedItem.Identifier)); }
    private ArchiveOrgFile FileFor(ArchiveOrgAudioTrack t) => SelectedItem?.Files?.FirstOrDefault(f => f.Name == t.FileName) ?? new ArchiveOrgFile(t.FileName, Format: t.Format, SizeBytes: t.SizeBytes);
    private string Meta(params string[] keys) { foreach (var key in keys) if (SelectedItem?.AdditionalMetadata?.TryGetValue(key, out var value) == true && !string.IsNullOrWhiteSpace(value)) return value; return ""; }
    private static string Clean(string value) => value.Replace(":", " ").Replace("(", " ").Replace(")", " ").Replace("\"", " ").Trim();
    private static string Join(IEnumerable<string>? values) => values is null ? "" : string.Join(", ", values.Where(x => !string.IsNullOrWhiteSpace(x)));
    private static string SizeLabel(long n) => n >= 1073741824 ? $"{n / 1073741824d:0.0} GB" : n >= 1048576 ? $"{n / 1048576d:0.0} MB" : $"{n / 1024d:0} KB";
    private void RaiseDetails() { foreach (var p in new[] { nameof(ItemTitle), nameof(ItemAuthor), nameof(ItemNarrator), nameof(ItemDescription), nameof(ItemLanguage), nameof(ItemYear), nameof(ItemSubjects), nameof(ItemRights), nameof(ItemIdentifier), nameof(AccessLabel), nameof(AccessExplanation), nameof(CanListen), nameof(CanDownload), nameof(CanAddToLibrary), nameof(TrackCountLabel), nameof(DownloadEstimate), nameof(DownloadRestriction) }) Raise(p); }
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null) { if (EqualityComparer<T>.Default.Equals(field, value)) return false; field = value; Raise(name); return true; }
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}