using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace PoRepoLineTracker.Api.Auth;

/// <summary>
/// Resolves the GitHub OAuth app credentials (ClientId / ClientSecret) once across auth setup,
/// the login endpoint, and account grant revocation. In Development, prefers the Dev-only OAuth
/// app (<c>GitHub:Dev:*</c>) so localhost callbacks stay separate from production.
/// </summary>
internal static class GitHubOAuthCredentials
{
    internal static (string? ClientId, string? ClientSecret, bool IsConfigured) Resolve(
        IConfiguration configuration, IHostEnvironment environment)
    {
        var clientId = environment.IsDevelopment()
            ? configuration[ConfigKeys.GitHub.DevClientId] ?? configuration[ConfigKeys.GitHub.ClientId]
            : configuration[ConfigKeys.GitHub.ClientId];
        var clientSecret = environment.IsDevelopment()
            ? configuration[ConfigKeys.GitHub.DevClientSecret] ?? configuration[ConfigKeys.GitHub.ClientSecret]
            : configuration[ConfigKeys.GitHub.ClientSecret];

        return (clientId, clientSecret, !string.IsNullOrEmpty(clientId) && !string.IsNullOrEmpty(clientSecret));
    }
}
