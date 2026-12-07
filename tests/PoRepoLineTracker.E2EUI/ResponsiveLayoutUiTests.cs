using FluentAssertions;
using Microsoft.Playwright;

namespace PoRepoLineTracker.E2EUI;

/// <summary>
/// Verifies responsive layout invariants: viewport meta on desktop, and zero horizontal overflow
/// plus 24x24 minimum tap targets on a 390px phone viewport on the signed-in /repositories shell.
/// </summary>
[Collection(E2EUiCollection.Name)]
public sealed class ResponsiveLayoutUiTests
{
    private readonly E2EUiFixture _fixture;

    public ResponsiveLayoutUiTests(E2EUiFixture fixture) => _fixture = fixture;

    [SkippableFact]
    public async Task ShellRenders()
    {
        var page = await _fixture.OpenAsync(E2EUiFixture.Desktop, "/login");
        await using var _ = page.Context;
        await using var guard = PlaywrightErrorGuard.Watch(page);

        await page.WaitForSelectorAsync("button, a", new PageWaitForSelectorOptions { Timeout = 20000 });
        (await page.InnerTextAsync("body")).Should().NotBeNullOrWhiteSpace();

        var viewportMeta = await page.GetAttributeAsync("meta[name=viewport]", "content");
        viewportMeta.Should().NotBeNullOrWhiteSpace("without it mobile browsers render at desktop width");
    }

    [SkippableFact]
    public async Task NoHorizontalScroll()
    {
        var page = await _fixture.OpenAuthenticatedAsync(E2EUiFixture.Mobile, "/repositories");
        await using var _ = page.Context;
        await using var guard = PlaywrightErrorGuard.Watch(page);

        await page.WaitForSelectorAsync("button, a", new PageWaitForSelectorOptions { Timeout = 25000 });
        await page.WaitForTimeoutAsync(2500);

        var overflow = await page.EvaluateAsync<int>(
            "() => document.documentElement.scrollWidth - document.documentElement.clientWidth");

        overflow.Should().BeLessThanOrEqualTo(1,
            "repositories must fit mobile viewport — wide data grids contain their own scrolling via .u-scroll-x");
    }

    [SkippableFact]
    public async Task Mobile_TapTargetsAreLargeEnough()
    {
        var page = await _fixture.OpenAuthenticatedAsync(E2EUiFixture.Mobile, "/repositories");
        await using var _ = page.Context;
        await using var guard = PlaywrightErrorGuard.Watch(page);

        await page.WaitForSelectorAsync("button, a", new PageWaitForSelectorOptions { Timeout = 25000 });
        await page.WaitForTimeoutAsync(2500);

        // "Visible" has to include visibility. On a phone the collapsed drawer is 0px wide and
        // visibility:hidden, but its links still have a layout box (their own padding) and a
        // non-null offsetParent, so they were measured as ~21px controls nobody can see or tap.
        var undersized = await page.EvaluateAsync<string[]>(@"() =>
            [...document.querySelectorAll('button, a, [role=button]')]
                .filter(el => el.offsetParent !== null && getComputedStyle(el).visibility !== 'hidden')
                .filter(el => { const r = el.getBoundingClientRect();
                    return r.width > 0 && r.height > 0 && (r.width < 24 || r.height < 24); })
                .map(el => (el.className || el.tagName) + ' :: ' + (el.textContent || '').trim().slice(0, 20))");

        undersized.Should().BeEmpty("every visible control on /repositories must meet the 24x24 minimum target size");
    }
}
