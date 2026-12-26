using Microsoft.Extensions.DependencyInjection;
using Physiquinator.Core.Data;
using Physiquinator.Core.Models;
using Physiquinator.Core.Services;
using Physiquinator.Tests.TestDoubles;
using Xunit;

namespace Physiquinator.Tests.Services;

public class RestAlertSettingsServiceTests
{
    private static (RestAlertSettingsService Settings, InMemoryPreferences Preferences) CreateSettings()
    {
        var preferences = new InMemoryPreferences();
        var userProfileService = new UserProfileService(
            new AppDatabase(":memory:"),
            new WorkoutSessionService(TimeProvider.System),
            preferences,
            new TempDbPathProvider(":memory:"),
            TimeProvider.System);

        var services = new ServiceCollection();
        services.AddSingleton<INotificationService, NoopNotificationService>();
        var provider = services.BuildServiceProvider();

        var settings = new RestAlertSettingsService(preferences, userProfileService, provider);
        return (settings, preferences);
    }

    [Fact]
    public void WakeLockMode_DefaultsToRestOnly()
    {
        var (settings, _) = CreateSettings();
        Assert.Equal(WorkoutWakeLockMode.RestOnly, settings.WakeLockMode);
    }

    [Theory]
    [InlineData(WorkoutWakeLockMode.Always)]
    [InlineData(WorkoutWakeLockMode.Never)]
    [InlineData(WorkoutWakeLockMode.RestOnly)]
    public void WakeLockMode_RoundTripsAndFiresChanged(WorkoutWakeLockMode mode)
    {
        var (settings, _) = CreateSettings();
        var changedFired = 0;
        settings.Changed += () => changedFired++;

        settings.SetWakeLockMode(mode);

        Assert.Equal(mode, settings.WakeLockMode);
        Assert.Equal(1, changedFired);
    }

    [Fact]
    public void WakeLockMode_InvalidPreference_FallsBackToRestOnly()
    {
        var (settings, preferences) = CreateSettings();
        preferences.Set("workout_wake_lock_mode", "InvalidValue");

        Assert.Equal(WorkoutWakeLockMode.RestOnly, settings.WakeLockMode);
    }
}
