using AudibleApi;
using Libation.Mobile.Core;

namespace Libation.Mobile.Audible;

/// <summary>Reads a title's plans through the signed-in account, so the answer reflects the user's own membership.</summary>
public sealed class SavedIdentityAudibleMembershipChecker(AudibleIdentitySnapshotStore snapshotStore) : IAudibleMembershipChecker
{
    private Api? _api;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<bool?> CheckAsync(string asin, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(asin)) return null;
        var api = await ApiAsync(cancellationToken).ConfigureAwait(false);
        if (api is null) return null;
        var item = await api.GetCatalogProductAsync(asin, CatalogOptions.ResponseGroupOptions.ALL_OPTIONS).ConfigureAwait(false);
        if (item is null) return null;
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(item);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return AudibleCatalogLookup.InMembership(doc.RootElement);
    }

    private async Task<Api?> ApiAsync(CancellationToken token)
    {
        if (_api is not null) return _api;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return _api ??= await new AudibleApiSessionFactory(snapshotStore).CreateFromSavedIdentityAsync(token).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
