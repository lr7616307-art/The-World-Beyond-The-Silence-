using System.Text.Json;
using Libation.Mobile.Core;
using Libation.Mobile.Telegram.Tdlib;

namespace Libation.Mobile.Telegram;

/// <summary>Where the app's Telegram api_id / api_hash come from (build-time, never typed by the user).</summary>
public sealed record TelegramAppKeys(int ApiId, string ApiHash)
{
    public static TelegramAppKeys? TryCreate(string? apiId, string? apiHash)
        => int.TryParse(apiId?.Trim(), out var id) && id > 0 && !string.IsNullOrWhiteSpace(apiHash)
            ? new TelegramAppKeys(id, apiHash.Trim())
            : null;
}

/// <summary>
/// The user's Telegram account, on TDLib (the library Telegram X is built on). TDLib stores the login and
/// its own database in <c>dataDirectory</c> and reconnects by itself, so there is no session to save or lose here.
/// </summary>
public sealed class TelegramAccountService : ITelegramAccountService, IDisposable
{
    internal const string NameKey = "telegram.display_name.v1";
    internal const string UsernameKey = "telegram.username.v1";
    /// <summary>Kept across sign-out so a different account signing in later can be recognised.</summary>
    internal const string LastUserIdKey = "telegram.last_user_id.v1";

    private readonly ISecretStore _secrets;
    private readonly TelegramAppKeys? _keys;
    private readonly string _dataDirectory;
    private readonly string _filesDirectory;
    private readonly string _deviceModel;
    private readonly string _platform;
    private readonly string _systemVersion;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _call = new(1, 1);
    private readonly List<(Func<string, bool> Test, TaskCompletionSource<string> Done)> _waiters = [];

    private TdClient? _client;
    private string _auth = string.Empty;
    private JsonElement _authState;
    private volatile bool _connected;
    private volatile string? _lostMessage;
    private bool _wasSignedIn;
    private int _generation;
    private long _myId;

    public TelegramAccountService(
        ISecretStore secrets, TelegramAppKeys? keys, string? dataDirectory = null, string? filesDirectory = null,
        string? deviceModel = null, string? platform = null, string? systemVersion = null)
    {
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _keys = keys;
        _dataDirectory = dataDirectory ?? Path.Combine(Path.GetTempPath(), "telegram");
        _filesDirectory = string.IsNullOrWhiteSpace(filesDirectory)
            ? Path.Combine(_dataDirectory, "tdlib-files")
            : Path.GetFullPath(filesDirectory);
        _deviceModel = string.IsNullOrWhiteSpace(deviceModel) ? "Android" : deviceModel.Trim();
        _platform = string.IsNullOrWhiteSpace(platform) ? "Android" : platform.Trim();
        _systemVersion = string.IsNullOrWhiteSpace(systemVersion) ? string.Empty : systemVersion.Trim();
    }

    public bool IsConfigured => _keys is not null;

    /// <summary>Changes whenever the account is replaced, so cached chat data can be dropped.</summary>
    public int Generation => Volatile.Read(ref _generation);

    /// <summary>The signed-in user's id once known (0 before).</summary>
    internal long MyUserId => Interlocked.Read(ref _myId);

    private string DatabaseDirectory => Path.Combine(_dataDirectory, "tdlib");
    private string FilesDirectory => _filesDirectory;

