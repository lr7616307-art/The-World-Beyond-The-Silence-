namespace Libation.Mobile.Core;

/// <summary>
/// Opens one Audible title in the platform's embedded marketplace page.
/// True means the user explicitly returned to VØRATH; it does not imply that
/// the title was added. The caller must verify membership through account sync.
/// </summary>
public interface IAudibleLibraryAddPage
{
    Task<bool> OpenAsync(string asin, CancellationToken cancellationToken = default);
}
