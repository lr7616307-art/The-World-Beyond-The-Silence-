namespace Libation.Mobile.Core;

/// <summary>
/// Opens one Audible title in the platform's embedded marketplace page.
/// True means the user explicitly returned to VØRATH; it does not imply that
/// the title was added. The caller must verify membership through account sync.
/// </summary>
public interface IAudibleLibraryAddPage
{
    Task<bool> OpenAsync(string asin, CancellationToken cancellationToken = default);

    /// <summary>Same, but knows the title so the page can fall back to a store search when the direct page is unavailable.</summary>
    Task<bool> OpenAsync(string asin, string title, CancellationToken cancellationToken = default) => OpenAsync(asin, cancellationToken);
}
