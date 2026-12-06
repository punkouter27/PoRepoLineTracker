using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Hosting;
using NSubstitute;
using PoRepoLineTracker.Api.Middleware;

namespace PoRepoLineTracker.Unit;

public class ProductionAuthEnforcementMiddlewareTests
{
    private bool _nextCalled;

    private ProductionAuthEnforcementMiddleware Build(string environmentName)
    {
        var env = Substitute.For<IWebHostEnvironment>();
        env.EnvironmentName.Returns(environmentName);

        return new ProductionAuthEnforcementMiddleware(
            _ => { _nextCalled = true; return Task.CompletedTask; },
            env,
            Substitute.For<ILogger<ProductionAuthEnforcementMiddleware>>());
    }

    private static DefaultHttpContext Request(string path, string query = "", bool authenticated = false)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(query);

        if (authenticated)
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "someone")], "test"));

        return context;
    }

    private async Task<DefaultHttpContext> InvokeAsync(string environment, string path, string query = "", bool authenticated = false)
    {
        var context = Request(path, query, authenticated);
        await Build(environment).InvokeAsync(context);
        return context;
    }

    [Theory]
    [InlineData("Development", "/insights", false)]
    [InlineData("Test", "/insights", false)]
    [InlineData("Production", "/login", false)]
    [InlineData("Production", "/health", false)]
    [InlineData("Production", "/auth/login", false)]
    [InlineData("Production", "/badge/7f8c1c1e-0000-0000-0000-000000000001/lines.svg", false)]
    [InlineData("Production", "/share/7f8c1c1e-0000-0000-0000-000000000001", false)]
    [InlineData("Production", "/api/repositories", false)]
    [InlineData("Production", "/hubs/analysis", false)]
    [InlineData("Production", "/insights", true)]
    public async Task PassesThrough(string environment, string path, bool authenticated)
    {
        var context = await InvokeAsync(environment, path, authenticated: authenticated);

        _nextCalled.Should().BeTrue();
        context.Response.StatusCode.Should().NotBe(StatusCodes.Status302Found);
    }

    [Fact]
    public async Task Production_UnauthenticatedPagesAndPrefixLookAlikes_RedirectToLoginWithRelativeReturnUrl()
    {
        var context = await InvokeAsync("Production", "/repositories/2025", "?tab=languages");
        context.Response.StatusCode.Should().Be(StatusCodes.Status302Found);
        var location = context.Response.Headers.Location.ToString();
        location.Should().StartWith("/login?returnUrl=").And.NotContain("github.com");
        var returnUrl = Uri.UnescapeDataString(location.Split("returnUrl=")[1]);
        Uri.IsWellFormedUriString(returnUrl, UriKind.Absolute).Should().BeFalse();
        returnUrl.Should().StartWith("/repositories/2025?tab=languages");
        _nextCalled.Should().BeFalse();

        (await InvokeAsync("Production", "/loginfoo")).Response.StatusCode.Should().Be(StatusCodes.Status302Found);
        (await InvokeAsync("Production", "/healthcheck-public")).Response.StatusCode.Should().Be(StatusCodes.Status302Found);
    }
}
