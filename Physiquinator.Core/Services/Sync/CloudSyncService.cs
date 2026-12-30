using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Physiquinator.Core.Services.Sync;

public enum CloudSyncState
{
    Disconnected,
    Idle,
    Syncing,
    Offline,
    NeedsReconnect,
    Error
}

public sealed record CloudSyncResult(
    bool Succeeded,
    bool PulledChanges,
    bool PushedChanges,
    string? ErrorMessage = null);

/// <summary>
/// Coordinates free, zero-server cross-platform sync using the user's own
/// Google Drive hidden <c>appDataFolder</c> space. It merges data in both
/// directions with <see cref="BackupRestoreService.MergeAllDataAsync"/>.
/// It stores gzipped snapshots per profile. It detects changes from file
/// metadata. It retries on ETag conflicts. It waits longer between syncs
/// during a workout. It retries offline changes when the device reconnects.
/// </summary>
public sealed class CloudSyncService : IDisposable
{
    public const string LegacySyncFileName = "physiquinator-sync.json";
    private const int MaxConflictRetries = 3;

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
    private readonly UserProfileService? _userProfileService;
    private readonly WorkoutSessionService? _sessionService;
    private readonly ISyncConnectivityMonitor? _connectivityMonitor;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly Lock _debounceLock = new();

    private CancellationTokenSource? _debounceCts;
    private bool _wasWorkoutActive;
    private volatile bool _hasPendingSync;
    private bool _disposed;
    private int _consecutiveFailures;
    private DateTimeOffset _nextBackoffUntilUtc = DateTimeOffset.MinValue;

