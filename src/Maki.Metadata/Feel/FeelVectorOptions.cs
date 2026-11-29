namespace Maki.Metadata.Feel;

/// <summary>
/// Paths for the published recommendation-only feel vectors (<c>feel-vectors.db</c>), kept apart
/// from <see cref="Embedding.EmbeddingOptions"/> so tests and tools can point at a separate artifact
/// or leave it absent without moving the search index.
/// </summary>
public sealed record FeelVectorOptions(string DatabasePath, string StagingDirectory);
