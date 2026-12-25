namespace Maki.Core.Sources;

/// <summary>
/// A source that mirrors the publisher's own web copies beside other uploads, and can tell them apart by
/// chapter id alone. Such a chapter counts as <c>QualityTier.Official</c> whatever the source's
/// <see cref="ISource.Kind"/>, and goes first in its chapter's source order unless another source
/// measures better.
/// </summary>
public interface IWebReleaseSource
{
    bool IsWebRelease(string sourceChapterId);
}
