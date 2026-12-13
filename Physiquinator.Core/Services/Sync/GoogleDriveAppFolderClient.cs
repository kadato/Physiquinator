using Physiquinator.Core.Serialization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Physiquinator.Core.Services.Sync;

/// <summary>
/// Minimal, zero-dependency Google Drive REST v3 client targeting the hidden
/// <c>appDataFolder</c> space. Works identically across MAUI (Android, Windows, iOS/macOS)
/// and Blazor WASM without any backend server.
/// </summary>
public interface IGoogleDriveClient
{
    Task<GoogleDriveFileResult?> DownloadFileAsync(string accessToken, string fileName, CancellationToken cancellationToken = default);
    Task<string> UploadFileAsync(string accessToken, string? existingFileId, string fileName, string jsonContent, CancellationToken cancellationToken = default);
    Task<string?> FetchAccountEmailAsync(string accessToken, CancellationToken cancellationToken = default);
}

public sealed record GoogleDriveFileResult(string FileId, string Content);

public sealed class GoogleDriveAppFolderClient(HttpClient httpClient) : IGoogleDriveClient
{
    public const string DriveAppDataScope = "https://www.googleapis.com/auth/drive.appdata";

    private static readonly Uri FilesEndpoint = new("https://www.googleapis.com/drive/v3/files");
    private static readonly Uri UploadEndpoint = new("https://www.googleapis.com/upload/drive/v3/files");
    private static readonly Uri AboutEndpoint = new("https://www.googleapis.com/drive/v3/about?fields=user(emailAddress)");

    public async Task<GoogleDriveFileResult?> DownloadFileAsync(
        string accessToken,
        string fileName,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        var fileId = await FindFileIdAsync(accessToken, fileName, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(fileId))
            return null;

        using var request = CreateAuthorizedRequest(
            HttpMethod.Get,
            $"{FilesEndpoint}/{Uri.EscapeDataString(fileId)}?alt=media",
            accessToken);

        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        EnsureSuccessOrAuthError(response);
        var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return new GoogleDriveFileResult(fileId, content);
    }

    public async Task<string> UploadFileAsync(
        string accessToken,
        string? existingFileId,
        string fileName,
        string jsonContent,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(jsonContent);

        var fileId = existingFileId ?? await FindFileIdAsync(accessToken, fileName, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(fileId))
        {
            using var patchRequest = CreateAuthorizedRequest(
                HttpMethod.Patch,
                $"{UploadEndpoint}/{Uri.EscapeDataString(fileId)}?uploadType=media&fields=id",
                accessToken);
            patchRequest.Content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

            using var patchResponse = await httpClient.SendAsync(patchRequest, cancellationToken).ConfigureAwait(false);
            if (patchResponse.StatusCode != HttpStatusCode.NotFound)
            {
                EnsureSuccessOrAuthError(patchResponse);
                var updated = await DeserializeAsync(patchResponse, PhysiquinatorJsonContext.Default.GoogleDriveFileDto, cancellationToken).ConfigureAwait(false);
                return updated?.Id ?? fileId;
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

        var multipartBody = new StringBuilder();
        multipartBody.Append("--").Append(boundary).Append("\r\n");
        multipartBody.Append("Content-Type: application/json; charset=UTF-8\r\n\r\n");
        multipartBody.Append(metadataJson).Append("\r\n");
        multipartBody.Append("--").Append(boundary).Append("\r\n");
        multipartBody.Append("Content-Type: application/json; charset=UTF-8\r\n\r\n");
        multipartBody.Append(jsonContent).Append("\r\n");
        multipartBody.Append("--").Append(boundary).Append("--");

        using var postRequest = CreateAuthorizedRequest(
            HttpMethod.Post,
            $"{UploadEndpoint}?uploadType=multipart&fields=id",
            accessToken);
        var content = new StringContent(multipartBody.ToString(), Encoding.UTF8);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/related; boundary={boundary}");
        postRequest.Content = content;

        using var postResponse = await httpClient.SendAsync(postRequest, cancellationToken).ConfigureAwait(false);
        EnsureSuccessOrAuthError(postResponse);
        var created = await DeserializeAsync(postResponse, PhysiquinatorJsonContext.Default.GoogleDriveFileDto, cancellationToken).ConfigureAwait(false);
        return created?.Id ?? string.Empty;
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

    private async Task<string?> FindFileIdAsync(string accessToken, string fileName, CancellationToken cancellationToken)
    {
        var escapedName = fileName.Replace("'", "\\'", StringComparison.Ordinal);
        var query = Uri.EscapeDataString($"name='{escapedName}' and trashed=false");
        var url = $"{FilesEndpoint}?spaces=appDataFolder&q={query}&fields=files(id,modifiedTime)&orderBy=modifiedTime%20desc&pageSize=1";

        using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        using var response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        EnsureSuccessOrAuthError(response);

        var list = await DeserializeAsync(response, PhysiquinatorJsonContext.Default.GoogleDriveFileListDto, cancellationToken).ConfigureAwait(false);
        return list?.Files is { Count: > 0 } ? list.Files[0].Id : null;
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

public sealed class GoogleDriveFileListDto
{
    [JsonPropertyName("files")]
    public List<GoogleDriveFileDto>? Files { get; set; }
}

public sealed class GoogleDriveFileDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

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
