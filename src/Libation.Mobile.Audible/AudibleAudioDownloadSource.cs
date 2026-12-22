using System.Text.RegularExpressions;
using System.Net;
using Newtonsoft.Json.Linq;
using AudibleApi;
using AudibleApi.Authorization;
using AudibleApi.Common;
using Libation.Mobile.Core;

namespace Libation.Mobile.Audible;

/// <summary>
/// A provider-authorized Widevine DASH manifest reference. This is not a downloaded
/// media file and must only be opened by a DRM-capable platform media pipeline.
/// </summary>
public sealed record AudibleWidevineContent(
    Uri ManifestUri,
    string? ContentFormat,
    string? Acr,
    long? FileVersion);

/// <summary>
/// Requests Audible-issued content licences and exposes Audible's authenticated
/// Widevine licence exchange. Protected media remains protected; this class does
/// not extract keys, decrypt streams, or bypass DRM.
/// </summary>
public sealed class AudibleAudioDownloadSource : IAuthorizedAudioDownloadSource, IDownloadCacheCleaner
{
    // Audible's Android media CDN varies responses by User-Agent. Use the
    // official Audible Player SDK identity on both the MPD request and Media3
    // segment requests, matching AudibleApi.Resources.Download_User_Agent.
    public const string AndroidDownloadUserAgent =
        "com.audible.playersdk.player/3.96.1 (Linux;Android 14) AndroidXMedia3/1.3.0";
    private static readonly Regex AsinPattern = new(
        "^[A-Za-z0-9]{10}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly Func<string, DownloadQuality, DrmType, CancellationToken, Task<ContentLicense>> _requestLicense;
    private readonly Func<string, string, CancellationToken, Task<string>> _requestWidevineLicense;
    private readonly Func<JObject, CancellationToken, Task<string>>? _requestWidevineLicenseRefresh;
    private readonly bool _widevineLicenseExchangeEnabled;
    private readonly string _downloadDirectory;

    public AudibleAudioDownloadSource(
        Api api,
        Locale locale,
        string downloadDirectory,
        AudibleDownloadQuality quality = AudibleDownloadQuality.High)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(locale);
        var apiQuality = quality == AudibleDownloadQuality.Normal
            ? DownloadQuality.Normal
            : DownloadQuality.High;
        _requestLicense = (asin, requestedQuality, drmType, _) =>
            api.GetDownloadLicenseAsync(asin, requestedQuality, ChapterTitlesType.Tree, drmType);
        // Use AudibleApi's public authenticated transport directly. Its
        // WidevineDrmLicense convenience method logs exceptions with the full
        // JSON request body, which can contain the DRM challenge. This path
        // intentionally emits no request/response body in diagnostics.
        _requestWidevineLicense = (asin, challenge, cancellationToken) =>
            RequestWidevineLicenseSafelyAsync(api, locale, asin, challenge, cancellationToken);
        _requestWidevineLicenseRefresh = (requestBody, cancellationToken) =>
            RequestWidevineLicenseRefreshSafelyAsync(api, locale, requestBody, cancellationToken);
        _widevineLicenseExchangeEnabled = true;
        _downloadDirectory = NormalizeDownloadDirectory(downloadDirectory);
        _quality = apiQuality;
    }

    private readonly DownloadQuality _quality;

    /// <summary>
    /// Injectable adapter seam for deterministic tests. Production callers should
    /// use the Api constructor so requests retain AudibleApi's authenticated session.
    /// </summary>
    public AudibleAudioDownloadSource(
        Func<string, DownloadQuality, DrmType, CancellationToken, Task<ContentLicense>> requestLicense,
        Func<string, string, CancellationToken, Task<string>> requestWidevineLicense,
        string downloadDirectory,
        AudibleDownloadQuality quality = AudibleDownloadQuality.High,
        Func<JObject, CancellationToken, Task<string>>? requestWidevineLicenseRefresh = null)
    {
        _requestLicense = requestLicense ?? throw new ArgumentNullException(nameof(requestLicense));
        _requestWidevineLicense = requestWidevineLicense ?? throw new ArgumentNullException(nameof(requestWidevineLicense));
        _requestWidevineLicenseRefresh = requestWidevineLicenseRefresh;
        _widevineLicenseExchangeEnabled = true;
        _downloadDirectory = NormalizeDownloadDirectory(downloadDirectory);
        _quality = quality == AudibleDownloadQuality.Normal ? DownloadQuality.Normal : DownloadQuality.High;
    }

