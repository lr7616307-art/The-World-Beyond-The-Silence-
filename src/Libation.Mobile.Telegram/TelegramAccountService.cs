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

    public SecretBackedSessionStream(ISecretStore secrets, string key, byte[]? existing)
    {
        _secrets = secrets;
        _key = key;
        if (existing is { Length: > 0 })
        {
            Write(existing, 0, existing.Length);
            Position = 0;
        }
    }

    public override void Flush()
    {
        base.Flush();
        var bytes = ToArray();
        if (bytes.Length == 0) return;
        _secrets.SetAsync(_key, Convert.ToBase64String(bytes)).GetAwaiter().GetResult();
    }
}

public sealed class TelegramAccountService : ITelegramAccountService, IDisposable
{
    internal const string SessionKey = "telegram.session.v1";
    internal const string NameKey = "telegram.display_name.v1";

    private readonly ISecretStore _secrets;
    private readonly TelegramAppKeys? _keys;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WTelegram.Client? _client;
    private TelegramLoginStep _pending = TelegramLoginStep.SignedOut;
    private string? _phone;

    public TelegramAccountService(ISecretStore secrets, TelegramAppKeys? keys)
    {
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        _keys = keys;
        // WTelegram's own progress and error lines go to the diagnostics log (never the phone number or code).
        WTelegram.Helpers.Log = (level, text) =>
        {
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
        return new TelegramAccountState(TelegramLoginStep.SignedIn, name);
    }

    public async Task<TelegramAccountState> StartLoginAsync(string phoneNumber, CancellationToken cancellationToken = default)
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
            await _secrets.RemoveAsync(NameKey, cancellationToken);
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
        => SubmitAsync(code?.Trim(), TelegramLoginStep.AwaitingCode, cancellationToken);

    public Task<TelegramAccountState> SubmitPasswordAsync(string password, CancellationToken cancellationToken = default)
        => SubmitAsync(password, TelegramLoginStep.AwaitingPassword, cancellationToken);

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
                await _secrets.SetAsync(NameKey, name, cancellationToken);
                _pending = TelegramLoginStep.SignedOut;
                return new TelegramAccountState(TelegramLoginStep.SignedIn, name);
            case "verification_code":
                _pending = TelegramLoginStep.AwaitingCode;
                return new TelegramAccountState(TelegramLoginStep.AwaitingCode,
                    Message: "Telegram sent a code to your Telegram app (or by SMS).");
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

    public async Task<TelegramAccountState> SignOutAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            try
            {
                if (_client is null && _keys is not null && await _secrets.GetAsync(SessionKey, cancellationToken) is { Length: > 0 })
                    _client = await CreateClientAsync(existingSession: await LoadSessionAsync(cancellationToken), cancellationToken);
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
            _pending = TelegramLoginStep.SignedOut;
            return new TelegramAccountState(_keys is null ? TelegramLoginStep.NotConfigured : TelegramLoginStep.SignedOut);
        }
        finally { _gate.Release(); }
    }

    /// <summary>For later parts: the connected client, restored from the saved session. Null when signed out.</summary>
    public async Task<WTelegram.Client?> GetConnectedClientAsync(CancellationToken cancellationToken = default)
    {
        if (_keys is null) return null;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_client?.User is not null) return _client;
            var session = await LoadSessionAsync(cancellationToken);
            if (session is null) return null;
            DisposeClient();
            _client = await CreateClientAsync(session, cancellationToken);
            await _client.LoginUserIfNeeded().WaitAsync(cancellationToken);
            return _client;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Write("telegram connect failed: " + ex.GetType().Name + ": " + ex.Message);
            return null;
        }
        finally { _gate.Release(); }
    }

    private async Task<byte[]?> LoadSessionAsync(CancellationToken cancellationToken)
    {
        var text = await _secrets.GetAsync(SessionKey, cancellationToken);
        if (string.IsNullOrEmpty(text)) return null;
        try { return Convert.FromBase64String(text); }
        catch (FormatException) { return null; }
    }

    private Task<WTelegram.Client> CreateClientAsync(byte[]? existingSession, CancellationToken cancellationToken)
    {
        var keys = _keys!;
        var store = new SecretBackedSessionStream(_secrets, SessionKey, existingSession);
        string? Config(string what) => what switch
        {
            "api_id" => keys.ApiId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "api_hash" => keys.ApiHash,
            "phone_number" => _phone,
            _ => null
        };
        return Task.FromResult(new WTelegram.Client(Config, store));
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
    }

    public void Dispose()
    {
        DisposeClient();
        _gate.Dispose();
    }
}
