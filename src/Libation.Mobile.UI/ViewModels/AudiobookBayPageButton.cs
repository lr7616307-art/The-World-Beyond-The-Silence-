namespace Libation.Mobile.UI.ViewModels;

/// <summary>One numbered button (or the "…" gap) in the Audiobook Bay page bar.</summary>
public sealed record AudiobookBayPageButton(string Label, int Number, bool IsCurrent)
{
    public bool IsClickable => Number > 0 && !IsCurrent;
}
