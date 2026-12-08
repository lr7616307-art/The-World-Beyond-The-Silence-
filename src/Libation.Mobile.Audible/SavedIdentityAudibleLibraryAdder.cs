using System.Net;
using AudibleApi;
using Libation.Mobile.Core;
using Newtonsoft.Json.Linq;

namespace Libation.Mobile.Audible;

/// <summary>
/// Adds a title to the account's Audible library with the same authenticated transport used for licences,
/// so the title then shows in the official Audible app and in every later sync.
/// </summary>
public sealed class SavedIdentityAudibleLibraryAdder(AudibleIdentitySnapshotStore snapshotStore) : IAudibleLibraryAdder
{
    public async Task<string?> AddAsync(string asin, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asin);
        var session = await new AudibleApiSessionFactory(snapshotStore)
            .CreateSessionFromSavedIdentityAsync(cancellationToken).ConfigureAwait(false);
        if (session is null) return "Sign in to Audible first (Account tab).";

        string last = "Audible did not accept the request.";
        // The endpoint is undocumented; try the request shapes Audible's own clients are known to use.
        foreach (var body in new[]
                 {
                     new JObject { ["asin"] = asin },
                     new JObject { ["asin"] = asin, ["content_type"] = "AYCL" },
                     new JObject { ["asins"] = new JArray(asin) },
                 })
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var response = await session.Value.Api.AdHocAuthenticatedRequestAsync(
                    "/1.0/library/item",
                    HttpMethod.Put,
                    session.Value.Api.Sharer.GetSharedHttpClient(session.Value.Locale.AudibleApiUri()),
                    body).ConfigureAwait(false);
                if ((int)response.StatusCode is >= 200 and < 300) return null;
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (text.Length > 160) text = text[..160];
                last = $"Audible answered {(int)response.StatusCode}: {text}";
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = ex.Message;
            }
        }
        return last;
    }
}
