using Physiquinator.Core.Serialization;
using Physiquinator.Core.Services;
using System.Text.Json;

namespace Physiquinator.Services;

/// <summary>
/// Production <see cref="IAppPreferences"/> implementation backed by MAUI
/// <c>Preferences</c>. In screenshot mode (env var
/// <c>PHYSIQUINATOR_SCREENSHOT_MODE</c>) persists to a JSON file instead so
/// automated UI captures get a clean, isolated preference store.
/// </summary>
public sealed class AppPreferences : IAppPreferences
{
    private readonly bool _isScreenshotMode = AppEnvironment.IsScreenshotMode;
    private readonly Dictionary<string, string> _inMemoryPrefs = [];
    private readonly string? _filePath;

    public AppPreferences()
    {
        var customDbDir = AppEnvironment.DatabaseDirectoryOverride;
        if (!_isScreenshotMode || string.IsNullOrEmpty(customDbDir))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(customDbDir);
            _filePath = Path.Combine(customDbDir, "screenshot_preferences.json");
            if (File.Exists(_filePath))
            {
                var json = File.ReadAllText(_filePath);
                _inMemoryPrefs = JsonSerializer.Deserialize(json, PhysiquinatorJsonContext.Default.DictionaryStringString) ?? [];
            }
        }
        catch
        {
            // Fallback to empty if file operations fail
        }
    }

    private void Save()
    {
        if (_filePath != null)
        {
            try
            {
                var json = JsonSerializer.Serialize(_inMemoryPrefs, PhysiquinatorJsonContext.Default.DictionaryStringString);
                File.WriteAllText(_filePath, json);
            }
            catch
            {
                // Ignore
            }
        }
    }

    public string Get(string key, string defaultValue)
    {
        if (_isScreenshotMode)
        {
            return _inMemoryPrefs.TryGetValue(key, out var val) ? val : defaultValue;
        }
#if ANDROID
        try
        {
            return Microsoft.Maui.Storage.Preferences.Default.Get(key, defaultValue);
        }
        catch (Java.Lang.ClassCastException)
        {
            return Microsoft.Maui.Storage.Preferences.Default.Get(key, false) ? "true" : "false";
        }
#else
        return Microsoft.Maui.Storage.Preferences.Default.Get(key, defaultValue);
#endif
    }

    public bool Get(string key, bool defaultValue)
    {
        if (_isScreenshotMode)
        {
            if (key.StartsWith(PreferenceKeys.ShowFirstTimeSeedModal, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return _inMemoryPrefs.TryGetValue(key, out var val) && bool.TryParse(val, out var b) ? b : defaultValue;
        }
#if ANDROID
        try
        {
            return Microsoft.Maui.Storage.Preferences.Default.Get(key, defaultValue);
        }
        catch (Java.Lang.ClassCastException)
        {
            var raw = Microsoft.Maui.Storage.Preferences.Default.Get(key, string.Empty);
            return bool.TryParse(raw, out var parsed) ? parsed : defaultValue;
        }
#else
        return Microsoft.Maui.Storage.Preferences.Default.Get(key, defaultValue);
#endif
    }

    public void Set(string key, string value)
    {
        if (_isScreenshotMode)
        {
            _inMemoryPrefs[key] = value;
            Save();
            return;
        }
        Microsoft.Maui.Storage.Preferences.Default.Set(key, value);
    }

    public void Set(string key, bool value)
    {
        if (_isScreenshotMode)
        {
            _inMemoryPrefs[key] = value.ToString();
            Save();
            return;
        }
        Microsoft.Maui.Storage.Preferences.Default.Set(key, value);
    }
}
