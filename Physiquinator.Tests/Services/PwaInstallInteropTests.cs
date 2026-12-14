using Microsoft.JSInterop;
using Physiquinator.UI.Services;
using Xunit;

namespace Physiquinator.Tests.Services;

/// <summary>
/// Checks the mapping in PwaInstallInterop. pwaInstall.js reports plain
/// state strings. An unrecognized state string returns Unavailable. An
/// unrecognized outcome string returns Error. The tests also pin each JS
/// identifier so the C# side and pwaInstall.js cannot drift apart.
/// </summary>
public class PwaInstallInteropTests
{
    private sealed class FakeJSRuntime(Func<string, string?> responder) : IJSRuntime
    {
        public List<string> Calls { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            Calls.Add(identifier);
            var value = responder(identifier);
            return new(value is null ? default(TValue)! : (TValue)(object)value);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add(identifier);
            var value = responder(identifier);
            return new(value is null ? default(TValue)! : (TValue)(object)value);
        }
    }

    [Theory]
    [InlineData("available", PwaInstallState.Available)]
    [InlineData("installed", PwaInstallState.Installed)]
    [InlineData("manual", PwaInstallState.Manual)]
    [InlineData("unavailable", PwaInstallState.Unavailable)]
    [InlineData(null, PwaInstallState.Unavailable)]
    [InlineData("", PwaInstallState.Unavailable)]
    [InlineData("surprise", PwaInstallState.Unavailable)]
    public void ParseState_maps_js_states_and_defaults_to_unavailable(string? value, PwaInstallState expected) =>
        Assert.Equal(expected, PwaInstallInterop.ParseState(value));

    [Theory]
    [InlineData("installed", PwaInstallOutcome.Installed)]
    [InlineData("dismissed", PwaInstallOutcome.Dismissed)]
    [InlineData("unavailable", PwaInstallOutcome.Unavailable)]
    [InlineData("error", PwaInstallOutcome.Error)]
    [InlineData(null, PwaInstallOutcome.Error)]
    [InlineData("accepted", PwaInstallOutcome.Error)]
    public void ParseOutcome_maps_js_outcomes_and_defaults_to_error(string? value, PwaInstallOutcome expected) =>
        Assert.Equal(expected, PwaInstallInterop.ParseOutcome(value));

    [Fact]
    public async Task GetStateAsync_reads_physiquinatorPwa_getState()
    {
        var runtime = new FakeJSRuntime(_ => "available");
        var interop = new PwaInstallInterop(runtime);

        var state = await interop.GetStateAsync();

        Assert.Equal(PwaInstallState.Available, state);
        Assert.Equal(["physiquinatorPwa.getState"], runtime.Calls);
    }

    [Fact]
    public async Task InstallAsync_reads_physiquinatorPwa_install()
    {
        var runtime = new FakeJSRuntime(_ => "dismissed");
        var interop = new PwaInstallInterop(runtime);

        var outcome = await interop.InstallAsync();

        Assert.Equal(PwaInstallOutcome.Dismissed, outcome);
        Assert.Equal(["physiquinatorPwa.install"], runtime.Calls);
    }

    [Fact]
    public async Task Watch_and_Unwatch_use_the_js_watch_handlers()
    {
        var runtime = new FakeJSRuntime(_ => null);
        var interop = new PwaInstallInterop(runtime);
        var dotNetRef = DotNetObjectReference.Create(new object());

        await interop.WatchAsync(dotNetRef);
        await interop.UnwatchAsync(dotNetRef);

        Assert.Equal(["physiquinatorPwa.watch", "physiquinatorPwa.unwatch"], runtime.Calls);
        dotNetRef.Dispose();
    }
}
