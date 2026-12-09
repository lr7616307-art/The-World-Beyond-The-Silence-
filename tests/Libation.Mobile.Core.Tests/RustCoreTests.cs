using System.Text.Json;
using System.Text.Json.Nodes;
using Libation.Mobile.Core;
using Libation.Mobile.Rust;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class RustCoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Unwrap_ReturnsDataOnSuccess()
    {
        var data = RustResponse.Unwrap("""{"success":true,"data":{"value":7}}""");
        Assert.Equal(7, data.GetProperty("value").GetInt32());
    }

    [Fact]
    public void Unwrap_ThrowsRustErrorMessage()
    {
        var ex = Assert.Throws<RustBridgeException>(() =>
            RustResponse.Unwrap("""{"success":false,"error":"nope"}"""));
        Assert.Equal("nope", ex.Message);
    }

    [Fact]
    public async Task AccountStore_RoundTripsAccountLargerThanOneSecret()
    {
        var secrets = new MemorySecrets(maxValueLength: 8 * 1024);
        var store = new RustAccountStore(secrets);
        var account = new JsonObject { ["account_id"] = "a:in", ["blob"] = new string('x', 40_000) };

        await store.SaveAsync(account);
        var loaded = await store.LoadAsync();

        Assert.NotNull(loaded);
        Assert.Equal(40_000, loaded!["blob"]!.GetValue<string>().Length);
        Assert.True(secrets.Count > 1);

        await store.ClearAsync();
        Assert.Equal(0, secrets.Count);
        Assert.Null(await store.LoadAsync());
    }

    [Fact]
    public async Task AccountStore_ShrinkingAccountRemovesOldChunks()
    {
        var secrets = new MemorySecrets();
        var store = new RustAccountStore(secrets);
        await store.SaveAsync(new JsonObject { ["blob"] = new string('x', 30_000) });
        var before = secrets.Count;
        await store.SaveAsync(new JsonObject { ["blob"] = "small" });
        Assert.True(secrets.Count < before);
        Assert.Equal("small", (await store.LoadAsync())!["blob"]!.GetValue<string>());
    }

    [Fact]
    public void AccountFactory_MapsRegistrationLikeLibriSync()
    {
        var account = RustAccountFactory.Build(Registration(), Locale(), Now);

        Assert.Equal("user-1:in", account["account_id"]!.GetValue<string>());
        Assert.Equal("Asha K (IN)", account["account_name"]!.GetValue<string>());
        var identity = account["identity"]!;
        Assert.Equal("access-1", identity["access_token"]!["token"]!.GetValue<string>());
        Assert.Equal("2026-11-30T11:00:00.000Z", identity["access_token"]!["expires_at"]!.GetValue<string>());
        Assert.Equal("refresh-1", identity["refresh_token"]!.GetValue<string>());
        Assert.Equal("adp-1", identity["adp_token"]!.GetValue<string>());
        Assert.Equal("session-1", identity["cookies"]!["session-id"]!.GetValue<string>());
        Assert.Equal("A2CZJZGLK2JJVM", identity["device_type"]!.GetValue<string>());
        Assert.Equal("store-cookie", identity["store_authentication_cookie"]!.GetValue<string>());
    }

    [Fact]
    public async Task Authenticator_SignsInAndStoresAccount()
    {
        var bridge = new FakeBridge();
        var accounts = new RustAccountStore(new MemorySecrets());
        var clock = new FixedClock(Now);
        var authenticator = new RustAccountAuthenticator(bridge, accounts, clock, Path.GetTempFileName());

        var challenge = await authenticator.BeginSignInAsync(new("audible-mobile", "IN"));
        Assert.Equal("www.amazon.in", challenge.AuthorizationUri.Host);

        var session = await authenticator.CompleteSignInAsync(challenge.ChallengeId,
            "https://www.amazon.in/ap/maplanding?openid.oa2.authorization_code=CODE");

        Assert.Equal("user-1:in", session.AccountId);
        Assert.Equal("access-1", session.AccessToken);
        Assert.True(await authenticator.HasRestorableIdentityAsync());
        Assert.Contains("ExchangeAuthCode", bridge.Calls);
        Assert.Equal("verifier-1", bridge.LastExchange!["pkce_verifier"]!.GetValue<string>());
        Assert.Equal("SERIAL-1", bridge.LastExchange!["device_serial"]!.GetValue<string>());
    }

    [Fact]
    public async Task Authenticator_RejectsCallbackFromAnotherHost()
    {
        var authenticator = new RustAccountAuthenticator(
            new FakeBridge(), new RustAccountStore(new MemorySecrets()), new FixedClock(Now), Path.GetTempFileName());
        var challenge = await authenticator.BeginSignInAsync(new("audible-mobile", "in"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => authenticator.CompleteSignInAsync(
            challenge.ChallengeId, "https://evil.example/ap/maplanding?openid.oa2.authorization_code=CODE"));
    }

    [Fact]
    public async Task Authenticator_RejectsUnsupportedMarketplace()
    {
        var authenticator = new RustAccountAuthenticator(
            new FakeBridge(), new RustAccountStore(new MemorySecrets()), new FixedClock(Now), Path.GetTempFileName());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            authenticator.BeginSignInAsync(new("audible-mobile", "zz")));
    }

    [Fact]
    public async Task Authenticator_ChallengeCanOnlyBeUsedOnce()
    {
        var authenticator = new RustAccountAuthenticator(
            new FakeBridge(), new RustAccountStore(new MemorySecrets()), new FixedClock(Now), Path.GetTempFileName());
        var challenge = await authenticator.BeginSignInAsync(new("audible-mobile", "in"));
        const string url = "https://www.amazon.in/ap/maplanding?openid.oa2.authorization_code=CODE";
        await authenticator.CompleteSignInAsync(challenge.ChallengeId, url);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            authenticator.CompleteSignInAsync(challenge.ChallengeId, url));
    }

    [Fact]
    public async Task Disconnect_ClearsAccountLegacyIdentityAndDatabase()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".db");
        await File.WriteAllTextAsync(databasePath, "x");
        var accounts = new RustAccountStore(new MemorySecrets());
        await accounts.SaveAsync(new JsonObject { ["account_id"] = "a" });
        var legacyCleared = false;
        var authenticator = new RustAccountAuthenticator(new FakeBridge(), accounts, new FixedClock(Now), databasePath,
            _ => { legacyCleared = true; return Task.CompletedTask; });

        await authenticator.DisconnectAsync();

        Assert.False(await authenticator.HasRestorableIdentityAsync());
        Assert.True(legacyCleared);
        Assert.False(File.Exists(databasePath));
    }

    [Fact]
    public async Task Catalogue_SyncsAllPagesThenReadsBooks()
    {
        var bridge = new FakeBridge { SyncPages = 3, BookCount = 450 };
        var accounts = new RustAccountStore(new MemorySecrets());
        await accounts.SaveAsync(StoredAccount(Now.AddHours(1)));
        var provider = new RustLibraryCatalogProvider(bridge, accounts,
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "lib.db"), new FixedClock(Now));

        var books = await provider.GetLibraryAsync();

        Assert.Equal(450, books.Count);
        Assert.Equal(3, bridge.Calls.Count(c => c == "SyncLibraryPage"));
        Assert.Equal(new[] { 1, 2, 3 }, bridge.SyncedPages);
        Assert.DoesNotContain("RefreshAccessToken", bridge.Calls);
    }

    [Fact]
    public async Task Catalogue_RefreshesTokenItselfWhenNearExpiry()
    {
        var bridge = new FakeBridge { SyncPages = 1, BookCount = 1 };
        var accounts = new RustAccountStore(new MemorySecrets());
        await accounts.SaveAsync(StoredAccount(Now.AddMinutes(20)));
        var provider = new RustLibraryCatalogProvider(bridge, accounts,
            Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "lib.db"), new FixedClock(Now));

        await provider.GetLibraryAsync();

        Assert.Contains("RefreshAccessToken", bridge.Calls);
        Assert.True(bridge.Calls.ToList().IndexOf("RefreshAccessToken") < bridge.Calls.ToList().IndexOf("SyncLibraryPage"));
        Assert.Equal("access-2", (await accounts.LoadAsync())!["identity"]!["access_token"]!["token"]!.GetValue<string>());
    }

    [Fact]
    public async Task Catalogue_RequiresSignIn()
    {
        var provider = new RustLibraryCatalogProvider(new FakeBridge(), new RustAccountStore(new MemorySecrets()),
            "unused.db", new FixedClock(Now));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetLibraryAsync());
    }

    [Fact]
    public void Map_BuildsEntryFromRustBook()
    {
        using var doc = JsonDocument.Parse("""
            {"audible_product_id":"B0TEST","title":"Dune","subtitle":"Book One","description":"d",
             "authors":["Frank Herbert"," "],"narrators":["A","B"],"duration_seconds":78300,
             "cover_url":"https://m.media-amazon.com/x.jpg","series_name":"Dune"}
            """);
        var book = RustLibraryCatalogProvider.Map(doc.RootElement)!;

        Assert.Equal("B0TEST", book.ProviderId);
        Assert.Equal("Dune: Book One", book.Title);
        Assert.Equal("Frank Herbert", book.Author);
        Assert.Equal("A, B", book.Narrator);
        Assert.Equal("21h 45m", book.Length);
        Assert.Equal("https://m.media-amazon.com/x.jpg", book.CoverImageUrl);
        Assert.Equal("Dune", book.Series);
    }

    [Fact]
    public void Map_DropsInsecureCoverAndMissingProductId()
    {
        using var insecure = JsonDocument.Parse("""{"audible_product_id":"B1","title":"T","cover_url":"http://x/y.jpg"}""");
        var book = RustLibraryCatalogProvider.Map(insecure.RootElement)!;
        Assert.Equal(string.Empty, book.CoverImageUrl);
        Assert.Equal("Unknown author", book.Author);

        using var noId = JsonDocument.Parse("""{"title":"T"}""");
        Assert.Null(RustLibraryCatalogProvider.Map(noId.RootElement));
    }

    private static JsonNode Locale() => JsonNode.Parse(
        """{"country_code":"in","name":"India","domain":"audible.in","with_username":true}""")!;

    private static JsonNode Registration() => JsonNode.Parse("""
        {"bearer":{"access_token":"access-1","refresh_token":"refresh-1","expires_in":"3600"},
         "mac_dms":{"device_private_key":"key-1","adp_token":"adp-1"},
         "website_cookies":[{"Name":"session-id","Value":"session-1","Path":"/","Domain":".amazon.in","Expires":"","IsSecure":true,"IsHttpOnly":true}],
         "store_authentication_cookie":{"cookie":"store-cookie"},
         "device_info":{"device_serial_number":"SERIAL-1","device_type":"A2CZJZGLK2JJVM","device_name":"iPhone"},
         "customer_info":{"account_pool":"Amazon","user_id":"user-1","home_region":"EU","name":"Asha K","given_name":"Asha"}}
        """)!;

    private static JsonObject StoredAccount(DateTimeOffset expires)
    {
        var account = RustAccountFactory.Build(Registration(), Locale(), Now);
        account["identity"]!["access_token"]!["expires_at"] = RustAccountFactory.FormatTimestamp(expires);
        return account;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class MemorySecrets(int maxValueLength = int.MaxValue) : ISecretStore
    {
        private readonly Dictionary<string, string> _values = new();
        public int Count => _values.Count;

        public Task SetAsync(string key, string value, CancellationToken cancellationToken = default)
        {
            if (value.Length > maxValueLength) throw new ArgumentOutOfRangeException(nameof(value));
            _values[key] = value;
            return Task.CompletedTask;
        }

        public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult(_values.TryGetValue(key, out var value) ? value : null);

        public Task RemoveAsync(string key, CancellationToken cancellationToken = default)
        {
            _values.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeBridge : IRustNativeBridge
    {
        private readonly object _gate = new();
        private readonly List<string> _calls = [];
        public IReadOnlyCollection<string> Calls { get { lock (_gate) return _calls.ToArray(); } }
        public List<int> SyncedPages { get; } = [];
        public JsonNode? LastExchange { get; private set; }
        public int SyncPages { get; init; } = 1;
        public int BookCount { get; init; }

        public string Invoke(string function, string parametersJson)
        {
            lock (_gate) _calls.Add(function);
            var p = string.IsNullOrWhiteSpace(parametersJson) ? null : JsonNode.Parse(parametersJson);
            switch (function)
            {
                case "GetSupportedLocales":
                    return Ok("""{"locales":[{"country_code":"us","name":"US","domain":"audible.com","with_username":true},{"country_code":"in","name":"India","domain":"audible.in","with_username":true}]}""");
                case "GenerateOAuthUrl":
                    var code = p!["locale_code"]!.GetValue<string>();
                    return Ok($$"""{"authorization_url":"https://www.amazon.{{code}}/ap/signin?x=1","pkce_verifier":"verifier-1","state":"s","device_serial":"SERIAL-1"}""");
                case "ParseOAuthCallback":
                    return Ok("""{"authorization_code":"AUTH-CODE"}""");
                case "ExchangeAuthCode":
                    LastExchange = p;
                    return Ok(Registration().ToJsonString());
                case "RefreshAccessToken":
                    return Ok("""{"access_token":"access-2","expires_in":3600,"token_type":"bearer"}""");
                case "InitDatabase":
                    return Ok("""{"initialized":true}""");
                case "SyncLibraryPage":
                    var page = p!["page"]!.GetValue<int>();
                    lock (_gate) SyncedPages.Add(page);
                    return Ok($$"""{"total_items":0,"has_more":{{(page < SyncPages ? "true" : "false")}}}""");
                case "GetBooks":
                    var offset = p!["offset"]!.GetValue<int>();
                    var limit = p["limit"]!.GetValue<int>();
                    var books = Enumerable.Range(offset, Math.Max(0, Math.Min(limit, BookCount - offset)))
                        .Select(i => $$"""{"audible_product_id":"B{{i}}","title":"Book {{i}}","authors":["A"],"narrators":[],"duration_seconds":3600,"cover_url":""}""");
                    return Ok($$"""{"books":[{{string.Join(",", books)}}],"total_count":{{BookCount}}}""");
                default:
                    return """{"success":false,"error":"unexpected call"}""";
            }
        }

        private static string Ok(string data) => $$"""{"success":true,"data":{{data}}}""";
    }
}
