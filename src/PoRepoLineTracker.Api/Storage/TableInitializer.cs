using System.Collections.Concurrent;
using Azure.Data.Tables;

namespace PoRepoLineTracker.Api.Storage;

/// <summary>
/// Calls <see cref="TableClient.CreateIfNotExistsAsync"/> once per (account URI, table name)
/// per process instead of repeating a 409 round-trip on every scoped request.
/// </summary>
internal static class TableInitializer
{
    private static readonly ConcurrentDictionary<string, Lazy<Task>> Initialized = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task EnsureCreatedAsync(TableClient table)
    {
        // Unit-test doubles can leave Uri null; bypass the process cache so tests stay isolated.
        if (table.Uri is null)
        {
            await table.CreateIfNotExistsAsync();
            return;
        }

        var key = table.Uri.AbsoluteUri;
        var entry = Initialized.GetOrAdd(key, _ => new Lazy<Task>(
            () => table.CreateIfNotExistsAsync(),
            LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            await entry.Value;
        }
        catch
        {
            // Evict a failed creation so a transient outage recovers on the next request.
            Initialized.TryRemove(new KeyValuePair<string, Lazy<Task>>(key, entry));
            throw;
        }
    }
}
