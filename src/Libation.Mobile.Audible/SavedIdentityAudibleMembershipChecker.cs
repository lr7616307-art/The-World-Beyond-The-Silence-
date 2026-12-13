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
        if (api is null) { Log("no signed-in session"); return null; }
        string? json = null;
        try { json = await RawProductJsonAsync(api, asin).ConfigureAwait(false); }
        catch (Exception ex) { Log("signed request failed: " + ex.GetType().Name + ": " + ex.Message); }
        if (json is null)
        {
            var item = await api.GetCatalogProductAsync(asin, CatalogOptions.ResponseGroupOptions.ALL_OPTIONS).ConfigureAwait(false);
            if (item is null) return null;
            json = Newtonsoft.Json.JsonConvert.SerializeObject(item);
            Log("used typed item (raw request unavailable)");
        }
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("product", out var product)) root = product;
        var answer = AudibleCatalogLookup.InMembership(root);
        if (System.Threading.Interlocked.Increment(ref _logged) <= 3)
            Log($"asin={asin} answer={(answer is null ? "unknown" : answer.ToString())} plans={AudibleCatalogLookup.LastPlanSample} is_ayce={(root.TryGetProperty("is_ayce", out var a) ? a.ToString() : "-")} price={(root.TryGetProperty("price", out var p) ? p.ToString() : "-")}");
        return answer;
    }

    private static int _logged;
    private static void Log(string text) => DiagnosticLog.Write("Audible availability: " + text);

    /// <summary>The account-signed answer for one title, read as raw JSON so no field is lost.</summary>
    private static async Task<string?> RawProductJsonAsync(Api api, string asin)
    {
        var path = $"/1.0/catalog/products/{asin}?response_groups=product_plans,price,product_attrs,product_desc,contributors,media";
        var method = typeof(Api).GetMethods().FirstOrDefault(m => m.Name == "AdHocAuthenticatedGetAsync");
        if (method is null) return null;
        var parameters = method.GetParameters();
        var args = parameters.Select(x => x.ParameterType == typeof(string) ? (object?)path
            : x.ParameterType == typeof(CancellationToken) ? CancellationToken.None
            : x.HasDefaultValue ? x.DefaultValue : null).ToArray();
        if (method.Invoke(api, args) is not Task task) return null;
        await task.ConfigureAwait(false);
        var result = task.GetType().GetProperty("Result")?.GetValue(task);
        if (result is HttpResponseMessage response)
        {
            using (response)
            {
                if (!response.IsSuccessStatusCode) { Log("HTTP " + (int)response.StatusCode); return null; }
                return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }
        return null;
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
