using Physiquinator.Core.Services;
using Physiquinator.Tests.TestDoubles;
using Xunit;

namespace Physiquinator.Tests.Services;

public class AppUpdateSettingsServiceTests
{
    [Fact]
    public void AutoCheckEnabled_DefaultsToTrue()
    {
        var prefs = new InMemoryPreferences();
        var sut = new AppUpdateSettingsService(prefs);

        Assert.True(sut.AutoCheckEnabled);
    }

    [Fact]
    public void SetAutoCheckEnabled_UpdatesPreferenceValue()
    {
        var prefs = new InMemoryPreferences();
        var sut = new AppUpdateSettingsService(prefs);

        sut.SetAutoCheckEnabled(false);
        Assert.False(sut.AutoCheckEnabled);

        sut.SetAutoCheckEnabled(true);
        Assert.True(sut.AutoCheckEnabled);
    }

    [Fact]
    public void IsAutoCheckDue_TrueWhenNoCheckWasRecorded()
    {
        var sut = new AppUpdateSettingsService(new InMemoryPreferences());

        Assert.Null(sut.LastCheckUtc);
        Assert.True(sut.IsAutoCheckDue);
    }

    [Fact]
    public void IsAutoCheckDue_FalseInsideInterval_TrueAfterIt()
    {
        var clock = new ManualTimeProvider();
        clock.SetUtcNow(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var sut = new AppUpdateSettingsService(new InMemoryPreferences(), clock);

        sut.RecordCheck();

        clock.Advance(TimeSpan.FromHours(23));
        Assert.False(sut.IsAutoCheckDue);

        clock.Advance(TimeSpan.FromHours(1));
        Assert.True(sut.IsAutoCheckDue);
    }
}
