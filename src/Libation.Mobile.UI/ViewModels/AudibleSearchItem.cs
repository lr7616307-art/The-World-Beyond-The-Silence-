using System.ComponentModel;
using System.Runtime.CompilerServices;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

/// <summary>One result of searching the Audible catalogue.</summary>
public sealed class AudibleSearchItem(AudibleSearchResult result, bool isAdded) : INotifyPropertyChanged
{
    private string? _coverPath;
    private bool _isAdded = isAdded;
    public AudibleSearchResult Result { get; private set; } = result;
    /// <summary>Fills in what the first answer lacked (for example the description) from Audible's catalogue.</summary>
    public void Update(AudibleSearchResult better)
    {
        Result = Result with
        {
            Description = (better.Description?.Length ?? 0) > (Result.Description?.Length ?? 0) ? better.Description! : Result.Description,
            Series = string.IsNullOrWhiteSpace(Result.Series) ? better.Series : Result.Series,
            Narrator = string.IsNullOrWhiteSpace(Result.Narrator) ? better.Narrator : Result.Narrator,
            Length = string.IsNullOrWhiteSpace(Result.Length) ? better.Length : Result.Length,
            InMembership = Result.InMembership ?? better.InMembership,
            Language = string.IsNullOrWhiteSpace(Result.Language) ? better.Language : Result.Language,
            IsPodcast = Result.IsPodcast || better.IsPodcast
        };
        Raise(nameof(Description)); Raise(nameof(Narrator)); Raise(nameof(Length)); Raise(nameof(SeriesLabel)); Raise(nameof(HasSeries));
        Raise(nameof(IsAvailable)); Raise(nameof(IsUnavailable)); Raise(nameof(CanAdd)); Raise(nameof(AvailabilityNote)); Raise(nameof(HasAvailabilityNote)); Raise(nameof(DetailLine)); Raise(nameof(HasDetailLine)); Raise(nameof(IsPodcast));
    }
    public void SetMembership(bool? value)
    {
        Result = Result with { InMembership = value };
        Raise(nameof(IsAvailable)); Raise(nameof(IsUnavailable)); Raise(nameof(AvailabilityNote)); Raise(nameof(HasAvailabilityNote));
    }
    public string Title => Result.Title;
    public string Author => Result.Author;
    public string Narrator => string.IsNullOrWhiteSpace(Result.Narrator) ? string.Empty : "Narrated by " + Result.Narrator;
    public string Length => Result.Length;
    public string? CoverPath { get => _coverPath; set { if (_coverPath == value) return; _coverPath = value; Raise(); Raise(nameof(HasNoCover)); } }
    public bool HasNoCover => string.IsNullOrEmpty(_coverPath);
    public bool IsAdded { get => _isAdded; set { if (_isAdded == value) return; _isAdded = value; Raise(); Raise(nameof(CanAdd)); Raise(nameof(AddLabel)); Raise(nameof(AvailabilityNote)); } }
    private bool _isAdding;
    public bool IsAdding { get => _isAdding; set { if (_isAdding == value) return; _isAdding = value; Raise(); Raise(nameof(CanAdd)); Raise(nameof(AddLabel)); } }
    /// <summary>Whether Audible explicitly includes the title with the current membership.</summary>
    public bool IsAvailable => Result.InMembership == true;
    public bool IsUnavailable => !IsAvailable;

    /// <summary>
    /// Opening the Audible product page is allowed for both included and purchase-only titles.
    /// Membership availability describes the title; it must not disable the link to Audible.
    /// </summary>
    public bool CanAdd => !_isAdded && !_isSent && !_isAdding && !_isSending;

    private DateTime _armedUntilUtc;
    private bool _isSent, _isSending;
    /// <summary>The first tap opened Audible; for 30 seconds the next tap sends the details to Telegram.</summary>
    public bool IsArmed => !_isSent && DateTime.UtcNow < _armedUntilUtc;
    public bool IsSent => _isSent;
    public bool IsSending => _isSending;
    public void Arm() { _armedUntilUtc = DateTime.UtcNow.AddSeconds(30); RaiseAddState(); }
    public void Disarm() { _armedUntilUtc = default; RaiseAddState(); }
    /// <summary>Idempotency lock: only the first caller gets true; later taps do nothing until it finishes.</summary>
    public bool TryBeginSend()
    {
        lock (this)
        {
            if (_isSent || _isSending) return false;
            _isSending = true;
        }
        RaiseAddState();
        return true;
    }
    public void EndSend(bool success)
    {
        lock (this) { _isSending = false; if (success) { _isSent = true; _armedUntilUtc = default; } }
        RaiseAddState();
    }
    private void RaiseAddState()
    {
        Raise(nameof(IsArmed)); Raise(nameof(CanAdd)); Raise(nameof(AddLabel)); Raise(nameof(AvailabilityNote)); Raise(nameof(HasAvailabilityNote));
    }

    public string AddLabel => _isSent ? "Sent" : _isSending ? "Sending…" : IsArmed ? "Send" : _isAdding ? "Opening…" : _isAdded ? "Added" : "Add";
    /// <summary>Owned beats everything; then Audible's own word on membership; unknown stays unknown instead of "Buy".</summary>
    public string AvailabilityNote => _isSent ? "Sent to Telegram"
        : IsArmed ? "Tap again to send to Telegram"
        : _isAdded ? "In library"
        : string.Empty;
    public bool HasAvailabilityNote => AvailabilityNote.Length > 0;
    public bool IsPodcast => Result.IsPodcast;
    /// <summary>"Series: X, Podcast, Language: English" — the pieces that exist, kept together.</summary>
    public string DetailLine => DetailLineFor(Result.Series, Result.IsPodcast, Result.Language, hideMissing: true);
    public bool HasDetailLine => DetailLine.Length > 0;
    /// <summary>
    /// Pieces that exist, kept together. With <paramref name="hideMissing"/> (Audible search only) absent pieces vanish;
    /// otherwise the original "N/A" wording is kept for Home and the Library.
    /// </summary>
    public static string DetailLineFor(string? series, bool podcast, string? language, bool hideMissing = false)
    {
        var hasSeries = !string.IsNullOrWhiteSpace(series);
        var hasLanguage = !string.IsNullOrWhiteSpace(language);
        var parts = new List<string>();
        if (hasSeries) parts.Add("Series: " + series!.Trim());
        else if (!hideMissing) parts.Add("Series: N/A");
        if (podcast) parts.Add("Podcast");
        if (hasLanguage) parts.Add("Language: " + language!.Trim());
        else if (!hideMissing) parts.Add("Language: N/A");
        return string.Join(", ", parts);
    }
    private bool _isExpanded;
    public bool IsExpanded { get => _isExpanded; set { if (_isExpanded == value) return; _isExpanded = value; Raise(); } }
    public string Description => string.IsNullOrWhiteSpace(Result.Description) ? "Loading description from Audible…" : Result.Description;
    public string SeriesLabel => string.IsNullOrWhiteSpace(Result.Series) ? string.Empty : "Series: " + Result.Series;
    public bool HasSeries => !string.IsNullOrWhiteSpace(Result.Series);
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
