using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Physiquinator.Core.Services;

/// <summary>
/// Coordinates automatic, local-first, open JSON backups and cross-device folder sync.
/// Writes an open <see cref="Data.AllDataBackup"/> JSON file to <see cref="IBackupSyncDestination"/>
/// and merges newer external snapshots on launch/resume.
/// </summary>
public sealed class LocalAutoBackupService(
    IBackupSyncDestination destination,
    BackupRestoreService backupRestore,
    IAppPreferences preferences,
    TimeProvider timeProvider)
{
    public const string BackupFileName = "physiquinator-backup.json";

    private readonly SemaphoreSlim _gate = new(1, 1);

    public bool IsSupported => destination.IsSupported;

    public string DisplayLocation => destination.DisplayLocation;

    public bool IsEnabled => preferences.Get(PreferenceKeys.AutoLocalBackupEnabled, true);

    public string? LastError { get; private set; }

    public DateTimeOffset? LastBackupUtc
    {
        get
        {
            var raw = preferences.Get(PreferenceKeys.AutoLocalBackupUtc, string.Empty);
            return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : null;
        }
    }

    public event Action? Changed;

    public void SetEnabled(bool enabled)
    {
        preferences.Set(PreferenceKeys.AutoLocalBackupEnabled, enabled);
        Changed?.Invoke();
    }

    /// <summary>
    /// Writes a backup if auto-backup is enabled and supported.
    /// Skips the write when the exported JSON hash matches the last written/synced hash.
    /// Never throws; errors are recorded in <see cref="LastError"/>.
    /// </summary>
    public Task<bool> BackupIfEnabledAsync(CancellationToken cancellationToken = default) =>
        IsSupported && IsEnabled
            ? BackupCoreAsync(forceWrite: false, cancellationToken)
            : Task.FromResult(false);

    /// <summary>
    /// Forces an immediate backup write regardless of whether the content hash changed.
    /// </summary>
    public Task<bool> BackupNowAsync(CancellationToken cancellationToken = default) =>
        IsSupported
            ? BackupCoreAsync(forceWrite: true, cancellationToken)
            : Task.FromResult(false);

    /// <summary>
    /// Reads the destination snapshot if present and, when its hash differs from the last
    /// known local snapshot, merges it into the active profile via <see cref="BackupRestoreService.ImportAllDataAsync"/>.
    /// </summary>
    public async Task<AllDataImportResult?> SyncFromDestinationIfNewerAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSupported || !IsEnabled)
            return null;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = await destination.ReadAsync(BackupFileName, cancellationToken).ConfigureAwait(false);
            if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.Json))
                return null;

            var incomingHash = ComputeHash(snapshot.Json);
            var lastHash = preferences.Get(PreferenceKeys.AutoLocalBackupHash, string.Empty);
            if (string.Equals(incomingHash, lastHash, StringComparison.Ordinal))
                return null;

            var result = await backupRestore.ImportAllDataAsync(snapshot.Json).ConfigureAwait(false);
            preferences.Set(PreferenceKeys.AutoLocalBackupHash, incomingHash);
            LastError = null;
            Changed?.Invoke();
            return result;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Changed?.Invoke();
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Explicitly restores from the destination backup file, even if its hash matches
    /// or auto-backup is currently disabled.
    /// </summary>
    public async Task<AllDataImportResult?> RestoreFromLocalBackupAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
            return null;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var snapshot = await destination.ReadAsync(BackupFileName, cancellationToken).ConfigureAwait(false);
            if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.Json))
                return null;

            var result = await backupRestore.ImportAllDataAsync(snapshot.Json).ConfigureAwait(false);
            preferences.Set(PreferenceKeys.AutoLocalBackupHash, ComputeHash(snapshot.Json));
            LastError = null;
            Changed?.Invoke();
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> BackupCoreAsync(bool forceWrite, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var json = await backupRestore.ExportAllDataAsync().ConfigureAwait(false);
            var hash = ComputeHash(json);
            var lastHash = preferences.Get(PreferenceKeys.AutoLocalBackupHash, string.Empty);

            if (!forceWrite && string.Equals(hash, lastHash, StringComparison.Ordinal))
                return false;

            var written = await destination.WriteAsync(BackupFileName, json, cancellationToken).ConfigureAwait(false);
            if (!written)
                return false;

            preferences.Set(PreferenceKeys.AutoLocalBackupHash, hash);
            preferences.Set(PreferenceKeys.AutoLocalBackupUtc, timeProvider.GetUtcNow().ToString("O"));
            LastError = null;
            Changed?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Changed?.Invoke();
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string ComputeHash(string json)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(bytes);
    }
}
