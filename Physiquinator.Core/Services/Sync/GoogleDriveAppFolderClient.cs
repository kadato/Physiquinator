using Physiquinator.Core.Serialization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Physiquinator.Core.Services.Sync;

/// <summary>
/// Minimal, zero-dependency Google Drive REST v3 client for the hidden
/// <c>appDataFolder</c> space. The client detects changes from file metadata
/// such as <c>md5Checksum</c>. It compresses uploads with GZip and finds
/// duplicate files. It controls concurrent writes with <c>ETag</c> and
/// <c>If-Match</c>.
/// </summary>
public interface IGoogleDriveClient
{
    Task<IReadOnlyList<GoogleDriveFileMetadata>> ListFilesAsync(
        string accessToken,
        string fileName,
        CancellationToken cancellationToken = default);

    Task<GoogleDriveFileResult?> DownloadFileByIdAsync(
        string accessToken,
        string fileId,
        CancellationToken cancellationToken = default);

    Task<GoogleDriveUploadResult> UploadFileAsync(
        string accessToken,
        string? existingFileId,
        string fileName,
        string jsonContent,
        bool compress = true,
        string? expectedETag = null,
        CancellationToken cancellationToken = default);

    Task DeleteFileAsync(
        string accessToken,
        string fileId,
        CancellationToken cancellationToken = default);

    Task<string?> FetchAccountEmailAsync(
        string accessToken,
        CancellationToken cancellationToken = default);
}

public sealed record GoogleDriveFileMetadata(
    string FileId,
    string? Md5Checksum = null,
    string? ModifiedTime = null);

public sealed record GoogleDriveFileResult(
    string FileId,
    string Content,
    string? Md5Checksum = null,
    string? ETag = null);

public sealed record GoogleDriveUploadResult(
    string FileId,
    string? Md5Checksum = null,
    string? ETag = null);

public sealed class GoogleDriveAppFolderClient(HttpClient httpClient) : IGoogleDriveClient
{
    public const string DriveAppDataScope = "https://www.googleapis.com/auth/drive.appdata";

    private static readonly Uri FilesEndpoint = new("https://www.googleapis.com/drive/v3/files");
    private static readonly Uri UploadEndpoint = new("https://www.googleapis.com/upload/drive/v3/files");
    private static readonly Uri AboutEndpoint = new("https://www.googleapis.com/drive/v3/about?fields=user(emailAddress)");

    public async Task<IReadOnlyList<GoogleDriveFileMetadata>> ListFilesAsync(
        string accessToken,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        var escapedName = fileName.Replace("'", "\\'", StringComparison.Ordinal);
        var query = Uri.EscapeDataString($"name='{escapedName}' and trashed=false");
        var url = $"{FilesEndpoint}?spaces=appDataFolder&q={query}&fields=files(id,md5Checksum,modifiedTime)&orderBy=modifiedTime%20desc&pageSize=10";

        using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        EnsureSuccessOrAuthError(response);

        var list = await DeserializeAsync(response, PhysiquinatorJsonContext.Default.GoogleDriveFileListDto, cancellationToken).ConfigureAwait(false);
        if (list?.Files is not { Count: > 0 })
            return [];

        var results = new List<GoogleDriveFileMetadata>(list.Files.Count);
        foreach (var f in list.Files.Where(f => !string.IsNullOrWhiteSpace(f.Id)))
        {
            results.Add(new GoogleDriveFileMetadata(f.Id!, f.Md5Checksum, f.ModifiedTime));
        }
        return results;
    }

    public async Task<GoogleDriveFileResult?> DownloadFileByIdAsync(
        string accessToken,
        string fileId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);

