namespace Physiquinator.Core.Services;

/// <summary>
/// App-agnostic destination for automatic, open, local-first backups
/// (for example, the OS Documents folder on Android/Desktop, or File System Access / WebDAV on Web).
/// Designed to be reused directly across apps (Physiquinator, HabitInator, DietInator).
/// </summary>
public interface IBackupSyncDestination
{
    /// <summary>True when this platform/configuration supports automatic backup &amp; sync.</summary>
    bool IsSupported { get; }

    /// <summary>Human-readable location shown in Settings (e.g. "Documents/Physiquinator/physiquinator-backup.json").</summary>
    string DisplayLocation { get; }

    /// <summary>Writes the latest JSON snapshot, replacing any previous snapshot at this destination.</summary>
    Task<bool> WriteAsync(string fileName, string json, CancellationToken cancellationToken = default);

    /// <summary>Reads the latest JSON snapshot if one exists, along with its last-modified UTC timestamp.</summary>
    Task<BackupSnapshot?> ReadAsync(string fileName, CancellationToken cancellationToken = default);
}

/// <summary>Snapshot payload and timestamp read from an <see cref="IBackupSyncDestination"/>.</summary>
public sealed record BackupSnapshot(string Json, DateTimeOffset LastModifiedUtc);

/// <summary>Default no-op destination for hosts without automatic local folder access (e.g. WASM/tests).</summary>
public sealed class NoopBackupSyncDestination : IBackupSyncDestination
{
    public bool IsSupported => false;

    public string DisplayLocation => string.Empty;

    public Task<bool> WriteAsync(string fileName, string json, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task<BackupSnapshot?> ReadAsync(string fileName, CancellationToken cancellationToken = default) =>
        Task.FromResult<BackupSnapshot?>(null);
}
