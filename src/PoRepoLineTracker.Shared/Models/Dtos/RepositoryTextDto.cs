using PoRepoLineTracker.Shared.Domain;

namespace PoRepoLineTracker.Shared.Models.Dtos;

/// <summary>
/// The text one tracked repository is embedded from for "Similar repositories": name, GitHub
/// description, the start of the README and the top file extensions, composed by
/// <see cref="RepositorySimilarity.BuildText"/>.
/// </summary>
public sealed class RepositoryTextDto
{
    public RepositoryId Id { get; set; }
    public string Owner { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}
