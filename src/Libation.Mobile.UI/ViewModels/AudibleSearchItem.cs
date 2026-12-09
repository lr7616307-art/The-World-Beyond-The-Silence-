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
            Description = string.IsNullOrWhiteSpace(Result.Description) ? better.Description : Result.Description,
            Series = string.IsNullOrWhiteSpace(Result.Series) ? better.Series : Result.Series,
            Narrator = string.IsNullOrWhiteSpace(Result.Narrator) ? better.Narrator : Result.Narrator,
            Length = string.IsNullOrWhiteSpace(Result.Length) ? better.Length : Result.Length,
            InMembership = Result.InMembership ?? better.InMembership
        };
        Raise(nameof(Description)); Raise(nameof(Narrator)); Raise(nameof(Length)); Raise(nameof(SeriesLabel)); Raise(nameof(HasSeries));
        Raise(nameof(IsAvailable)); Raise(nameof(IsUnavailable)); Raise(nameof(CanAdd)); Raise(nameof(AvailabilityNote));
    }
    public string Title => Result.Title;
    public string Author => Result.Author;
    public string Narrator => string.IsNullOrWhiteSpace(Result.Narrator) ? string.Empty : "Narrated by " + Result.Narrator;
    public string Length => Result.Length;
    public string? CoverPath { get => _coverPath; set { if (_coverPath == value) return; _coverPath = value; Raise(); Raise(nameof(HasNoCover)); } }
    public bool HasNoCover => string.IsNullOrEmpty(_coverPath);
    public bool IsAdded { get => _isAdded; set { if (_isAdded == value) return; _isAdded = value; Raise(); Raise(nameof(CanAdd)); Raise(nameof(AddLabel)); } }
    private bool _isAdding;
    public bool IsAdding { get => _isAdding; set { if (_isAdding == value) return; _isAdding = value; Raise(); Raise(nameof(CanAdd)); Raise(nameof(AddLabel)); } }
    /// <summary>Whether Audible explicitly includes the title with the current membership.</summary>
    public bool IsAvailable => Result.InMembership == true;
    public bool IsUnavailable => !IsAvailable;

    /// <summary>
    /// Opening the Audible product page is allowed for both included and purchase-only titles.
    /// Membership availability describes the title; it must not disable the link to Audible.
    /// </summary>
    public bool CanAdd => !_isAdded && !_isAdding;

    public string AddLabel => _isAdded ? "Added" : _isAdding ? "Opening…" : "Add";
    public string AvailabilityNote => IsAvailable ? "Included in membership" : "Buy";
    private bool _isExpanded;
    public bool IsExpanded { get => _isExpanded; set { if (_isExpanded == value) return; _isExpanded = value; Raise(); } }
    public string Description => string.IsNullOrWhiteSpace(Result.Description) ? "Loading description from Audible…" : Result.Description;
    public string SeriesLabel => string.IsNullOrWhiteSpace(Result.Series) ? string.Empty : "Series: " + Result.Series;
    public bool HasSeries => !string.IsNullOrWhiteSpace(Result.Series);
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
