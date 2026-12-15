using Microsoft.Extensions.Configuration;
using Microsoft.JSInterop;
using Physiquinator.Core.Services.Sync;

namespace Physiquinator.Wasm.Services;

/// <summary>
/// Browser-side Google Identity Services (GIS) OAuth provider for Blazor WASM.
/// Requests a <c>drive.appdata</c> access token directly in the browser with no backend server.
/// </summary>
public sealed class WasmGoogleAuthProvider(IJSRuntime jsRuntime, IConfiguration? configuration = null) : IGoogleAuthProvider
{
    private string? _lastAccessToken;
    private readonly string _defaultClientId = (configuration?["GoogleSync:ClientId"] ?? string.Empty).Trim();

    public bool IsSupported => true;

    public string DefaultClientId => _defaultClientId;

    public async Task<GoogleAuthToken?> SignInAsync(string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);

        WasmGoogleTokenDto? result;
        try
        {
            result = await jsRuntime.InvokeAsync<WasmGoogleTokenDto?>(
                "physiquinatorGoogleAuth.requestAccessToken",
                cancellationToken,
                clientId,
                "consent").ConfigureAwait(false);
        }
        catch (JSException ex)
        {
            throw new InvalidOperationException(ex.Message, ex);
        }

        if (result is null || string.IsNullOrWhiteSpace(result.AccessToken))
            return null;

        _lastAccessToken = result.AccessToken;
        var expiresIn = result.ExpiresIn > 0 ? result.ExpiresIn : 3600;
        return new GoogleAuthToken(
            result.AccessToken,
            RefreshToken: null,
            DateTimeOffset.UtcNow.AddSeconds(expiresIn));
    }

    public async Task<GoogleAuthToken?> RefreshTokenAsync(
        string clientId,
        string refreshToken,
        CancellationToken cancellationToken = default)
    {
        // GIS browser token clients don't issue long-lived refresh tokens; try silent re-request.
        try
        {
            var result = await jsRuntime.InvokeAsync<WasmGoogleTokenDto?>(
                "physiquinatorGoogleAuth.requestAccessToken",
                cancellationToken,
                clientId,
                string.Empty).ConfigureAwait(false);

            if (result is null || string.IsNullOrWhiteSpace(result.AccessToken))
                return null;

            _lastAccessToken = result.AccessToken;
            var expiresIn = result.ExpiresIn > 0 ? result.ExpiresIn : 3600;
            return new GoogleAuthToken(
                result.AccessToken,
                RefreshToken: null,
                DateTimeOffset.UtcNow.AddSeconds(expiresIn));
        }
        catch
        {
            return null;
        }
    }

    public async Task SignOutAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_lastAccessToken))
            return;

        try
        {
            await jsRuntime.InvokeVoidAsync(
                "physiquinatorGoogleAuth.revokeToken",
                cancellationToken,
                _lastAccessToken).ConfigureAwait(false);
        }
        catch
        {
            // Ignore JS interop failures on sign-out.
        }
        finally
        {
            _lastAccessToken = null;
        }
    }

    private sealed record WasmGoogleTokenDto(string? AccessToken, int ExpiresIn);
}
