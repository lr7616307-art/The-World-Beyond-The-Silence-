using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

public sealed partial class MainViewModel
{
    private bool _isInitialLibraryLoading = true;
    private bool _hasLoadedLibraryOnce;
    private CancellationTokenSource? _uiStateSaveDelay;
    private bool _restoringUiState;

    public bool IsInitialLibraryLoading => _isInitialLibraryLoading;
    public bool HasLoadedLibraryOnce => _hasLoadedLibraryOnce;
    /// <summary>The empty-library message is only allowed after the first load has finished.</summary>
    public bool ShowEmptyLibraryState => _hasLoadedLibraryOnce && !_isInitialLibraryLoading && !HasLocalAudioBooks;

    private void FinishInitialLibraryLoad()
    {
        _isInitialLibraryLoading = false;
        _hasLoadedLibraryOnce = true;
        OnPropertyChanged(nameof(IsInitialLibraryLoading));
        OnPropertyChanged(nameof(HasLoadedLibraryOnce));
        OnPropertyChanged(nameof(ShowEmptyLibraryState));
        OnPropertyChanged(nameof(HasNoLocalAudioBooks));
    }

    public int LibraryScrollIndex { get; set; }

    public AppUiState CaptureUiState() => new(
        AppUiStateStore.Tabs[Math.Clamp(_selectedTabIndex, 0, 3)],
        _listeningStatusFilter,
        AudibleSearchText,
        _isBookDetailsVisible ? _detailBook?.Id : null,
        LibraryScrollIndex);

    /// <summary>Saves straight away (used when the app goes to the background).</summary>
    public void SaveUiStateNow()
    {
        if (_restoringUiState || !_hasLoadedLibraryOnce) return;
        AppUiStateStore.Save(CaptureUiState());
    }

    /// <summary>Saves a moment after the last change so quick taps write once.</summary>
    private void ScheduleUiStateSave()
    {
        if (_restoringUiState) return;
        _uiStateSaveDelay?.Cancel();
        var cts = _uiStateSaveDelay = new CancellationTokenSource();
        _ = Task.Delay(600, cts.Token).ContinueWith(t => { if (!t.IsCanceled) SaveUiStateNow(); }, TaskScheduler.Default);
    }

    private void RestoreUiState(AppUiState state)
    {
        _restoringUiState = true;
        try
        {
            var tab = Array.IndexOf(AppUiStateStore.Tabs, state.Tab);
            if (tab > 0) SelectTab(tab);
            SetListeningStatusFilter(state.Filter);
            if (!string.IsNullOrEmpty(state.SearchQuery)) AudibleSearchText = state.SearchQuery;
            LibraryScrollIndex = Math.Max(0, state.LibraryScrollIndex);
        }
        finally { _restoringUiState = false; }
    }

    private void RestoreOpenBook(string? bookId)
    {
        if (string.IsNullOrEmpty(bookId) || !_allBooks.Any(b => b.Id == bookId)) return;
        _restoringUiState = true;
        try { OpenBookDetails(bookId); }
        finally { _restoringUiState = false; }
    }
}
