using System.Security.Cryptography;
using Azure;
using Azure.Data.Tables;
using Microsoft.AspNetCore.DataProtection;

namespace PoRepoLineTracker.Api.Storage;

/// <summary>
/// One user's weekly-digest settings: a row in the preferences table under its own partition.
///
/// <para><b>Its own row, not columns on <see cref="UserPreferencesEntity"/>.</b> Saving
/// preferences replaces that whole row from what the page sends, and the page never holds the
/// webhook URL (it is a secret, shown masked). Columns there would have been wiped by every
/// extension edit, the way <c>DefaultsVersion</c> would be without its carry-over. Same table,
/// so no new table to provision; <see cref="Partition"/> keeps the sweep's query to these rows.</para>
/// </summary>
public class DigestSettingsEntity : ITableEntity
{
    public const string Partition = "DIGEST";

    public string PartitionKey { get; set; } = Partition;
    public string RowKey { get; set; } = string.Empty; // UserId
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    public bool Enabled { get; set; }

    /// <summary><see cref="DayOfWeek"/> as an int: Table Storage has no enum type.</summary>
    public int Day { get; set; } = (int)DayOfWeek.Monday;

    /// <summary>The webhook URL, encrypted with Data Protection like the GitHub token. Never logged.</summary>
    public string ProtectedWebhookUrl { get; set; } = string.Empty;

    /// <summary>Safe to show: host and the last four characters (<see cref="DigestSettingsStore.Mask"/>).</summary>
    public string MaskedWebhookUrl { get; set; } = string.Empty;

    /// <summary>The last scheduled attempt, delivered or not. The due check reads this.</summary>
    public DateTime? LastAttemptUtc { get; set; }

    /// <summary>The last scheduled delivery that the webhook accepted.</summary>
    public DateTime? LastSentUtc { get; set; }

    public string? LastError { get; set; }

    /// <summary>A method, not a property: the table serializer would try to store a property.</summary>
    public UserId GetUserId() => new(Guid.Parse(RowKey));
}

/// <summary>
/// Reads and writes <see cref="DigestSettingsEntity"/> rows. Concrete, like the other table
/// services' callers would want: one implementation and nothing substitutes it.
/// </summary>
public sealed class DigestSettingsStore
{
    private readonly TableClient _table;
    private readonly IDataProtector _protector;
    private bool _tableInitialized;

    public DigestSettingsStore(TableServiceClient tableServiceClient, IConfiguration configuration, IDataProtectionProvider dataProtection)
    {
        // The preferences table: see the entity remarks for why this is not a table of its own.
        var tableName = configuration[ConfigKeys.AzureTableStorage.UserPreferencesTableName] ?? "PoRepoLineTrackerUserPreferences";
        _table = tableServiceClient.GetTableClient(tableName);
        _protector = dataProtection.CreateProtector("PoRepoLineTracker.DigestWebhookUrl");
    }

    private async Task EnsureTableAsync()
    {
        if (_tableInitialized) return;
        await _table.CreateIfNotExistsAsync();
        _tableInitialized = true;
    }

    public async Task<DigestSettingsEntity?> GetAsync(UserId userId)
    {
        await EnsureTableAsync();
        var row = await _table.GetEntityIfExistsAsync<DigestSettingsEntity>(DigestSettingsEntity.Partition, userId.ToString());
        return row.HasValue ? row.Value : null;
    }

    public async Task SaveAsync(DigestSettingsEntity entity)
    {
        await EnsureTableAsync();
        await _table.UpsertEntityAsync(entity, TableUpdateMode.Replace);
    }

    /// <summary>Every switched-on row, in one partition query: the hourly sweep's whole read.</summary>
    public async Task<List<DigestSettingsEntity>> GetEnabledAsync(CancellationToken cancellationToken)
    {
        await EnsureTableAsync();
        var rows = new List<DigestSettingsEntity>();
        await foreach (var row in _table.QueryAsync<DigestSettingsEntity>(
                           e => e.PartitionKey == DigestSettingsEntity.Partition && e.Enabled, cancellationToken: cancellationToken))
            rows.Add(row);
        return rows;
    }

    /// <summary>
    /// Stamps a scheduled attempt. A merge of just these columns, not a replace of the row the
    /// sweep read before sending: a Settings save in between (a new URL, the switch turned off)
    /// must survive. An empty <c>LastError</c> means success; a merge cannot
    /// write a null, so null would have left the previous week's error in place.
    /// </summary>
    public async Task RecordAttemptAsync(UserId userId, DateTime attemptUtc, string? error)
    {
        await EnsureTableAsync();
        var patch = new TableEntity(DigestSettingsEntity.Partition, userId.ToString())
        {
            [nameof(DigestSettingsEntity.LastAttemptUtc)] = attemptUtc,
            [nameof(DigestSettingsEntity.LastError)] = error ?? string.Empty
        };
        if (error is null) patch[nameof(DigestSettingsEntity.LastSentUtc)] = attemptUtc;
        await _table.UpdateEntityAsync(patch, ETag.All, TableUpdateMode.Merge);
    }

    public void SetWebhookUrl(DigestSettingsEntity entity, string url)
    {
        entity.ProtectedWebhookUrl = _protector.Protect(url);
        entity.MaskedWebhookUrl = Mask(url);
    }

    /// <summary>
    /// The plain URL, or null when none is stored or it can no longer be decrypted (the key ring
    /// was lost with the host's filesystem). The caller reports that as "save the URL again".
    /// </summary>
    public string? ReadWebhookUrl(DigestSettingsEntity entity)
    {
        if (string.IsNullOrEmpty(entity.ProtectedWebhookUrl)) return null;
        try
        {
            return _protector.Unprotect(entity.ProtectedWebhookUrl);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>
    /// "https://hooks.slack.com/…a1b2": enough to recognise which hook it is, not enough to post.
    /// Also the only form of the URL that may appear in a log line.
    /// </summary>
    public static string Mask(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? $"{uri.Scheme}://{uri.Host}/…{(url.Length > 4 ? url[^4..] : string.Empty)}"
            : "…";
}
