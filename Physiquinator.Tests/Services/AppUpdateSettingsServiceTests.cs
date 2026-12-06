using Physiquinator.Core.Services;
using Xunit;

namespace Physiquinator.Tests.Services;

public class AppUpdateSettingsServiceTests
{
    [Fact]
    public void AutoCheckEnabled_DefaultsToTrue()
    {
        var prefs = new FakeAppPreferences();
        var sut = new AppUpdateSettingsService(prefs);

        Assert.True(sut.AutoCheckEnabled);
    }

    [Fact]
    public void SetAutoCheckEnabled_UpdatesPreferenceValue()
    {
        var prefs = new FakeAppPreferences();
        var sut = new AppUpdateSettingsService(prefs);

        sut.SetAutoCheckEnabled(false);
        Assert.False(sut.AutoCheckEnabled);

        sut.SetAutoCheckEnabled(true);
        Assert.True(sut.AutoCheckEnabled);
    }

    [Fact]
    public void IsAutoCheckDue_TrueWhenNoCheckWasRecorded()
    {
        var sut = new AppUpdateSettingsService(new FakeAppPreferences());

        Assert.Null(sut.LastCheckUtc);
        Assert.True(sut.IsAutoCheckDue);
    }

    [Fact]
    public void IsAutoCheckDue_FalseInsideInterval_TrueAfterIt()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        var sut = new AppUpdateSettingsService(new FakeAppPreferences(), clock);

        sut.RecordCheck();

        clock.Now = clock.Now.AddHours(23);
        Assert.False(sut.IsAutoCheckDue);

        clock.Now = clock.Now.AddHours(1);
        Assert.True(sut.IsAutoCheckDue);
    }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeAppPreferences : IAppPreferences
    {
        private readonly Dictionary<string, object> _store = [];

        public string Get(string key, string defaultValue)
        {
            if (_store.TryGetValue(key, out var val) && val is string strVal)
            {
                return strVal;
            }
            return defaultValue;
        }

        public bool Get(string key, bool defaultValue)
        {
            if (_store.TryGetValue(key, out var val) && val is bool boolVal)
            {
                return boolVal;
            }
            return defaultValue;
        }

        public void Set(string key, string value) => _store[key] = value;

        public void Set(string key, bool value) => _store[key] = value;
    }
}
