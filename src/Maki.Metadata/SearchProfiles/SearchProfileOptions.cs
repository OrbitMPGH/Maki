namespace Maki.Metadata.SearchProfiles;

/// <summary>
/// Paths for the published descriptive-search profile database (<c>search-profiles.db</c>), kept
/// separate from <see cref="Embedding.EmbeddingOptions"/> so tests and tools can point at a
/// standalone artifact or leave it absent without invalidating the main vector index.
/// </summary>
public sealed record SearchProfileOptions(string DatabasePath, string StagingDirectory);
