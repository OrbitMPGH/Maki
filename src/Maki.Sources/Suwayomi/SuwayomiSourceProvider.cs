namespace Maki.Sources.Suwayomi;

public sealed class SuwayomiSourceProvider(
    SuwayomiSettings settings, SuwayomiClient client, SuwayomiMangaIdCache cache, ILogger<SuwayomiSourceProvider> logger) : ISourceProvider
{
    private volatile IReadOnlyList<ISource> _current = [];
    public IReadOnlyList<ISource> Current => _current;

    public async Task ReloadAsync(CancellationToken ct = default)
    {
        if (await settings.GetAsync(ct) is not { } connection) { _current = []; return; }

        IReadOnlyList<SuwayomiStoredSource> stored;
        try { stored = await settings.StoredAsync(ct); }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Ignoring the stored Suwayomi source list: it is not valid JSON");
            _current = [];
            return;
        }

        var sources = new List<ISource>();
        foreach (var entry in stored.DistinctBy(e => e.Id))
        {
            if (!entry.HasValidId)
            {
                logger.LogWarning("Skipping Suwayomi source {Id} ({Name}): not a source id", entry.Id, entry.Name);
                continue;
            }
            sources.Add(new SuwayomiSource(entry, connection.BaseUri, client, cache));
        }
        _current = sources;
    }
}
