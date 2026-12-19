namespace Maki.Metadata.MangaBaka;

public record MangaBakaDumpOptions(
    string DatabasePath, string StagingDirectory, bool Shared = false, string? SnapshotDirectory = null);
