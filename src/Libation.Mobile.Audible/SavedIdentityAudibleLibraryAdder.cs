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
                if ((int)response.StatusCode is >= 200 and < 300) return null;
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (text.Length > 90) text = text[..90];
                attempts.Add($"{method} {(int)response.StatusCode} {text}");
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                attempts.Add($"{method} {ex.GetType().Name}");
            }
        }
        var last = string.Join(" | ", attempts.Take(8));
        return last;
    }
}
