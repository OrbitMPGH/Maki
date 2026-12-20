namespace Maki.Core.Sources;

public interface ISourceProvider {
    IReadOnlyList<ISource> Current { get; }
    Task ReloadAsync(CancellationToken ct = default);
}
