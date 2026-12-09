using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Libation.Mobile.Core;

namespace Libation.Mobile.Telegram;

/// <summary>
/// Owns WTelegram's encrypted session snapshots. Current sessions use a versioned envelope;
/// the previous raw-base64 v1 keys remain readable until a new authenticated session is committed.
/// </summary>
internal sealed class TelegramSessionStorage
{
    internal const string LegacySessionKey = "telegram.session.v1";
    internal const string LegacyBackupKey = "telegram.session.backup.v1";
    internal const string CurrentSessionKey = "telegram.session.v2";
    internal const string CurrentBackupKey = "telegram.session.backup.v2";
    private const int CurrentVersion = 2;

    private readonly ISecretStore _secrets;
    private readonly byte[] _apiHashBytes;
    private readonly string _keyFingerprint;
    private readonly object _sync = new();
    private byte[]? _activeSession;
    private string? _saveFailure;

    public TelegramSessionStorage(ISecretStore secrets, TelegramAppKeys? keys)
    {
        _secrets = secrets ?? throw new ArgumentNullException(nameof(secrets));
        try
        {
            _apiHashBytes = keys is null ? [] : Convert.FromHexString(keys.ApiHash);
            _keyFingerprint = _apiHashBytes.Length == 16
                ? Convert.ToHexString(SHA256.HashData(_apiHashBytes))
                : string.Empty;
        }
        catch (FormatException)
        {
            _apiHashBytes = [];
            _keyFingerprint = string.Empty;
        }
    }

