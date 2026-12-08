using System.ComponentModel;
using System.Runtime.CompilerServices;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

/// <summary>One result of searching the Audible catalogue.</summary>
public sealed class AudibleSearchItem(AudibleSearchResult result, bool isAdded) : INotifyPropertyChanged
{
    private string? _coverPath;
    private bool _isAdded = isAdded;
    public AudibleSearchResult Result { get; } = result;
    public string Title => Result.Title;
    public string Author => Result.Author;
    public string Narrator => string.IsNullOrWhiteSpace(Result.Narrator) ? string.Empty : "Narrated by " + Result.Narrator;
    public string Length => Result.Length;
    public string? CoverPath { get => _coverPath; set { if (_coverPath == value) return; _coverPath = value; Raise(); Raise(nameof(HasNoCover)); } }
    public bool HasNoCover => string.IsNullOrEmpty(_coverPath);
    public bool IsAdded { get => _isAdded; set { if (_isAdded == value) return; _isAdded = value; Raise(); Raise(nameof(CanAdd)); Raise(nameof(AddLabel)); } }
    /// <summary>Only titles Audible explicitly marks as included are treated as available.</summary>
    public bool IsAvailable => Result.InMembership == true;
    public bool IsUnavailable => !IsAvailable;
    public bool CanAdd => !_isAdded && IsAvailable;
    public string AddLabel => _isAdded ? "Added" : "Add";
    public string AvailabilityNote => IsAvailable ? "Available" : "Unavailable";
    private bool _isExpanded;
    public bool IsExpanded { get => _isExpanded; set { if (_isExpanded == value) return; _isExpanded = value; Raise(); } }
    public string Description => string.IsNullOrWhiteSpace(Result.Description) ? "No description available." : Result.Description;
    public string SeriesLabel => string.IsNullOrWhiteSpace(Result.Series) ? string.Empty : "Series: " + Result.Series;
    public bool HasSeries => !string.IsNullOrWhiteSpace(Result.Series);
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
