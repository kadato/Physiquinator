using System.Text;
using Physiquinator.Core.Services;

namespace Physiquinator.Services;

/// <summary>
/// Stores an open JSON backup in the user's <c>Documents/Physiquinator/</c> folder:
/// uses <c>MediaStore</c> on Android 10+ (zero permissions required, survives uninstall)
/// and <see cref="Environment.SpecialFolder.MyDocuments"/> on Desktop.
/// </summary>
public sealed class LocalFolderBackupSyncDestination : IBackupSyncDestination
{
    private const string AppFolderName = "Physiquinator";

    public bool IsSupported => true;

    public string DisplayLocation => $"Documents/{AppFolderName}/{LocalAutoBackupService.BackupFileName}";

    public Task<bool> WriteAsync(string fileName, string json, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(json);

#if ANDROID
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            return Task.FromResult(WriteAndroidMediaStore(fileName, json));
        }
#endif
        return WriteFileSystemAsync(fileName, json, cancellationToken);
    }

    public Task<BackupSnapshot?> ReadAsync(string fileName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

#if ANDROID
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            return Task.FromResult(ReadAndroidMediaStore(fileName));
        }
#endif
        return ReadFileSystemAsync(fileName, cancellationToken);
    }

    private static string GetDocumentsFolderPath()
    {
#if ANDROID
        var docs = Android.OS.Environment.GetExternalStoragePublicDirectory(Android.OS.Environment.DirectoryDocuments);
        var root = docs?.AbsolutePath ?? FileSystem.AppDataDirectory;
        return Path.Combine(root, AppFolderName);
#else
        var root = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(root))
            root = FileSystem.AppDataDirectory;
        return Path.Combine(root, AppFolderName);
#endif
    }

    private static async Task<bool> WriteFileSystemAsync(string fileName, string json, CancellationToken cancellationToken)
    {
        var dir = GetDocumentsFolderPath();
        Directory.CreateDirectory(dir);
        var targetPath = Path.Combine(dir, fileName);
        var tempPath = targetPath + ".tmp";

        await File.WriteAllTextAsync(tempPath, json, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        File.Move(tempPath, targetPath, overwrite: true);
        return true;
    }

    private static async Task<BackupSnapshot?> ReadFileSystemAsync(string fileName, CancellationToken cancellationToken)
    {
        var targetPath = Path.Combine(GetDocumentsFolderPath(), fileName);
        if (!File.Exists(targetPath))
            return null;

        var json = await File.ReadAllTextAsync(targetPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        var modified = new DateTimeOffset(File.GetLastWriteTimeUtc(targetPath), TimeSpan.Zero);
        return new BackupSnapshot(json, modified);
    }

#if ANDROID
    [System.Runtime.Versioning.SupportedOSPlatform("android29.0")]
    private static bool WriteAndroidMediaStore(string fileName, string json)
    {
        var context = Android.App.Application.Context;
        var resolver = context.ContentResolver;
        var collection = Android.Provider.MediaStore.Files.GetContentUri("external");
        if (resolver is null || collection is null)
            return false;

        var bytes = Encoding.UTF8.GetBytes(json);
        var existing = FindAndroidMediaStoreRow(resolver, collection, fileName);

        // Write atomically via IS_PENDING so a process kill mid-write never
        // leaves the user's backup file truncated or corrupted.
        using var values = new Android.Content.ContentValues();
        values.Put(Android.Provider.MediaStore.IMediaColumns.DisplayName, fileName);
        values.Put(Android.Provider.MediaStore.IMediaColumns.MimeType, "application/json");
        values.Put(
            Android.Provider.MediaStore.IMediaColumns.RelativePath,
            $"{Android.OS.Environment.DirectoryDocuments}/{AppFolderName}");
        values.Put(Android.Provider.MediaStore.IMediaColumns.IsPending, 1);

        var inserted = resolver.Insert(collection, values);
        if (inserted is null)
            return false;

        try
        {
            using (var outStream = resolver.OpenOutputStream(inserted, "w"))
            {
                if (outStream is null)
                {
                    try { resolver.Delete(inserted, null, null); } catch { /* ignore */ }
                    return false;
                }

                outStream.Write(bytes, 0, bytes.Length);
                outStream.Flush();
            }

            using var publish = new Android.Content.ContentValues();
            publish.Put(Android.Provider.MediaStore.IMediaColumns.IsPending, 0);
            resolver.Update(inserted, publish, null, null);

            if (existing is not null && existing.Value.Uri != inserted)
            {
                try { resolver.Delete(existing.Value.Uri, null, null); } catch { /* ignore */ }
            }

            return true;
        }
        catch
        {
            try { resolver.Delete(inserted, null, null); } catch { /* ignore */ }
            throw;
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android29.0")]
    private static BackupSnapshot? ReadAndroidMediaStore(string fileName)
    {
        var context = Android.App.Application.Context;
        var resolver = context.ContentResolver;
        var collection = Android.Provider.MediaStore.Files.GetContentUri("external");
        if (resolver is null || collection is null)
            return null;

        var row = FindAndroidMediaStoreRow(resolver, collection, fileName);
        if (row is null)
            return null;

        using var stream = resolver.OpenInputStream(row.Value.Uri);
        if (stream is null)
            return null;

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var json = reader.ReadToEnd();
        return new BackupSnapshot(json, row.Value.ModifiedUtc);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("android29.0")]
    private static (Android.Net.Uri Uri, DateTimeOffset ModifiedUtc)? FindAndroidMediaStoreRow(
        Android.Content.ContentResolver resolver,
        Android.Net.Uri collection,
        string fileName)
    {
        string[] projection =
        [
            Android.Provider.IBaseColumns.Id,
            Android.Provider.MediaStore.IMediaColumns.DateModified,
        ];
        const string selection =
            $"{Android.Provider.MediaStore.IMediaColumns.DisplayName} = ? AND {Android.Provider.MediaStore.IMediaColumns.RelativePath} LIKE ?";
        string[] selectionArgs = [fileName, $"{Android.OS.Environment.DirectoryDocuments}/{AppFolderName}%"];

        using var cursor = resolver.Query(collection, projection, selection, selectionArgs, null);
        if (cursor is null || !cursor.MoveToFirst())
            return null;

        var id = cursor.GetLong(0);
        var dateModifiedSec = cursor.GetLong(1);
        var uri = Android.Content.ContentUris.WithAppendedId(collection, id);
        var modified = dateModifiedSec > 0
            ? DateTimeOffset.FromUnixTimeSeconds(dateModifiedSec)
            : DateTimeOffset.UtcNow;

        return (uri, modified);
    }
#endif
}