    public TimeSpan BackoffBaseDelay { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan BackoffMaxDelay { get; set; } = TimeSpan.FromMinutes(5);

    public CloudSyncService(
        IGoogleAuthProvider authProvider,
        IGoogleDriveClient driveClient,
        ISecureTokenStore tokenStore,
        BackupRestoreService backupRestore,
        IAppPreferences preferences,
        TimeProvider timeProvider,
        SyncChangeNotifier? changeNotifier = null,
        UserProfileService? userProfileService = null,
        WorkoutSessionService? sessionService = null,
        ISyncConnectivityMonitor? connectivityMonitor = null)
    {
        _authProvider = authProvider;
        _driveClient = driveClient;
        _tokenStore = tokenStore;
        _backupRestore = backupRestore;
        _preferences = preferences;
        _timeProvider = timeProvider;
        _changeNotifier = changeNotifier;
        _userProfileService = userProfileService;
        _sessionService = sessionService;
        _connectivityMonitor = connectivityMonitor;

        State = IsConnected ? CloudSyncState.Idle : CloudSyncState.Disconnected;
        _wasWorkoutActive = _sessionService?.CurrentPlan is not null;

        _changeNotifier?.DataChanged += OnLocalDataChanged;
        _sessionService?.WorkoutStateChanged += OnWorkoutStateChanged;
        _connectivityMonitor?.ConnectivityRestored += OnConnectivityRestored;
    }

    public static string GetSyncFileName(Guid profileId) => $"physiquinator-sync-{profileId:N}.json.gz";

    public TimeSpan DebounceDelay { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Delay before sync while a workout runs. Logging sets does not trigger a
    /// Drive round-trip every few seconds. Finishing the workout flushes pending
    /// changes at once.
    /// </summary>
    public TimeSpan ActiveWorkoutDebounceDelay { get; set; } = TimeSpan.FromSeconds(30);

    public bool IsSupported => _authProvider.IsSupported;

    public bool IsConnected => IsSupported && _preferences.Get(PreferenceKeys.CloudSyncEnabled, false);

    public bool AutoSyncEnabled => _preferences.Get(PreferenceKeys.CloudSyncAutoEnabled, true);

    public bool HasPendingSync => _hasPendingSync;

    public string ActiveProfileName => _userProfileService?.GetActiveProfile().Name ?? string.Empty;

    public string AccountEmail => _preferences.Get(PreferenceKeys.CloudSyncAccountEmail, string.Empty);

    public string ClientId
    {
        get
        {
            var custom = _preferences.Get(PreferenceKeys.CloudSyncGoogleClientId, string.Empty).Trim();
            return string.IsNullOrEmpty(custom) ? _authProvider.DefaultClientId : custom;
        }
    }

    public bool HasDefaultClientId => !string.IsNullOrWhiteSpace(_authProvider.DefaultClientId);

    public bool HasClientId => !string.IsNullOrWhiteSpace(ClientId);

    public CloudSyncState State { get; private set; }

    public string? LastError { get; private set; }

    public string? LastSyncSummary { get; private set; }

    public DateTimeOffset? LastSyncUtc
    {
        get
        {
            var profileId = GetActiveProfileId();
            var raw = _preferences.Get(ProfileKey(PreferenceKeys.CloudSyncLastUtc, profileId), string.Empty);
            if (string.IsNullOrEmpty(raw) && profileId == UserProfileService.DemoProfileId)
                raw = _preferences.Get(PreferenceKeys.CloudSyncLastUtc, string.Empty);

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
                State = IsConnected ? CloudSyncState.NeedsReconnect : CloudSyncState.Disconnected;
                Changed?.Invoke();
                return new CloudSyncResult(false, false, false, "Sign-in was canceled.");
            }

            await SaveTokenAsync(token).ConfigureAwait(false);

            var email = token.AccountEmail
                ?? await _driveClient.FetchAccountEmailAsync(token.AccessToken, cancellationToken).ConfigureAwait(false)
                ?? "Google Drive";

            _preferences.Set(PreferenceKeys.CloudSyncEnabled, true);
            _preferences.Set(PreferenceKeys.CloudSyncAccountEmail, email);

            return await SyncNowAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var friendly = FormatUserFriendlyError(ex);
            LastError = friendly;
            State = IsConnected ? CloudSyncState.Error : CloudSyncState.Disconnected;
            Changed?.Invoke();
            return new CloudSyncResult(false, false, false, friendly);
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

            var profileId = GetActiveProfileId();
            _preferences.Set(PreferenceKeys.CloudSyncEnabled, false);
            _preferences.Set(PreferenceKeys.CloudSyncAccountEmail, string.Empty);
            _preferences.Set(PreferenceKeys.CloudSyncLastHash, string.Empty);
            _preferences.Set(ProfileKey(PreferenceKeys.CloudSyncLastHash, profileId), string.Empty);
            _preferences.Set(ProfileKey(PreferenceKeys.CloudSyncLastRemoteMd5, profileId), string.Empty);
            _hasPendingSync = false;
            LastError = null;
            LastSyncSummary = null;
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

        if (_timeProvider.GetUtcNow() < _nextBackoffUntilUtc)
            return null;

        return await SyncNowAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Performs a full two-way sync. First, the sync checks metadata. It pulls
    /// remote changes when the remote file changed. It merges in both directions.
    /// It exports local data, compresses it with GZip, and pushes it. It retries
    /// the push on an ETag conflict.
    /// </summary>
    public async Task<CloudSyncResult> SyncNowAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
            return new CloudSyncResult(false, false, false, "Google Drive is not connected.");

        if (_connectivityMonitor is { IsOnline: false })
        {
            _hasPendingSync = true;
            return Fail("Offline. Changes will sync automatically when back online.", CloudSyncState.Offline);
        }

        await _syncGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            State = CloudSyncState.Syncing;
            LastError = null;
            Changed?.Invoke();

            var accessToken = await GetValidAccessTokenAsync(forceRefresh: false, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(accessToken))
                return Fail("Your Google session expired. Reconnect to keep syncing.", CloudSyncState.NeedsReconnect);

            try
            {
                return await ExecuteTwoWaySyncWithRetryAsync(accessToken, cancellationToken).ConfigureAwait(false);
            }
            catch (GoogleAuthExpiredException)
            {
                var refreshed = await GetValidAccessTokenAsync(forceRefresh: true, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(refreshed))
                    return Fail("Your Google session expired. Reconnect to keep syncing.", CloudSyncState.NeedsReconnect);

                return await ExecuteTwoWaySyncWithRetryAsync(refreshed, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (HttpRequestException)
        {
            _hasPendingSync = true;
            return Fail("Offline or unable to reach Google Drive. Changes will sync when online.", CloudSyncState.Offline);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _hasPendingSync = true;
            return Fail("Sync timed out. Check your connection and try again.", CloudSyncState.Offline);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            State = CloudSyncState.Idle;
            Changed?.Invoke();
            return new CloudSyncResult(false, false, false, "Sync canceled.");
        }
        catch (Exception ex)
        {
            return Fail(FormatUserFriendlyError(ex));
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task<CloudSyncResult> ExecuteTwoWaySyncWithRetryAsync(
        string accessToken,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxConflictRetries; attempt++)
        {
            try
            {
                return await ExecuteTwoWaySyncAsync(accessToken, forceDownload: attempt > 0, cancellationToken).ConfigureAwait(false);
            }
            catch (GoogleDriveConflictException) when (attempt < MaxConflictRetries - 1)
            {
                // Another device wrote at the same time. Clear the cached remote MD5.
                // Pull, merge, and retry.
                var profileId = GetActiveProfileId();
                _preferences.Set(ProfileKey(PreferenceKeys.CloudSyncLastRemoteMd5, profileId), string.Empty);
            }
        }

        return Fail("Sync did not resolve the conflict after several retries. Try again.");
    }

    private async Task<CloudSyncResult> ExecuteTwoWaySyncAsync(
        string accessToken,
        bool forceDownload,
        CancellationToken cancellationToken)
    {
        var profileId = GetActiveProfileId();
        var syncFileName = GetSyncFileName(profileId);
        var hashKey = ProfileKey(PreferenceKeys.CloudSyncLastHash, profileId);
        var md5Key = ProfileKey(PreferenceKeys.CloudSyncLastRemoteMd5, profileId);
        var utcKey = ProfileKey(PreferenceKeys.CloudSyncLastUtc, profileId);

        var lastHash = _preferences.Get(hashKey, string.Empty);
        var lastRemoteMd5 = _preferences.Get(md5Key, string.Empty);

        var pulledChanges = false;
        var pushedChanges = false;
        string? remoteHash = null;
        string? remoteETag = null;
        string? canonicalFileId = null;
        var duplicateFileIds = new List<string>();
        var skippedDownloadByMd5 = false;

        // 1. List profile-scoped sync files. Read metadata only. Use the list to
        // detect changes and duplicates.
        var files = await _driveClient.ListFilesAsync(accessToken, syncFileName, cancellationToken).ConfigureAwait(false);

        if (files.Count > 0)
        {
            var primary = files[0];
            canonicalFileId = primary.FileId;

            if (files.Count > 1)
            {
                for (var i = 1; i < files.Count; i++)
                    duplicateFileIds.Add(files[i].FileId);
            }

            // Fast path. When no duplicates exist and the remote MD5 matches the
            // last synced MD5, skip the download.
            var md5Unchanged = !forceDownload
                && files.Count == 1
                && !string.IsNullOrWhiteSpace(primary.Md5Checksum)
                && string.Equals(primary.Md5Checksum, lastRemoteMd5, StringComparison.OrdinalIgnoreCase);

            if (md5Unchanged)
            {
                skippedDownloadByMd5 = true;
            }
            else
            {
                // Download primary file and merge if content differs from last synced hash.
                var remote = await _driveClient.DownloadFileByIdAsync(accessToken, primary.FileId, cancellationToken).ConfigureAwait(false);
                if (remote is not null)
                {
                    remoteETag = remote.ETag;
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

                // Merge any duplicate files created by simultaneous first-time syncs on two devices.
                foreach (var dupId in duplicateFileIds)
                {
                    var dup = await _driveClient.DownloadFileByIdAsync(accessToken, dupId, cancellationToken).ConfigureAwait(false);
                    if (dup is not null && !string.IsNullOrWhiteSpace(dup.Content))
                    {
                        await _backupRestore.MergeAllDataAsync(dup.Content).ConfigureAwait(false);
                        pulledChanges = true;
                    }
                }
            }
        }
        else if (profileId == UserProfileService.DemoProfileId)
        {
            // Migrate the legacy single-file physiquinator-sync.json.
            var legacyFiles = await _driveClient.ListFilesAsync(accessToken, LegacySyncFileName, cancellationToken).ConfigureAwait(false);
            if (legacyFiles.Count > 0)
            {
                var legacy = await _driveClient.DownloadFileByIdAsync(accessToken, legacyFiles[0].FileId, cancellationToken).ConfigureAwait(false);
                if (legacy is not null && !string.IsNullOrWhiteSpace(legacy.Content))
                {
                    await _backupRestore.MergeAllDataAsync(legacy.Content).ConfigureAwait(false);
                    pulledChanges = true;
                }
            }
        }

        // 2. Export merged local state as compact JSON. Push only when the remote
        // file is missing, duplicated, or different.
        var localJson = await _backupRestore.ExportSyncSnapshotAsync().ConfigureAwait(false);
        var localHash = ComputeHash(localJson);

        var needsUpload = canonicalFileId is null
            || duplicateFileIds.Count > 0
            || (skippedDownloadByMd5
                ? !string.Equals(localHash, lastHash, StringComparison.Ordinal)
                : !string.Equals(localHash, remoteHash, StringComparison.Ordinal));

        if (needsUpload && skippedDownloadByMd5 && canonicalFileId is not null)
        {
            // The md5 fast path skipped the download, so no ETag was captured.
            // Fetch the current file before pushing so a concurrent remote edit
            // surfaces as a conflict instead of being silently overwritten.
            var current = await _driveClient.DownloadFileByIdAsync(
                accessToken, canonicalFileId, cancellationToken).ConfigureAwait(false);
            if (current is null)
            {
                canonicalFileId = null;
            }
            else
            {
                remoteETag = current.ETag;
                if (!string.IsNullOrWhiteSpace(current.Content))
                {
                    var currentHash = ComputeHash(current.Content);
                    if (!string.Equals(currentHash, lastHash, StringComparison.Ordinal))
                    {
                        await _backupRestore.MergeAllDataAsync(current.Content).ConfigureAwait(false);
                        pulledChanges = true;
                        localJson = await _backupRestore.ExportSyncSnapshotAsync().ConfigureAwait(false);
                        localHash = ComputeHash(localJson);
                    }
                    remoteHash = currentHash;
                    needsUpload = !string.Equals(localHash, remoteHash, StringComparison.Ordinal);
                }
            }
        }

        if (needsUpload)
        {
            var uploaded = await _driveClient.UploadFileAsync(
                accessToken,
                canonicalFileId,
                syncFileName,
                localJson,
                compress: true,
                expectedETag: remoteETag,
                cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(uploaded.Md5Checksum))
                _preferences.Set(md5Key, uploaded.Md5Checksum);

            pushedChanges = true;

            // Clean up duplicate files now that their merged contents are safely stored in canonicalFileId.
            foreach (var dupId in duplicateFileIds)
            {
                try
                {
                    await _driveClient.DeleteFileAsync(accessToken, dupId, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort cleanup. The next sync retries this cleanup when needed.
                }
            }
        }
        else if (files.Count == 1 && !string.IsNullOrWhiteSpace(files[0].Md5Checksum))
        {
            _preferences.Set(md5Key, files[0].Md5Checksum!);
        }

        _preferences.Set(hashKey, localHash);
        _preferences.Set(utcKey, _timeProvider.GetUtcNow().ToString("O"));
        _hasPendingSync = false;
        _consecutiveFailures = 0;
        _nextBackoffUntilUtc = DateTimeOffset.MinValue;
        LastError = null;
        LastSyncSummary = (pulledChanges, pushedChanges) switch
        {
            (true, true) => "Merged updates both ways",
            (true, false) => "Downloaded latest updates",
            (false, true) => "Uploaded your changes",
            _ => "Up to date"
        };
        State = CloudSyncState.Idle;
        Changed?.Invoke();

        if (pulledChanges)
            _changeNotifier?.NotifyRemoteDataMerged();

        return new CloudSyncResult(true, pulledChanges, pushedChanges);
    }

    private Guid GetActiveProfileId() =>
        _userProfileService?.GetActiveProfile().Id ?? UserProfileService.DemoProfileId;

    private static string ProfileKey(string baseKey, Guid profileId) => $"{baseKey}_{profileId:N}";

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

    private CloudSyncResult Fail(string message, CloudSyncState state = CloudSyncState.Error)
    {
        if (state is CloudSyncState.Offline or CloudSyncState.Error)
        {
            _consecutiveFailures++;
            _nextBackoffUntilUtc = _timeProvider.GetUtcNow() + ComputeBackoffDelay(_consecutiveFailures);
        }

        LastError = message;
        State = state;
        Changed?.Invoke();
        return new CloudSyncResult(false, false, false, message);
    }

    private TimeSpan ComputeBackoffDelay(int attempt)
    {
        var exp = Math.Min(attempt, 10);
        var maxMs = Math.Min(BackoffMaxDelay.TotalMilliseconds, BackoffBaseDelay.TotalMilliseconds * Math.Pow(2, exp - 1));
        if (maxMs <= 0)
            return TimeSpan.Zero;

        // Marc Brooker Full Jitter: random(0, min(cap, base * 2^(attempt-1)))
        var jitteredMs = Random.Shared.NextDouble() * maxMs;
        return TimeSpan.FromMilliseconds(jitteredMs);
    }

    private static string FormatUserFriendlyError(Exception ex)
    {
        var msg = ex.Message ?? string.Empty;

        if (msg.Contains("invalid_client", StringComparison.OrdinalIgnoreCase))
            return "The Google OAuth Client ID is invalid. Check your setup and try again.";
        if (msg.Contains("redirect_uri_mismatch", StringComparison.OrdinalIgnoreCase))
            return "Google sign-in redirect is misconfigured for this app address.";
        if (msg.Contains("access_denied", StringComparison.OrdinalIgnoreCase))
            return "Google Drive access was denied. Try connecting again and approve Drive access.";
        if (msg.Contains("popup_blocked", StringComparison.OrdinalIgnoreCase))
            return "Your browser blocked the Google sign-in window. Allow pop-ups and try again.";
        if (msg.Contains("state mismatch", StringComparison.OrdinalIgnoreCase))
            return "Sign-in could not be verified. Please try again.";
        if (msg.Contains("Google token exchange failed", StringComparison.OrdinalIgnoreCase))
            return "Could not complete Google sign-in. Please try again.";

        return string.IsNullOrWhiteSpace(msg)
            ? "Sync could not finish. Please try again."
            : msg;
    }

    private void OnLocalDataChanged()
    {
        if (_disposed || !IsConnected || !AutoSyncEnabled)
            return;

        var wasPending = _hasPendingSync;
        _hasPendingSync = true;
        if (!wasPending)
            Changed?.Invoke();
        var delay = _sessionService?.CurrentPlan is not null
            ? ActiveWorkoutDebounceDelay
            : DebounceDelay;
        ScheduleDebouncedSync(delay);
    }

    private void OnWorkoutStateChanged(object? sender, EventArgs e)
    {
        var isActive = _sessionService?.CurrentPlan is not null;
        var justFinished = _wasWorkoutActive && !isActive;
        _wasWorkoutActive = isActive;

        if (justFinished && !_disposed && IsConnected && AutoSyncEnabled && _hasPendingSync)
        {
            CancelPendingDebounce();
            _ = SyncIfConnectedAsync(CancellationToken.None);
        }
    }

    private void OnConnectivityRestored()
    {
        if (_disposed || !IsConnected || !AutoSyncEnabled || !_hasPendingSync)
            return;

        _nextBackoffUntilUtc = DateTimeOffset.MinValue;
        CancelPendingDebounce();
        _ = SyncIfConnectedAsync(CancellationToken.None);
    }

    private void ScheduleDebouncedSync(TimeSpan delay)
    {
        CancellationTokenSource cts;
        lock (_debounceLock)
        {
            if (_disposed) return;
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            cts = new CancellationTokenSource();
            _debounceCts = cts;
        }

        _ = RunDebouncedSyncAsync(delay, cts.Token);
    }

    private async Task RunDebouncedSyncAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);

            if (!cancellationToken.IsCancellationRequested)
                await SyncIfConnectedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer local change, workout finish, or service disposal.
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
        _sessionService?.WorkoutStateChanged -= OnWorkoutStateChanged;
        _connectivityMonitor?.ConnectivityRestored -= OnConnectivityRestored;
        CancelPendingDebounce();
        _syncGate.Dispose();
    }
}
