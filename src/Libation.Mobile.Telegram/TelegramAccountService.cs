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

public sealed class TelegramAccountService : ITelegramAccountService, IDisposable
{
    // Legacy v1 keys remain readable for one-time migration into TelegramSessionStorage's v2 envelope.
    internal const string SessionKey = TelegramSessionStorage.LegacySessionKey;
    internal const string NameKey = "telegram.display_name.v1";
    internal const string SessionBackupKey = TelegramSessionStorage.LegacyBackupKey;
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
    private readonly TelegramSessionStorage _sessionStore;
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
        _sessionStore = new TelegramSessionStorage(_secrets, _keys);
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
        var hasSession = await _sessionStore.HasAnySessionAsync(cancellationToken);
        var name = await _secrets.GetAsync(NameKey, cancellationToken);
        if (!hasSession || string.IsNullOrWhiteSpace(name))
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
            await _sessionStore.ClearAsync(cancellationToken);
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
                // Commit a validated, versioned session only after Telegram has confirmed the account.
                await _sessionStore.PersistAuthenticatedSessionAsync(cancellationToken);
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
                if (_client is null && _keys is not null)
                {
                    var saved = await _sessionStore.LoadCandidatesAsync(cancellationToken);
                    if (saved.Candidates.FirstOrDefault() is { } candidate)
                        _client = await CreateClientAsync(candidate.Bytes, cancellationToken);
                }
                if (_client is not null)
                    await _client.Auth_LogOut().WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Offline or already revoked: still forget the session on this device.
            }
            DisposeClient();
            await _sessionStore.ClearAsync(cancellationToken);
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
                    // Refresh the known-good v2 backup only after Telegram accepts the live session.
                    await _sessionStore.PersistAuthenticatedSessionAsync(cancellationToken);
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
    /// <summary>
    /// Restores the latest validated session, then falls back to the last confirmed backup if the
    /// primary snapshot is incomplete, unreadable or revoked. Transient network errors are retried once.
    /// </summary>
    public async Task<WTelegram.Client?> GetConnectedClientAsync(CancellationToken cancellationToken = default)
    {
        if (_keys is null) return null;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_client?.User is not null) return _client;
            if (DateTime.UtcNow < _retryAfterUtc) return null;

            var saved = await _sessionStore.LoadCandidatesAsync(cancellationToken);
            if (saved.Candidates.Count == 0)
            {
                _lostMessage = saved.Problem;
                _retryAfterUtc = DateTime.UtcNow.AddSeconds(30);
                return null;
            }

            var revoked = false;
            foreach (var candidate in saved.Candidates)
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        DisposeClient();
                        _client = await CreateClientAsync(candidate.Bytes, cancellationToken);
                        await _client.LoginUserIfNeeded().WaitAsync(cancellationToken);
                        if (_client.User is null)
                            throw new InvalidOperationException("SESSION_LOST: Telegram did not restore an authenticated user.");

                        await _sessionStore.PersistAuthenticatedSessionAsync(cancellationToken);
                        _lostMessage = null;
                        return _client;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        DiagnosticLog.Write("telegram connect failed: " + ex.GetType().Name + ": " + ex.Message);
                        DisposeClient();

                        // A bad local snapshot is not a network error. Move straight to the next
                        // independently saved copy instead of retrying the same unreadable bytes.
                        if (IsSessionUnreadable(ex))
                            break;

                        if (IsSessionLost(ex))
                        {
                            revoked = true;
                            break;
                        }

                        if (attempt >= 1)
                        {
                            _lostMessage = "Could not reach Telegram or save its latest session. Check your connection and app storage, then tap Sync again.";
                            _retryAfterUtc = DateTime.UtcNow.AddSeconds(30);
                            return null;
                        }

                        await Task.Delay(TimeSpan.FromMilliseconds(600), cancellationToken);
                    }
                }
            }

            if (revoked)
            {
                // Telegram explicitly rejected every saved authorization. Forget those credentials,
                // but preserve LastUserIdKey so a fresh login can still detect an account switch.
                await _sessionStore.ClearAsync(cancellationToken);
                await _secrets.RemoveAsync(NameKey, cancellationToken);
                await _secrets.RemoveAsync(UsernameKey, cancellationToken);
                _lostMessage = "Telegram ended this device's saved login. Connect Telegram again in Account.";
            }
            else
            {
                _lostMessage = saved.Problem
                    ?? "The saved Telegram session could not be restored. Connect Telegram again in Account.";
            }

            _retryAfterUtc = DateTime.UtcNow.AddSeconds(30);
            return null;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Recognises local WTelegram session-deserialization failures, including missing data-centre keys.</summary>
    private static bool IsSessionUnreadable(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException!)
        {
            var message = current.Message;
            if (message.Contains("Exception while reading session file", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Integrity check failed in session loading", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Padding is invalid", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Arg_ParamName_Name, buffer", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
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

    private Task<WTelegram.Client> CreateClientAsync(byte[]? existingSession, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var keys = _keys ?? throw new InvalidOperationException("Telegram is not configured.");
        _sessionStore.BeginClient(existingSession);

        string? Config(string what) => what switch
        {
            "api_id" => keys.ApiId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "api_hash" => keys.ApiHash,
            "phone_number" => _phone,
            _ => null
        };

        // This is WTelegramClient's documented persistent-session overload. Unlike a timer
        // observing MemoryStream during Write/SetLength, the callback receives one complete,
        // immutable encrypted snapshot from Session.Save().
        return Task.FromResult(new WTelegram.Client(
            Config,
            existingSession ?? Array.Empty<byte>(),
            snapshot => _sessionStore.SaveSnapshot(snapshot)));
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
