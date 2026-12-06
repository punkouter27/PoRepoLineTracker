using Azure.Data.Tables;
using Azure.Identity;
using PoRepoLineTracker.Api.Extensions;

namespace PoRepoLineTracker.Integration;

/// <summary>
/// Resolves an optional real Azure Table Storage client for live integration tests.
/// Local storage emulators are never used; when no live test storage endpoint is configured,
/// integration tests run cleanly against in-memory substitutes.
/// </summary>
public static class TableStorageTestState
{
    public const string ServiceUrlEnvVar = "TEST_AZURE_TABLE_STORAGE_SERVICE_URL";
    public const string ConnectionStringEnvVar = "TEST_AZURE_TABLE_STORAGE_CONNECTION_STRING";

    public static TableServiceClient? CreateClientOrNull()
    {
        var serviceUrl = Environment.GetEnvironmentVariable(ServiceUrlEnvVar);
        if (!string.IsNullOrWhiteSpace(serviceUrl))
        {
            if (InfrastructureServiceExtensions.IsEmulatorStorageSetting(serviceUrl))
                throw new InvalidOperationException("Local storage emulators are not supported in tests.");
            return new TableServiceClient(new Uri(serviceUrl), new DefaultAzureCredential());
        }

        var connStr = Environment.GetEnvironmentVariable(ConnectionStringEnvVar);
        if (!string.IsNullOrWhiteSpace(connStr))
        {
            if (InfrastructureServiceExtensions.IsEmulatorStorageSetting(connStr))
                throw new InvalidOperationException("Local storage emulators are not supported in tests.");
            return new TableServiceClient(connStr);
        }

        return null;
    }
}