        using var request = CreateAuthorizedRequest(
            HttpMethod.Get,
            $"{FilesEndpoint}/{Uri.EscapeDataString(fileId)}?alt=media",
            accessToken);

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        EnsureSuccessOrAuthError(response);
        var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var content = DecodePayload(bytes);
        var etag = response.Headers.ETag?.ToString();
        return new GoogleDriveFileResult(fileId, content, Md5Checksum: null, ETag: etag);
    }

    public async Task<GoogleDriveUploadResult> UploadFileAsync(
        string accessToken,
        string? existingFileId,
        string fileName,
        string jsonContent,
        bool compress = true,
        string? expectedETag = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(jsonContent);

        var payloadBytes = compress ? CompressUtf8(jsonContent) : Encoding.UTF8.GetBytes(jsonContent);
        var mediaType = compress ? "application/gzip" : "application/json";

        var fileId = existingFileId;
        if (string.IsNullOrEmpty(fileId))
        {
            var existing = await ListFilesAsync(accessToken, fileName, cancellationToken).ConfigureAwait(false);
            fileId = existing.Count > 0 ? existing[0].FileId : null;
        }

        if (!string.IsNullOrEmpty(fileId))
        {
            using var patchRequest = CreateAuthorizedRequest(
                HttpMethod.Patch,
                $"{UploadEndpoint}/{Uri.EscapeDataString(fileId)}?uploadType=media&fields=id,md5Checksum",
                accessToken);

            if (!string.IsNullOrWhiteSpace(expectedETag))
            {
                patchRequest.Headers.TryAddWithoutValidation("If-Match", expectedETag);
            }

            var mediaContent = new ByteArrayContent(payloadBytes);
            mediaContent.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            patchRequest.Content = mediaContent;

            using var patchResponse = await httpClient.SendAsync(patchRequest, cancellationToken).ConfigureAwait(false);
            if (patchResponse.StatusCode == HttpStatusCode.PreconditionFailed)
                throw new GoogleDriveConflictException("Remote sync file was updated by another device.");

            if (patchResponse.StatusCode != HttpStatusCode.NotFound)
            {
                EnsureSuccessOrAuthError(patchResponse);
                var updated = await DeserializeAsync(patchResponse, PhysiquinatorJsonContext.Default.GoogleDriveFileDto, cancellationToken).ConfigureAwait(false);
                return new GoogleDriveUploadResult(
                    updated?.Id ?? fileId,
                    updated?.Md5Checksum,
                    patchResponse.Headers.ETag?.ToString());
            }
            // If the file disappeared remotely (404), fall through and recreate it cleanly.
        }

        // Create a new file inside the hidden appDataFolder using multipart/related upload.
        var boundary = "physiquinator_" + Guid.NewGuid().ToString("N");
        var metadata = new GoogleDriveCreateMetadataDto
        {
            Name = fileName,
            Parents = ["appDataFolder"]
        };
        var metadataJson = JsonSerializer.Serialize(metadata, PhysiquinatorJsonContext.Default.GoogleDriveCreateMetadataDto);

        using var ms = new MemoryStream();
        await WriteAsciiAsync(ms, $"--{boundary}\r\nContent-Type: application/json; charset=UTF-8\r\n\r\n", cancellationToken).ConfigureAwait(false);
        var metaBytes = Encoding.UTF8.GetBytes(metadataJson);
        await ms.WriteAsync(metaBytes, cancellationToken).ConfigureAwait(false);
        await WriteAsciiAsync(ms, $"\r\n--{boundary}\r\nContent-Type: {mediaType}\r\n\r\n", cancellationToken).ConfigureAwait(false);
        await ms.WriteAsync(payloadBytes, cancellationToken).ConfigureAwait(false);
        await WriteAsciiAsync(ms, $"\r\n--{boundary}--", cancellationToken).ConfigureAwait(false);

        using var postRequest = CreateAuthorizedRequest(
            HttpMethod.Post,
            $"{UploadEndpoint}?uploadType=multipart&fields=id,md5Checksum",
            accessToken);
        var content = new ByteArrayContent(ms.ToArray());
        content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/related; boundary={boundary}");
        postRequest.Content = content;

        using var postResponse = await httpClient.SendAsync(postRequest, cancellationToken).ConfigureAwait(false);
        EnsureSuccessOrAuthError(postResponse);
        var created = await DeserializeAsync(postResponse, PhysiquinatorJsonContext.Default.GoogleDriveFileDto, cancellationToken).ConfigureAwait(false);
        return new GoogleDriveUploadResult(
            created?.Id ?? string.Empty,
            created?.Md5Checksum,
            postResponse.Headers.ETag?.ToString());
    }

    public async Task DeleteFileAsync(
        string accessToken,
        string fileId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileId);

        using var request = CreateAuthorizedRequest(
            HttpMethod.Delete,
            $"{FilesEndpoint}/{Uri.EscapeDataString(fileId)}",
            accessToken);

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return;

        EnsureSuccessOrAuthError(response);
    }

    public async Task<string?> FetchAccountEmailAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
            return null;

        try
        {
            using var request = CreateAuthorizedRequest(HttpMethod.Get, AboutEndpoint.AbsoluteUri, accessToken);
            using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            var about = await DeserializeAsync(response, PhysiquinatorJsonContext.Default.GoogleDriveAboutDto, cancellationToken).ConfigureAwait(false);
            return about?.User?.EmailAddress;
        }
        catch
        {
            return null;
        }
    }

    public static byte[] CompressUtf8(string text)
    {
        var raw = Encoding.UTF8.GetBytes(text);
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(raw, 0, raw.Length);
        }
        return output.ToArray();
    }

    public static string DecodePayload(byte[] bytes)
    {
        if (bytes.Length == 0)
            return string.Empty;

        // Detect the GZip magic header 0x1F 0x8B. Legacy uncompressed JSON files still load.
        if (bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)
        {
            using var input = new MemoryStream(bytes);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var reader = new StreamReader(gzip, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private static ValueTask WriteAsciiAsync(Stream stream, string text, CancellationToken cancellationToken)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        return stream.WriteAsync(bytes, cancellationToken);
    }

    private static HttpRequestMessage CreateAuthorizedRequest(HttpMethod method, string url, string accessToken)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return request;
    }

    private static void EnsureSuccessOrAuthError(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new GoogleAuthExpiredException($"Google Drive authorization failed ({(int)response.StatusCode}).");

        response.EnsureSuccessStatusCode();
    }

    private static async Task<T?> DeserializeAsync<T>(
        HttpResponseMessage response,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(body) ? default : JsonSerializer.Deserialize(body, typeInfo);
    }
}

public sealed class GoogleAuthExpiredException(string message) : Exception(message);

public sealed class GoogleDriveConflictException(string message) : Exception(message);

public sealed class GoogleDriveFileListDto
{
    [JsonPropertyName("files")]
    public List<GoogleDriveFileDto>? Files { get; set; }
}

public sealed class GoogleDriveFileDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("md5Checksum")]
    public string? Md5Checksum { get; set; }

    [JsonPropertyName("modifiedTime")]
    public string? ModifiedTime { get; set; }
}

public sealed class GoogleDriveCreateMetadataDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("parents")]
    public List<string> Parents { get; set; } = [];
}

public sealed class GoogleDriveAboutDto
{
    [JsonPropertyName("user")]
    public GoogleDriveUserDto? User { get; set; }
}

public sealed class GoogleDriveUserDto
{
    [JsonPropertyName("emailAddress")]
    public string? EmailAddress { get; set; }
}

public sealed class GoogleOAuthTokenResponseDto
{
    [JsonPropertyName("access_token")]
    public string? AccessToken { get; set; }

    [JsonPropertyName("refresh_token")]
    public string? RefreshToken { get; set; }

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; set; }
}
