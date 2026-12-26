using System.ComponentModel;
using System.Runtime.CompilerServices;
using Libation.Mobile.Core;

namespace Libation.Mobile.UI.ViewModels;

/// <summary>
/// Coordinates Audible sign-in inside VØRATH. The in-app Audible page handles
/// credentials; only its validated final HTTPS callback reaches the auth adapter.
/// </summary>
public sealed class AudibleSignInViewModel : INotifyPropertyChanged
{
    private readonly AccountConnectionService _connection;
    private readonly IExternalBrowserLauncher _browser;
    private string _marketplace = "in";
    private string _status = "Checking Audible connection…";
    private bool _isBusy;
    private AccountConnectionState? _lastState;
    private int _syncedAudiobookCount;
    private DateTimeOffset? _lastLibrarySync;
    private string _librarySyncStatus = "No successful Audible library sync yet.";
    private Func<CancellationToken, Task>? _beforeDisconnectCleanup;
    private readonly Func<CancellationToken, Task<bool>>? _isCurrentAndroidRegistration;
    private bool _requiresAndroidRegistrationRefresh;

    public AudibleSignInViewModel(
        AccountConnectionService connection,
        IExternalBrowserLauncher browser,
        Func<CancellationToken, Task<bool>>? isCurrentAndroidRegistration = null)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _browser = browser ?? throw new ArgumentNullException(nameof(browser));
        _isCurrentAndroidRegistration = isCurrentAndroidRegistration;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public string Marketplace
    {
        get => _marketplace;
        set
        {
            if (_marketplace == value) return;
            _marketplace = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(MarketplaceLabel));
            OnPropertyChanged(nameof(MarketplaceValueLabel));
            OnPropertyChanged(nameof(MarketplaceRegionLabel));
        OnPropertyChanged(nameof(MarketplaceRegionLabel));
        OnPropertyChanged(nameof(AccessTokenStatusLabel));
        OnPropertyChanged(nameof(AccessTokenExpiresLabel));
        OnPropertyChanged(nameof(AccessTokenRemainingLabel));
        OnPropertyChanged(nameof(LibraryCountValueLabel));
        OnPropertyChanged(nameof(LastSyncValueLabel));
        }
    }
    public string Status
    {
        get => _status;
        private set { if (_status == value) return; _status = value; OnPropertyChanged(); }
    }
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (_isBusy == value) return;
            _isBusy = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanBegin));
            OnPropertyChanged(nameof(CanRefreshAndroidRegistration));
            OnPropertyChanged(nameof(CanAddAccount));
            OnPropertyChanged(nameof(CanSyncLibrary));
        }
    }
    public bool CanBegin => !IsBusy;
    // Expired is still a locally configured account: network availability must not hide it.
    public bool HasConnectedAccount => _lastState?.Status is AccountConnectionStatus.Connected or AccountConnectionStatus.Expired;
    public bool RequiresAndroidRegistrationRefresh => _requiresAndroidRegistrationRefresh;
    public bool CanRefreshAndroidRegistration =>
        HasConnectedAccount && RequiresAndroidRegistrationRefresh && !IsBusy;
    public bool CanAddAccount => !HasConnectedAccount && !IsBusy;
    public bool NoAccountConnected => !HasConnectedAccount;
    /// <summary>Two-letter marketplace code shown in the account avatar.</summary>
    public string AccountBadge => HasConnectedAccount ? Marketplace.Trim().ToUpperInvariant() : "＋";
    public bool CanSyncLibrary => HasConnectedAccount && !IsBusy;
    public string ConnectionStatusLabel => _lastState?.Status switch
    {
        AccountConnectionStatus.Connected => "Connected",
        AccountConnectionStatus.Expired => "Session expired",
        AccountConnectionStatus.ReauthenticationRequired => "Sign-in required",
        _ => "Not connected"
    };
    public string AccountDisplayName => HasConnectedAccount ? "Audible" : "No account connected";
    public string AccountOwnerLabel => "Name not supplied by Audible";
    public string AccountIdLabel
    {
        get
        {
            var accountId = _lastState?.AccountId;
            if (!HasConnectedAccount || string.IsNullOrWhiteSpace(accountId) || accountId == "audible-account")
                return "Amazon account ID not supplied";
            return accountId.Length > 28 ? accountId[..28] + "…" : accountId;
        }
    }
    public string MarketplaceValueLabel => MarketplaceLabel.StartsWith("Marketplace · ", StringComparison.Ordinal)
        ? MarketplaceLabel["Marketplace · ".Length..]
        : MarketplaceLabel;
    public string MarketplaceLabel
    {
        get
        {
            var (name, domain) = Marketplace.ToLowerInvariant() switch
            {
                "in" => ("India", "audible.in"),
                "us" => ("United States", "audible.com"),
                "uk" => ("United Kingdom", "audible.co.uk"),
                "de" => ("Germany", "audible.de"),
                "fr" => ("France", "audible.fr"),
                "ca" => ("Canada", "audible.ca"),
                "au" => ("Australia", "audible.com.au"),
                "it" => ("Italy", "audible.it"),
                "es" => ("Spain", "audible.es"),
                "jp" => ("Japan", "audible.co.jp"),
                "br" => ("Brazil", "audible.com.br"),
                _ => ("Selected marketplace", "Audible")
            };
            return $"Marketplace · {name} ({domain})";
        }
    }
    public string SyncedAudiobookCountLabel => _lastLibrarySync is null || _lastLibrarySync.Value.Year < 1970
        ? "Library not synced yet"
        : $"{_syncedAudiobookCount} audiobooks synced";
    public string LibrarySyncStatusLabel => _librarySyncStatus;
    public string LastLibrarySyncLabel => _lastLibrarySync is null
        ? "No successful sync yet"
        : $"Last synced · {_lastLibrarySync.Value.ToLocalTime():g}";

    public string MarketplaceRegionLabel => Marketplace.ToLowerInvariant() switch
    {
        "in" => "India (IN)",
        "us" => "United States (US)",
        "uk" => "United Kingdom (UK)",
        "de" => "Germany (DE)",
        "fr" => "France (FR)",
        "ca" => "Canada (CA)",
        "au" => "Australia (AU)",
        "it" => "Italy (IT)",
        "es" => "Spain (ES)",
        "jp" => "Japan (JP)",
        "br" => "Brazil (BR)",
        _ => Marketplace.ToUpperInvariant()
    };
    public string AccessTokenStatusLabel => _lastState?.Status switch
    {
        AccountConnectionStatus.Connected => "Active",
        AccountConnectionStatus.Expired => "Expired",
        AccountConnectionStatus.ReauthenticationRequired => "Sign-in required",
        _ => "Unavailable"
    };
    public string AccessTokenExpiresLabel => _lastState?.ExpiresAtUtc is { } expiry && expiry.Year > 1970
        ? "Expires: " + expiry.ToLocalTime().ToString("dd MMM yyyy, h:mm tt", System.Globalization.CultureInfo.InvariantCulture)
        : "Expiry unavailable";
    public string AccessTokenRemainingLabel
    {
        get
        {
            if (_lastState?.ExpiresAtUtc is not { } expiry) return string.Empty;
            var remaining = expiry - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) return "Expired";
            var minutes = Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));
            return minutes >= 60
                ? $"Time remaining: {minutes / 60}h {minutes % 60}m"
                : $"Time remaining: {minutes}m";
        }
    }
    public string LibraryCountValueLabel => _lastLibrarySync is null
        ? "Not synced yet"
        : $"{_syncedAudiobookCount:N0} audiobooks";
    public string LastSyncValueLabel => _lastLibrarySync is null
        ? "No successful sync yet"
        : _lastLibrarySync.Value.ToLocalTime().ToString("dd MMM yyyy, h:mm tt", System.Globalization.CultureInfo.InvariantCulture);

    public void UpdateLibrarySummary(int count, DateTimeOffset? lastSync, string status)
    {
        _syncedAudiobookCount = Math.Max(0, count);
        _lastLibrarySync = lastSync?.ToUniversalTime();
        _librarySyncStatus = string.IsNullOrWhiteSpace(status) ? "Library sync status unavailable" : status;
        OnPropertyChanged(nameof(SyncedAudiobookCountLabel));
        OnPropertyChanged(nameof(LibrarySyncStatusLabel));
        OnPropertyChanged(nameof(LastLibrarySyncLabel));
        OnPropertyChanged(nameof(LibraryCountValueLabel));
        OnPropertyChanged(nameof(LastSyncValueLabel));
    }

    /// <summary>
    /// Platform hosts may install a local offline-licence cleanup step. It runs
    /// before account secrets are cleared so a failure never strands DRM key sets.
    /// </summary>
    public void SetBeforeDisconnectCleanup(Func<CancellationToken, Task>? cleanup)
        => _beforeDisconnectCleanup = cleanup;

    private void NotifyAccountSummaryChanged()
    {
        OnPropertyChanged(nameof(HasConnectedAccount));
        OnPropertyChanged(nameof(RequiresAndroidRegistrationRefresh));
        OnPropertyChanged(nameof(CanRefreshAndroidRegistration));
        OnPropertyChanged(nameof(CanAddAccount));
        OnPropertyChanged(nameof(CanSyncLibrary));
        OnPropertyChanged(nameof(NoAccountConnected));
        OnPropertyChanged(nameof(AccountBadge));
        OnPropertyChanged(nameof(ConnectionStatusLabel));
        OnPropertyChanged(nameof(AccountDisplayName));
        OnPropertyChanged(nameof(AccountOwnerLabel));
        OnPropertyChanged(nameof(MarketplaceValueLabel));
        OnPropertyChanged(nameof(AccountIdLabel));
        OnPropertyChanged(nameof(MarketplaceLabel));
    }

    private async Task RefreshAndroidRegistrationRequirementAsync(CancellationToken cancellationToken)
    {
        var required = false;
        if (HasConnectedAccount && _isCurrentAndroidRegistration is not null)
        {
            try
            {
                required = !await _isCurrentAndroidRegistration(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // An unreadable profile is not treated as Widevine-ready. The
                // encrypted snapshot itself is never surfaced to the UI.
                required = true;
            }
        }

        if (_requiresAndroidRegistrationRefresh == required)
            return;

        _requiresAndroidRegistrationRefresh = required;
        OnPropertyChanged(nameof(RequiresAndroidRegistrationRefresh));
        OnPropertyChanged(nameof(CanRefreshAndroidRegistration));
    }

    public async Task<string> GetDisplayStateAsync()
    {
        await LoadStatusAsync();
        return Status;
    }

    public async Task RefreshAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy || !HasConnectedAccount) return;
        try
        {
            IsBusy = true;
            await LoadStatusAsync(cancellationToken);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task LoadStatusAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // Refresh the saved account before deciding whether it is usable. The Audible
            // maintainer has a 30-minute renewal window, so this is a no-network fast path
            // for healthy tokens and prevents an expired session marker from blocking sync
            // when a valid refresh credential is still available.
            var state = await _connection.RefreshAsync(cancellationToken);
            _lastState = state;
            await RefreshAndroidRegistrationRequirementAsync(cancellationToken);
            NotifyAccountSummaryChanged();
            Status = RequiresAndroidRegistrationRefresh
                ? "Your Audible account is connected, but its saved device registration is not the current Android profile. Refresh it once before downloading protected Audible titles."
                : state.Status switch
                {
                    AccountConnectionStatus.Connected => "Audible account connected.",
                    AccountConnectionStatus.Expired => "Your Audible session expired and automatic refresh did not succeed. Check your connection and try again.",
                    AccountConnectionStatus.ReauthenticationRequired => "Saved Audible credentials need repair. Sign in again to restore your library.",
                    _ => "Sign in to Audible inside VØRATH to access your library."
                };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            // A transient refresh failure must not hide an otherwise restorable
            // account. Preserve the persisted session and report its actual state.
            try
            {
                var state = await _connection.GetStateAsync(cancellationToken);
                _lastState = state;
                await RefreshAndroidRegistrationRequirementAsync(cancellationToken);
                NotifyAccountSummaryChanged();
                Status = RequiresAndroidRegistrationRefresh
                    ? "Your saved Audible device registration needs a one-time Android profile refresh before protected downloads."
                    : state.Status switch
                    {
                        AccountConnectionStatus.Expired => "Audible token refresh failed. Check your internet connection and retry; saved credentials were not changed.",
                        AccountConnectionStatus.ReauthenticationRequired => "Saved Audible credentials need repair. Sign in again to restore your library.",
                        AccountConnectionStatus.Connected => "Could not refresh account status, but your saved Audible connection is still valid.",
                        _ => "Sign in to Audible inside VØRATH to access your library."
                    };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                Status = "Could not refresh or read the saved account status. Your encrypted account data was not changed.";
            }
        }
    }

    public async Task BeginSignInAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy) return;
        string? challengeId = null;
        try
        {
            IsBusy = true;

            // India is the default. Android presents India, US and UK choices
            // before generating the marketplace-specific Audible challenge.
            if (_browser is IAudibleMarketplaceSelector selector)
            {
                var selectedMarketplace = await selector.SelectMarketplaceAsync(Marketplace, cancellationToken);
                if (string.IsNullOrWhiteSpace(selectedMarketplace))
                {
                    Status = "Audible sign-in cancelled before opening the sign-in page.";
                    return;
                }
                Marketplace = selectedMarketplace;
            }

            Status = $"Preparing secure Audible {Marketplace.ToUpperInvariant()} sign-in…";
            var request = new AccountSignInRequest("audible-mobile", Marketplace.Trim());
            var challenge = await _connection.BeginSignInAsync(request, cancellationToken);
            challengeId = challenge.ChallengeId;

            Status = "Complete sign-in on the Audible page inside VØRATH. Your password and verification codes stay on that sign-in page.";
            var responseUrl = await _browser.OpenAsync(
                challenge.AuthorizationUri,
                challenge.SignInCookies ?? Array.Empty<ExternalSignInCookie>(),
                cancellationToken);
            if (string.IsNullOrWhiteSpace(responseUrl))
            {
                await _connection.CancelSignInAsync(challenge.ChallengeId, CancellationToken.None);
                challengeId = null;
                Status = "Sign-in cancelled. Your existing Audible connection, if any, is unchanged.";
                return;
            }

            Status = "Completing secure Audible device registration…";
            var state = await _connection.CompleteSignInAsync(challenge.ChallengeId, responseUrl, cancellationToken);
            _lastState = state;
            _requiresAndroidRegistrationRefresh = false;
            NotifyAccountSummaryChanged();
            challengeId = null;
            if (state.Status == AccountConnectionStatus.Connected)
            {
                UpdateLibrarySummary(0, null, "Account connected. Sync your Audible library to load its titles.");
                Status = "Audible account connected. Your current Android device identity is saved.";
            }
            else
            {
                Status = "Sign-in completed, but the account needs attention.";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Status = "Sign-in cancelled. Start a new attempt to continue.";
            throw;
        }
        catch (Exception ex)
        {
            if (!string.IsNullOrWhiteSpace(challengeId))
            {
                try { await _connection.CancelSignInAsync(challengeId, CancellationToken.None); }
                catch (Exception) { /* The challenge expires automatically if cancellation fails. */ }
            }
            var detail = ex.Message
                .Replace("Atna|", "[token-redacted]", StringComparison.Ordinal)
                .Replace("Atnr|", "[token-redacted]", StringComparison.Ordinal);
            if (detail.Length > 180) detail = detail[..177] + "…";
            Status = string.IsNullOrWhiteSpace(detail)
                ? $"Audible sign-in failed ({ex.GetType().Name})."
                : $"Audible sign-in failed: {detail}";
        }
        finally { IsBusy = false; }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy) return;
        try
        {
            IsBusy = true;
            if (_beforeDisconnectCleanup is not null)
            {
                Status = "Removing this account's protected offline copies from the device…";
                await _beforeDisconnectCleanup(cancellationToken);
            }
            await _connection.DisconnectAsync(cancellationToken);
            _lastState = await _connection.GetStateAsync(cancellationToken);
            _requiresAndroidRegistrationRefresh = false;
            NotifyAccountSummaryChanged();
            UpdateLibrarySummary(0, null, "Account disconnected. No Audible library is currently connected.");
            Status = "Audible account disconnected. Saved credentials were removed from encrypted storage.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Status = "Disconnect cancelled.";
            throw;
        }
        catch (Exception)
        {
            Status = "Could not fully disconnect. Secure account data may still be present; retry disconnect.";
        }
        finally { IsBusy = false; }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
