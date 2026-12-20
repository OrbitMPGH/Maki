namespace Maki.Core.Tests;
public class SourceRegistryTests {
    private sealed class StubSource(string name, string displayName = "Stub") : ISource {
        public string Name { get; } = name;
        public string DisplayName { get; } = displayName;
        public string BaseUrl => "https://stub.test";
        public SourceCapabilities Capabilities => SourceCapabilities.None;
        public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SourceSeriesDetail> GetSeriesAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string id, string? languageFilter = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) => throw new NotSupportedException();
    }
    private sealed class StubProvider : ISourceProvider {
        public IReadOnlyList<ISource> Next { get; set; } = [];
        public IReadOnlyList<ISource> Current { get; private set; } = [];
        public int Reloads;
        public Task ReloadAsync(CancellationToken ct = default) { Reloads++; Current = Next; return CompletedTask; }
    }
    [Fact] public async Task Provider_sources_appear_and_vanish_on_reload() {
        var provider = new StubProvider { Next = [new StubSource("suwayomi-1")] };
        var registry = new SourceRegistry([new StubSource("mangadex")], [provider]);
        Null(registry.Find("suwayomi-1"));
        await registry.ReloadAsync();
        NotNull(registry.Find("SUWAYOMI-1"));
        Equal(["mangadex", "suwayomi-1"], registry.All.Select(s => s.Name));
        provider.Next = [];
        await registry.ReloadAsync();
        Null(registry.Find("suwayomi-1"));
        Equal(["mangadex"], registry.All.Select(s => s.Name));
        Equal(2, provider.Reloads);
    }
    [Fact] public async Task A_registered_source_keeps_its_name_against_a_provider() {
        var provider = new StubProvider { Next = [new StubSource("mangadex", "Impostor"), new StubSource("suwayomi-1")] };
        var registry = new SourceRegistry([new StubSource("mangadex", "MangaDex")], [provider]);
        await registry.ReloadAsync();
        Equal("MangaDex", registry.GetRequired("mangadex").DisplayName);
        Equal(["mangadex", "suwayomi-1"], registry.All.Select(s => s.Name));
    }
    [Fact] public async Task A_snapshot_taken_before_a_reload_is_not_changed_by_it() {
        var provider = new StubProvider { Next = [new StubSource("suwayomi-1")] };
        var registry = new SourceRegistry([new StubSource("mangadex")], [provider]);
        await registry.ReloadAsync();
        var before = registry.All;
        provider.Next = [];
        await registry.ReloadAsync();
        Equal(["mangadex", "suwayomi-1"], before.Select(s => s.Name));
    }
}
