using System.IO.Compression;
using Microsoft.JSInterop;
using SQLite;

namespace Physiquinator.Web.Services;

/// <summary>
/// Periodically exports the on-disk SQLite databases to the browser's IndexedDB so
/// data survives platform restarts with ephemeral filesystems.
/// The browser pushes the copies back on page load (see WebDbRestoreEndpoint).
/// </summary>
public sealed class WebDbSyncService(
    IJSRuntime jsRuntime,
    WebUserContext userContext,
    ILogger<WebDbSyncService> logger)
{
    private readonly string? _dbDirectory = WebDatabasePathProvider.ResolveDatabaseDirectory();
    private readonly Dictionary<string, FileStamp> _exported = [];

    private readonly record struct FileStamp(DateTime WrittenUtc, long Length);

    public async Task SaveAllAsync(CancellationToken cancellationToken)
    {
        if (_dbDirectory is null || !Directory.Exists(_dbDirectory))
            return;

        // Only the current account's databases belong in this browser's IndexedDB.
        foreach (var file in Directory.GetFiles(_dbDirectory, $"physiquinator_{userContext.TenantKey}*.db3"))
        {
            try
            {
                // A WAL-only change leaves the main file's stamp untouched, so
                // include the sidecar in the comparison.
                FileStamp stamp = GetStamp(file);
                if (_exported.TryGetValue(file, out FileStamp exported) && exported == stamp)
                    continue;

                await CheckpointAsync(file);
                var bytes = await File.ReadAllBytesAsync(file, cancellationToken);
                if (bytes.Length == 0)
                    continue;

                // Gzip before base64. Base64 adds a third on top of the raw
                // bytes, and this payload crosses the circuit on every write.
                // The browser decompresses back into the IndexedDB blob, so the
                // stored format and the restore path do not change.
                await jsRuntime.InvokeVoidAsync(
                    "physiquinatorDb.saveFromServer",
                    cancellationToken,
                    Path.GetFileName(file),
                    CompressToBase64(bytes),
                    true);

                _exported[file] = GetStamp(file);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to sync database file {File} to the browser", Path.GetFileName(file));
            }
        }
    }

    private static string CompressToBase64(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(bytes);

        return Convert.ToBase64String(output.GetBuffer(), 0, (int)output.Length);
    }

    private static FileStamp GetStamp(string dbPath)
    {
        var info = new FileInfo(dbPath);
        DateTime writtenUtc = info.Exists ? info.LastWriteTimeUtc : DateTime.MinValue;
        var length = info.Exists ? info.Length : 0;

        var walPath = dbPath + "-wal";
        var wal = new FileInfo(walPath);
        if (wal.Exists && wal.LastWriteTimeUtc > writtenUtc)
            writtenUtc = wal.LastWriteTimeUtc;
        if (wal.Exists)
            length += wal.Length;

        return new FileStamp(writtenUtc, length);
    }

    /// <summary>Flushes WAL frames into the main file so the exported copy is complete.</summary>
    private static async Task CheckpointAsync(string dbPath)
    {
        // Must be a private, non-pooled connection. SQLiteAsyncConnection draws
        // from a pool keyed by path, so closing one here also kills the live
        // circuit connections for the same file and their next query fails
        // with "SafeHandle cannot be null".
        await Task.Run(() =>
        {
            var db = new SQLiteConnection(dbPath);
            try
            {
                db.ExecuteScalar<string>("PRAGMA wal_checkpoint(TRUNCATE)");
            }
            finally
            {
                try
                {
                    db.Close();
                }
                catch
                {
                    // Ignore close failures. The export continues with whatever was flushed.
                }
            }
        }).ConfigureAwait(false);
    }
}
