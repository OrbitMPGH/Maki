using Maki.Sources.Common;
namespace Maki.Api.Tests;
public class IdleUnloadJobTests {
    public static TheoryData<string, Func<string?, int>> Resolvers => new() {
        { "artifact", ArtifactIdleUnloadJob.Resolve },
        { "embedder", EmbedderIdleUnloadJob.Resolve },
        { "vector", ArtifactIdleUnloadJob.ResolveVector },
        { "core", ArtifactIdleUnloadJob.ResolveCore },
        { "browser", BrowserIdleShutdownJob.Resolve },
        { "ef-query-cache", EfQueryCache.ResolveMinutes },
    };
    [Theory] [MemberData(nameof(Resolvers))]
    public void Unusable_values_fall_back_to_a_default_that_still_unloads(string job, Func<string?, int> resolve) {
        var fallback = resolve(null);
        True(fallback > 0, job);
        foreach (var value in new[] { "", "   ", "not-a-number", "-1", "-5", "1.5" }) { Equal(fallback, resolve(value)); }
    }
    [Theory] [MemberData(nameof(Resolvers))]
    public void A_valid_value_is_used_as_given(string _, Func<string?, int> resolve) { Equal(1, resolve("1")); Equal(45, resolve("45")); Equal(45, resolve(" 45 ")); }
    [Fact] public void The_windows_default_to_one_minute() { Equal(1, ArtifactIdleUnloadJob.Resolve(null)); Equal(1, ArtifactIdleUnloadJob.ResolveVector(null)); Equal(1, EmbedderIdleUnloadJob.Resolve(null)); }
    private sealed class FakeBrowser(string name, bool throws) : IIdleBrowser {
        public string BrowserName => name;
        public bool IsRunning => true;
        public TimeSpan? AskedFor { get; private set; }
        public Task<bool> ReleaseIfIdleAsync(TimeSpan idleFor) { AskedFor = idleFor; return throws ? Task.FromException<bool>(new InvalidOperationException("driver is wedged")) : FromResult(true); }
    }
    [Fact] public async Task BrowserIdleShutdown_AsksEveryBrowserEvenAfterOneThrows() {
        var wedged = new FakeBrowser("Wedged", throws: true);
        var healthy = new FakeBrowser("Healthy", throws: false);
        var previous = Environment.GetEnvironmentVariable(BrowserIdleShutdownJob.IdleMinutesVariable);
        Environment.SetEnvironmentVariable(BrowserIdleShutdownJob.IdleMinutesVariable, "7");
        try { await new BrowserIdleShutdownJob([wedged, healthy], NullLogger<BrowserIdleShutdownJob>.Instance).Execute(null!); }
        finally { Environment.SetEnvironmentVariable(BrowserIdleShutdownJob.IdleMinutesVariable, previous); }
        Equal(Mins(7), wedged.AskedFor);
        Equal(Mins(7), healthy.AskedFor);
    }
    [Fact] public void Zero_DisablesRatherThanFallingBack() { Equal(0, ArtifactIdleUnloadJob.Resolve("0")); Equal(0, EmbedderIdleUnloadJob.Resolve("0")); Equal(0, BrowserIdleShutdownJob.Resolve("0")); Equal(0, ArtifactIdleUnloadJob.ResolveVector("0")); Equal(0, ArtifactIdleUnloadJob.ResolveCore("0")); }
}
