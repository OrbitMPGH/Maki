namespace Maki.Metadata.Taste;

/// <summary>
/// Where the behavioural-vector artifact lives. Mirrors <c>RecoGraphOptions</c> and
/// <c>CoReadOptions</c>: an absent file is the normal state of an install, not an error.
/// </summary>
public sealed record TasteVectorOptions(string DatabasePath, string StagingDirectory)
{
    /// <summary>Durable memory-mapped binary layer installed from compact wire downloads.</summary>
    public string DurablePath => Path.ChangeExtension(DatabasePath, ".mkvec");

    /// <summary>True when either the durable binary layer or legacy SQLite database is present.</summary>
    public bool HasArtifact => File.Exists(DurablePath) || File.Exists(DatabasePath);

    /// <summary>The active layer path on disk (preferring the durable binary layer when at least as new).</summary>
    public string ActivePath => SnapshotFile.PreferDurable(DurablePath, DatabasePath) ? DurablePath : DatabasePath;
}
