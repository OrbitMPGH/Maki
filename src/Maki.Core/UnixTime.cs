namespace Maki.Core;

/// <summary>
/// Unix times read from a remote answer. A value no date can hold gives null, where
/// <see cref="DateTimeOffset.FromUnixTimeSeconds"/> throws and one bad row takes the whole list with it.
/// </summary>
public static class UnixTime
{
    private static readonly long MinMilliseconds = DateTimeOffset.MinValue.ToUnixTimeMilliseconds();
    private static readonly long MaxMilliseconds = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    public static DateTimeOffset? FromMilliseconds(long milliseconds) =>
        milliseconds >= MinMilliseconds && milliseconds <= MaxMilliseconds
            ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
            : null;

    public static DateTimeOffset? FromSeconds(long seconds) =>
        seconds >= MinMilliseconds / 1000 && seconds <= MaxMilliseconds / 1000
            ? DateTimeOffset.FromUnixTimeSeconds(seconds)
            : null;
}
