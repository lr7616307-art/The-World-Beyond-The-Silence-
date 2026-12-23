using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Libation.Mobile.Core.ArchiveOrg;
using Libation.Mobile.UI.ViewModels;

namespace Libation.Mobile.UI.Views;

public partial class ArchiveOrgPage : UserControl
{
    private readonly ArchiveOrgViewModel vm;
    public ArchiveOrgPage(IArchiveOrgCatalogueService catalogue, IArchiveOrgAccessService access, IArchiveOrgFileResolver resolver, IArchiveOrgStreamingService streaming) : this(new ArchiveOrgViewModel(catalogue, access, resolver, streaming)) { }
    public ArchiveOrgPage(ArchiveOrgViewModel viewModel, bool initialize = true) { vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel)); InitializeComponent(); DataContext = vm; if (initialize) _ = vm.InitializeAsync(); }
    public ArchiveOrgViewModel ViewModel => vm;
    public event Action<ArchiveOrgItemMetadata, ArchiveOrgAudioTrack, Uri>? PlayTrackRequested { add => vm.PlayTrackRequested += value; remove => vm.PlayTrackRequested -= value; }
    public event Action<ArchiveOrgItemMetadata>? DownloadItemRequested { add => vm.DownloadItemRequested += value; remove => vm.DownloadItemRequested -= value; }
    public event Action<ArchiveOrgItemMetadata, ArchiveOrgAudioTrack>? DownloadTrackRequested { add => vm.DownloadTrackRequested += value; remove => vm.DownloadTrackRequested -= value; }
    public event Action<ArchiveOrgItemMetadata, IReadOnlyList<ArchiveOrgAudioTrack>>? DownloadTracksRequested { add => vm.DownloadTracksRequested += value; remove => vm.DownloadTracksRequested -= value; }
    public event Action<ArchiveOrgItemMetadata>? AddToLibraryRequested { add => vm.AddToLibraryRequested += value; remove => vm.AddToLibraryRequested -= value; }
    public event Action<Uri>? OpenOriginalRequested { add => vm.OpenOriginalRequested += value; remove => vm.OpenOriginalRequested -= value; }
    public event Action<string>? ShareRequested { add => vm.ShareRequested += value; remove => vm.ShareRequested -= value; }
    public event Action? CloseRequested;

    /// <summary>Handles Android Back using the same nested history as the visible page.</summary>
    public bool TryHandleSystemBack()
    {
        if (vm.IsDownloadSelectionVisible)
        {
            vm.BackFromDownloadSelection();
            return true;
        }
        if (vm.IsDetailsVisible)
        {
            vm.BackFromDetails();
            return true;
        }
        if (vm.IsSearchSectionVisible || vm.IsCatalogueSectionVisible)
        {
            vm.OpenDiscoverSection();
            return true;
        }
        if (vm.IsDiscoverVisible)
        {
            CloseRequested?.Invoke();
            return true;
        }
        return false;
    }
    private void CloseClicked(object? s, RoutedEventArgs e) => CloseRequested?.Invoke();
    private async void OpenSearchClicked(object? s, RoutedEventArgs e)
    {
        vm.OpenSearchSection();
        SearchBox.Focus();
    }
    private async void OpenCatalogueClicked(object? s, RoutedEventArgs e) => await vm.OpenCatalogueSectionAsync();
    private void DiscoverClicked(object? s, RoutedEventArgs e) => vm.OpenDiscoverSection();
    private async void CatalogueFilterChanged(object? s, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        if (CatalogueSortBox.SelectedItem is ComboBoxItem sortItem && sortItem.Content is string sort) vm.Sort = sort;
        if (CatalogueLanguageBox.SelectedItem is ComboBoxItem languageItem && languageItem.Content is string language) vm.LanguageFilter = language;
        if (CatalogueSubjectBox.SelectedItem is ComboBoxItem subjectItem && subjectItem.Content is string subject) vm.SubjectFilter = subject;
        await vm.SearchAsync();
    }
    private void SelectRecommendedClicked(object? s, RoutedEventArgs e) => vm.SelectRecommendedQuality();
    private void ClearSelectionClicked(object? s, RoutedEventArgs e) => vm.ClearSelectedTracks();
    private async void SearchClicked(object? s, RoutedEventArgs e) => await vm.SearchAsync();
    private async void SearchKeyDown(object? s, KeyEventArgs e) { if (e.Key == Key.Enter) { e.Handled = true; await vm.SearchAsync(); } }
    private async void ClearSearchClicked(object? s, RoutedEventArgs e) { vm.SearchText = ""; SearchBox.Focus(); await vm.SearchAsync(); }
    private async void RefreshClicked(object? s, RoutedEventArgs e) => await vm.SearchAsync();
    private async void CategoryClicked(object? s, RoutedEventArgs e) { if (s is Button { Tag: string tag }) await vm.SelectCategoryAsync(tag); }
    private async void ResultClicked(object? s, RoutedEventArgs e) { if (s is Button { Tag: ArchiveOrgSearchItem item }) await vm.OpenDetailsAsync(item); }
    private async void LoadMoreClicked(object? s, RoutedEventArgs e) => await vm.LoadMoreAsync();
    private void BackClicked(object? s, RoutedEventArgs e) => vm.BackFromDetails();
    private void BackToDetailsClicked(object? s, RoutedEventArgs e) => vm.BackFromDownloadSelection();
    private async void ListenClicked(object? s, RoutedEventArgs e) => await vm.PlayTrackAsync();
    private void DownloadOptionsClicked(object? s, RoutedEventArgs e) => vm.ShowDownloadSelection();
    private void AddClicked(object? s, RoutedEventArgs e) => vm.AddToLibrary();
    private void OpenOriginalClicked(object? s, RoutedEventArgs e) => vm.OpenOriginal();
    private void ShareClicked(object? s, RoutedEventArgs e) => vm.ShareItem();
    private async void TrackPlayClicked(object? s, RoutedEventArgs e) { if (s is Button { Tag: ArchiveOrgAudioTrack t }) await vm.PlayTrackAsync(t); }
    private async void TrackDownloadClicked(object? s, RoutedEventArgs e) { if (s is Button { Tag: ArchiveOrgAudioTrack t }) { vm.SelectTrack(t); vm.DownloadScope = "Individual track"; await vm.DownloadSelectedAsync(); } }
    private void SelectTrackClicked(object? s, RoutedEventArgs e) { if (s is Button { Tag: ArchiveOrgTrackSelection entry }) vm.SelectTrack(entry.Track); }
    private async void StartDownloadClicked(object? s, RoutedEventArgs e) => await vm.DownloadSelectedAsync();
    private void DownloadScopeChanged(object? s, SelectionChangedEventArgs e) { if (s is ComboBox c && c.SelectedItem is ComboBoxItem i && i.Content is string value) vm.DownloadScope = value; }
    private async void FilterChanged(object? s, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        if (MediaFilterBox.SelectedItem is ComboBoxItem m && m.Content is string mt) vm.MediaFilter = mt;
        if (SortBox.SelectedItem is ComboBoxItem so && so.Content is string st) vm.Sort = st;
        if (LanguageBox.SelectedItem is ComboBoxItem l && l.Content is string lt) vm.LanguageFilter = lt;
        if (SubjectBox.SelectedItem is ComboBoxItem sub && sub.Content is string su) vm.SubjectFilter = su;
        if (FormatBox.SelectedItem is ComboBoxItem f && f.Content is string ft) vm.FormatFilter = ft;
        await vm.SearchAsync();
    }
}