    /// <summary>Stable app-private staging area for Telegram uploads. Files are retained so TDLib can reuse partial uploads.</summary>
    internal string UploadDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "telegram", "uploads");
    private string? PhotoPath => Path.Combine(_dataDirectory, "telegram-profile.jpg");

    // ---- engine ----------------------------------------------------------------------------------------------

    private TdClient EnsureClient()
    {
        lock (_gate)
        {
            if (_client is not null) return _client;
            Directory.CreateDirectory(DatabaseDirectory);
            Directory.CreateDirectory(FilesDirectory);
            _auth = string.Empty;
            _connected = false;
            _client = TdClient.Create(OnUpdate);
            return _client;
        }
    }

    /// <summary>Hands a connected client to callers that read chats and files.</summary>
    internal TdClient? PeekClient() => _client;

    internal event Action<JsonElement>? RawUpdate;

    private void OnUpdate(JsonElement update)
    {
        var type = Td.Type(update);
        if (type == "updateAuthorizationState")
        {
            HandleAuthState(Td.Get(update, "authorization_state"));
            return;
        }
        if (type == "updateConnectionState")
            _connected = Td.Type(Td.Get(update, "state")) == "connectionStateReady";
        try { RawUpdate?.Invoke(update); } catch (Exception) { }
    }

    private void HandleAuthState(JsonElement state)
    {
        var type = Td.Type(state);
        List<(Func<string, bool> Test, TaskCompletionSource<string> Done)> ready;
        lock (_gate)
        {
            _auth = type;
            _authState = state;
            ready = _waiters.Where(w => w.Test(type)).ToList();
            foreach (var w in ready) _waiters.Remove(w);
        }
        DiagnosticLog.Write("telegram auth state: " + type);
        if (type == "authorizationStateWaitTdlibParameters") _ = SendParametersAsync();
        if (type == "authorizationStateReady") { _wasSignedIn = true; _lostMessage = null; }
        if (type == "authorizationStateWaitPhoneNumber" && _wasSignedIn)
        {
            _wasSignedIn = false;
            _lostMessage = "Telegram ended this login. Connect Telegram again in Account.";
            Interlocked.Increment(ref _generation);
        }
        foreach (var w in ready) w.Done.TrySetResult(type);
    }

    private async Task SendParametersAsync()
    {
        if (_keys is null || _client is null) return;
        try
        {
            await _client.SendAsync(Td.Request("setTdlibParameters",
                ("use_test_dc", false),
                ("database_directory", DatabaseDirectory),
                ("files_directory", FilesDirectory),
                ("database_encryption_key", string.Empty),
                ("use_file_database", true),
                ("use_chat_info_database", true),
                ("use_message_database", true),
                ("use_secret_chats", false),
                ("api_id", _keys.ApiId),
                ("api_hash", _keys.ApiHash),
                ("system_language_code", "en"),
                ("device_model", _deviceModel),
                ("system_version", _systemVersion),
                ("application_version", "1.0"),
                // Partial files are resumable user downloads; do not age them out automatically.
                ("enable_storage_optimizer", false)));
        }
        catch (Exception ex) { DiagnosticLog.Write("telegram parameters failed: " + ex.Message); }
    }

    /// <summary>Waits until the login state satisfies the test (or the time runs out) and returns the state.</summary>
    private async Task<string> WaitForAsync(Func<string, bool> test, TimeSpan timeout, CancellationToken token)
    {
        TaskCompletionSource<string> tcs;
        lock (_gate)
        {
            if (test(_auth)) return _auth;
            tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((test, tcs));
        }
        try { return await tcs.Task.WaitAsync(timeout, token); }
        catch (TimeoutException) { lock (_gate) return _auth; }
    }

    private static bool IsSettled(string state) => state is not ("" or "authorizationStateWaitTdlibParameters");

    // ---- state -----------------------------------------------------------------------------------------------

    public async Task<TelegramAccountState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        if (_keys is null) return new TelegramAccountState(TelegramLoginStep.NotConfigured);
        EnsureClient();
        var state = await WaitForAsync(IsSettled, TimeSpan.FromSeconds(10), cancellationToken);
        return await ToAccountStateAsync(state, cancellationToken);
    }

    private async Task<TelegramAccountState> ToAccountStateAsync(string state, CancellationToken token, string? message = null)
    {
        switch (state)
        {
            case "authorizationStateReady":
                var name = await _secrets.GetAsync(NameKey, token);
                var username = await _secrets.GetAsync(UsernameKey, token);
                if (string.IsNullOrWhiteSpace(name)) { await RefreshProfileAsync(token); name = await _secrets.GetAsync(NameKey, token); username = await _secrets.GetAsync(UsernameKey, token); }
                return new TelegramAccountState(TelegramLoginStep.SignedIn, string.IsNullOrWhiteSpace(name) ? "Telegram account" : name,
                    Message: message, Username: string.IsNullOrWhiteSpace(username) ? null : username,
                    PhotoPath: File.Exists(PhotoPath) ? PhotoPath : null);
            case "authorizationStateWaitCode":
                return new TelegramAccountState(TelegramLoginStep.AwaitingCode, Message: message ?? DescribeDelivery(CodeType()));
            case "authorizationStateWaitPassword":
                return new TelegramAccountState(TelegramLoginStep.AwaitingPassword,
                    Message: message ?? "This account has two-step verification. Enter your Telegram password.");
            case "authorizationStateWaitPhoneNumber":
            case "authorizationStateClosed":
            case "authorizationStateLoggingOut":
            case "authorizationStateClosing":
                return new TelegramAccountState(TelegramLoginStep.SignedOut, Message: message ?? _lostMessage);
            case "authorizationStateWaitRegistration":
                return new TelegramAccountState(TelegramLoginStep.SignedOut,
                    Message: "This number has no Telegram account. Create one in the Telegram app first.");
            case "":
            case "authorizationStateWaitTdlibParameters":
                return new TelegramAccountState(TelegramLoginStep.SignedOut, Message: message ?? "Telegram is still starting. Try again in a moment.");
            default:
                return new TelegramAccountState(TelegramLoginStep.SignedOut,
                    Message: message ?? "This account needs a sign-in step the app does not support.");
        }
    }

    private string CodeType()
    {
        lock (_gate) return Td.Type(Td.Get(Td.Get(_authState, "code_info"), "type"));
    }

    internal static string DescribeDelivery(string? via) => via switch
    {
        null or "" => "Telegram sent you a code. Check your Telegram app, or tap \"Send code by SMS\".",
        var v when v.Contains("TelegramMessage", StringComparison.OrdinalIgnoreCase) || v.Contains("App", StringComparison.OrdinalIgnoreCase) =>
            "Telegram sent the code to your Telegram app, not by SMS. Open Telegram on a device where you are signed in and look in the chat named \"Telegram\". No Telegram app? Tap \"Send code by SMS\".",
        var v when v.Contains("Sms", StringComparison.OrdinalIgnoreCase) => "Telegram sent the code by SMS to your phone.",
        var v when v.Contains("Call", StringComparison.OrdinalIgnoreCase) => "Telegram will call you and read out the code.",
        var v => $"Telegram sent the code ({v}). Enter it below, or tap \"Send code by SMS\"."
    };

    private async Task RefreshProfileAsync(CancellationToken token)
    {
        try
        {
            var me = await EnsureClient().SendAsync(Td.Request("getMe"), token);
            Interlocked.Exchange(ref _myId, Td.Long(me, "id"));
            var name = string.Join(' ', new[] { Td.Str(me, "first_name"), Td.Str(me, "last_name") }.Where(x => x.Length > 0));
            var username = Td.Items(Td.Get(me, "usernames"), "active_usernames").Select(u => u.GetString()).FirstOrDefault(u => !string.IsNullOrEmpty(u));
            if (string.IsNullOrWhiteSpace(name)) name = username ?? "Telegram account";
            await _secrets.SetAsync(NameKey, name, token);
            if (!string.IsNullOrWhiteSpace(username)) await _secrets.SetAsync(UsernameKey, username, token);
            else await _secrets.RemoveAsync(UsernameKey, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { DiagnosticLog.Write("telegram profile failed: " + ex.Message); }
    }

    /// <summary>Returns only user-visible profile and current-session information; no auth keys or TDLib credentials.</summary>
    public async Task<TelegramAccountDetails?> GetAccountDetailsAsync(CancellationToken cancellationToken = default)
    {
        var client = await GetReadyClientAsync(cancellationToken);
        var me = await client.SendAsync(Td.Request("getMe"), cancellationToken);
        var userId = Td.Long(me, "id");
        var phone = Td.Str(me, "phone_number");

        string? bio = null;
        string? birthday = null;
        if (userId > 0)
        {
            try
            {
                var fullInfo = await client.SendAsync(Td.Request("getUserFullInfo", ("user_id", userId)), cancellationToken);
                var bioText = Td.Str(Td.Get(fullInfo, "bio"), "text").Trim();
                if (!string.IsNullOrWhiteSpace(bioText)) bio = bioText;
                var birth = Td.Get(fullInfo, "birthdate");
                var day = Td.Int(birth, "day");
                var month = Td.Int(birth, "month");
                var year = Td.Int(birth, "year");
                if (day is >= 1 and <= 31 && month is >= 1 and <= 12)
                {
                    var date = new DateTime(year is >= 1 and <= 9999 ? year : 2000, month, day);
                    birthday = year > 0
                        ? date.ToString("dd MMM yyyy", System.Globalization.CultureInfo.InvariantCulture)
                        : date.ToString("dd MMM", System.Globalization.CultureInfo.InvariantCulture);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DiagnosticLog.Write("telegram full profile details unavailable: " + ex.GetType().Name);
            }
        }

        string? ip = null;
        string? location = null;
        DateTimeOffset? loggedInAt = null;
        string? deviceModel = null;
        string? platform = null;
        string? systemVersion = null;
        try
        {
            var sessions = await client.SendAsync(Td.Request("getActiveSessions"), cancellationToken);
            var current = Td.Items(sessions, "sessions").FirstOrDefault(s => Td.Bool(s, "is_current"));
            if (current.ValueKind == JsonValueKind.Object)
            {
                ip = Td.Str(current, "ip_address");
                location = Td.Str(current, "location");
                var loginUnix = Td.Long(current, "log_in_date");
                if (loginUnix > 0)
                {
                    try { loggedInAt = DateTimeOffset.FromUnixTimeSeconds(loginUnix); }
                    catch (ArgumentOutOfRangeException) { }
                }
                deviceModel = Td.Str(current, "device_model");
                platform = Td.Str(current, "platform");
                systemVersion = Td.Str(current, "system_version");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write("telegram active session details unavailable: " + ex.GetType().Name);
        }

        return new TelegramAccountDetails(
            userId, NullIfBlank(phone), NullIfBlank(bio), NullIfBlank(birthday), NullIfBlank(ip),
            NullIfBlank(location), loggedInAt, NullIfBlank(deviceModel), NullIfBlank(platform), NullIfBlank(systemVersion));
    }

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public async Task<string?> GetProfilePhotoPathAsync(CancellationToken cancellationToken = default)
    {
        if (File.Exists(PhotoPath)) return PhotoPath;
        try
        {
            var client = await GetReadyClientAsync(cancellationToken);
            var me = await client.SendAsync(Td.Request("getMe"), cancellationToken);
            var fileId = Td.Int(Td.Get(Td.Get(me, "profile_photo"), "small"), "id");
            if (fileId == 0) return null;
            var local = await TelegramFiles.DownloadAsync(this, client, fileId, null, cancellationToken);
            if (local is null) return null;
            Directory.CreateDirectory(_dataDirectory);
            File.Copy(local, PhotoPath!, overwrite: true);
            return PhotoPath;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { DiagnosticLog.Write("telegram profile photo failed: " + ex.Message); return null; }
    }

    // ---- login -----------------------------------------------------------------------------------------------

    public async Task<TelegramAccountState> StartLoginAsync(string phoneNumber, CancellationToken cancellationToken = default)
    {
        if (_keys is null) return new TelegramAccountState(TelegramLoginStep.NotConfigured);
        var phone = NormalizePhone(phoneNumber);
        if (phone is null)
            return new TelegramAccountState(TelegramLoginStep.SignedOut, Message: TelegramErrorMessages.Describe("PHONE_NUMBER_INVALID"));
        await _call.WaitAsync(cancellationToken);
        try
        {
            var client = EnsureClient();
            var state = await WaitForAsync(IsSettled, TimeSpan.FromSeconds(15), cancellationToken);
            if (state == "authorizationStateReady") return await ToAccountStateAsync(state, cancellationToken);
            if (state != "authorizationStateWaitPhoneNumber")
                return await ToAccountStateAsync(state, cancellationToken);
            await client.SendAsync(Td.Request("setAuthenticationPhoneNumber", ("phone_number", phone)), cancellationToken);
            state = await WaitForAsync(s => s is not "authorizationStateWaitPhoneNumber", TimeSpan.FromSeconds(30), cancellationToken);
            return await FinishStepAsync(state, cancellationToken);
        }
        catch (TdException ex) { return new TelegramAccountState(TelegramLoginStep.SignedOut, Message: TelegramErrorMessages.Describe(ex.Message)); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write("telegram login failed: " + ex);
            return new TelegramAccountState(TelegramLoginStep.SignedOut, Message: TelegramErrorMessages.Describe(ex));
        }
        finally { _call.Release(); }
    }

    public async Task<TelegramAccountState> SubmitCodeAsync(string code, CancellationToken cancellationToken = default)
        => await SubmitAsync(code, "authorizationStateWaitCode", TelegramLoginStep.AwaitingCode,
            Td.Request("checkAuthenticationCode", ("code", (code ?? string.Empty).Trim())), cancellationToken);

    public async Task<TelegramAccountState> SubmitPasswordAsync(string password, CancellationToken cancellationToken = default)
        => await SubmitAsync(password, "authorizationStateWaitPassword", TelegramLoginStep.AwaitingPassword,
            Td.Request("checkAuthenticationPassword", ("password", password ?? string.Empty)), cancellationToken);

    private async Task<TelegramAccountState> SubmitAsync(string? value, string expected, TelegramLoginStep step,
        Dictionary<string, object?> request, CancellationToken cancellationToken)
    {
        if (_keys is null) return new TelegramAccountState(TelegramLoginStep.NotConfigured);
        if (string.IsNullOrEmpty(value))
            return new TelegramAccountState(step, Message: step == TelegramLoginStep.AwaitingCode
                ? "Enter the code Telegram sent you." : "Enter your Telegram password.");
        await _call.WaitAsync(cancellationToken);
        try
        {
            string current; lock (_gate) current = _auth;
            if (current != expected)
                return new TelegramAccountState(TelegramLoginStep.SignedOut, Message: "Start again with your phone number.");
            await EnsureClient().SendAsync(request, cancellationToken);
            var state = await WaitForAsync(s => s != expected, TimeSpan.FromSeconds(30), cancellationToken);
            return await FinishStepAsync(state, cancellationToken);
        }
        catch (TdException ex)
        {
            // A wrong code or password can be retried; the state stays where it is.
            return new TelegramAccountState(step, Message: TelegramErrorMessages.Describe(ex.Message));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write("telegram code/password step failed: " + ex.Message);
            return new TelegramAccountState(step, Message: TelegramErrorMessages.Describe(ex));
        }
        finally { _call.Release(); }
    }

    private async Task<TelegramAccountState> FinishStepAsync(string state, CancellationToken token)
    {
        if (state != "authorizationStateReady") return await ToAccountStateAsync(state, token);
        var changed = false;
        await RefreshProfileAsync(token);
        var userId = MyUserId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var lastId = await _secrets.GetAsync(LastUserIdKey, token);
        changed = userId != "0" && lastId != userId; // no remembered account counts as different: stale data is dropped once
        if (userId != "0") await _secrets.SetAsync(LastUserIdKey, userId, token);
        Interlocked.Increment(ref _generation);
        var result = await ToAccountStateAsync(state, token);
        return result with { AccountChanged = changed };
    }

    public async Task<TelegramAccountState> ResendCodeAsync(CancellationToken cancellationToken = default)
    {
        if (_keys is null) return new TelegramAccountState(TelegramLoginStep.NotConfigured);
        string current; lock (_gate) current = _auth;
        if (current != "authorizationStateWaitCode")
            return new TelegramAccountState(TelegramLoginStep.SignedOut, Message: "Start again with your phone number.");
        try
        {
            await EnsureClient().SendAsync(Td.Request("resendAuthenticationCode"), cancellationToken);
            await Task.Delay(800, cancellationToken);
            return await ToAccountStateAsync("authorizationStateWaitCode", cancellationToken);
        }
        catch (TdException ex)
        {
            return new TelegramAccountState(TelegramLoginStep.AwaitingCode, Message: TelegramErrorMessages.Describe(ex.Message));
        }
    }

    private static string? NormalizePhone(string? input)
    {
        var digits = new string((input ?? string.Empty).Where(char.IsDigit).ToArray());
        return digits.Length is >= 6 and <= 15 ? digits : null;
    }

    // ---- sign out, reconnect -----------------------------------------------------------------------------------

    public async Task<TelegramAccountState> SignOutAsync(CancellationToken cancellationToken = default)
    {
        await _call.WaitAsync(cancellationToken);
        try
        {
            try
            {
                if (_client is not null)
                {
                    _wasSignedIn = false;
                    await _client.SendAsync(Td.Request("logOut"), cancellationToken).WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
                    await WaitForAsync(s => s == "authorizationStateClosed", TimeSpan.FromSeconds(10), cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* offline or already ended */ }
            DropClient();
            try { if (Directory.Exists(DatabaseDirectory)) Directory.Delete(DatabaseDirectory, true); } catch (IOException) { }
            try { if (Directory.Exists(FilesDirectory)) Directory.Delete(FilesDirectory, true); } catch (IOException) { }
            await _secrets.RemoveAsync(NameKey, cancellationToken);
            await _secrets.RemoveAsync(UsernameKey, cancellationToken);
            try { if (File.Exists(PhotoPath)) File.Delete(PhotoPath!); } catch (IOException) { }
            _lostMessage = null;
            Interlocked.Increment(ref _generation);
            return new TelegramAccountState(TelegramLoginStep.SignedOut);
        }
        finally { _call.Release(); }
    }

    private void DropClient()
    {
        lock (_gate) { _client?.Detach(); _client = null; _auth = string.Empty; _connected = false; }
    }

    /// <summary>Confirms that the account is signed in and TDLib has a working connection.</summary>
    public async Task<bool> CheckConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (_keys is null) return false;
        try
        {
            EnsureClient();
            var state = await WaitForAsync(IsSettled, TimeSpan.FromSeconds(10), cancellationToken);
            if (state != "authorizationStateReady") return false;
            for (var i = 0; i < 30 && !_connected; i++) await Task.Delay(500, cancellationToken);
            return _connected;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { DiagnosticLog.Write("telegram connection check failed: " + ex.GetType().Name); return false; }
    }

    /// <summary>TDLib reconnects by itself; this only makes sure the engine is running.</summary>
    public Task ResetConnectionAsync(CancellationToken cancellationToken = default)
    {
        if (_keys is not null) EnsureClient();
        return Task.CompletedTask;
    }

    /// <summary>The signed-in client, started if necessary. Throws when signed out.</summary>
    internal async Task<TdClient> GetReadyClientAsync(CancellationToken cancellationToken)
    {
        if (_keys is null) throw new InvalidOperationException("Telegram is not set up in this build.");
        var client = EnsureClient();
        var state = await WaitForAsync(s => s is "authorizationStateReady" or "authorizationStateWaitPhoneNumber" or "authorizationStateClosed",
            TimeSpan.FromSeconds(20), cancellationToken);
        if (state != "authorizationStateReady")
            throw new InvalidOperationException(_lostMessage ?? "Connect Telegram in Account first.");
        if (MyUserId == 0) await RefreshProfileAsync(cancellationToken);
        return client;
    }

    public void Dispose() { DropClient(); _call.Dispose(); }
}
