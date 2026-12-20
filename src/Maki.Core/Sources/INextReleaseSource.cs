namespace Maki.Core.Sources;

public interface INextReleaseSource {
    DateTime? AnnouncedNextRelease(string sourceSeriesId);
}
