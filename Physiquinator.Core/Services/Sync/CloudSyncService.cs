using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Physiquinator.Core.Services.Sync;

public enum CloudSyncState
{
    Disconnected,
    Idle,
    Syncing,
    Error
}

public sealed record CloudSyncResult(
    bool Succeeded,
    bool PulledChanges,
    bool PushedChanges,
    string? ErrorMessage = null);

/// <summary>
/// Coordinates free, zero-server cross-platform sync using the user's own
/// Google Drive hidden <c>appDataFolder</c>, combined with conflict-safe
/// two-way merging (<see cref="BackupRestoreService.MergeAllDataAsync"/>)
/// and debounced auto-sync on data changes.
/// </summary>
public sealed class CloudSyncService : IDisposable
{
    public const string SyncFileName = "physiquinator-sync.json";

    private const string AccessTokenKey = "cloud_sync_google_access_token";
    private const string RefreshTokenKey = "cloud_sync_google_refresh_token";
    private const string ExpiresAtKey = "cloud_sync_google_expires_at";

    private readonly IGoogleAuthProvider _authProvider;
    private readonly IGoogleDriveClient _driveClient;
    private readonly ISecureTokenStore _tokenStore;
    private readonly BackupRestoreService _backupRestore;
    private readonly IAppPreferences _preferences;
    private readonly TimeProvider _timeProvider;
    private readonly SyncChangeNotifier? _changeNotifier;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly Lock _debounceLock = new();

    private CancellationTokenSource? _debounceCts;
    private string? _cachedFileId;
    private bool _disposed;

    public CloudSyncService(
        IGoogleAuthProvider authProvider,
        IGoogleDriveClient driveClient,
        ISecureTokenStore tokenStore,
        BackupRestoreService backupRestore,
        IAppPreferences preferences,
        TimeProvider timeProvider,
        SyncChangeNotifier? changeNotifier = null)
    {
        _authProvider = authProvider;
        _driveClient = driveClient;
        _tokenStore = tokenStore;
        _backupRestore = backupRestore;
        _preferences = preferences;
        _timeProvider = timeProvider;
        _changeNotifier = changeNotifier;

        State = IsConnected ? CloudSyncState.Idle : CloudSyncState.Disconnected;

        _changeNotifier?.DataChanged += OnLocalDataChanged;
    }

    public TimeSpan DebounceDelay { get; set; } = TimeSpan.FromSeconds(4);

    public bool IsSupported => _authProvider.IsSupported;

    public bool IsConnected => IsSupported && _preferences.Get(PreferenceKeys.CloudSyncEnabled, false);

    public bool AutoSyncEnabled => _preferences.Get(PreferenceKeys.CloudSyncAutoEnabled, true);

    public string AccountEmail => _preferences.Get(PreferenceKeys.CloudSyncAccountEmail, string.Empty);

    public string ClientId
    {
        get
        {
            var custom = _preferences.Get(PreferenceKeys.CloudSyncGoogleClientId, string.Empty).Trim();
            return string.IsNullOrEmpty(custom) ? _authProvider.DefaultClientId : custom;
        }
    }

    public bool HasClientId => !string.IsNullOrWhiteSpace(ClientId);

    public CloudSyncState State { get; private set; }

    public string? LastError { get; private set; }

    public DateTimeOffset? LastSyncUtc
    {
        get
        {
            var raw = _preferences.Get(PreferenceKeys.CloudSyncLastUtc, string.Empty);
            return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;
        }
    }

    public event Action? Changed;

    public void SetClientId(string clientId)
    {
        _preferences.Set(PreferenceKeys.CloudSyncGoogleClientId, (clientId ?? string.Empty).Trim());
        LastError = null;
        Changed?.Invoke();
    }

    public void SetAutoSyncEnabled(bool enabled)
    {
        _preferences.Set(PreferenceKeys.CloudSyncAutoEnabled, enabled);
        Changed?.Invoke();
    }

    /// <summary>
    /// Starts interactive Google sign-in and immediately performs an initial two-way sync.
    /// </summary>
    public async Task<CloudSyncResult> ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
            return new CloudSyncResult(false, false, false, "Google Drive sync is not supported on this platform.");

