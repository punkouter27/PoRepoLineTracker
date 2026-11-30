using PoRepoLineTracker.Shared.Domain;

namespace PoRepoLineTracker.Shared.Models.Dtos;

/// <summary>One of the caller's other repositories, ranked by how alike its text is to the one being viewed.</summary>
public sealed class SimilarRepositoryDto
{
    public RepositoryId Id { get; set; }
    public string Owner { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;

    /// <summary>Cosine similarity of the two TF-IDF vectors, 0-100.</summary>
    public double Percent { get; set; }
}
