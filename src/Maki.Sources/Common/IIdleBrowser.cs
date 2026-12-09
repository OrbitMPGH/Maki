namespace Maki.Sources.Common;

/// <summary>
/// A source that keeps a headless browser alive between calls and can be asked to give it back.
///
/// <para>
/// Both implementations launch lazily and then hold the browser for the life of the process, which
/// is right while a sync is running and wrong for the rest of the day. It is not a small amount:
/// measured inside the container on a NAS, the headless shell's four processes held 65 MB (and
/// the Playwright Node driver that drove them, gone since, another 96 MB), none of it visible to
/// the managed heap and none of it needed by an instance nobody is scraping with.
/// </para>
///
/// <para>
/// Relaunching costs well under a second, likely one or two from a hard disk (the Cloudflare
/// clearance is cached by the fetcher and survives it), so this is for an instance that has been
/// quiet for minutes, not something to do between two chapters.
/// </para>
/// </summary>
public interface IIdleBrowser
{
    /// <summary>The source this browser belongs to, for the log line.</summary>
    string BrowserName { get; }

    /// <summary>Whether a browser is launched right now, for the memory diagnostics.</summary>
    bool IsRunning { get; }

    /// <summary>
    /// Closes the browser when nothing has used it for <paramref name="idleFor"/>, and reports
    /// whether it did. Never waits on an in-flight scrape.
    /// </summary>
    Task<bool> ReleaseIfIdleAsync(TimeSpan idleFor);

    /// <summary>
    /// Lets go of a shared browser another source retired, so the retired process can close. Never
    /// waits on an in-flight scrape; that scrape moves to a fresh browser on its next call.
    /// </summary>
    Task<bool> ReleaseIfEvictedAsync() => Task.FromResult(false);
}
