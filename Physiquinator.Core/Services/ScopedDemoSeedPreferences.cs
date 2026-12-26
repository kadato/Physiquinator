namespace Physiquinator.Core.Services;

public sealed class ScopedDemoSeedPreferences(IAppPreferences preferences) : IDemoSeedPreferences
{
    private Guid ActiveProfileId => PhysiquinatorServiceCollectionExtensions.GetActiveProfileId(preferences);

    private string GetScopedKey(string key) => ProfilePreferenceKeys.For(key, ActiveProfileId);

    public bool Get(string key, bool defaultValue) => preferences.Get(GetScopedKey(key), defaultValue);

    public void Set(string key, bool value) => preferences.Set(GetScopedKey(key), value);

    public bool IsDefaultProfile => ActiveProfileId == UserProfileService.DemoProfileId;
}
