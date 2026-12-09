using TL;
using Libation.Mobile.Core;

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
/// The Telegram session lives in memory while the client runs and is mirrored, encrypted, into the
/// secret store every time WTelegramClient flushes it.
/// </summary>
internal sealed class SecretBackedSessionStream : MemoryStream
{
    private readonly ISecretStore _secrets;
    private readonly string _key;

    /// <summary>
    /// Writes to the secret store only while allowed. A reconnect that fails must never overwrite the saved
    /// login with a half-empty session, which is what made the account look connected but stop working.
    /// </summary>
    public bool AllowPersist { get; set; }

    public SecretBackedSessionStream(ISecretStore secrets, string key, byte[]? existing)
    {
        _secrets = secrets;
        _key = key;
        AllowPersist = existing is not { Length: > 0 }; // a brand-new login may save; a restored one waits until it is confirmed
        if (existing is { Length: > 0 })
        {
            Write(existing, 0, existing.Length);
            Position = 0;
        }
    }

    // WTelegramClient does not always call Flush after it rewrites the session, so a login could live only in
    // memory and be lost when Android killed the app. Any change to the stream now schedules a save shortly after
    // the writing stops (waiting avoids saving a half-written session).
    private Timer? _saveTimer;
    private void ScheduleSave()
    {
        if (!AllowPersist) return;
        lock (this)
        {
            _saveTimer ??= new Timer(_ => { try { Persist(); } catch (Exception) { } }, null, Timeout.Infinite, Timeout.Infinite);
            _saveTimer.Change(400, Timeout.Infinite);
        }
    }

    public override void Write(byte[] buffer, int offset, int count) { base.Write(buffer, offset, count); ScheduleSave(); }
    public override void Write(ReadOnlySpan<byte> buffer) { base.Write(buffer); ScheduleSave(); }
    public override void WriteByte(byte value) { base.WriteByte(value); ScheduleSave(); }
    public override void SetLength(long value) { base.SetLength(value); ScheduleSave(); }
    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    { await base.WriteAsync(buffer, offset, count, cancellationToken); ScheduleSave(); }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    { await base.WriteAsync(buffer, cancellationToken); ScheduleSave(); }

    public override void Flush()
    {
        base.Flush();
        Persist();
    }

    // MemoryStream.FlushAsync does not call Flush(), so a session saved asynchronously was never kept.
    public override async Task FlushAsync(CancellationToken cancellationToken)
    {
        await base.FlushAsync(cancellationToken);
        Persist();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _saveTimer?.Dispose(); } catch (Exception) { }
            try { Persist(); } catch (Exception) { }
        }
        base.Dispose(disposing);
    }

    /// <summary>Saves the current session into the secret store.</summary>
    public void Persist()
    {
        if (!AllowPersist) return;
        byte[] bytes;
        try { bytes = ToArray(); } catch (ObjectDisposedException) { return; }
        if (bytes.Length == 0) return;
        _secrets.SetAsync(_key, Convert.ToBase64String(bytes)).GetAwaiter().GetResult();
    }
}

public sealed class TelegramAccountService : ITelegramAccountService, IDisposable
{
    internal const string SessionKey = "telegram.session.v1";
    internal const string NameKey = "telegram.display_name.v1";
    /// <summary>Copy of the last session that was confirmed to be logged in.</summary>
    internal const string SessionBackupKey = "telegram.session.backup.v1";
    internal const string UsernameKey = "telegram.username.v1";
    /// <summary>Kept across sign-out so a different account signing in later can be recognised.</summary>
    internal const string LastUserIdKey = "telegram.last_user_id.v1";

    private int _generation;
    private DateTime _retryAfterUtc = DateTime.MinValue;
    private volatile string? _lostMessage;
    /// <summary>Changes whenever the connection or the account is replaced, so cached chat data can be dropped.</summary>
    public int Generation => Volatile.Read(ref _generation);

    private readonly ISecretStore _secrets;
    private readonly TelegramAppKeys? _keys;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WTelegram.Client? _client;
    private SecretBackedSessionStream? _sessionStream;
    private readonly string? _dataDirectory;
    private TelegramLoginStep _pending = TelegramLoginStep.SignedOut;
    private string? _phone;
    private volatile string? _codeVia;
    private volatile int _waitSeconds;