    public async Task<bool> HasAnySessionAsync(CancellationToken cancellationToken = default)
    {
        // This is only a UI/account-state presence check, not session restoration. Keep it
        // independent of payload validation so older placeholder/legacy entries still render
        // their saved account state. A read failure for one key must not hide a readable backup.
        foreach (var key in new[] { CurrentSessionKey, CurrentBackupKey, LegacySessionKey, LegacyBackupKey })
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(await _secrets.GetAsync(key, cancellationToken)))
                    return true;
            }
            catch (Exception exception) when (exception is CryptographicException or IOException
                or InvalidOperationException or UnauthorizedAccessException)
            {
                DiagnosticLog.Write($"telegram session presence check skipped unreadable key ({key}): {exception.GetType().Name}");
            }
        }
        return false;
    }

    public void BeginClient(byte[]? initialSession)
    {
        lock (_sync)
        {
            _activeSession = initialSession?.ToArray();
            _saveFailure = null;
        }
    }

    /// <summary>
    /// Called synchronously by WTelegram's byte[] + save-callback constructor. The callback is
    /// invoked with a complete encrypted snapshot, not while a custom stream is midway through
    /// a Write/SetLength pair. Invalid/incomplete DC snapshots never replace the last good copy.
    /// </summary>
    public void SaveSnapshot(byte[] snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!TryValidateSnapshot(snapshot, _apiHashBytes, out var reason))
        {
            DiagnosticLog.Write("telegram session snapshot skipped: " + reason);
            return;
        }

        lock (_sync)
        {
            try
            {
                var encoded = SerializeEnvelope(snapshot);
                _secrets.SetAsync(CurrentSessionKey, encoded).GetAwaiter().GetResult();
                _activeSession = snapshot.ToArray();
                _saveFailure = null;
            }
            catch (Exception exception)
            {
                _saveFailure = exception.GetType().Name;
                DiagnosticLog.Write("telegram session persistence failed: " + exception.GetType().Name);
            }
        }
    }

    /// <summary>
    /// Called only after Telegram has confirmed the account. It promotes the current validated
    /// snapshot to both primary and backup, then removes legacy keys after the v2 copies exist.
    /// </summary>
    public async Task PersistAuthenticatedSessionAsync(CancellationToken cancellationToken = default)
    {
        byte[]? snapshot;
        string? saveFailure;
        lock (_sync)
        {
            snapshot = _activeSession?.ToArray();
            saveFailure = _saveFailure;
        }

        if (!string.IsNullOrEmpty(saveFailure))
            throw new IOException("Telegram signed in, but its encrypted session could not be saved (" + saveFailure + ").");
        if (snapshot is null || !TryValidateSnapshot(snapshot, _apiHashBytes, out _))
            throw new InvalidOperationException("Telegram did not produce a complete, restorable session. Start login again.");

        var encoded = SerializeEnvelope(snapshot);
        await _secrets.SetAsync(CurrentSessionKey, encoded, cancellationToken);
        await _secrets.SetAsync(CurrentBackupKey, encoded, cancellationToken);
        await _secrets.RemoveAsync(LegacySessionKey, cancellationToken);
        await _secrets.RemoveAsync(LegacyBackupKey, cancellationToken);

        lock (_sync)
        {
            _activeSession = snapshot;
            _saveFailure = null;
        }
    }

    public async Task<TelegramSessionLoadResult> LoadCandidatesAsync(CancellationToken cancellationToken = default)
    {
        var candidates = new List<TelegramSessionCandidate>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hadStoredData = false;
        var keyMismatch = false;
        var invalidData = false;

        async Task<string?> ReadStoredValueAsync(string key)
        {
            try { return await _secrets.GetAsync(key, cancellationToken); }
            catch (Exception exception) when (exception is CryptographicException or IOException
                or InvalidOperationException or UnauthorizedAccessException)
            {
                hadStoredData = true;
                invalidData = true;
                DiagnosticLog.Write($"telegram session entry unreadable ({key}): {exception.GetType().Name}");
                return null;
            }
        }

        async Task AddEnvelopeAsync(string key, string source)
        {
            var text = await ReadStoredValueAsync(key);
            if (string.IsNullOrWhiteSpace(text)) return;
            hadStoredData = true;

            SessionEnvelope? envelope;
            try { envelope = JsonSerializer.Deserialize<SessionEnvelope>(text); }
            catch (JsonException) { invalidData = true; return; }

            if (envelope is null || envelope.Version != CurrentVersion || string.IsNullOrWhiteSpace(envelope.Payload))
            {
                invalidData = true;
                return;
            }
            if (!string.Equals(envelope.KeyFingerprint, _keyFingerprint, StringComparison.Ordinal))
            {
                keyMismatch = true;
                return;
            }

            byte[] bytes;
            try { bytes = Convert.FromBase64String(envelope.Payload); }
            catch (FormatException) { invalidData = true; return; }
            AddValidated(bytes, source, isLegacy: false);
        }

        async Task AddLegacyAsync(string key, string source)
        {
            var text = await ReadStoredValueAsync(key);
            if (string.IsNullOrWhiteSpace(text)) return;
            hadStoredData = true;

            byte[] bytes;
            try { bytes = Convert.FromBase64String(text); }
            catch (FormatException) { invalidData = true; return; }
            AddValidated(bytes, source, isLegacy: true);
        }

        void AddValidated(byte[] bytes, string source, bool isLegacy)
        {
            if (!TryValidateSnapshot(bytes, _apiHashBytes, out _))
            {
                invalidData = true;
                return;
            }

            var digest = Convert.ToHexString(SHA256.HashData(bytes));
            if (seen.Add(digest))
                candidates.Add(new TelegramSessionCandidate(bytes, source, isLegacy));
        }

        // Prefer the newest primary, then its independently committed backup, then v1 migration data.
        await AddEnvelopeAsync(CurrentSessionKey, "v2 primary");
        await AddEnvelopeAsync(CurrentBackupKey, "v2 backup");
        await AddLegacyAsync(LegacySessionKey, "v1 primary");
        await AddLegacyAsync(LegacyBackupKey, "v1 backup");

        string? problem = null;
        if (candidates.Count == 0 && hadStoredData)
        {
            if (keyMismatch)
                problem = "This saved Telegram session was encrypted with a different application API hash. Keep TELEGRAM_API_HASH unchanged between builds; a session created with another hash cannot be restored.";
            else if (invalidData)
                problem = "The saved Telegram session is incomplete or damaged. A data-centre authorization key is missing or the encrypted snapshot is unreadable. Connect Telegram again in Account to create a fresh session.";
            else
                problem = "The saved Telegram session could not be restored. Connect Telegram again in Account.";
        }

        return new TelegramSessionLoadResult(candidates, problem);
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        foreach (var key in new[] { CurrentSessionKey, CurrentBackupKey, LegacySessionKey, LegacyBackupKey })
            await _secrets.RemoveAsync(key, cancellationToken);
        lock (_sync)
        {
            _activeSession = null;
            _saveFailure = null;
        }
    }

    private string SerializeEnvelope(byte[] snapshot)
    {
        if (string.IsNullOrEmpty(_keyFingerprint))
            throw new InvalidOperationException("The Telegram application API hash is not a valid 16-byte hexadecimal key.");
        return JsonSerializer.Serialize(new SessionEnvelope(
            CurrentVersion,
            _keyFingerprint,
            Convert.ToBase64String(snapshot)));
    }

    internal static bool TryValidateSnapshot(byte[] snapshot, string apiHash, out string reason)
    {
        byte[] key;
        try { key = Convert.FromHexString(apiHash); }
        catch (FormatException)
        {
            reason = "configured Telegram API hash is not hexadecimal";
            return false;
        }
        return TryValidateSnapshot(snapshot, key, out reason);
    }

    private static bool TryValidateSnapshot(byte[] snapshot, byte[] key, out string reason)
    {
        if (key.Length != 16)
        {
            reason = "configured Telegram API hash is not a 16-byte hexadecimal key";
            return false;
        }
        if (snapshot.Length < 64 || snapshot.Length % 16 != 0)
        {
            reason = "encrypted session block has an invalid length";
            return false;
        }

        try
        {
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;
            using var decryptor = aes.CreateDecryptor(key, snapshot[..16]);
            var plaintext = decryptor.TransformFinalBlock(snapshot, 16, snapshot.Length - 16);
            if (plaintext.Length < 32)
            {
                reason = "decrypted session is too short";
                return false;
            }

            var actualHash = SHA256.HashData(plaintext.AsSpan(32));
            if (!CryptographicOperations.FixedTimeEquals(actualHash, plaintext.AsSpan(0, 32)))
            {
                reason = "encrypted session integrity check failed";
                return false;
            }

            using var json = JsonDocument.Parse(plaintext.AsMemory(32));
            if (!TryGetProperty(json.RootElement, "DCSessions", out var dcSessions)
                || dcSessions.ValueKind != JsonValueKind.Object)
            {
                reason = "session has no data-centre session map";
                return false;
            }

            foreach (var dc in dcSessions.EnumerateObject())
            {
                if (dc.Value.ValueKind != JsonValueKind.Object
                    || !TryGetProperty(dc.Value, "AuthKey", out var authKey)
                    || authKey.ValueKind != JsonValueKind.String)
                {
                    reason = "a data-centre authorization key is missing";
                    return false;
                }

                var keyBytes = Convert.FromBase64String(authKey.GetString()!);
                if (keyBytes.Length != 256)
                {
                    reason = "a data-centre authorization key has an invalid length";
                    return false;
                }
            }

            reason = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException
            or FormatException or ArgumentException or InvalidOperationException)
        {
            reason = "encrypted session could not be validated (" + exception.GetType().Name + ")";
            return false;
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private sealed record SessionEnvelope(int Version, string KeyFingerprint, string Payload);
}

internal sealed record TelegramSessionCandidate(byte[] Bytes, string Source, bool IsLegacy);

internal sealed record TelegramSessionLoadResult(
    IReadOnlyList<TelegramSessionCandidate> Candidates,
    string? Problem);
