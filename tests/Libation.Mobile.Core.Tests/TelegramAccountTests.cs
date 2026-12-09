using Libation.Mobile.Core;
using Libation.Mobile.Telegram;
using Libation.Mobile.UI.ViewModels;
using Xunit;

namespace Libation.Mobile.Core.Tests;

public sealed class TelegramAccountTests
{
    [Theory]
    [InlineData("PHONE_NUMBER_INVALID", "not valid")]
    [InlineData("rpc PHONE_CODE_INVALID", "not correct")]
    [InlineData("PHONE_CODE_EXPIRED", "expired")]
    [InlineData("PASSWORD_HASH_INVALID", "password is not correct")]
    [InlineData("FLOOD_WAIT_120", "2 min")]
    [InlineData("FLOOD_WAIT_30", "30 s")]
    [InlineData("Unable to connect to the remote server", "Could not reach")]
    [InlineData("something odd with secrets abc123", "sign-in failed")]
    public void ErrorMessages_AreFriendly_AndNeverEchoRawText(string raw, string expectedPart)
    {
        var text = TelegramErrorMessages.Describe(raw);
        Assert.Contains(expectedPart, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("abc123", text);
    }

    [Theory]
    [InlineData("12345", "abcdef", true)]
    [InlineData(" 12345 ", " abcdef ", true)]
    [InlineData("", "abc", false)]
    [InlineData("0", "abc", false)]
    [InlineData("x", "abc", false)]
    [InlineData("123", "", false)]
    [InlineData(null, null, false)]
    public void AppKeys_ParseOnlyWhenBothPresent(string? id, string? hash, bool ok)
        => Assert.Equal(ok, TelegramAppKeys.TryCreate(id, hash) is not null);

    [Fact]
    public async Task WithoutKeys_ServiceReportsNotConfigured()
    {
        using var service = new TelegramAccountService(new MemorySecrets(), keys: null);
        Assert.False(service.IsConfigured);
        Assert.Equal(TelegramLoginStep.NotConfigured, (await service.GetStateAsync()).Step);
        Assert.Equal(TelegramLoginStep.NotConfigured, (await service.StartLoginAsync("+911234567890")).Step);
    }

    [Fact]
    public async Task BadPhoneNumber_IsRejectedBeforeAnyNetwork()
    {
        using var service = new TelegramAccountService(new MemorySecrets(), new TelegramAppKeys(1, "h"));
        var state = await service.StartLoginAsync("12");
        Assert.Equal(TelegramLoginStep.SignedOut, state.Step);
        Assert.Contains("not valid", state.Message);
    }

    [Fact]
    public async Task SavedSessionAndName_MeansSignedIn_WithoutNetwork_AndSignOutForgetsIt()
    {
        var secrets = new MemorySecrets();
        await secrets.SetAsync(TelegramAccountService.SessionKey, "c2Vzc2lvbg==");
        using var service = new TelegramAccountService(secrets, new TelegramAppKeys(1, "h"));
        // A session without a completed login (no name yet) is not "signed in".
        Assert.Equal(TelegramLoginStep.SignedOut, (await service.GetStateAsync()).Step);
        await secrets.SetAsync(TelegramAccountService.NameKey, "Asha K");
        var state = await service.GetStateAsync();
        Assert.Equal(TelegramLoginStep.SignedIn, state.Step);
        Assert.Equal("Asha K", state.DisplayName);

        var after = await service.SignOutAsync();
        Assert.Equal(TelegramLoginStep.SignedOut, after.Step);
        Assert.Null(await secrets.GetAsync(TelegramAccountService.SessionKey));
        Assert.Null(await secrets.GetAsync(TelegramAccountService.NameKey));
    }

    [Fact]
    public async Task SessionStorage_WritesVersionedSnapshotsAndMigratesLegacySession()
    {
        var secrets = new MemorySecrets();
        var bytes = CreateSessionSnapshot(ApiHash, includeAuthKey: true);
        await secrets.SetAsync(TelegramAccountService.SessionKey, Convert.ToBase64String(bytes));

        var storage = new TelegramSessionStorage(secrets, new TelegramAppKeys(1, ApiHash));
        var loaded = await storage.LoadCandidatesAsync();
        var legacy = Assert.Single(loaded.Candidates);
        Assert.True(legacy.IsLegacy);
        Assert.Equal(bytes, legacy.Bytes);

        storage.BeginClient(legacy.Bytes);
        await storage.PersistAuthenticatedSessionAsync();

        var primary = await secrets.GetAsync(TelegramSessionStorage.CurrentSessionKey);
        var backup = await secrets.GetAsync(TelegramSessionStorage.CurrentBackupKey);
        Assert.False(string.IsNullOrWhiteSpace(primary));
        Assert.Equal(primary, backup);
        Assert.Null(await secrets.GetAsync(TelegramAccountService.SessionKey));
        Assert.Null(await secrets.GetAsync(TelegramAccountService.SessionBackupKey));

        var restored = await storage.LoadCandidatesAsync();
        Assert.Equal(bytes, Assert.Single(restored.Candidates).Bytes);
    }

    [Fact]
    public async Task SessionStorage_DoesNotOverwriteGoodSessionWithMissingDataCenterKey()
    {
        var secrets = new MemorySecrets();
        var storage = new TelegramSessionStorage(secrets, new TelegramAppKeys(1, ApiHash));
        var valid = CreateSessionSnapshot(ApiHash, includeAuthKey: true);
        var incomplete = CreateSessionSnapshot(ApiHash, includeAuthKey: false);

        storage.BeginClient(null);
        storage.SaveSnapshot(valid);
        storage.SaveSnapshot(incomplete);

        var restored = await storage.LoadCandidatesAsync();
        Assert.Equal(valid, Assert.Single(restored.Candidates).Bytes);
    }

    [Fact]
    public async Task SessionStorage_FallsBackToConfirmedBackupWhenPrimaryEnvelopeIsUnreadable()
    {
        var secrets = new MemorySecrets();
        var storage = new TelegramSessionStorage(secrets, new TelegramAppKeys(1, ApiHash));
        var knownGood = CreateSessionSnapshot(ApiHash, includeAuthKey: true);

        storage.BeginClient(knownGood);
        await storage.PersistAuthenticatedSessionAsync();
        await secrets.SetAsync(TelegramSessionStorage.CurrentSessionKey, "{unreadable");

        var restored = await storage.LoadCandidatesAsync();
        var backup = Assert.Single(restored.Candidates);
        Assert.Equal("v2 backup", backup.Source);
        Assert.Equal(knownGood, backup.Bytes);
    }

    [Fact]
    public async Task SessionStorage_ReadFailureOnPrimaryFallsBackToConfirmedBackup()
    {
        var backing = new MemorySecrets();
        var seed = new TelegramSessionStorage(backing, new TelegramAppKeys(1, ApiHash));
        var snapshot = CreateSessionSnapshot(ApiHash, includeAuthKey: true);
        seed.BeginClient(snapshot);
        await seed.PersistAuthenticatedSessionAsync();

        var secrets = new ReadFailingSecrets(backing, TelegramSessionStorage.CurrentSessionKey);
        var restored = new TelegramSessionStorage(secrets, new TelegramAppKeys(1, ApiHash));
        var loaded = await restored.LoadCandidatesAsync();

        var candidate = Assert.Single(loaded.Candidates);
        Assert.Equal("v2 backup", candidate.Source);
        Assert.Equal(snapshot, candidate.Bytes);
        Assert.True(await restored.HasAnySessionAsync());
    }

    [Fact]
    public async Task SessionStorage_RejectsSnapshotsEncryptedWithDifferentApiHash()
    {
        var secrets = new MemorySecrets();
        var storage = new TelegramSessionStorage(secrets, new TelegramAppKeys(1, ApiHash));
        storage.BeginClient(null);
        storage.SaveSnapshot(CreateSessionSnapshot(ApiHash, includeAuthKey: true));

        var changedKeys = new TelegramSessionStorage(secrets,
            new TelegramAppKeys(1, "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"));
        var result = await changedKeys.LoadCandidatesAsync();

        Assert.Empty(result.Candidates);
        Assert.Contains("different application API hash", result.Problem);
    }

    [Fact]
    public void SessionValidator_RejectsNullOrMissingDataCenterAuthKey()
    {
        var nullKey = CreateSessionSnapshot(ApiHash, includeAuthKey: false);
        Assert.False(TelegramSessionStorage.TryValidateSnapshot(nullKey, ApiHash, out var reason));
        Assert.Contains("authorization key is missing", reason);
    }

    private const string ApiHash = "0123456789abcdef0123456789abcdef";

    private static byte[] CreateSessionSnapshot(string apiHash, bool includeAuthKey)
    {
        var json = includeAuthKey
            ? "{\"DCSessions\":{\"2\":{\"AuthKey\":\"" + Convert.ToBase64String(Enumerable.Range(0, 256).Select(i => (byte)i).ToArray()) + "\"}}}"
            : "{\"DCSessions\":{\"2\":{}}}";
        var jsonBytes = System.Text.Encoding.UTF8.GetBytes(json);
        var digest = System.Security.Cryptography.SHA256.HashData(jsonBytes);
        var plaintext = digest.Concat(jsonBytes).ToArray();

        using var aes = System.Security.Cryptography.Aes.Create();
        aes.Mode = System.Security.Cryptography.CipherMode.CBC;
        aes.Padding = System.Security.Cryptography.PaddingMode.PKCS7;
        aes.Key = Convert.FromHexString(apiHash);
        aes.GenerateIV();
        using var encryptor = aes.CreateEncryptor();
        var ciphertext = encryptor.TransformFinalBlock(plaintext, 0, plaintext.Length);
        return aes.IV.Concat(ciphertext).ToArray();
    }

    [Fact]
    public async Task ViewModel_WalksThroughCodeAndPassword_AndDisconnects()
    {
        var dir = Path.Combine(Path.GetTempPath(), "TgVm", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var fake = new FakeAccount();
            var vm = new MainViewModel(new JsonLibraryRepository(Path.Combine(dir, "l.json")),
                new JsonDownloadQueue(Path.Combine(dir, "q.json")), telegramAccount: fake);
            await vm.InitializeAsync();
            Assert.True(vm.IsTelegramSignedOut);
            Assert.True(vm.ShowConnectTelegramButton);

            vm.TelegramPhoneInput = "+91 98765 43210";
            await vm.TelegramStartLoginAsync();
            Assert.True(vm.IsTelegramAwaitingCode);
            Assert.Equal("+91 98765 43210", fake.Phone);

            vm.TelegramCodeInput = "12345";
            await vm.TelegramSubmitCodeAsync();
            Assert.True(vm.IsTelegramAwaitingPassword);
            Assert.Equal(string.Empty, vm.TelegramCodeInput);

            vm.TelegramPasswordInput = "pw";
            await vm.TelegramSubmitPasswordAsync();
            Assert.True(vm.IsTelegramSignedIn);
            Assert.Contains("Asha", vm.TelegramProfileName);
            Assert.Equal("Connected", vm.TelegramAccountStatus);
            Assert.False(vm.ShowConnectTelegramButton);
            Assert.Equal(string.Empty, vm.TelegramPasswordInput);

            await vm.TelegramSignOutAsync();
            Assert.True(vm.IsTelegramSignedOut);
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }

    [Fact]
    public async Task ViewModel_WithoutService_ShowsNotConfigured()
    {
        var dir = Path.Combine(Path.GetTempPath(), "TgVm", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var vm = new MainViewModel(new JsonLibraryRepository(Path.Combine(dir, "l.json")),
                new JsonDownloadQueue(Path.Combine(dir, "q.json")));
            await vm.InitializeAsync();
            Assert.True(vm.IsTelegramNotConfigured);
            Assert.Contains("not configured", vm.TelegramAccountStatus);
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
    }

    private sealed class FakeAccount : ITelegramAccountService
    {
        public string? Phone;
        public bool IsConfigured => true;
        public Task<TelegramAccountState> GetStateAsync(CancellationToken c = default) => Task.FromResult(new TelegramAccountState(TelegramLoginStep.SignedOut));
        public Task<TelegramAccountState> StartLoginAsync(string phoneNumber, CancellationToken c = default) { Phone = phoneNumber; return Task.FromResult(new TelegramAccountState(TelegramLoginStep.AwaitingCode)); }
        public Task<TelegramAccountState> SubmitCodeAsync(string code, CancellationToken c = default) => Task.FromResult(new TelegramAccountState(TelegramLoginStep.AwaitingPassword));
        public Task<TelegramAccountState> SubmitPasswordAsync(string password, CancellationToken c = default) => Task.FromResult(new TelegramAccountState(TelegramLoginStep.SignedIn, "Asha K"));
        public Task<TelegramAccountState> SignOutAsync(CancellationToken c = default) => Task.FromResult(new TelegramAccountState(TelegramLoginStep.SignedOut));
    }

    private sealed class ReadFailingSecrets(ISecretStore inner, string failingKey) : ISecretStore
    {
        public Task SetAsync(string key, string value, CancellationToken c = default) => inner.SetAsync(key, value, c);
        public Task<string?> GetAsync(string key, CancellationToken c = default)
            => key == failingKey
                ? Task.FromException<string?>(new System.Security.Cryptography.CryptographicException("simulated unreadable primary"))
                : inner.GetAsync(key, c);
        public Task RemoveAsync(string key, CancellationToken c = default) => inner.RemoveAsync(key, c);
    }

    private sealed class MemorySecrets : ISecretStore
    {
        private readonly Dictionary<string, string> _values = [];
        public Task SetAsync(string key, string value, CancellationToken c = default) { _values[key] = value; return Task.CompletedTask; }
        public Task<string?> GetAsync(string key, CancellationToken c = default) => Task.FromResult(_values.GetValueOrDefault(key));
        public Task RemoveAsync(string key, CancellationToken c = default) { _values.Remove(key); return Task.CompletedTask; }
    }
}
