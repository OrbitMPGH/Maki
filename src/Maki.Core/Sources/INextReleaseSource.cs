namespace Maki.Core.Sources;

// Optional capability: returns next release date captured during the last ListChaptersAsync call.
public interface INextReleaseSource
{
    DateTime? AnnouncedNextRelease(string sourceSeriesId);
}
