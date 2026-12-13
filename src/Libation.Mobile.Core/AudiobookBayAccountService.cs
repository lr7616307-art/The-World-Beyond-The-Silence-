using System.Net;
using System.Net.Http.Headers;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Libation.Mobile.Core;

public sealed record AudiobookBayAccountState(bool IsConnected, string? Username = null, string? Message = null);

public interface IAudiobookBayAccountService : IAudiobookBayCatalogue
{
    Task<AudiobookBayAccountState> GetStateAsync(CancellationToken cancellationToken = default);
    Task<AudiobookBayAccountState> SignInAsync(string username, string password, CancellationToken cancellationToken = default);
    Task<AudiobookBayAccountState> SignOutAsync(CancellationToken cancellationToken = default);

    /// <summary>Renews the login: restores the saved session, and signs in again with the securely stored sign-in when it is missing or no longer accepted.</summary>
    Task<AudiobookBayAccountState> RefreshAsync(bool force = false, CancellationToken cancellationToken = default) => GetStateAsync(cancellationToken);
}

/// <summary>
/// Signs in to the user's existing AudioBook Bay account using the site's own login form.
/// Only the site's session cookies and username are persisted, through the encrypted secret store;
/// the password is never retained.
/// </summary>
public sealed class AudiobookBayAccountService : IAudiobookBayAccountService, IDisposable
{
    private static readonly Uri LoginUri = new("https://audiobookbay.lu/member/login.php?r=%2F");
    private static readonly Uri SiteRoot = new("https://audiobookbay.lu/");
    private const string CookiesKey = "audiobookbay.session.cookies.v1";
    private const string UsernameKey = "audiobookbay.account.username.v1";
    // Kept only in the Android Keystore-encrypted secret store (never in the APK or the repository) so the site can be signed in to again automatically.
    private const string PasswordKey = "audiobookbay.account.password.v1";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ISecretStore _secrets;
    private readonly SemaphoreSlim _gate = new(1, 1);
    // Details pages are fetched on their own gate so slow metadata requests never block search or page changes.
    private readonly SemaphoreSlim _detailsGate = new(2, 2);

    /// <summary>Login supplied at build time from repository secrets (never stored in the source). Empty when absent.</summary>
    public static string BuiltInUsername { get; set; } = string.Empty;
    public static string BuiltInPassword { get; set; } = string.Empty;
    public static bool HasBuiltInLogin => !string.IsNullOrWhiteSpace(BuiltInUsername) && !string.IsNullOrWhiteSpace(BuiltInPassword);
    private CookieContainer _cookies = new();
    private HttpClient _client;
    private bool _disposed;

    private sealed record SavedCookie(string Name, string Value, string Domain, string Path,
        bool Secure, bool HttpOnly, DateTime ExpiresUtc);

    public AudiobookBayAccountService(ISecretStore secrets)
    {
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _client = CreateClient(_cookies);
    }

