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

        var attempts = new List<string>();
        var shapes = new List<(HttpMethod Method, string Path, JObject Body)>();
        foreach (var method in new[] { HttpMethod.Put, HttpMethod.Post })
        {
            shapes.Add((method, "/1.0/library/item", new JObject { ["asin"] = asin }));
            shapes.Add((method, "/1.0/library/item?asin=" + Uri.EscapeDataString(asin), new JObject { ["asin"] = asin }));
            shapes.Add((method, "/1.0/library/item", new JObject { ["asin"] = asin, ["content_type"] = "AYCL" }));
            shapes.Add((method, "/1.0/library/item", new JObject { ["asin"] = asin, ["right_type"] = "AYCL" }));
            shapes.Add((method, "/1.0/library/item/" + Uri.EscapeDataString(asin), new JObject { ["asin"] = asin }));
        }
        foreach (var (method, path, body) in shapes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var response = await session.Value.Api.AdHocAuthenticatedRequestAsync(
                    path,
                    method,
                    session.Value.Api.Sharer.GetSharedHttpClient(session.Value.Locale.AudibleApiUri()),
                    body).ConfigureAwait(false);
                if ((int)response.StatusCode is >= 200 and < 300)
                {
                    // A 2xx is not proof: check the title really is in the account's library now.
                    var present = await IsInLibraryAsync(session.Value, asin);
                    if (present != false) return null;
                    attempts.Add($"{method} {path} answered OK but the title is not in the library");
                    continue;
                }
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (text.Length > 90) text = text[..90];
                attempts.Add($"{method} {(int)response.StatusCode} {text}");
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) break; // not a request-shape problem
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                attempts.Add($"{method} {(ex.Message.Length > 70 ? ex.Message[..70] : ex.Message)}");
                if (ex.Message.Contains("AccessDenied", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("403")) break;
            }
        }
        var last = string.Join(" | ", attempts.Take(3));
        return last;
    }

    /// <summary>True/false when Audible answers clearly, null when it cannot be checked.</summary>
    private static async Task<bool?> IsInLibraryAsync((AudibleApi.Api Api, AudibleApi.Locale Locale) session, string asin)
    {
        try
        {
            using var response = await session.Api.AdHocAuthenticatedRequestAsync(
                "/1.0/library/" + Uri.EscapeDataString(asin) + "?response_groups=product_attrs",
                HttpMethod.Get,
                session.Api.Sharer.GetSharedHttpClient(session.Locale.AudibleApiUri()),
                null).ConfigureAwait(false);
            if ((int)response.StatusCode is >= 200 and < 300) return true;
            if (response.StatusCode == HttpStatusCode.NotFound) return false;
            return null;
        }
        catch (Exception) { return null; }
    }
}
