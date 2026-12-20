using Maki.Api.Jobs; using Maki.Sources.Common;
namespace Maki.Api.Tests;
public class IdleUnloadJobTests {
    public static TheoryData<string, Func<string?, int>> Resolvers => new() {
        { "artifact", ArtifactIdleUnloadJob.Resolve },
        { "embedder", EmbedderIdleUnloadJob.Resolve },
        { "vector", ArtifactIdleUnloadJob.ResolveVector },
        { "core", ArtifactIdleUnloadJob.ResolveCore },
        { "browser", BrowserIdleShutdownJob.Resolve },
        { "ef-query-cache", Maki.Data.EfQueryCache.ResolveMinutes },
    };
    [Theory] [MemberData(nameof(Resolvers))]
    public void Unusable_values_fall_back_to_a_default_that_still_unloads(string job, Func<string?, int> resolve) {
        var fallback = resolve(null); Assert.True(fallback > 0, job);
        foreach (var value in new[] { "", "   ", "not-a-number", "-1", "-5", "1.5" }) { Assert.Equal(fallback, resolve(value)); }
    }
    [Theory] [MemberData(nameof(Resolvers))]
    public void A_valid_value_is_used_as_given(string _, Func<string?, int> resolve) { Assert.Equal(1, resolve("1")); Assert.Equal(45, resolve("45")); Assert.Equal(45, resolve(" 45 ")); }
    [Fact] public void The_windows_default_to_one_minute() { Assert.Equal(1, ArtifactIdleUnloadJob.Resolve(null)); Assert.Equal(1, ArtifactIdleUnloadJob.ResolveVector(null)); Assert.Equal(1, EmbedderIdleUnloadJob.Resolve(null)); }
    private sealed class FakeBrowser(string name, bool throws) : IIdleBrowser {
        public string BrowserName => name;
        public bool IsRunning => true;
        public TimeSpan? AskedFor { get; private set; }
        public Task<bool> ReleaseIfIdleAsync(TimeSpan idleFor) { AskedFor = idleFor; return throws ? Task.FromException<bool>(new InvalidOperationException("driver is wedged")) : Task.FromResult(true); }
    }
    [Fact] public async Task BrowserIdleShutdown_AsksEveryBrowserEvenAfterOneThrows() {
        var wedged = new FakeBrowser("Wedged", throws: true); var healthy = new FakeBrowser("Healthy", throws: false); var previous = Environment.GetEnvironmentVariable(BrowserIdleShutdownJob.IdleMinutesVariable);
        Environment.SetEnvironmentVariable(BrowserIdleShutdownJob.IdleMinutesVariable, "7");
        try { await new BrowserIdleShutdownJob([wedged, healthy], NullLogger<BrowserIdleShutdownJob>.Instance).Execute(null!); }
        finally { Environment.SetEnvironmentVariable(BrowserIdleShutdownJob.IdleMinutesVariable, previous); }
        Assert.Equal(TimeSpan.FromMinutes(7), wedged.AskedFor); Assert.Equal(TimeSpan.FromMinutes(7), healthy.AskedFor);
    }
    [Fact] public void Zero_DisablesRatherThanFallingBack() { Assert.Equal(0, ArtifactIdleUnloadJob.Resolve("0")); Assert.Equal(0, EmbedderIdleUnloadJob.Resolve("0")); Assert.Equal(0, BrowserIdleShutdownJob.Resolve("0")); Assert.Equal(0, ArtifactIdleUnloadJob.ResolveVector("0")); Assert.Equal(0, ArtifactIdleUnloadJob.ResolveCore("0")); }
}
