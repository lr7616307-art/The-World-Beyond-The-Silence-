namespace Libation.Mobile.Core;

public enum TelegramLoginStep
{
    /// <summary>This build has no Telegram api_id/api_hash.</summary>
    NotConfigured,
    SignedOut,
    AwaitingCode,
    AwaitingPassword,
    SignedIn
}

/// <summary>Result of every account call. <see cref="Message"/> carries a user-safe error or hint.</summary>
public sealed record TelegramAccountState(
    TelegramLoginStep Step,
    string? DisplayName = null,
    string? Message = null,
    string? Username = null,
    string? PhotoPath = null,
    bool AccountChanged = false)
{
    public bool IsSignedIn => Step == TelegramLoginStep.SignedIn;
}

/// <summary>The user's own Telegram account. Independent of the Audible account.</summary>
/// <summary>Non-secret profile and current-session details reported by Telegram/TDLib.</summary>
public sealed record TelegramAccountDetails(
    long UserId,
    string? PhoneNumber = null,
    string? Bio = null,
    string? Birthday = null,
    string? ServerIpAddress = null,
    string? LoginLocation = null,
    DateTimeOffset? LoggedInAt = null,
    string? DeviceModel = null,
    string? Platform = null,
    string? SystemVersion = null);

public interface ITelegramAccountService
{
    bool IsConfigured { get; }

    /// <summary>Reads the saved state without touching the network.</summary>
    Task<TelegramAccountState> GetStateAsync(CancellationToken cancellationToken = default);

    /// <summary>Reconnects from the saved session and reports whether Telegram is reachable.</summary>
    Task<bool> CheckConnectionAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

    Task<TelegramAccountState> StartLoginAsync(string phoneNumber, CancellationToken cancellationToken = default);
    Task<TelegramAccountState> SubmitCodeAsync(string code, CancellationToken cancellationToken = default);
    Task<TelegramAccountState> SubmitPasswordAsync(string password, CancellationToken cancellationToken = default);

    /// <summary>Asks Telegram to send the code another way (SMS or call) when it did not arrive.</summary>
    Task<TelegramAccountState> ResendCodeAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new TelegramAccountState(TelegramLoginStep.AwaitingCode, Message: "Sending the code another way is not available."));

    /// <summary>The account's profile picture saved on this device (downloaded once), or null.</summary>
    Task<string?> GetProfilePhotoPathAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    /// <summary>Reads Telegram profile and current-session metadata. Sensitive session credentials are never returned.</summary>
    Task<TelegramAccountDetails?> GetAccountDetailsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<TelegramAccountDetails?>(null);

    /// <summary>Logs out on Telegram (best effort) and deletes the saved session from this device.</summary>
    Task<TelegramAccountState> SignOutAsync(CancellationToken cancellationToken = default);
}

/// <summary>Turns Telegram's raw error codes into short messages a user can act on. No I/O.</summary>
public static class TelegramErrorMessages
{
    private const string Fallback = "Telegram sign-in failed. Please try again.";

    /// <summary>Like <see cref="Describe(string?)"/>, but an unknown failure names its type and message so it can be reported.</summary>
    public static string Describe(Exception exception)
    {
        var text = Describe(exception.Message);
        if (text != Fallback) return text;
        var root = exception;
        while (root.InnerException is { } inner) root = inner;
        var detail = $"{exception.GetType().Name}: {Trim(exception.Message)}"
            + (ReferenceEquals(root, exception) ? string.Empty : $" / {root.GetType().Name}: {Trim(root.Message)}");
        return $"Telegram sign-in failed ({detail}). Please try again.";
    }

    private static string Trim(string? value)
    {
        var text = (value ?? string.Empty).ReplaceLineEndings(" ").Trim();
        return text.Length <= 140 ? text : text[..140] + "…";
    }

