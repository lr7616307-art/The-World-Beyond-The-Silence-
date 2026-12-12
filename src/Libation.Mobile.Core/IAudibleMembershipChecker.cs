namespace Libation.Mobile.Core;

/// <summary>Asks Audible, as the signed-in account, whether a title is included with that account's membership.</summary>
public interface IAudibleMembershipChecker
{
    /// <summary>True: included. False: needs a purchase. Null: Audible gave no usable answer.</summary>
    Task<bool?> CheckAsync(string asin, CancellationToken cancellationToken = default);
}
