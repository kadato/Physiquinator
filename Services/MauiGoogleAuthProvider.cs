using Physiquinator.Core.Serialization;
using Physiquinator.Core.Services.Sync;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Physiquinator.Services;

/// <summary>
/// Client-side Google OAuth 2.0 + PKCE provider for .NET MAUI (zero server required).
/// Uses <see cref="WebAuthenticator"/> on Android/iOS and a temporary loopback
/// <see cref="HttpListener"/> on Windows/macOS.
/// </summary>
public sealed class MauiGoogleAuthProvider : IGoogleAuthProvider
{
    public const string MobileCallbackScheme = "dev.karoly.physiquinator";
    private const string MobileRedirectUri = $"{MobileCallbackScheme}:/oauth2redirect";
    private static readonly Uri AuthEndpoint = new("https://accounts.google.com/o/oauth2/v2/auth");
    private static readonly Uri TokenEndpoint = new("https://oauth2.googleapis.com/token");

    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly string _defaultClientId;

    public MauiGoogleAuthProvider(string? defaultClientId = null)
    {
        _defaultClientId = ResolveDefaultClientId(defaultClientId);
    }

    public bool IsSupported => true;

    public string DefaultClientId => _defaultClientId;

    private static string ResolveDefaultClientId(string? explicitId)
    {
        if (!string.IsNullOrWhiteSpace(explicitId))
            return explicitId.Trim();

        var fromEnv = Environment.GetEnvironmentVariable("PHYSIQUINATOR_GOOGLE_CLIENT_ID");
        if (!string.IsNullOrWhiteSpace(fromEnv))
            return fromEnv.Trim();

        var meta = typeof(MauiGoogleAuthProvider).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => string.Equals(a.Key, "PhysiquinatorGoogleClientId", StringComparison.Ordinal))
            ?.Value;

        return string.IsNullOrWhiteSpace(meta) ? string.Empty : meta.Trim();
    }

    public async Task<GoogleAuthToken?> SignInAsync(string clientId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);

        var codeVerifier = GenerateCodeVerifier();
        var codeChallenge = ComputeCodeChallenge(codeVerifier);
        var state = GenerateState();

#if ANDROID || IOS
        var redirectUri = MobileRedirectUri;
        var authUrl = BuildAuthorizeUrl(clientId, redirectUri, codeChallenge, state);

        WebAuthenticatorResult result;
        try
        {
            result = await WebAuthenticator.Default.AuthenticateAsync(
                new WebAuthenticatorOptions
                {
                    Url = new Uri(authUrl),
                    CallbackUrl = new Uri(redirectUri),
                    PrefersEphemeralWebBrowserSession = false
                }).ConfigureAwait(false);
        }
        catch (TaskCanceledException)
        {
            return null;
        }

        if (!result.Properties.TryGetValue("state", out var returnedState)
            || !string.Equals(returnedState, state, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("OAuth state mismatch. Please try signing in again.");
        }

        if (!result.Properties.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code))
            return null;

        return await ExchangeCodeForTokenAsync(clientId, code, codeVerifier, redirectUri, cancellationToken).ConfigureAwait(false);
#else
        var port = GetUnusedLoopbackPort();
        var redirectUri = $"http://127.0.0.1:{port}/";
        var authUrl = BuildAuthorizeUrl(clientId, redirectUri, codeChallenge, state);

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        listener.Start();

        await MainThread.InvokeOnMainThreadAsync(() =>
            Browser.Default.OpenAsync(new Uri(authUrl), BrowserLaunchMode.SystemPreferred)).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));

        HttpListenerContext context;
        try
        {
            context = await listener.GetContextAsync().WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        var query = context.Request.QueryString;
        var code = query["code"];
        var returnedState = query["state"];
        var error = query["error"];

        var ok = string.IsNullOrEmpty(error)
            && !string.IsNullOrWhiteSpace(code)
            && string.Equals(returnedState, state, StringComparison.Ordinal);

        await WriteLoopbackResponseAsync(context.Response, ok).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(error))
            throw new InvalidOperationException($"Google sign-in failed: {error}");

        if (!ok || string.IsNullOrWhiteSpace(code))
            return null;

        return await ExchangeCodeForTokenAsync(clientId, code, codeVerifier, redirectUri, cancellationToken).ConfigureAwait(false);
#endif
    }

    public async Task<GoogleAuthToken?> RefreshTokenAsync(
        string clientId,
        string refreshToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(refreshToken))
            return null;

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token",
        });

        using var response = await _httpClient.PostAsync(TokenEndpoint, content, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;

        return await ParseTokenResponseAsync(response, cancellationToken).ConfigureAwait(false);
    }

    public Task SignOutAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    private async Task<GoogleAuthToken> ExchangeCodeForTokenAsync(
        string clientId,
        string code,
        string codeVerifier,
        string redirectUri,
        CancellationToken cancellationToken)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["code"] = code,
            ["code_verifier"] = codeVerifier,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
        });

        using var response = await _httpClient.PostAsync(TokenEndpoint, content, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var errBody = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException($"Google token exchange failed ({(int)response.StatusCode}): {errBody}");
        }

        return await ParseTokenResponseAsync(response, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Google did not return an access token.");
    }

    private static async Task<GoogleAuthToken?> ParseTokenResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var dto = JsonSerializer.Deserialize(json, PhysiquinatorJsonContext.Default.GoogleOAuthTokenResponseDto);
        if (dto is null || string.IsNullOrWhiteSpace(dto.AccessToken))
            return null;

        var expiresIn = dto.ExpiresIn > 0 ? dto.ExpiresIn : 3600;
        return new GoogleAuthToken(
            dto.AccessToken,
            dto.RefreshToken,
            DateTimeOffset.UtcNow.AddSeconds(expiresIn));
    }

    private static string BuildAuthorizeUrl(string clientId, string redirectUri, string codeChallenge, string state)
    {
        var query = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["response_type"] = "code",
            ["scope"] = GoogleDriveAppFolderClient.DriveAppDataScope,
            ["code_challenge"] = codeChallenge,
            ["code_challenge_method"] = "S256",
            ["access_type"] = "offline",
            ["prompt"] = "consent",
            ["state"] = state,
        };

        var qs = string.Join("&", query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return $"{AuthEndpoint}?{qs}";
    }

    private static string GenerateCodeVerifier()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Base64UrlEncode(bytes);
    }

    private static string ComputeCodeChallenge(string verifier)
    {
        var hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        return Base64UrlEncode(hash);
    }

    private static string GenerateState() => Base64UrlEncode(RandomNumberGenerator.GetBytes(16));

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

#if !(ANDROID || IOS)
    private static int GetUnusedLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();
        return port;
    }

    private static async Task WriteLoopbackResponseAsync(HttpListenerResponse response, bool success)
    {
        var html = success
            ? "<!doctype html><html><body style='font-family:system-ui;text-align:center;padding:3rem'><h2>Connected to Physiquinator</h2><p>You can close this tab and return to the app.</p></body></html>"
            : "<!doctype html><html><body style='font-family:system-ui;text-align:center;padding:3rem'><h2>Sign-in canceled</h2><p>You can close this tab and return to Physiquinator.</p></body></html>";

        var bytes = Encoding.UTF8.GetBytes(html);
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.OutputStream.Close();
    }
#endif
}
