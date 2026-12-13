namespace Physiquinator.Core.Services.Sync;

/// <summary>OAuth token bundle returned by a platform Google sign-in flow.</summary>
public sealed record GoogleAuthToken(
    string AccessToken,
    string? RefreshToken,
    DateTimeOffset ExpiresAtUtc,
    string? AccountEmail = null);

/// <summary>
/// Platform-specific Google OAuth provider (PKCE loopback/WebAuthenticator on MAUI,
/// Google Identity Services Token Client on Web/WASM). No backend server required.
/// </summary>
public interface IGoogleAuthProvider
{
    /// <summary>True when this host supports interactive Google Drive sign-in.</summary>
    bool IsSupported { get; }

    /// <summary>Optional built-in Google OAuth Client ID for this platform.</summary>
    string DefaultClientId { get; }

    /// <summary>Starts an interactive Google sign-in requesting the <c>drive.appdata</c> scope.</summary>
    Task<GoogleAuthToken?> SignInAsync(string clientId, CancellationToken cancellationToken = default);

    /// <summary>Exchanges a stored refresh token for a fresh access token, if supported.</summary>
    Task<GoogleAuthToken?> RefreshTokenAsync(string clientId, string refreshToken, CancellationToken cancellationToken = default);

    /// <summary>Revokes or clears any platform-cached Google sign-in state.</summary>
    Task SignOutAsync(CancellationToken cancellationToken = default);
}

/// <summary>Default no-op auth provider for tests or hosts without Google OAuth.</summary>
public sealed class NoopGoogleAuthProvider : IGoogleAuthProvider
{
    public bool IsSupported => false;

    public string DefaultClientId => string.Empty;

    public Task<GoogleAuthToken?> SignInAsync(string clientId, CancellationToken cancellationToken = default) =>
        Task.FromResult<GoogleAuthToken?>(null);

    public Task<GoogleAuthToken?> RefreshTokenAsync(string clientId, string refreshToken, CancellationToken cancellationToken = default) =>
        Task.FromResult<GoogleAuthToken?>(null);

    public Task SignOutAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

/// <summary>Stores OAuth tokens (OS SecureStorage on MAUI, browser storage on Web/WASM).</summary>
public interface ISecureTokenStore
{
    Task<string?> GetAsync(string key);
    Task SetAsync(string key, string value);
    Task RemoveAsync(string key);
}

/// <summary>Fallback token store backed by <see cref="IAppPreferences"/>.</summary>
public sealed class PreferenceTokenStore(IAppPreferences preferences) : ISecureTokenStore
{
    public Task<string?> GetAsync(string key)
    {
        var value = preferences.Get(key, string.Empty);
        return Task.FromResult(string.IsNullOrEmpty(value) ? null : value);
    }

    public Task SetAsync(string key, string value)
    {
        preferences.Set(key, value);
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key)
    {
        preferences.Set(key, string.Empty);
        return Task.CompletedTask;
    }
}
