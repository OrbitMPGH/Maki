namespace Maki.Core.Quality;

public sealed class RegexCache(TimeSpan? timeout = null) {
    public static readonly TimeSpan DefaultTimeout = Ms(200);
    const RegexOptions Options = IgnoreCase | CultureInvariant;
    readonly TimeSpan _timeout = timeout ?? DefaultTimeout;
    readonly Dictionary<string, Regex?> _compiled = new(Ord);
    readonly HashSet<string> _timedOut = new(Ord);
    public bool HasTimedOut(string pattern) => _timedOut.Contains(pattern);
    public bool? IsMatch(string input, string pattern) {
        if (_timedOut.Contains(pattern)) return null;
        if (!_compiled.TryGetValue(pattern, out var regex)) {
            regex = TryBuild(pattern, _timeout);
            _compiled[pattern] = regex;
        }
        if (regex is null) return null;
        try { return regex.IsMatch(input); } catch (RegexMatchTimeoutException) {
            _timedOut.Add(pattern);
            return null;
        }
    }

    public static bool IsValid(string pattern) => TryBuild(pattern, DefaultTimeout) is not null;
    static Regex? TryBuild(string pattern, TimeSpan timeout) {
        try { return new Regex(pattern, Options, timeout); } catch (ArgumentException) { return null; }
    }
}