    public TelegramAccountService(ISecretStore secrets, TelegramAppKeys? keys, string? dataDirectory = null)
    {
        _dataDirectory = dataDirectory;
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _keys = keys;
        // WTelegram's own progress and error lines go to the diagnostics log (never the phone number or code).
        WTelegram.Helpers.Log = (level, text) =>
        {
            if (text is not null)
            {
                var via = System.Text.RegularExpressions.Regex.Match(text, @"verification code has been sent via (\w+)");
                if (via.Success) _codeVia = via.Groups[1].Value;
                var wait = System.Text.RegularExpressions.Regex.Match(text, @"must wait (\d+) more seconds");
                if (wait.Success && int.TryParse(wait.Groups[1].Value, out var seconds)) _waitSeconds = seconds;
            }
            if (level >= 2) DiagnosticLog.Write($"wtelegram[{level}] " + System.Text.RegularExpressions.Regex.Replace(text ?? string.Empty, @"\d{7,}", "#"));
        };
    }

    public bool IsConfigured => _keys is not null;

    public async Task<TelegramAccountState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        if (_keys is null) return new TelegramAccountState(TelegramLoginStep.NotConfigured);
        if (_pending is TelegramLoginStep.AwaitingCode or TelegramLoginStep.AwaitingPassword)
            return new TelegramAccountState(_pending);
        // The name is only saved once login completed, so a half-finished login never counts as signed in.
        var session = await _secrets.GetAsync(SessionKey, cancellationToken);
        var name = await _secrets.GetAsync(NameKey, cancellationToken);
        if (string.IsNullOrEmpty(session) || string.IsNullOrWhiteSpace(name))
            return new TelegramAccountState(TelegramLoginStep.SignedOut);
        var username = await _secrets.GetAsync(UsernameKey, cancellationToken);
        return new TelegramAccountState(TelegramLoginStep.SignedIn, name,
            Username: string.IsNullOrWhiteSpace(username) ? null : username, PhotoPath: ExistingPhotoPath(),
            Message: _lostMessage);
    }

    private string? PhotoPath => _dataDirectory is null ? null : Path.Combine(_dataDirectory, "telegram-profile.jpg");
    private string? ExistingPhotoPath() => PhotoPath is { } p && File.Exists(p) ? p : null;

    public async Task<string?> GetProfilePhotoPathAsync(CancellationToken cancellationToken = default)
    {
        if (ExistingPhotoPath() is { } existing) return existing;
        if (PhotoPath is not { } path) return null;
        try
        {
            var client = await GetConnectedClientAsync(cancellationToken);
            if (client?.User is not { } user) return null;
            Directory.CreateDirectory(_dataDirectory!);
            using var stream = new MemoryStream();
            await client.DownloadProfilePhotoAsync(user, stream, big: false).WaitAsync(cancellationToken);
            if (stream.Length == 0) return null;
            await File.WriteAllBytesAsync(path, stream.ToArray(), cancellationToken);
            return path;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            DiagnosticLog.Write("telegram profile photo failed: " + ex.GetType().Name + ": " + ex.Message);
            return null;
        }
    }

    // WTelegram does its connection and key exchange synchronously before its first await. On a phone that
    // takes seconds, so the whole login step runs on the thread pool and never freezes the screen.
    public Task<TelegramAccountState> StartLoginAsync(string phoneNumber, CancellationToken cancellationToken = default)
        => Task.Run(() => StartLoginCoreAsync(phoneNumber, cancellationToken), cancellationToken);

    private async Task<TelegramAccountState> StartLoginCoreAsync(string phoneNumber, CancellationToken cancellationToken)
    {
        if (_keys is null) return new TelegramAccountState(TelegramLoginStep.NotConfigured);
        var phone = NormalizePhone(phoneNumber);
        if (phone is null)
            return new TelegramAccountState(TelegramLoginStep.SignedOut,
                Message: TelegramErrorMessages.Describe("PHONE_NUMBER_INVALID"));

        await _gate.WaitAsync(cancellationToken);
        try
        {
            DisposeClient();
            await _secrets.RemoveAsync(SessionKey, cancellationToken);
            await _secrets.RemoveAsync(SessionBackupKey, cancellationToken);
            await _secrets.RemoveAsync(NameKey, cancellationToken);
            await _secrets.RemoveAsync(UsernameKey, cancellationToken);
            DeletePhoto();
            _client = await CreateClientAsync(existingSession: null, cancellationToken);
            _phone = phone;
            return await ContinueAsync(phone, TelegramLoginStep.SignedOut, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write("telegram login failed: " + ex);
            DisposeClient();
            return new TelegramAccountState(TelegramLoginStep.SignedOut, Message: TelegramErrorMessages.Describe(ex));
        }
        finally { _gate.Release(); }
    }

    public Task<TelegramAccountState> SubmitCodeAsync(string code, CancellationToken cancellationToken = default)
        // Telegram codes are digits; people paste "12 345" or "1-2345".
        => Task.Run(() => SubmitAsync(new string((code ?? string.Empty).Where(char.IsDigit).ToArray()), TelegramLoginStep.AwaitingCode, cancellationToken), cancellationToken);

    public Task<TelegramAccountState> SubmitPasswordAsync(string password, CancellationToken cancellationToken = default)
        => Task.Run(() => SubmitAsync(password, TelegramLoginStep.AwaitingPassword, cancellationToken), cancellationToken);

    public Task<TelegramAccountState> ResendCodeAsync(CancellationToken cancellationToken = default)
        => Task.Run(async () =>
        {
            if (_keys is null) return new TelegramAccountState(TelegramLoginStep.NotConfigured);
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (_client is null || _pending != TelegramLoginStep.AwaitingCode)
                    return new TelegramAccountState(TelegramLoginStep.SignedOut, Message: "Start again with your phone number.");
                _waitSeconds = 0;
                // An empty code tells WTelegram to ask Telegram for the next delivery method (SMS, then call).
                var state = await ContinueAsync(string.Empty, TelegramLoginStep.AwaitingCode, cancellationToken);
                if (_waitSeconds > 0)
                    return state with { Message = $"Telegram makes you wait {_waitSeconds} seconds before sending the code another way. Try again after that." };
                return state;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DiagnosticLog.Write("telegram resend failed: " + ex.GetType().Name + ": " + ex.Message);
                return new TelegramAccountState(TelegramLoginStep.AwaitingCode, Message: TelegramErrorMessages.Describe(ex));
            }
            finally { _gate.Release(); }
        }, cancellationToken);

    private async Task<TelegramAccountState> SubmitAsync(string? value, TelegramLoginStep expected, CancellationToken cancellationToken)
    {
        if (_keys is null) return new TelegramAccountState(TelegramLoginStep.NotConfigured);
        if (string.IsNullOrEmpty(value))
            return new TelegramAccountState(expected, Message: expected == TelegramLoginStep.AwaitingCode
                ? "Enter the code Telegram sent you." : "Enter your Telegram password.");
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_client is null || _pending != expected)
                return new TelegramAccountState(TelegramLoginStep.SignedOut, Message: "Start again with your phone number.");
            return await ContinueAsync(value, expected, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A wrong code or password is retryable; other failures restart the login.
            DiagnosticLog.Write("telegram code/password step failed: " + ex.GetType().Name + ": " + ex.Message);
            var message = TelegramErrorMessages.Describe(ex);
            var retryable = ex.Message.Contains("CODE_INVALID", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("PASSWORD_HASH_INVALID", StringComparison.OrdinalIgnoreCase);
            if (retryable) return new TelegramAccountState(expected, Message: message);
            DisposeClient();
            return new TelegramAccountState(TelegramLoginStep.SignedOut, Message: message);
        }
        finally { _gate.Release(); }
    }

    private async Task<TelegramAccountState> ContinueAsync(string input, TelegramLoginStep current, CancellationToken cancellationToken)
    {
        var next = await _client!.Login(input).WaitAsync(cancellationToken);
        switch (next)
        {
            case null:
            case "":
                var user = _client.User;
                var name = string.Join(' ', new[] { user?.first_name, user?.last_name }.Where(x => !string.IsNullOrWhiteSpace(x)));
                if (string.IsNullOrWhiteSpace(name)) name = user?.username ?? "Telegram account";
                // Make sure the session is really saved before the account counts as signed in.
                _sessionStream?.Persist();
                if (_sessionStream is not null)
                    await _secrets.SetAsync(SessionBackupKey, Convert.ToBase64String(_sessionStream.ToArray()), cancellationToken);
                var userId = (user?.id ?? 0).ToString(System.Globalization.CultureInfo.InvariantCulture);
                var lastId = await _secrets.GetAsync(LastUserIdKey, cancellationToken);
                var changed = userId != "0" && lastId != userId; // no remembered account counts as different: stale data is dropped once
                if (userId != "0") await _secrets.SetAsync(LastUserIdKey, userId, cancellationToken);
                Interlocked.Increment(ref _generation);
                await _secrets.SetAsync(NameKey, name, cancellationToken);
                if (!string.IsNullOrWhiteSpace(user?.username)) await _secrets.SetAsync(UsernameKey, user!.username, cancellationToken);
                else await _secrets.RemoveAsync(UsernameKey, cancellationToken);
                _pending = TelegramLoginStep.SignedOut;
                return new TelegramAccountState(TelegramLoginStep.SignedIn, name, Username: user?.username, AccountChanged: changed);
            case "verification_code":
                _pending = TelegramLoginStep.AwaitingCode;
                return new TelegramAccountState(TelegramLoginStep.AwaitingCode, Message: DescribeDelivery(_codeVia));
            case "password":
                _pending = TelegramLoginStep.AwaitingPassword;
                return new TelegramAccountState(TelegramLoginStep.AwaitingPassword,
                    Message: "This account has two-step verification. Enter your Telegram password.");
            default:
                // "name" means the number has no Telegram account; we never create accounts.
                DisposeClient();
                return new TelegramAccountState(TelegramLoginStep.SignedOut,
                    Message: "This number has no Telegram account. Create one in the Telegram app first.");
        }
    }

    internal static string DescribeDelivery(string? via) => via switch
    {
        null or "" => "Telegram sent you a code. Check your Telegram app, or tap \"Send code by SMS\".",
        var v when v.Contains("App", StringComparison.OrdinalIgnoreCase) =>
            "Telegram sent the code to your Telegram app, not by SMS. Open Telegram on a device where you are signed in and look in the chat named \"Telegram\". No Telegram app? Tap \"Send code by SMS\".",
        var v when v.Contains("Sms", StringComparison.OrdinalIgnoreCase) => "Telegram sent the code by SMS to your phone.",
        var v when v.Contains("Call", StringComparison.OrdinalIgnoreCase) => "Telegram will call you and read out the code.",
        var v => $"Telegram sent the code ({v}). Enter it below, or tap \"Send code by SMS\"."
    };

    public async Task<TelegramAccountState> SignOutAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            try
            {
                if (_client is null && _keys is not null && await _secrets.GetAsync(SessionKey, cancellationToken) is { Length: > 0 })
                    _client = await CreateClientAsync(existingSession: await LoadSessionAsync(SessionKey, cancellationToken), cancellationToken);
                if (_client is not null)
                    await _client.Auth_LogOut().WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Offline or already revoked: still forget the session on this device.
            }
            DisposeClient();
            await _secrets.RemoveAsync(SessionKey, cancellationToken);
            await _secrets.RemoveAsync(NameKey, cancellationToken);
            await _secrets.RemoveAsync(UsernameKey, cancellationToken);
            DeletePhoto();
            _pending = TelegramLoginStep.SignedOut;
            return new TelegramAccountState(_keys is null ? TelegramLoginStep.NotConfigured : TelegramLoginStep.SignedOut);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Restores the saved session if necessary and confirms that Telegram authenticated this client.</summary>
    public async Task<bool> CheckConnectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            _retryAfterUtc = DateTime.MinValue; // an explicit check (Sync / keep-alive) may always try again
            // Client.User stays populated after a transport drop, so ask Telegram something small.
            // Only a failed ping rebuilds the connection from the saved session.
            var live = await GetConnectedClientAsync(cancellationToken);
            if (live is not null)
            {
                try
                {
                    await live.Users_GetUsers(TL.InputUser.Self).WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
                    // Keep the stored login as fresh as the live one (salts, DC data), so a restart reuses it.
                    if (_sessionStream is { AllowPersist: true } stream)
                    {
                        stream.Persist();
                        await _secrets.SetAsync(SessionBackupKey, Convert.ToBase64String(stream.ToArray()), cancellationToken);
                    }
                    _lostMessage = null;
                    return true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    DiagnosticLog.Write("telegram ping failed, reconnecting: " + ex.GetType().Name);
                }
            }
            await ResetConnectionAsync(cancellationToken);
            var client = await GetConnectedClientAsync(cancellationToken);
            return client?.User is not null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            DiagnosticLog.Write("telegram connection check failed: " + ex.GetType().Name);
            return false;
        }
    }

    /// <summary>Drops the live connection but keeps the saved session, so the next call reconnects from scratch.</summary>
    public async Task ResetConnectionAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try { DisposeClient(); }
        finally { _gate.Release(); }
    }

    /// <summary>The connected client, restored from the saved session (retrying once). Null when signed out or unreachable.</summary>
    public async Task<WTelegram.Client?> GetConnectedClientAsync(CancellationToken cancellationToken = default)
    {
        if (_keys is null) return null;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_client?.User is not null) return _client;
            if (DateTime.UtcNow < _retryAfterUtc) return null; // do not hammer Telegram after a refusal
            var session = await LoadSessionAsync(SessionKey, cancellationToken);
            if (session is null) return null;
            var triedBackup = false;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    DisposeClient();
                    _client = await CreateClientAsync(session, cancellationToken);
                    await _client.LoginUserIfNeeded().WaitAsync(cancellationToken);
                    if (_client.User is null) throw new InvalidOperationException("SESSION_LOST: not logged in");
                    // Confirmed logged in: now it is safe to save, and to keep a known-good copy.
                    _sessionStream!.AllowPersist = true;
                    _sessionStream.Persist();
                    await _secrets.SetAsync(SessionKey, Convert.ToBase64String(_sessionStream.ToArray()), cancellationToken);
                    await _secrets.SetAsync(SessionBackupKey, Convert.ToBase64String(_sessionStream.ToArray()), cancellationToken);
                    _lostMessage = null;
                    return _client;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    DiagnosticLog.Write("telegram connect failed: " + ex.GetType().Name + ": " + ex.Message);
                    DisposeClient();
                    if (IsSessionLost(ex))
                    {
                        // Try the last confirmed copy once.
                        if (!triedBackup && await LoadSessionAsync(SessionBackupKey, cancellationToken) is { } backup
                            && !backup.AsSpan().SequenceEqual(session))
                        {
                            triedBackup = true;
                            session = backup;
                            continue;
                        }
                        // "phone_number" means the saved session has no logged-in user at all: it can never be reused,
                        // so keeping it would leave Account claiming "Connected" forever.
                        if (IsRevoked(ex) || ex.Message.Contains("phone_number", StringComparison.OrdinalIgnoreCase))
                        {
                            // Telegram itself said the login was ended (revoked / deactivated): forget it.
                            await _secrets.RemoveAsync(SessionKey, cancellationToken);
                            await _secrets.RemoveAsync(SessionBackupKey, cancellationToken);
                            await _secrets.RemoveAsync(NameKey, cancellationToken);
                            await _secrets.RemoveAsync(UsernameKey, cancellationToken);
                            throw new InvalidOperationException("SESSION_REVOKED: Telegram ended this login.");
                        }
                        // The saved login could not be reused here, but Telegram did not say it was ended
                        // (the session may still be listed in Telegram). Keep it, wait a little, and say so honestly.
                        _lostMessage = "This device could not reuse its saved Telegram login. Tap Sync to try again; if it keeps failing, disconnect and connect Telegram again in Account.";
                        _retryAfterUtc = DateTime.UtcNow.AddSeconds(30);
                        return null;
                    }
                    if (attempt >= 1) return null;
                    await Task.Delay(TimeSpan.FromMilliseconds(600), cancellationToken);
                }
            }
        }
        finally { _gate.Release(); }
    }

    /// <summary>Telegram refused the saved login (revoked, expired, or asking for a phone number again).</summary>
    private static bool IsSessionLost(Exception ex)
        => IsRevoked(ex)
        || ex.Message.Contains("phone_number", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("SESSION_LOST", StringComparison.OrdinalIgnoreCase);

    private static bool IsRevoked(Exception ex)
        => ex.Message.Contains("AUTH_KEY_UNREGISTERED", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("SESSION_REVOKED", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("SESSION_EXPIRED", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("USER_DEACTIVATED", StringComparison.OrdinalIgnoreCase);

    private async Task<byte[]?> LoadSessionAsync(string key, CancellationToken cancellationToken)
    {
        var text = await _secrets.GetAsync(key, cancellationToken);
        if (string.IsNullOrEmpty(text)) return null;
        try { return Convert.FromBase64String(text); }
        catch (FormatException) { return null; }
    }

    private Task<WTelegram.Client> CreateClientAsync(byte[]? existingSession, CancellationToken cancellationToken)
    {
        var keys = _keys!;
        var store = new SecretBackedSessionStream(_secrets, SessionKey, existingSession);
        _sessionStream = store;
        string? Config(string what) => what switch
        {
            "api_id" => keys.ApiId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "api_hash" => keys.ApiHash,
            "phone_number" => _phone,
            _ => null
        };
        return Task.FromResult(new WTelegram.Client(Config, store));
    }

    private void DeletePhoto()
    {
        try { if (PhotoPath is { } p && File.Exists(p)) File.Delete(p); } catch (IOException) { }
    }

    private static string? NormalizePhone(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var digits = new string(input.Where(char.IsDigit).ToArray());
        return digits.Length is >= 7 and <= 15 ? "+" + digits : null;
    }

    private void DisposeClient()
    {
        try { _client?.Dispose(); } catch (Exception) { }
        _client = null;
        _pending = TelegramLoginStep.SignedOut;
        Interlocked.Increment(ref _generation);
    }

    public void Dispose()
    {
        DisposeClient();
        _gate.Dispose();
    }
}