        var clientId = ClientId;
        if (string.IsNullOrWhiteSpace(clientId))
        {
            const string msg = "Enter your Google OAuth Client ID under Sync setup first.";
            LastError = msg;
            State = CloudSyncState.Error;
            Changed?.Invoke();
            return new CloudSyncResult(false, false, false, msg);
        }

        State = CloudSyncState.Syncing;
        LastError = null;
        Changed?.Invoke();

        try
        {
            var token = await _authProvider.SignInAsync(clientId, cancellationToken).ConfigureAwait(false);
            if (token is null || string.IsNullOrWhiteSpace(token.AccessToken))
            {
                State = CloudSyncState.Disconnected;
                Changed?.Invoke();
                return new CloudSyncResult(false, false, false, "Sign-in was canceled.");
            }

            await SaveTokenAsync(token).ConfigureAwait(false);

            var email = token.AccountEmail
                ?? await _driveClient.FetchAccountEmailAsync(token.AccessToken, cancellationToken).ConfigureAwait(false)
                ?? "Google Drive";

            _preferences.Set(PreferenceKeys.CloudSyncEnabled, true);
            _preferences.Set(PreferenceKeys.CloudSyncAccountEmail, email);
            _cachedFileId = null;

            return await SyncNowAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            State = IsConnected ? CloudSyncState.Error : CloudSyncState.Disconnected;
            Changed?.Invoke();
            return new CloudSyncResult(false, false, false, ex.Message);
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        CancelPendingDebounce();
        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            try
            {
                await _authProvider.SignOutAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Ignore provider sign-out failures; always clear local state.
            }

            await _tokenStore.RemoveAsync(AccessTokenKey).ConfigureAwait(false);
            await _tokenStore.RemoveAsync(RefreshTokenKey).ConfigureAwait(false);
            await _tokenStore.RemoveAsync(ExpiresAtKey).ConfigureAwait(false);

            _preferences.Set(PreferenceKeys.CloudSyncEnabled, false);
            _preferences.Set(PreferenceKeys.CloudSyncAccountEmail, string.Empty);
            _preferences.Set(PreferenceKeys.CloudSyncLastHash, string.Empty);
            _cachedFileId = null;
            LastError = null;
            State = CloudSyncState.Disconnected;
            Changed?.Invoke();
        }
        finally
        {
            _syncGate.Release();
        }
    }

    /// <summary>
    /// Runs a background sync only if connected and auto-sync is enabled.
    /// Never throws.
    /// </summary>
    public async Task<CloudSyncResult?> SyncIfConnectedAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConnected || !AutoSyncEnabled)
            return null;

        return await SyncNowAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Performs a full two-way sync: Pull -> Conflict-safe Merge -> Export -> Push if changed.
    /// </summary>
    public async Task<CloudSyncResult> SyncNowAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
            return new CloudSyncResult(false, false, false, "Google Drive is not connected.");

        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            State = CloudSyncState.Syncing;
            LastError = null;
            Changed?.Invoke();

            var accessToken = await GetValidAccessTokenAsync(forceRefresh: false, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(accessToken))
                return Fail("Session expired. Tap Reconnect Google Drive.");

            try
            {
                return await ExecuteTwoWaySyncAsync(accessToken, cancellationToken).ConfigureAwait(false);
            }
            catch (GoogleAuthExpiredException)
            {
                var refreshed = await GetValidAccessTokenAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(refreshed))
                    return Fail("Session expired. Tap Reconnect Google Drive.");

                return await ExecuteTwoWaySyncAsync(refreshed, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (HttpRequestException)
        {
            return Fail("Offline or unable to reach Google Drive. Will retry when online.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            State = CloudSyncState.Idle;
            Changed?.Invoke();
            return new CloudSyncResult(false, false, false, "Sync canceled.");
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task<CloudSyncResult> ExecuteTwoWaySyncAsync(string accessToken, CancellationToken cancellationToken)
    {
        var pulledChanges = false;
        var pushedChanges = false;

        // 1. Pull remote snapshot and merge if it differs from our last synced hash.
        var remote = await _driveClient.DownloadFileAsync(accessToken, SyncFileName, cancellationToken).ConfigureAwait(false);
        string? remoteHash = null;
        var lastHash = _preferences.Get(PreferenceKeys.CloudSyncLastHash, string.Empty);

        if (remote is not null)
        {
            _cachedFileId = remote.FileId;
            if (!string.IsNullOrWhiteSpace(remote.Content))
            {
                remoteHash = ComputeHash(remote.Content);
                if (!string.Equals(remoteHash, lastHash, StringComparison.Ordinal))
                {
                    await _backupRestore.MergeAllDataAsync(remote.Content).ConfigureAwait(false);
                    pulledChanges = true;
                }
            }
        }

        // 2. Export our merged local state and push if remote is missing or differs.
        var localJson = await _backupRestore.ExportSyncSnapshotAsync().ConfigureAwait(false);
        var localHash = ComputeHash(localJson);

        if (remote is null || !string.Equals(localHash, remoteHash, StringComparison.Ordinal))
        {
            _cachedFileId = await _driveClient
                .UploadFileAsync(accessToken, _cachedFileId, SyncFileName, localJson, cancellationToken)
                .ConfigureAwait(false);
            pushedChanges = true;
        }

        _preferences.Set(PreferenceKeys.CloudSyncLastHash, localHash);
        _preferences.Set(PreferenceKeys.CloudSyncLastUtc, _timeProvider.GetUtcNow().ToString("O"));
        LastError = null;
        State = CloudSyncState.Idle;
        Changed?.Invoke();

        return new CloudSyncResult(true, pulledChanges, pushedChanges);
    }

    private async Task<string?> GetValidAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        var accessToken = await _tokenStore.GetAsync(AccessTokenKey).ConfigureAwait(false);
        var expiresRaw = await _tokenStore.GetAsync(ExpiresAtKey).ConfigureAwait(false);

        var isExpired = forceRefresh
            || string.IsNullOrWhiteSpace(accessToken)
            || !DateTimeOffset.TryParse(expiresRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresAt)
            || expiresAt <= _timeProvider.GetUtcNow().AddMinutes(2);

        if (!isExpired)
            return accessToken;

        var refreshToken = await _tokenStore.GetAsync(RefreshTokenKey).ConfigureAwait(false);
        var clientId = ClientId;
        if (string.IsNullOrWhiteSpace(clientId))
            return null;

        var refreshed = await _authProvider.RefreshTokenAsync(clientId, refreshToken ?? string.Empty, cancellationToken).ConfigureAwait(false);
        if (refreshed is null || string.IsNullOrWhiteSpace(refreshed.AccessToken))
            return null;

        // Preserve existing refresh token if Google omits it in the refresh response.
        var tokenToSave = refreshed with { RefreshToken = refreshed.RefreshToken ?? refreshToken };
        await SaveTokenAsync(tokenToSave).ConfigureAwait(false);
        return tokenToSave.AccessToken;
    }

    private async Task SaveTokenAsync(GoogleAuthToken token)
    {
        await _tokenStore.SetAsync(AccessTokenKey, token.AccessToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(token.RefreshToken))
            await _tokenStore.SetAsync(RefreshTokenKey, token.RefreshToken).ConfigureAwait(false);
        await _tokenStore.SetAsync(ExpiresAtKey, token.ExpiresAtUtc.ToString("O")).ConfigureAwait(false);
    }

    private CloudSyncResult Fail(string message)
    {
        LastError = message;
        State = CloudSyncState.Error;
        Changed?.Invoke();
        return new CloudSyncResult(false, false, false, message);
    }

    private void OnLocalDataChanged()
    {
        if (_disposed || !IsConnected || !AutoSyncEnabled)
            return;

        CancellationTokenSource cts;
        lock (_debounceLock)
        {
            if (_disposed) return;
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            cts = new CancellationTokenSource();
            _debounceCts = cts;
        }

        _ = RunDebouncedSyncAsync(cts.Token);
    }

    private async Task RunDebouncedSyncAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (DebounceDelay > TimeSpan.Zero)
                await Task.Delay(DebounceDelay, cancellationToken).ConfigureAwait(false);

            if (!cancellationToken.IsCancellationRequested)
                await SyncIfConnectedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer local change or service disposal.
        }
        catch
        {
            // SyncIfConnectedAsync already records LastError.
        }
    }

    private void CancelPendingDebounce()
    {
        lock (_debounceLock)
        {
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;
        }
    }

    private static string ComputeHash(string json)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(bytes);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _changeNotifier?.DataChanged -= OnLocalDataChanged;
        CancelPendingDebounce();
        _syncGate.Dispose();
    }
}
