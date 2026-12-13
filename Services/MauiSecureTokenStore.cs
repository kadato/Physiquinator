using Physiquinator.Core.Services;
using Physiquinator.Core.Services.Sync;

namespace Physiquinator.Services;

/// <summary>
/// Persists OAuth tokens in MAUI <see cref="SecureStorage"/>, falling back to
/// <see cref="IAppPreferences"/> on unpackaged desktop environments where
/// SecureStorage is unavailable.
/// </summary>
public sealed class MauiSecureTokenStore(IAppPreferences fallbackPreferences) : ISecureTokenStore
{
    public async Task<string?> GetAsync(string key)
    {
        try
        {
            var value = await SecureStorage.Default.GetAsync(key).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(value))
                return value;
        }
        catch
        {
            // Fall back below (e.g. unpackaged portable Windows EXE).
        }

        var fallback = fallbackPreferences.Get(key, string.Empty);
        return string.IsNullOrEmpty(fallback) ? null : fallback;
    }

    public async Task SetAsync(string key, string value)
    {
        try
        {
            await SecureStorage.Default.SetAsync(key, value).ConfigureAwait(false);
            return;
        }
        catch
        {
            // Fall back below.
        }

        fallbackPreferences.Set(key, value);
    }

    public Task RemoveAsync(string key)
    {
        try
        {
            SecureStorage.Default.Remove(key);
        }
        catch
        {
            // Ignore on unpackaged desktop.
        }

        fallbackPreferences.Set(key, string.Empty);
        return Task.CompletedTask;
    }
}