    private static string NormalizeDownloadDirectory(string downloadDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadDirectory);
        return Path.GetFullPath(downloadDirectory);
    }

    /// <summary>
    /// Restores the already-authenticated account. This method does not launch
    /// login or create a new device registration.
    /// </summary>
    public static async Task<AudibleAudioDownloadSource?> FromSavedIdentityAsync(
        AudibleIdentitySnapshotStore snapshotStore,
        string downloadDirectory,
        AudibleDownloadQuality quality = AudibleDownloadQuality.High,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshotStore);
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadDirectory);
        var session = await new AudibleApiSessionFactory(snapshotStore)
            .CreateSessionFromSavedIdentityAsync(cancellationToken)
            .ConfigureAwait(false);
        return session is null
            ? null
            : new AudibleAudioDownloadSource(
                session.Value.Api, session.Value.Locale, downloadDirectory, quality);
    }

    public Task<AuthorizedAudioDownload> ResolveAsync(
        string audiobookId,
        CancellationToken cancellationToken = default)
        => ResolveWithDrmAsync(audiobookId, DrmType.Adrm, cancellationToken);

    /// <summary>
    /// Requests a Widevine content licence specifically. AudibleApi may downgrade
    /// the requested DRM type when the saved device registration is not its
    /// supported Android Audible profile; such a response is rejected here.
    /// </summary>
    public async Task<AudibleWidevineContent> ResolveWidevineAsync(
        string audiobookId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateAsin(audiobookId);

        var license = await _requestLicense(audiobookId, _quality, DrmType.Widevine, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (license is null ||
            !string.Equals(license.StatusCode, "Granted", StringComparison.OrdinalIgnoreCase))
            throw new AudibleWidevineContentGrantException(
                license?.StatusCode ?? "Missing",
                license?.DrmType.ToString() ?? "Unknown");

        if (!string.Equals(license.DrmType.ToString(), "Widevine", StringComparison.OrdinalIgnoreCase))
            throw new AudibleWidevineNotAvailableException();

        // For Widevine, AudibleApi's LicenseResponse is the DASH manifest URL.
        // The separate WidevineDrmLicense call exchanges the platform-generated
        // MediaDrm challenge; this URL is not an offline audio-file URL.
        var manifest = license.LicenseResponse;
        if (string.IsNullOrWhiteSpace(manifest) ||
            !Uri.TryCreate(manifest, UriKind.Absolute, out var manifestUri) ||
            !string.Equals(manifestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Audible returned no valid HTTPS Widevine manifest URL.");

        var contentReference = license.ContentMetadata?.ContentReference;
        return new AudibleWidevineContent(
            manifestUri,
            contentReference?.ContentFormat,
            contentReference?.Acr,
            contentReference?.FileVersion);
    }

    private async Task<AuthorizedAudioDownload> ResolveWithDrmAsync(
        string audiobookId,
        DrmType requestedDrm,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateAsin(audiobookId);

        var license = await _requestLicense(audiobookId, _quality, requestedDrm, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (license is null ||
            !string.Equals(license.StatusCode, "Granted", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "Audible did not grant an offline download licence for this audiobook.");

        var grantedDrm = license.DrmType.ToString();
        var offlineUrl = license.ContentMetadata?.ContentUrl?.OfflineUrl;
        if (string.IsNullOrWhiteSpace(offlineUrl) ||
            !Uri.TryCreate(offlineUrl, UriKind.Absolute, out var downloadUri) ||
            !string.Equals(downloadUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Audible returned no valid HTTPS offline download URL.");

        var protectionKind = grantedDrm switch
        {
            "Mpeg" => AudioProtectionKind.Unprotected,
            "Adrm" => AudioProtectionKind.AudibleAdrm,
            "Widevine" => AudioProtectionKind.Widevine,
            _ => AudioProtectionKind.UnknownProtected
        };
        var contentFormat = license.ContentMetadata?.ContentReference?.ContentFormat;
        var protection = new AudioProtectionDescriptor(protectionKind, contentFormat);

        var extension = grantedDrm switch
        {
            "Mpeg" => ".mp3",
            "Adrm" when contentFormat?.Contains("AAXC", StringComparison.OrdinalIgnoreCase) == true => ".aaxc",
            "Adrm" when contentFormat?.Contains("AAX", StringComparison.OrdinalIgnoreCase) == true => ".aax",
            _ => ".protected"
        };

        Directory.CreateDirectory(_downloadDirectory);
        var destinationPath = Path.Combine(
            _downloadDirectory,
            audiobookId.ToUpperInvariant() + extension);

        return new AuthorizedAudioDownload(downloadUri, destinationPath)
        {
            Protection = protection,
            RequestHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["User-Agent"] = "Audible/671 CFNetwork/1240.0.4 Darwin/20.6.0"
            }
        };
    }

    /// <summary>
    /// Exchanges the exact challenge string generated by the platform DRM session
    /// with Audible's authenticated Widevine endpoint. The challenge and response
    /// are transient values: callers must not log or persist them.
    /// </summary>
    public async Task<string> RequestWidevineLicenseAsync(
        string audiobookId,
        string licenseChallenge,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateAsin(audiobookId);
        ArgumentException.ThrowIfNullOrWhiteSpace(licenseChallenge);

        if (!_widevineLicenseExchangeEnabled)
            throw new NotSupportedException(
                "Audible Widevine licence exchange is disabled until the upstream challenge-logging issue is fixed.");

        var response = await _requestWidevineLicense(audiobookId, licenseChallenge, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(response))
            throw new InvalidDataException("Audible returned an empty Widevine licence response.");

        return response;
    }

    /// <summary>
    /// Exchanges opaque Android MediaDrm challenge bytes using the Base64 text
    /// transport required by Audible's JSON string field, then returns the provider
    /// licence as opaque bytes for MediaDrm. No DRM message is parsed here.
    /// </summary>
    public async Task<byte[]> RequestWidevineLicenseBytesAsync(
        string audiobookId,
        byte[] platformChallenge,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(platformChallenge);
        if (platformChallenge.Length is 0 or > AudibleWidevineLicenseEncoding.MaximumMessageBytes)
            throw new ArgumentOutOfRangeException(
                nameof(platformChallenge), "The Widevine challenge has an unsupported size.");

        cancellationToken.ThrowIfCancellationRequested();
        var encodedChallenge = AudibleWidevineLicenseEncoding.EncodeChallenge(platformChallenge);
        var encodedResponse = await RequestWidevineLicenseAsync(
            audiobookId, encodedChallenge, cancellationToken).ConfigureAwait(false);
        return AudibleWidevineLicenseEncoding.DecodeLicenseResponse(encodedResponse);
    }

    /// <summary>
    /// Performs the observed Audible content-license-refresh exchange for one
    /// Widevine title. The result status is returned verbatim and must be checked
    /// by the caller; HTTP 200 does not mean an individual title was granted.
    /// This method is not wired to playback or account-disconnect flows.
    /// </summary>
    public async Task<AudibleWidevineLicenseRefreshResult> RefreshWidevineLicenseAsync(
        string audiobookId,
        AudibleWidevineProviderLicenseReference reference,
        byte[] platformChallenge,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateAsin(audiobookId);
        ArgumentNullException.ThrowIfNull(reference);
        ArgumentNullException.ThrowIfNull(platformChallenge);
        var requestBody = AudibleWidevineLicenseRefreshProtocol.CreateRequestBody(
            audiobookId, reference, platformChallenge);

        var request = _requestWidevineLicenseRefresh
            ?? throw new NotSupportedException(
                "The authenticated Audible licence-refresh transport is unavailable in this adapter.");
        var responseJson = await request(requestBody, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return AudibleWidevineLicenseRefreshProtocol.ParseResponse(responseJson, audiobookId);
    }

    private static async Task<string> RequestWidevineLicenseRefreshSafelyAsync(
        Api api,
        Locale locale,
        JObject requestBody,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The challenge-bearing request body is passed only to AudibleApi's
        // authenticated transport. It is never attached to an exception or log.
        using var response = await api.AdHocAuthenticatedRequestAsync(
            "/1.0/content-license-refresh",
            HttpMethod.Post,
            api.Sharer.GetSharedHttpClient(locale.AudibleApiUri()),
            requestBody).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException(
                $"Audible licence refresh failed with HTTP status {(int)response.StatusCode}.");

        if (response.Content.Headers.ContentLength is > 1024 * 1024)
            throw new InvalidDataException("Audible returned an oversized licence-refresh response.");

        var responseJson = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (System.Text.Encoding.UTF8.GetByteCount(responseJson) > 1024 * 1024)
            throw new InvalidDataException("Audible returned an oversized licence-refresh response.");

        return responseJson;
    }

    private static async Task<string> RequestWidevineLicenseSafelyAsync(
        Api api,
        Locale locale,
        string asin,
        string challenge,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var requestBody = new JObject
        {
            { "consumption_type", "Download" },
            { "drm_type", "Widevine" },
            { "tenant_id", "Audible" },
            { "licenseChallenge", challenge }
        };

        // This mirrors the pinned AudibleApi endpoint contract but deliberately
        // avoids its WidevineDrmLicense wrapper, whose error logs include the
        // request JObject. AdHocAuthenticatedRequestAsync applies the same ADP
        // and bearer authentication using the restored identity.
        using var response = await api.AdHocAuthenticatedRequestAsync(
            $"/1.0/content/{asin}/drmlicense",
            HttpMethod.Post,
            api.Sharer.GetSharedHttpClient(locale.AudibleApiUri()),
            requestBody).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        if (response.StatusCode != HttpStatusCode.OK)
        {
            var errorBody = await ReadBoundedWidevineErrorBodyAsync(
                response.Content, cancellationToken).ConfigureAwait(false);
            throw AudibleWidevineLicenseHttpException.FromResponse(
                response.StatusCode, errorBody);
        }

        var responseJson = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        JObject parsed;
        try
        {
            parsed = JObject.Parse(responseJson);
        }
        catch (Newtonsoft.Json.JsonException)
        {
            throw new InvalidDataException("Audible returned an invalid Widevine licence response.");
        }

        var license = parsed["license"]?.Value<string>();
        if (string.IsNullOrWhiteSpace(license))
            throw new InvalidDataException("Audible returned no Widevine licence value.");

        return license;
    }

    private const int MaximumWidevineErrorBodyBytes = 16 * 1024;

    private static async Task<string?> ReadBoundedWidevineErrorBodyAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is long length && length > MaximumWidevineErrorBodyBytes)
            return null;

        await using var stream = await content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[4096];

        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
                break;
            if (buffer.Length + read > MaximumWidevineErrorBodyBytes)
                return null;
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken)
                .ConfigureAwait(false);
        }

        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    public Task RemovePartialCacheAsync(DownloadQueueItem item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        cancellationToken.ThrowIfCancellationRequested();
        if (!AudiobookIds.IsAudible(item.AudiobookId) || !Directory.Exists(_downloadDirectory))
            return Task.CompletedTask;

        var asin = item.AudiobookId[AudiobookIds.AudiblePrefix.Length..];
        ValidateAsin(asin);
        foreach (var path in Directory.EnumerateFiles(_downloadDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Path.GetFileName(path).StartsWith(asin + ".", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!AudioFileDownloader.DeleteCachedFiles(path))
                throw new IOException("Some Audible HTTP cache files could not be removed.");
        }
        return Task.CompletedTask;
    }

    private static void ValidateAsin(string audiobookId)
    {
        if (string.IsNullOrWhiteSpace(audiobookId) || !AsinPattern.IsMatch(audiobookId))
            throw new ArgumentException(
                "The Audible audiobook identifier is not a valid 10-character ASIN.",
                nameof(audiobookId));
    }
}
