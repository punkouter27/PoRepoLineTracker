using Azure;
using Azure.Data.Tables;
using System.Text.Json;

namespace PoRepoLineTracker.Api.Storage;

public class CommitLineCountEntity : ITableEntity
{
    public string PartitionKey { get; set; } = default!; // RepositoryId (as string)
    public string RowKey { get; set; } = default!;       // CommitSha
    public DateTimeOffset? Timestamp { get; set; }
    public ETag ETag { get; set; }

    public Guid Id { get; set; }
    public Guid RepositoryId { get; set; }
    public string CommitSha { get; set; } = string.Empty;
    public DateTime CommitDate { get; set; }
    public int TotalLines { get; set; }
    public int LinesAdded { get; set; }
    public int LinesRemoved { get; set; }
    public string LinesByFileTypeJson { get; set; } = string.Empty; // Stored as JSON string

    // The code/comment/blank split (TotalLines above is the code count). Nullable because rows
    // written before the split lack these columns; Table Storage is schemaless, so they read back
    // as null and the API reports "no split" until a full re-analysis rewrites the row.
    public int? CommentLines { get; set; }
    public int? BlankLines { get; set; }
    public string? CommentLinesByFileTypeJson { get; set; }
    public string? BlankLinesByFileTypeJson { get; set; }

    // Author information
    public string AuthorName { get; set; } = string.Empty;
    public string AuthorEmail { get; set; } = string.Empty;

    // A TagsJson column used to live here, holding CommitTagger's per-commit classification.
    // Azure Table Storage is schemaless, so rows written before its removal keep the property and
    // it is simply ignored on read — no migration, no backfill.

    public CommitLineCount ToDomainModel()
    {
        return new CommitLineCount
        {
            Id = Id,
            RepositoryId = new RepositoryId(RepositoryId),
            CommitSha = CommitSha,
            CommitDate = CommitDate,
            TotalLines = TotalLines,
            LinesAdded = LinesAdded,
            LinesRemoved = LinesRemoved,
            LinesByFileType = ReadMap(LinesByFileTypeJson) ?? new Dictionary<string, int>(),
            CommentLines = CommentLines,
            BlankLines = BlankLines,
            CommentLinesByFileType = ReadMap(CommentLinesByFileTypeJson),
            BlankLinesByFileType = ReadMap(BlankLinesByFileTypeJson),
            AuthorName = AuthorName,
            AuthorEmail = AuthorEmail
        };
    }

    public static CommitLineCountEntity FromDomainModel(CommitLineCount model)
    {
        return new CommitLineCountEntity
        {
            PartitionKey = model.RepositoryId.ToString(),
            RowKey = model.CommitSha,
            Id = model.Id,
            RepositoryId = model.RepositoryId.Value,
            CommitSha = model.CommitSha,
            CommitDate = model.CommitDate.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(model.CommitDate, DateTimeKind.Utc)
                : model.CommitDate.ToUniversalTime(),
            TotalLines = model.TotalLines,
            LinesAdded = model.LinesAdded,
            LinesRemoved = model.LinesRemoved,
            LinesByFileTypeJson = WriteMap(model.LinesByFileType)!,
            CommentLines = model.CommentLines,
            BlankLines = model.BlankLines,
            CommentLinesByFileTypeJson = WriteMap(model.CommentLinesByFileType),
            BlankLinesByFileTypeJson = WriteMap(model.BlankLinesByFileType),
            AuthorName = model.AuthorName,
            AuthorEmail = model.AuthorEmail
        };
    }

    private static Dictionary<string, int>? ReadMap(string? json) =>
        string.IsNullOrEmpty(json)
            ? null
            : JsonSerializer.Deserialize(json, AppJsonSerializerContext.Default.DictionaryStringInt32);

    private static string? WriteMap(Dictionary<string, int>? map) =>
        map is null ? null : JsonSerializer.Serialize(map, AppJsonSerializerContext.Default.DictionaryStringInt32);
}
