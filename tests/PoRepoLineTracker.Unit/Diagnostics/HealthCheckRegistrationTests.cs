using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using NSubstitute;
using PoRepoLineTracker.Api.Features.Diagnostics;

namespace PoRepoLineTracker.Unit.Diagnostics;

public class HealthCheckRegistrationTests
{
    [Fact]
    public async Task Storage_KeyVault_and_GitHubApi_checks_report_expected_statuses()
    {
        var storageCheck = new AzureTableStorageHealthCheck(
            Substitute.For<Azure.Data.Tables.TableServiceClient>(),
            BuildConfig(("AzureTableStorage:RepositoryTableName", "Test")),
            Substitute.For<ILogger<AzureTableStorageHealthCheck>>());
        var storageResult = await storageCheck.CheckHealthAsync(NewContext("azure-table-storage"));
        storageResult.Status.Should().BeOneOf(HealthStatus.Healthy, HealthStatus.Unhealthy);
        storageResult.Description.Should().NotBeNullOrEmpty();

        var kvLog = Substitute.For<ILogger<KeyVaultHealthCheck>>();
        var configEmpty = BuildConfig();
        var configSet = BuildConfig(("KeyVault:Uri", "https://example-vault.vault.azure.net/"));
        var kvHealthy = new KeyVaultHealthCheck(configSet, kvLog) { Probe = (_, _) => Task.CompletedTask };
        var kvFails = new KeyVaultHealthCheck(configSet, kvLog) { Probe = (_, _) => throw new HttpRequestException("down") };
        var kvUnset = new KeyVaultHealthCheck(configEmpty, kvLog) { Probe = (_, _) => throw new InvalidOperationException("must not be called") };
        (await kvHealthy.CheckHealthAsync(NewContext("key-vault"))).Status.Should().Be(HealthStatus.Healthy);
        (await kvFails.CheckHealthAsync(NewContext("key-vault"))).Status.Should().Be(HealthStatus.Degraded);
        var kvOff = await kvUnset.CheckHealthAsync(NewContext("key-vault"));
        kvOff.Status.Should().Be(HealthStatus.Healthy);
        kvOff.Data.Should().ContainKey("off");

        foreach (var (code, remaining, expected) in new[]
        {
            (HttpStatusCode.OK, "42", HealthStatus.Degraded),
            (HttpStatusCode.Unauthorized, "5000", HealthStatus.Degraded),
            (HttpStatusCode.OK, "4999", HealthStatus.Healthy),
        })
        {
            var factory = Substitute.For<IHttpClientFactory>();
            factory.CreateClient(Arg.Any<string>()).Returns(BuildStubHttp(code, "X-RateLimit-Remaining", remaining));
            var ghCheck = new GitHubApiHealthCheck(factory, Substitute.For<ILogger<GitHubApiHealthCheck>>());
            (await ghCheck.CheckHealthAsync(NewContext("github-api"))).Status.Should().Be(expected);
        }
    }

    [Theory]
    [InlineData("InstrumentationKey=x;IngestionEndpoint=https://westus2-1.in.applicationinsights.azure.com/;LiveEndpoint=https://l/", "https://westus2-1.in.applicationinsights.azure.com/")]
    [InlineData("InstrumentationKey=x", "https://dc.services.visualstudio.com/")]
    [InlineData(null, null)]
    public void Telemetry_check_probes_the_ingestion_endpoint_the_exporter_uses(string? connectionString, string? expected) =>
        TelemetryExportHealthCheck.IngestionEndpoint(connectionString).Should().Be(expected);

    [Fact]
    public async Task GitHubSignIn_check_evaluates_live_responses_and_unconfigured_environments()
    {
        foreach (var (error, expected) in new[]
        {
            ("bad_verification_code", HealthStatus.Healthy),
            ("incorrect_client_credentials", HealthStatus.Unhealthy),
            ("something_else", HealthStatus.Degraded),
        })
        {
            var factory = Substitute.For<IHttpClientFactory>();
            factory.CreateClient(Arg.Any<string>()).Returns(new HttpClient(new JsonStub($"{{\"error\":\"{error}\"}}")));
            var check = new GitHubSignInHealthCheck(factory, Env("Production"), GitHubOptions("id", "secret"),
                Substitute.For<ILogger<GitHubSignInHealthCheck>>());
            (await check.CheckHealthAsync(NewContext("github-sign-in"))).Status.Should().Be(expected);
        }

        foreach (var (environment, off) in new[] { ("Production", false), ("Test", true), ("Development", true) })
        {
            var factory = Substitute.For<IHttpClientFactory>();
            var check = new GitHubSignInHealthCheck(factory, Env(environment), GitHubOptions("", ""),
                Substitute.For<ILogger<GitHubSignInHealthCheck>>());
            var result = await check.CheckHealthAsync(NewContext("github-sign-in"));
            result.Data.ContainsKey("off").Should().Be(off);
            result.Status.Should().Be(off ? HealthStatus.Healthy : HealthStatus.Degraded);
            factory.DidNotReceiveWithAnyArgs().CreateClient(default!);
        }
    }

    private static Microsoft.Extensions.Hosting.IHostEnvironment Env(string name)
    {
        var env = Substitute.For<Microsoft.Extensions.Hosting.IHostEnvironment>();
        env.EnvironmentName.Returns(name);
        return env;
    }

    private static Microsoft.Extensions.Options.IOptionsMonitor<AspNet.Security.OAuth.GitHub.GitHubAuthenticationOptions> GitHubOptions(string id, string secret)
    {
        var monitor = Substitute.For<Microsoft.Extensions.Options.IOptionsMonitor<AspNet.Security.OAuth.GitHub.GitHubAuthenticationOptions>>();
        monitor.Get(Arg.Any<string>()).Returns(new AspNet.Security.OAuth.GitHub.GitHubAuthenticationOptions { ClientId = id, ClientSecret = secret });
        return monitor;
    }

    private sealed class JsonStub(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
    }

    private static HealthCheckContext NewContext(string name) =>
        new() { Registration = new HealthCheckRegistration(name, Substitute.For<IHealthCheck>(), null, null) };

    private static IConfiguration BuildConfig(params (string Key, string Value)[] pairs)
    {
        var dict = pairs.ToDictionary(p => p.Key, p => (string?)p.Value);
        return new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
    }

    private static HttpClient BuildStubHttp(HttpStatusCode status, string headerName, string headerValue) =>
        new(new StubHandler(status, headerName, headerValue)) { BaseAddress = new Uri("https://api.github.com/") };

    private sealed class StubHandler(HttpStatusCode status, string headerName, string headerValue) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(status);
            response.Headers.TryAddWithoutValidation(headerName, headerValue);
            return Task.FromResult(response);
        }
    }
}
