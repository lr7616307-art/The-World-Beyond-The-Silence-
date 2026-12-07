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
    public bool CanAdd => !_isAdded;
    public string AddLabel => _isAdded ? "Added" : "Add";
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
