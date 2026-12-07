using FluentAssertions;
using Microsoft.Playwright;

namespace PoRepoLineTracker.E2EUI;

/// <summary>
/// System-aware light/dark theming, asserted from the rendered result: both schemes must
/// paint, and they must paint differently. (The data-theme boot attribute and the dark chart
/// surface are covered in <see cref="ChartAndShellUiTests"/> against the signed-in pages.)
/// </summary>
[Collection(E2EUiCollection.Name)]
public sealed class ThemeAndAssetsUiTests
{
    private readonly E2EUiFixture _fixture;

    public ThemeAndAssetsUiTests(E2EUiFixture fixture) => _fixture = fixture;

    private static Task<string> BodyBackgroundAsync(IPage page) => page.EvaluateAsync<string>(
        "() => getComputedStyle(document.documentElement).backgroundColor");

    [SkippableFact]
    public async Task Theme_RendersBothSchemes_AndRespondsToTheSystemPreference()
    {
        // The app must follow the OS preference, not pick one and ignore it.
        var light = await _fixture.OpenAsync(E2EUiFixture.Desktop, "/login", ColorScheme.Light);
        await using var _ = light.Context;
        await using var lightGuard = PlaywrightErrorGuard.Watch(light);
        await light.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions { Timeout = 20000 });
        var lightBackground = await BodyBackgroundAsync(light);
        lightBackground.Should().NotBeNullOrWhiteSpace();

        var dark = await _fixture.OpenAsync(E2EUiFixture.Desktop, "/login", ColorScheme.Dark);
        await using var __ = dark.Context;
        await using var darkGuard = PlaywrightErrorGuard.Watch(dark);
        await dark.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions { Timeout = 20000 });
        var darkBackground = await BodyBackgroundAsync(dark);
        darkBackground.Should().NotBeNullOrWhiteSpace();

        darkBackground.Should().NotBe(lightBackground,
            "a system-aware theme must render differently under a dark preference");
    }
}
