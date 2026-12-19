namespace Maki.Core.Sources;

// Thread-safe snapshot registry merging static ISource registrations with dynamic ISourceProviders.
public class SourceRegistry
{
    private readonly IReadOnlyList<ISource> _static;
    private readonly IReadOnlyList<ISourceProvider> _providers;
    private readonly SemaphoreSlim _reloadGate = new(1, 1);
    private Dictionary<string, ISource> _byName;

    public SourceRegistry(IEnumerable<ISource> sources) : this(sources, []) { }

    public SourceRegistry(IEnumerable<ISource> sources, IEnumerable<ISourceProvider> providers)
    {
        _static = [.. sources];
        _providers = [.. providers];
        _byName = Build();
    }

    public IReadOnlyCollection<ISource> All => Volatile.Read(ref _byName).Values;
    public ISource? Find(string name) => Volatile.Read(ref _byName).GetValueOrDefault(name);
    public ISource GetRequired(string name) => Find(name) ?? throw new InvalidOperationException($"Unknown source: {name}");

    public async Task ReloadAsync(CancellationToken ct = default)
    {
        await _reloadGate.WaitAsync(ct);
        try
        {
            foreach (var provider in _providers) await provider.ReloadAsync(ct);
            Volatile.Write(ref _byName, Build());
        }
        finally
        {
            _reloadGate.Release();
        }
    }

    // Registered sources first (preserving registration order); provider sources never override built-ins.
    private Dictionary<string, ISource> Build()
    {
        var byName = _static.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var source in _providers.SelectMany(p => p.Current)) byName.TryAdd(source.Name, source);
        return byName;
    }
}
