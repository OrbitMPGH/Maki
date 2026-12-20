namespace Maki.Core.Sources;

// Dynamic sources merged by SourceRegistry. Current must build from persisted state, never live network calls.
public interface ISourceProvider {
    IReadOnlyList<ISource> Current { get; }
    Task ReloadAsync(CancellationToken ct = default);
}
