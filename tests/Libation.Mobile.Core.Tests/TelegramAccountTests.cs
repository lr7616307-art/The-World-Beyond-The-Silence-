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
    public async Task SessionStream_MirrorsEveryFlushIntoTheSecretStore()
    {
        var secrets = new MemorySecrets();
        using (var stream = new SecretBackedSessionStream(secrets, "k", existing: null))
        {
            stream.Write([1, 2, 3], 0, 3);
            stream.Flush();
        }
        Assert.Equal([1, 2, 3], Convert.FromBase64String((await secrets.GetAsync("k"))!));
        using var reopened = new SecretBackedSessionStream(secrets, "k", [1, 2, 3]);
        Assert.Equal(3, reopened.Length);
        Assert.Equal(0, reopened.Position);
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

    private sealed class MemorySecrets : ISecretStore
    {
        private readonly Dictionary<string, string> _values = [];
        public Task SetAsync(string key, string value, CancellationToken c = default) { _values[key] = value; return Task.CompletedTask; }
        public Task<string?> GetAsync(string key, CancellationToken c = default) => Task.FromResult(_values.GetValueOrDefault(key));
        public Task RemoveAsync(string key, CancellationToken c = default) { _values.Remove(key); return Task.CompletedTask; }
    }
}