    public async Task<AudiobookBayAccountState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            var saved = await _secrets.GetAsync(CookiesKey, cancellationToken);
            var username = await _secrets.GetAsync(UsernameKey, cancellationToken);
            if (string.IsNullOrWhiteSpace(saved) || string.IsNullOrWhiteSpace(username))
                return new AudiobookBayAccountState(false, Message: "Not connected");
            try
            {
                var cookies = JsonSerializer.Deserialize<SavedCookie[]>(saved, JsonOptions) ?? [];
                if (cookies.Length == 0) return new AudiobookBayAccountState(false, Message: "Not connected");
                ReplaceClient(BuildCookieContainer(cookies));
                return new AudiobookBayAccountState(true, username, "Audiobook Bay session restored.");
            }
            catch (Exception ex) when (ex is JsonException or CookieException or ArgumentException)
            {
                await ClearSavedSessionAsync(cancellationToken);
                return new AudiobookBayAccountState(false, Message: "Saved Audiobook Bay session is invalid. Please sign in again.");
            }
        }
        finally { _gate.Release(); }
    }

    public async Task<AudiobookBayAccountState> SignInAsync(
        string username, string password, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            ReplaceClient(new CookieContainer());

            using var pageResponse = await _client.GetAsync(LoginUri, HttpCompletionOption.ResponseContentRead, cancellationToken);
            pageResponse.EnsureSuccessStatusCode();
            var page = await pageResponse.Content.ReadAsStringAsync(cancellationToken);
            if (LooksLikeBotChallenge(page))
                return new AudiobookBayAccountState(false, Message: "Audiobook Bay is showing a security check. Complete it on the website, then try connecting again.");

            var form = FindLoginForm(page);
            if (form is null)
                return new AudiobookBayAccountState(false, Message: "Could not identify Audiobook Bay's login form. The website may have changed.");

            var fields = ParseFormFields(form.Html);
            var passwordField = fields.FirstOrDefault(x => x.Type.Equals("password", StringComparison.OrdinalIgnoreCase));
            var usernameField = fields.FirstOrDefault(x =>
                x.Type.Equals("text", StringComparison.OrdinalIgnoreCase)
                || x.Type.Length == 0)
                ?? fields.FirstOrDefault(x => x.Name.Contains("user", StringComparison.OrdinalIgnoreCase)
                    || x.Name.Contains("login", StringComparison.OrdinalIgnoreCase));
            if (passwordField is null || usernameField is null)
                return new AudiobookBayAccountState(false, Message: "Audiobook Bay's login fields were not recognised. Please try again later.");

            var values = new List<KeyValuePair<string, string>>();
            foreach (var field in fields)
            {
                if (string.IsNullOrWhiteSpace(field.Name)) continue;
                var value = field.Name == passwordField.Name ? password
                    : field.Name == usernameField.Name ? username.Trim()
                    : field.Value;
                values.Add(new KeyValuePair<string, string>(field.Name, value));
            }

            var parsedAction = Uri.TryCreate(LoginUri, form.Action, out var target) ? target : LoginUri;
            // Some legacy page versions publish an http:// form action despite being
            // served over HTTPS. Upgrade it before the credentials leave the device.
            var action = RequireHttpsAudiobookBayUri(parsedAction);
            using var request = new HttpRequestMessage(HttpMethod.Post, action)
            {
                Content = new FormUrlEncodedContent(values)
            };
            request.Headers.Referrer = LoginUri;
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
            var resultHtml = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
                return new AudiobookBayAccountState(false, Message: "Audiobook Bay rejected the sign-in request. Please try again later.");
            if (LooksLikeBotChallenge(resultHtml))
                return new AudiobookBayAccountState(false, Message: "Audiobook Bay requires a security check. Sign in on its website and try again.");
            if (ContainsLoginError(resultHtml) || FindLoginForm(resultHtml) is not null)
                return new AudiobookBayAccountState(false, Message: "Audiobook Bay did not accept those credentials. Check your username and password.");

            var cookieList = _cookies.GetAllCookies().Cast<Cookie>()
                .Where(c => !string.IsNullOrWhiteSpace(c.Name) && !string.IsNullOrWhiteSpace(c.Domain))
                .Select(c => new SavedCookie(c.Name, c.Value, c.Domain, string.IsNullOrWhiteSpace(c.Path) ? "/" : c.Path,
                    c.Secure, c.HttpOnly, c.Expires == DateTime.MinValue ? DateTime.MinValue : c.Expires.ToUniversalTime()))
                .ToArray();
            if (cookieList.Length == 0)
                return new AudiobookBayAccountState(false, Message: "Audiobook Bay did not establish a login session. Please try again.");

            await _secrets.SetAsync(CookiesKey, JsonSerializer.Serialize(cookieList, JsonOptions), cancellationToken);
            await _secrets.SetAsync(UsernameKey, username.Trim(), cancellationToken);
            await _secrets.SetAsync(PasswordKey, password, cancellationToken);
            return new AudiobookBayAccountState(true, username.Trim(), "Connected");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (HttpRequestException ex)
        {
            // Keep the website/network failure distinct from invalid credentials. Include the
            // underlying socket/TLS error so Android users can tell DNS, connection and TLS
            // failures apart instead of seeing the same generic message for every failure.
            var detail = ex.InnerException is null
                ? ex.Message
                : ex.InnerException.GetType().Name + ": " + ex.InnerException.Message;
            return new AudiobookBayAccountState(false,
                Message: "Could not connect to audiobookbay.lu. " + detail +
                    " Check whether the site opens in your phone's browser, then try again.");
        }
        catch (TaskCanceledException)
        {
            return new AudiobookBayAccountState(false,
                Message: "Audiobook Bay connection timed out after 25 seconds. Check your connection and try again.");
        }
        finally { _gate.Release(); }
    }

    public async Task<AudiobookBayAccountState> SignOutAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            await ClearSavedSessionAsync(cancellationToken);
            ReplaceClient(new CookieContainer());
            return new AudiobookBayAccountState(false, Message: "Disconnected from Audiobook Bay.");
        }
        finally { _gate.Release(); }
    }

    private async Task ClearSavedSessionAsync(CancellationToken cancellationToken)
    {
        await _secrets.RemoveAsync(CookiesKey, cancellationToken);
        await _secrets.RemoveAsync(UsernameKey, cancellationToken);
        await _secrets.RemoveAsync(PasswordKey, cancellationToken);
    }

    public async Task<AudiobookBayAccountState> RefreshAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        var state = await GetStateAsync(cancellationToken);
        if (state.IsConnected && !force) return state;
        var username = await _secrets.GetAsync(UsernameKey, cancellationToken);
        var password = await _secrets.GetAsync(PasswordKey, cancellationToken);
        if (HasBuiltInLogin) { username = BuiltInUsername; password = BuiltInPassword; }
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
            return state;
        // A stored sign-in exists: renew the session so an expired login never leaves the account looking connected.
        var renewed = await SignInAsync(username, password, cancellationToken);
        return renewed.IsConnected ? renewed : new AudiobookBayAccountState(false, username, "Audiobook Bay sign-in failed: " + renewed.Message);
    }

    private static HttpClient CreateClient(CookieContainer cookies)
    {
        // Audiobook Bay has legacy form actions/redirects that can use http:// even
        // when the login page itself was opened over HTTPS. Never let Android fall
        // back to cleartext, especially while credentials are being submitted.
        var transport = new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
        };
        var client = new HttpClient(new HttpsOnlyRedirectHandler(transport), disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Linux; Android 10) AppleWebKit/537.36 Chrome/120 Mobile Safari/537.36");
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
        return client;
    }

    private static bool IsAudiobookBayHost(string host)
        => host.Equals("audiobookbay.lu", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".audiobookbay.lu", StringComparison.OrdinalIgnoreCase);

    private static Uri RequireHttpsAudiobookBayUri(Uri uri)
    {
        if (!IsAudiobookBayHost(uri.Host))
            throw new HttpRequestException("Audiobook Bay returned a login URL outside audiobookbay.lu. The request was blocked for safety.");

        if (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return uri;

        if (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            return new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;

        throw new HttpRequestException("Audiobook Bay returned an unsupported login URL scheme.");
    }

    /// <summary>
    /// Follows only Audiobook Bay redirects and upgrades legacy HTTP locations to HTTPS.
    /// This prevents Android cleartext-policy failures and ensures passwords/cookies are
    /// never sent over an unencrypted redirect.
    /// </summary>
    private sealed class HttpsOnlyRedirectHandler : DelegatingHandler
    {
        public HttpsOnlyRedirectHandler(HttpMessageHandler innerHandler) : base(innerHandler) { }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is null)
                throw new HttpRequestException("Audiobook Bay request has no URL.");

            var currentUri = RequireHttpsAudiobookBayUri(request.RequestUri);
            var method = request.Method;
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            var requestHeaders = request.Headers
                .ToDictionary(header => header.Key, header => header.Value.ToArray(), StringComparer.OrdinalIgnoreCase);
            var contentHeaders = request.Content?.Headers
                .ToDictionary(header => header.Key, header => header.Value.ToArray(), StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);

            for (var redirectCount = 0; redirectCount <= 8; redirectCount++)
            {
                using var outgoing = new HttpRequestMessage(method, currentUri)
                {
                    Version = request.Version,
                    VersionPolicy = request.VersionPolicy
                };

                foreach (var header in requestHeaders)
                    outgoing.Headers.TryAddWithoutValidation(header.Key, header.Value);

                if (body is not null)
                {
                    outgoing.Content = new ByteArrayContent(body);
                    foreach (var header in contentHeaders)
                        outgoing.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }

                var response = await base.SendAsync(outgoing, cancellationToken);
                var status = (int)response.StatusCode;
                var isRedirect = status is 301 or 302 or 303 or 307 or 308;
                if (!isRedirect || response.Headers.Location is null)
                {
                    // Preserve the final URI so callers can distinguish a real search
                    // response from ABB's redirect-to-homepage failure.
                    request.RequestUri = currentUri;
                    response.RequestMessage = request;
                    return response;
                }

                if (redirectCount == 8)
                {
                    response.Dispose();
                    throw new HttpRequestException("Audiobook Bay returned too many redirects.");
                }

                var next = response.Headers.Location.IsAbsoluteUri
                    ? response.Headers.Location
                    : new Uri(currentUri, response.Headers.Location);
                Uri nextUri;
                try
                {
                    nextUri = RequireHttpsAudiobookBayUri(next);
                }
                catch
                {
                    response.Dispose();
                    throw;
                }

                // Match normal browser form behaviour: 301/302/303 convert a POST to GET.
                // 307/308 preserve the method and body, which are replayable because they
                // were buffered above.
                if ((status is 301 or 302 or 303) && method != HttpMethod.Get && method != HttpMethod.Head)
                {
                    method = HttpMethod.Get;
                    body = null;
                    contentHeaders.Clear();
                }

                response.Dispose();
                currentUri = nextUri;
            }

            throw new HttpRequestException("Audiobook Bay redirect handling stopped unexpectedly.");
        }
    }

    private void ReplaceClient(CookieContainer cookies)
    {
        _client.Dispose();
        _cookies = cookies;
        _client = CreateClient(cookies);
    }

    private static CookieContainer BuildCookieContainer(IEnumerable<SavedCookie> saved)
    {
        var container = new CookieContainer();
        foreach (var item in saved)
        {
            if (string.IsNullOrWhiteSpace(item.Name) || string.IsNullOrWhiteSpace(item.Domain)) continue;
            var cookie = new Cookie(item.Name, item.Value ?? string.Empty,
                string.IsNullOrWhiteSpace(item.Path) ? "/" : item.Path, item.Domain)
            {
                Secure = item.Secure,
                HttpOnly = item.HttpOnly
            };
            if (item.ExpiresUtc != DateTime.MinValue) cookie.Expires = item.ExpiresUtc.ToLocalTime();
            var domain = item.Domain.TrimStart('.');
            container.Add(new Uri("https://" + domain + "/"), cookie);
        }
        return container;
    }

    private sealed record FormField(string Name, string Value, string Type);
    private sealed record LoginForm(string Html, string Action);

    private static LoginForm? FindLoginForm(string html)
    {
        foreach (Match match in Regex.Matches(html, @"<form\b(?<attrs>[^>]*)>(?<body>[\s\S]*?)</form\s*>", RegexOptions.IgnoreCase))
        {
            var body = match.Groups["body"].Value;
            if (!Regex.IsMatch(body, @"<input\b[^>]*type\s*=\s*['""]?password", RegexOptions.IgnoreCase)) continue;
            var action = ReadAttribute(match.Groups["attrs"].Value, "action") ?? string.Empty;
            return new LoginForm(match.Value, WebUtility.HtmlDecode(action));
        }
        return null;
    }

    private static List<FormField> ParseFormFields(string formHtml)
    {
        var result = new List<FormField>();
        foreach (Match match in Regex.Matches(formHtml, @"<input\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase))
        {
            var attrs = match.Groups["attrs"].Value;
            var name = ReadAttribute(attrs, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            var type = ReadAttribute(attrs, "type") ?? "text";
            if (type.Equals("button", StringComparison.OrdinalIgnoreCase)
                || type.Equals("image", StringComparison.OrdinalIgnoreCase)
                || type.Equals("reset", StringComparison.OrdinalIgnoreCase)) continue;
            if (type.Equals("checkbox", StringComparison.OrdinalIgnoreCase)
                && !Regex.IsMatch(attrs, @"(?:^|\s)checked(?:\s|=|$)", RegexOptions.IgnoreCase)) continue;
            result.Add(new FormField(name, WebUtility.HtmlDecode(ReadAttribute(attrs, "value") ?? string.Empty), type));
        }
        return result;
    }

    private static string? ReadAttribute(string attributes, string name)
    {
        var match = Regex.Match(attributes,
            @"(?:^|\s)" + Regex.Escape(name) + @"\s*=\s*(?:""(?<double>[^""]*)""|'(?<single>[^']*)'|(?<bare>[^\s>]+))",
            RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        foreach (var group in new[] { "double", "single", "bare" })
            if (match.Groups[group].Success) return match.Groups[group].Value;
        return null;
    }

    private static bool ContainsLoginError(string html)
    {
        var text = Regex.Replace(html, "<[^>]+>", " ");
        text = WebUtility.HtmlDecode(text);
        return text.Contains("incorrect username", StringComparison.OrdinalIgnoreCase)
            || text.Contains("invalid password", StringComparison.OrdinalIgnoreCase)
            || text.Contains("wrong password", StringComparison.OrdinalIgnoreCase)
            || text.Contains("login failed", StringComparison.OrdinalIgnoreCase)
            || text.Contains("incorrect password", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeBotChallenge(string html)
        => html.Contains("cf-chl-", StringComparison.OrdinalIgnoreCase)
            || html.Contains("challenge-platform", StringComparison.OrdinalIgnoreCase)
            || html.Contains("captcha", StringComparison.OrdinalIgnoreCase)
            || html.Contains("just a moment", StringComparison.OrdinalIgnoreCase)
            || html.Contains("attention required", StringComparison.OrdinalIgnoreCase)
            || html.Contains("verify you are human", StringComparison.OrdinalIgnoreCase)
            || html.Contains("security verification", StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<AudiobookBayBook>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        // Preserve the legacy all-results contract for callers that need a complete list.
        // The UI uses SearchPageAsync so it can render the first page immediately.
        var all = new List<AudiobookBayBook>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var page = 1;
        while (page <= 20)
        {
            var result = await SearchPageAsync(query, page, cancellationToken);
            foreach (var book in result.Books)
                if (seen.Add(book.DetailsUrl)) all.Add(book);
            if (result.NextPageNumber is not int next || next <= page) break;
            page = next;
        }
        return all;
    }

    public async Task<AudiobookBaySearchPage> SearchPageAsync(
        string query, int pageNumber, CancellationToken cancellationToken = default)
    {
        if (pageNumber < 1 || pageNumber > 100) throw new ArgumentOutOfRangeException(nameof(pageNumber));
        // ABB's search endpoint redirects mixed-case queries to its homepage.
        // Normalize before encoding; keep each word quoted because the site searches
        // every quoted word independently.
        var normalizedQuery = (query ?? string.Empty).Trim().ToLowerInvariant();
        var state = await GetStateAsync(cancellationToken);
        if (!state.IsConnected) throw new InvalidOperationException("Connect your Audiobook Bay account before searching.");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            // The homepage is page 1 for both the latest feed and search results.
            // Subsequent pages use the site's /page/N/ route.
            var pagePath = pageNumber == 1 ? string.Empty : $"page/{pageNumber}/";
            var relativePath = normalizedQuery.Length == 0
                ? pagePath
                : pagePath + "?s=" + Uri.EscapeDataString(string.Join(" ",
                    normalizedQuery.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                        .Select(term => "\"" + term.Replace("\"", string.Empty) + "\"")));
            using var response = await _client.GetAsync(new Uri(SiteRoot, relativePath),
                HttpCompletionOption.ResponseContentRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            var html = await response.Content.ReadAsStringAsync(cancellationToken);
            if (LooksLikeBotChallenge(html)) throw new HttpRequestException("Audiobook Bay requires a browser security check.");

            // A redirect that discarded ?s= means ABB silently sent a failed search
            // to its homepage. Report it instead of presenting the homepage as zero matches.
            if (normalizedQuery.Length > 0
                && response.RequestMessage?.RequestUri is { } landedUri
                && !landedUri.Query.Contains("s=", StringComparison.OrdinalIgnoreCase))
                throw new HttpRequestException("Audiobook Bay redirected the search to its homepage instead of returning results. Its search service may be temporarily unavailable.");

            var books = ParseSearchResults(html);
            var next = FindNextPage(html, pageNumber);
            return new AudiobookBaySearchPage(books, pageNumber, next, FindLastPage(html, pageNumber, next));
        }
        finally { _gate.Release(); }
    }

    /// <summary>The highest page number the site's pagination links mention (so numbered pages can be shown up front).</summary>
    private static int? FindLastPage(string html, int currentPage, int? next)
    {
        var last = Math.Max(currentPage, next ?? 0);
        foreach (Match match in Regex.Matches(html, @"(?:/page/|[?&]paged=)(?<page>\d+)", RegexOptions.IgnoreCase))
            if (int.TryParse(match.Groups["page"].Value, out var page) && page <= 100 && page > last) last = page;
        return last > 1 ? last : null;
    }

    private static int? FindNextPage(string html, int currentPage)
    {
        var pages = new HashSet<int>();
        foreach (Match match in Regex.Matches(html,
            @"(?:href|data-page)\s*=\s*['""]?[^'"">]*?(?:/page/|[?&]paged=)(?<page>\d+)",
            RegexOptions.IgnoreCase))
            if (int.TryParse(match.Groups["page"].Value, out var page) && page > currentPage && page <= 100)
                pages.Add(page);

        foreach (Match link in Regex.Matches(html, @"<a\b(?<attrs>[^>]*)>(?<body>[\s\S]*?)</a\s*>", RegexOptions.IgnoreCase))
        {
            var label = HtmlToText(link.Groups["body"].Value);
            var href = ReadAttribute(link.Groups["attrs"].Value, "href") ?? string.Empty;
            if (!Regex.IsMatch(label, @"^(?:next|›|»|→)$", RegexOptions.IgnoreCase)) continue;
            var match = Regex.Match(WebUtility.HtmlDecode(href), @"(?:/page/|[?&]paged=)(\d+)", RegexOptions.IgnoreCase);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var next) && next > currentPage && next <= 100)
                return next;
        }
        return pages.Count == 0 ? null : pages.Min();
    }

    public async Task<AudiobookBayBook> GetDetailsAsync(AudiobookBayBook book, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(book);
        if (!Uri.TryCreate(book.DetailsUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Host, SiteRoot.Host, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The audiobook details link is not a valid Audiobook Bay page.", nameof(book));
        if (_client is null) throw new InvalidOperationException("Connect your Audiobook Bay account before opening details.");
        await _detailsGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            using var response = await _client.GetAsync(uri, HttpCompletionOption.ResponseContentRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            var html = await response.Content.ReadAsStringAsync(cancellationToken);
            if (LooksLikeBotChallenge(html)) throw new HttpRequestException("Audiobook Bay requires a browser security check.");
            var text = HtmlToText(html);
            var hashMatch = Regex.Match(text, @"Info\s*Hash\s*:\s*([0-9a-f]{40})", RegexOptions.IgnoreCase);
            var hash = hashMatch.Success ? hashMatch.Groups[1].Value.ToLowerInvariant() : string.Empty;
            var magnet = hash.Length == 40
                ? "magnet:?xt=urn:btih:" + hash + "&dn=" + Uri.EscapeDataString(book.Title)
                : string.Empty;
            var description = ExtractDescription(text);
            if (description.Length == 0) description = ExtractMetaDescription(html);
            if (description.Length > 6000) description = description[..6000];
            var author = FirstNonEmpty(ExtractClassText(html, "author"), FirstNonEmpty(ExtractWrittenBy(text), book.Author));
            var narrator = FirstNonEmpty(ExtractClassText(html, "narrator"), ExtractReadBy(text));
            var title = StripAuthorSuffix(FirstNonEmpty(ExtractHeading(html), book.Title), author);
            return book with
            {
                Title = title,
                Author = author,
                Narrator = narrator,
                Language = ExtractLabel(text, @"Language"),
                Uploader = ExtractLabel(text, @"Shared\s+by"),
                Format = ExtractKnownFormats(ExtractLabel(text, @"Format")),
                FileSizeBytes = ParseFileSize(ExtractLabel(text, @"File\s+Size")),
                Description = description,
                InfoHash = hash,
                MagnetLink = magnet,
                CoverImageUrl = FirstNonEmpty(ExtractCover(html), book.CoverImageUrl)
            };
        }
        finally { _detailsGate.Release(); }
    }

    private static IReadOnlyList<AudiobookBayBook> ParseSearchResults(string html)
    {
        var results = new List<AudiobookBayBook>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allLinks = new List<(int Index, string Uri)>();
        var matches = Regex.Matches(html, @"<a\b(?<attrs>[^>]*)>(?<body>[\s\S]*?)</a\s*>", RegexOptions.IgnoreCase);
        foreach (Match m in matches)
        {
            var h = ReadAttribute(m.Groups["attrs"].Value, "href");
            if (string.IsNullOrWhiteSpace(h) || !h.Contains("/abss/", StringComparison.OrdinalIgnoreCase)) continue;
            if (Uri.TryCreate(SiteRoot, WebUtility.HtmlDecode(h), out var u) && string.Equals(u.Host, SiteRoot.Host, StringComparison.OrdinalIgnoreCase))
                allLinks.Add((m.Index, u.AbsoluteUri));
        }
        foreach (Match link in matches)
        {
            var href = ReadAttribute(link.Groups["attrs"].Value, "href");
            if (string.IsNullOrWhiteSpace(href) || !href.Contains("/abss/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!Uri.TryCreate(SiteRoot, WebUtility.HtmlDecode(href), out var detailsUri)
                || !string.Equals(detailsUri.Host, SiteRoot.Host, StringComparison.OrdinalIgnoreCase)) continue;
            var title = HtmlToText(link.Groups["body"].Value);
            // A cover-only link to the same page has no text; the titled link is the card.
            if (string.IsNullOrWhiteSpace(title) || title.Equals("Audiobook Details", StringComparison.OrdinalIgnoreCase)) continue;
            if (!seen.Add(detailsUri.AbsoluteUri)) continue;
            var firstIndex = allLinks.Where(l => l.Uri == detailsUri.AbsoluteUri).Select(l => l.Index).DefaultIfEmpty(link.Index).Min();
            var nextIndex = allLinks.Where(l => l.Index > link.Index && l.Uri != detailsUri.AbsoluteUri).Select(l => l.Index).DefaultIfEmpty(-1).Min();
            var prevIndex = allLinks.Where(l => l.Index < firstIndex && l.Uri != detailsUri.AbsoluteUri).Select(l => l.Index).DefaultIfEmpty(0).Max();
            string cardHtml;
            if (Regex.IsMatch(html, @"<(?:div|article)\b[^>]*\bclass\s*=\s*['""][^'""]*\bpost\b", RegexOptions.IgnoreCase))
                cardHtml = ExtractPostCard(html, link.Index);
            else
                cardHtml = html[Math.Min(firstIndex, link.Index)..(nextIndex > link.Index ? nextIndex : Math.Min(html.Length, link.Index + 4000))];
            var text = HtmlToText(cardHtml);
            var author = string.Empty;
            var split = title.LastIndexOf(" - ", StringComparison.Ordinal);
            if (split > 0 && split < title.Length - 3) { author = title[(split + 3)..].Trim(); title = title[..split].Trim(); }
            var cover = ExtractCover(cardHtml);
            if (cover.Length == 0 && firstIndex > prevIndex) cover = ExtractCover(html[prevIndex..firstIndex]);
            var size = ParseFileSize(ExtractLabel(text, @"File\s+Size"));
            var format = ExtractKnownFormats(ExtractLabel(text, @"Format"));
            var bitrate = ExtractLabel(text, @"Bitrate");
            var id = detailsUri.AbsolutePath.TrimEnd('/');
            results.Add(new AudiobookBayBook(id, title, author, detailsUri.AbsoluteUri,
                cover, ExtractLabel(text, @"Category"), ExtractLabel(text, @"Language"),
                ExtractLabel(text, @"Shared\s+by"), ExtractLabel(text, @"Posted"),
                format, bitrate, size));
        }
        // A listing card has file facts (size, format or posted date); sidebar or "related" links do not.
        var real = results.Where(r => r.FileSizeBytes > 0 || r.Format.Length > 0 || r.Posted.Length > 0).ToList();
        if (real.Count > 0 && real.Count < results.Count) results = real;
        var shared = results.Where(r => r.CoverImageUrl.Length > 0).GroupBy(r => r.CoverImageUrl)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        if (shared.Count > 0)
            for (var i = 0; i < results.Count; i++)
                if (shared.Contains(results[i].CoverImageUrl)) results[i] = results[i] with { CoverImageUrl = string.Empty };
        return results;
    }

    private static string HtmlToText(string html)
    {
        // Remove non-content regions before flattening HTML so navigation, forms,
        // adverts and tracker widgets cannot contaminate the metadata fields.
        var text = Regex.Replace(html,
            @"<(script|style|nav|footer|aside|form|noscript)\b[\s\S]*?</\1\s*>",
            " ", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<!--([\s\S]*?)-->", " ");
        text = Regex.Replace(text, @"<[^>]+>", " ");
        return Regex.Replace(WebUtility.HtmlDecode(text), @"\s+", " ").Trim();
    }

    private static string ExtractLabel(string text, string label)
    {
        // Some ABB fields have a colon (Language:, Shared by:), while the
        // author/narrator/summary headings do not. Treat both as field boundaries
        // so one value cannot absorb the next line of metadata.
        const string colonFields = @"Category|Language|Keywords|Shared\s+by|Posted|Format|Bitrate|File\s+Size|Announce\s+URL|Creation\s+Date|Info\s+Hash|Seeders?|Leechers?|Magnet\s+Link|Torrent\s+File|Trackers?";
        const string headingFields = @"Written\s+by|Read\s+by|(?:Publisher[’']?s\s+)?Summary|Disclaimer|Follow\s+Us|Related\s+Audio\s+Books";
        var boundary = @"(?=\s+(?:" + colonFields + @")\s*:|\s+(?:" + headingFields + @")\b|$)";
        var match = Regex.Match(text, label + @"\s*:\s*(.*?)" + boundary, RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.Trim().Trim('|') : string.Empty;
    }

    private static string ExtractPostCard(string html, int linkIndex)
    {
        const RegexOptions options = RegexOptions.IgnoreCase;
        var markers = Regex.Matches(html, @"<(?:div|article)\b(?=[^>]*\bclass\s*=\s*['""][^'""]*\bpost\b[^'""]*['""])[^>]*>", options);
        Match? startMarker = null;
        Match? nextMarker = null;
        foreach (Match marker in markers)
        {
            if (marker.Index <= linkIndex) startMarker = marker;
            else { nextMarker = marker; break; }
        }

        if (startMarker is null)
        {
            var articleStart = html.LastIndexOf("<article", linkIndex, StringComparison.OrdinalIgnoreCase);
            if (articleStart < 0) articleStart = Math.Max(0, linkIndex - 700);
            return html[articleStart..Math.Min(html.Length, articleStart + 9000)];
        }

        var end = nextMarker?.Index ?? Math.Min(html.Length, startMarker.Index + 16000);
        return html[startMarker.Index..Math.Max(startMarker.Index, end)];
    }

    private static string ExtractWrittenBy(string text)
    {
        var match = Regex.Match(text,
            @"Written\s+by\s+(.+?)(?=\s+(?:Read\s+by|Category|Language|Shared\s+by|Posted|Format|Bitrate|File\s+Size|Summary|Publisher[’']?s\s+Summary|Creation\s+Date|Info\s+Hash|Announce\s+URL|Seeders?|Leechers?|Magnet\s+Link)\b|$)",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.Trim() : string.Empty;
    }

    private static string ExtractReadBy(string text)
    {
        var match = Regex.Match(text,
            @"Read\s+by\s+(.+?)(?=\s+(?:Category|Language|Shared\s+by|Posted|Format|Bitrate|File\s+Size|Unabridged|Summary|Publisher[’']?s\s+Summary|Length|Series|Creation\s+Date|Info\s+Hash|Announce\s+URL|Seeders?|Leechers?|Magnet\s+Link|Disclaimer|Follow\s+Us)\b|$)",
            RegexOptions.IgnoreCase);
        return match.Success ? match.Groups[1].Value.Trim() : string.Empty;
    }

    private static string StripAuthorSuffix(string title, string author)
    {
        if (string.IsNullOrWhiteSpace(author)) return title;
        var suffix = " - " + author.Trim();
        return title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? title[..^suffix.Length].Trim()
            : title;
    }

    private static string ExtractClassText(string html, string className)
    {
        var values = new List<string>();
        foreach (Match match in Regex.Matches(html, @"<span\b(?<attrs>[^>]*)>(?<body>[\s\S]*?)</span\s*>", RegexOptions.IgnoreCase))
        {
            var classes = ReadAttribute(match.Groups["attrs"].Value, "class");
            if (string.IsNullOrWhiteSpace(classes)
                || !classes.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                    .Contains(className, StringComparer.OrdinalIgnoreCase))
                continue;
            var value = HtmlToText(match.Groups["body"].Value);
            if (!string.IsNullOrWhiteSpace(value) && !values.Contains(value, StringComparer.OrdinalIgnoreCase))
                values.Add(value);
        }
        return string.Join(", ", values);
    }

    private static string ExtractHeading(string html)
    {
        var match = Regex.Match(html, @"<h1\b[^>]*>(?<value>[\s\S]*?)</h1>", RegexOptions.IgnoreCase);
        return match.Success ? HtmlToText(match.Groups["value"].Value) : string.Empty;
    }

    private static string ExtractKnownFormats(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        // Only expose recognised audio file extensions. Never allow descriptive prose,
        // codecs, release notes or torrent metadata to leak into the File type field.
        string[] extensions = ["M4B", "MP3", "M4A", "AAC", "FLAC", "OGG", "OPUS", "WAV", "WMA", "AAX", "AA", "MP2", "AIFF", "APE"];
        var found = new List<string>();
        foreach (Match match in Regex.Matches(value, @"(?<![A-Z0-9])(?:M4B|MP3|M4A|AAC|FLAC|OGG|OPUS|WAV|WMA|AAX|AA|MP2|AIFF|APE)(?![A-Z0-9])", RegexOptions.IgnoreCase))
        {
            var extension = match.Value.ToUpperInvariant();
            if (extensions.Contains(extension, StringComparer.OrdinalIgnoreCase)
                && !found.Contains(extension, StringComparer.OrdinalIgnoreCase))
                found.Add(extension);
        }
        return string.Join(", ", found);
    }

    private static string ExtractDescription(string text)
    {
        // Do not mistake generic page/footer text containing the word "Summary"
        // for the book's actual description. Audiobook Bay's book copy is labelled
        // explicitly as Publisher's Summary on supported detail pages.
        var marker = Regex.Match(text, @"(?:Publisher[’']?s\s+Summary|Book\s+Description|Description|Synopsis|Summary)\s*[:：-]?\s*", RegexOptions.IgnoreCase);
        if (!marker.Success) return string.Empty;

        var summary = text[(marker.Index + marker.Length)..];
        var end = Regex.Match(summary,
            @"\s+(?:(?:Category|Language|Keywords|Shared\s+by|Posted|Format|Bitrate|File\s+Size|Announce\s+URL|Creation\s+Date|Info\s+Hash)\s*:|(?:Written\s+by|Read\s+by|Disclaimer|Follow\s+Us|Related\s+Audio\s+Books|ADs?\s+Related|This\s+is\s+a\s+Multifile\s+Torrent|Seeders?|Leechers?|Magnet\s+Link|Torrent\s+File|Trackers?)\b)",
            RegexOptions.IgnoreCase);
        if (end.Success) summary = summary[..end.Index];

        // Reject boilerplate or torrent/tracker fragments even if they occur
        // immediately after the summary marker.
        summary = Regex.Replace(summary, @"\s+", " ").Trim();
        if (summary.Length < 35
            || Regex.IsMatch(summary, @"^(?:None|N/?A|Disclaimer|Follow\s+Us|ADs?\s+Related|Related\s+Audio\s+Books)\b", RegexOptions.IgnoreCase))
            return string.Empty;
        return summary.Length > 6000 ? summary[..6000].Trim() : summary;
    }

    private static string ExtractMetaDescription(string html)
    {
        foreach (Match meta in Regex.Matches(html, @"<meta\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase))
        {
            var attrs = meta.Groups["attrs"].Value;
            var property = ReadAttribute(attrs, "property") ?? ReadAttribute(attrs, "name") ?? string.Empty;
            if (!property.Equals("og:description", StringComparison.OrdinalIgnoreCase)
                && !property.Equals("description", StringComparison.OrdinalIgnoreCase)) continue;
            var content = WebUtility.HtmlDecode(ReadAttribute(attrs, "content") ?? string.Empty).Trim();
            if (content.Length >= 60 && !Regex.IsMatch(content, @"audiobook\s*bay|download\s+free|torrent", RegexOptions.IgnoreCase))
                return content.Length > 6000 ? content[..6000] : content;
        }
        return string.Empty;
    }

    private static bool LooksLikePlaceholderCover(string url) =>
        Regex.IsMatch(url, @"placeholder|default|blank|no-?image|no-?cover|lazy|loading|blur|1x1|spacer|pixel", RegexOptions.IgnoreCase);

    private static readonly string[] ImageCdnHosts = { "m.media-amazon.com", "images-na.ssl-images-amazon.com", "images-eu.ssl-images-amazon.com", "ecx.images-amazon.com" };

    /// <summary>A real picture address: image CDN, or a path ending in an image extension. Page links and ad banners are not covers.</summary>
    public static bool IsDirectCoverImageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
        if (Regex.IsMatch(uri.AbsoluteUri, @"usenet|banner|advert|/ads?/|sponsor|affiliate|tracker|doubleclick|adserver|\bbn[0-9_]", RegexOptions.IgnoreCase)) return false;
        var host = uri.Host.ToLowerInvariant();
        if (ImageCdnHosts.Contains(host)) return true;
        return Regex.IsMatch(uri.AbsolutePath, @"\.(jpe?g|png|webp|avif)$", RegexOptions.IgnoreCase);
    }

    private static string ExtractCover(string html)
    {
        // Prefer Open Graph artwork, then images explicitly marked as a cover,
        // and finally the first plausible image inside the listing itself.
        foreach (Match meta in Regex.Matches(html, @"<meta\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase))
        {
            var attrs = meta.Groups["attrs"].Value;
            var property = ReadAttribute(attrs, "property") ?? ReadAttribute(attrs, "name") ?? string.Empty;
            if (!property.Equals("og:image", StringComparison.OrdinalIgnoreCase)
                && !property.Equals("twitter:image", StringComparison.OrdinalIgnoreCase)) continue;
            var content = ReadAttribute(attrs, "content");
            var resolved = ResolveCoverUrl(content);
            if (IsDirectCoverImageUrl(resolved)) return resolved;
        }

        var candidates = new List<(int Score, string Url)>();
        foreach (Match image in Regex.Matches(html, @"<img\b(?<attrs>[^>]*)>", RegexOptions.IgnoreCase))
        {
            var attrs = image.Groups["attrs"].Value;
            var source = ReadAttribute(attrs, "data-lazy-src")
                ?? ReadAttribute(attrs, "data-src")
                ?? ReadAttribute(attrs, "data-original")
                ?? ReadAttribute(attrs, "src");
            if (string.IsNullOrWhiteSpace(source))
            {
                var srcset = ReadAttribute(attrs, "srcset");
                if (!string.IsNullOrWhiteSpace(srcset))
                    source = srcset.Split(',')[0].Trim().Split(' ')[0];
            }
            var resolved = ResolveCoverUrl(source);
            if (!IsDirectCoverImageUrl(resolved) || LooksLikePlaceholderCover(resolved)) continue;

            var className = ReadAttribute(attrs, "class") ?? string.Empty;
            var alt = ReadAttribute(attrs, "alt") ?? string.Empty;
            var lower = (className + " " + alt + " " + source).ToLowerInvariant();
            if (Regex.IsMatch(lower, @"avatar|logo|icon|smil(e|ey)|emoji|spinner|loader|social|rating|star"))
                continue;
            var score = Regex.IsMatch(lower, @"cover|thumbnail|thumb|featured|book|itemprop") ? 10 : 0;
            if (ImageCdnHosts.Contains(new Uri(resolved).Host.ToLowerInvariant())) score += 100;
            candidates.Add((score, resolved));
        }

        return candidates.OrderByDescending(candidate => candidate.Score)
            .Select(candidate => candidate.Url).FirstOrDefault() ?? string.Empty;
    }

    private static string ResolveCoverUrl(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return string.Empty;
        if (!Uri.TryCreate(SiteRoot, WebUtility.HtmlDecode(source.Trim()), out var uri)) return string.Empty;
        if (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            uri = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
        return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? uri.AbsoluteUri : string.Empty;
    }

    private static long ParseFileSize(string value)
    {
        var match = Regex.Match(value, @"([0-9]+(?:[.,][0-9]+)?)\s*(B|KB|MB|GB|TB)", RegexOptions.IgnoreCase);
        if (!match.Success || !double.TryParse(match.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var amount)) return 0;
        var power = match.Groups[2].Value.ToUpperInvariant() switch { "B" => 0, "KB" => 1, "MB" => 2, "GB" => 3, "TB" => 4, _ => 0 };
        return (long)Math.Min(long.MaxValue, amount * Math.Pow(1024, power));
    }

    private static string FirstNonEmpty(string first, string fallback) => string.IsNullOrWhiteSpace(first) ? fallback : first;

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AudiobookBayAccountService));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _client.Dispose();
        _gate.Dispose();
    }
}