    public static string Describe(string? raw)
    {
        var text = raw ?? string.Empty;
        if (text.Contains("PHONE_NUMBER_INVALID", StringComparison.OrdinalIgnoreCase))
            return "That phone number is not valid. Include the country code, for example +91…";
        if (text.Contains("PHONE_CODE_INVALID", StringComparison.OrdinalIgnoreCase))
            return "That code is not correct. Check the latest message from Telegram and try again.";
        if (text.Contains("PHONE_CODE_EXPIRED", StringComparison.OrdinalIgnoreCase))
            return "That code has expired. Go back and request a new one.";
        if (text.Contains("PASSWORD_HASH_INVALID", StringComparison.OrdinalIgnoreCase))
            return "That password is not correct.";
        if (text.Contains("PHONE_NUMBER_BANNED", StringComparison.OrdinalIgnoreCase))
            return "Telegram does not allow this number to sign in.";
        if (text.Contains("API_ID_INVALID", StringComparison.OrdinalIgnoreCase))
            return "Telegram rejected this build's app keys. Telegram sign-in is not available in this build.";
        if (text.Contains("FLOOD", StringComparison.OrdinalIgnoreCase))
        {
            var digits = new string(text.Where(char.IsDigit).ToArray());
            return int.TryParse(digits, out var seconds) && seconds > 0
                ? $"Telegram asked to wait {FormatWait(seconds)} before trying again."
                : "Telegram asked to wait before trying again.";
        }
        if (text.Contains("AUTH_KEY", StringComparison.OrdinalIgnoreCase)
            || text.Contains("SESSION_REVOKED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("USER_DEACTIVATED", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not connected", StringComparison.OrdinalIgnoreCase))
            return "Telegram is not accepting this device's login right now. Tap Sync to retry; if it keeps failing, connect Telegram again in Account.";
        if (text.Contains("network", StringComparison.OrdinalIgnoreCase)
            || text.Contains("socket", StringComparison.OrdinalIgnoreCase)
            || text.Contains("connect", StringComparison.OrdinalIgnoreCase)
            || text.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            return "Could not reach Telegram. Check your connection and try again.";
        return Fallback;
    }

    /// <summary>The real reason an upload failed, in words a user can act on (never the sign-in fallback).</summary>
    public static string DescribeUpload(Exception exception)
    {
        switch (exception)
        {
            case OperationCanceledException: return "Upload interrupted.";
            case UnauthorizedAccessException: return "Permission denied while reading the audiobook file. Choose the download folder again in Settings and retry.";
            case FileNotFoundException or DirectoryNotFoundException: return "The audiobook file is no longer available on this device.";
        }
        var text = exception.Message;
        if (exception is TelegramFloodWaitException flood) return $"Telegram asked to wait {FormatWait(flood.Seconds)} before the next upload.";
        if (text.Contains("CHAT_WRITE_FORBIDDEN", StringComparison.OrdinalIgnoreCase) || text.Contains("CHAT_SEND", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not enough rights", StringComparison.OrdinalIgnoreCase) || text.Contains("USER_BANNED_IN_CHANNEL", StringComparison.OrdinalIgnoreCase))
            return "Telegram rejected the upload: you are not allowed to post in this chat.";
        if (text.Contains("FILE_PARTS_INVALID", StringComparison.OrdinalIgnoreCase) || text.Contains("too big", StringComparison.OrdinalIgnoreCase)
            || text.Contains("FILE_SIZE", StringComparison.OrdinalIgnoreCase) || text.Contains("413", StringComparison.Ordinal))
            return "Telegram rejected the upload: the file is too large (the limit is 2 GB, or 4 GB with Telegram Premium).";
        if (text.Contains("FLOOD", StringComparison.OrdinalIgnoreCase)) return Describe(text);
        if (text.Contains("no longer have access", StringComparison.OrdinalIgnoreCase)) return text;
        if (text.Contains("network", StringComparison.OrdinalIgnoreCase) || text.Contains("socket", StringComparison.OrdinalIgnoreCase)
            || text.Contains("timed out", StringComparison.OrdinalIgnoreCase) || text.Contains("Could not reach", StringComparison.OrdinalIgnoreCase))
            return "Network error while uploading. Check your connection and try again.";
        if (text.Contains("AUTH_KEY", StringComparison.OrdinalIgnoreCase) || text.Contains("SESSION_REVOKED", StringComparison.OrdinalIgnoreCase))
            return "Telegram is not accepting this device's login. Connect Telegram again in Account.";
        if (exception is IOException and not TelegramDownloadException) return "Could not read the audiobook file: " + Trim(text);
        return "Telegram rejected the upload (" + text.ReplaceLineEndings(" ").Trim() + ").";
    }

    private static string FormatWait(int seconds)
        => seconds >= 3600 ? $"{(seconds + 3599) / 3600} h"
         : seconds >= 60 ? $"{(seconds + 59) / 60} min"
         : $"{seconds} s";
}
