namespace Libation.Mobile.Core;

/// <summary>Adds an Audible title (Plus catalogue / free) to the signed-in account's real Audible library.</summary>
public interface IAudibleLibraryAdder
{
    /// <summary>Returns null on success, otherwise a short, user-readable reason.</summary>
    Task<string?> AddAsync(string asin, CancellationToken cancellationToken = default);
}
