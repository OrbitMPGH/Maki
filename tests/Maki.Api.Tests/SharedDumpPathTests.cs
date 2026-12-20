namespace Maki.Api.Tests;
public class SharedDumpPathTests : IDisposable {
    private readonly TempDir _root = new();
    public void Dispose() => _root.Dispose();
    [Fact] public void Without_a_shared_folder_the_dump_lives_in_the_config_dir() { var config = Combine(_root, "config"); var paths = new AppPaths(config); False(paths.SharesMangaBakaDump); Equal(Combine(config, "mangabaka.db"), paths.MangaBakaDbPath); }
    [Fact] public void A_shared_folder_moves_only_the_dump() {
        var config = Combine(_root, "config");
        var shared = Combine(_root, "simulated");
        var paths = new AppPaths(config, shared);
        True(paths.SharesMangaBakaDump);
        Equal(Combine(shared, "mangabaka.db"), paths.MangaBakaDbPath);
        Equal(Combine(config, "maki.db"), paths.DatabasePath);
        Equal(Combine(config, "embeddings.db"), paths.EmbeddingsDbPath);
        Equal(Combine(config, "ease-table.db"), paths.EaseDbPath);
    }
    [Theory] [InlineData("  ")]
    public void A_blank_shared_folder_is_ignored(string shared) => False(new AppPaths(Combine(_root, "config"), shared).SharesMangaBakaDump);
    [Fact] public void Pointing_the_shared_folder_at_the_config_dir_still_owns_the_dump() { var config = Combine(_root, "config"); var paths = new AppPaths(config, config + Path.DirectorySeparatorChar); False(paths.SharesMangaBakaDump); }
}
