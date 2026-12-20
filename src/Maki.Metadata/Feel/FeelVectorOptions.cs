namespace Maki.Metadata.Feel;

/// <summary>
/// Paths for the published recommendation-only feel vectors (<c>feel-vectors.db</c>), kept apart
/// from <see cref="Embedding.EmbeddingOptions"/> so tests and tools can point at a separate artifact
/// or leave it absent without moving the search index.
/// </summary>
public sealed record FeelVectorOptions(string DatabasePath, string StagingDirectory)
{
    /// <summary>Durable memory-mapped binary layer installed from compact wire downloads.</summary>
    public string DurablePath => Path.ChangeExtension(DatabasePath, ".mkvec");

    /// <summary>True when either the durable binary layer or legacy SQLite database is present.</summary>
    public bool HasArtifact => File.Exists(DurablePath) || File.Exists(DatabasePath);

    /// <summary>The active layer path on disk (preferring the durable binary layer when at least as new).</summary>
    public string ActivePath => SnapshotFile.PreferDurable(DurablePath, DatabasePath) ? DurablePath : DatabasePath;
}
