namespace Maki.Core.Sources;

// Chapter requires login/purchase on this source; skip retries and move to the next source.
public sealed class ChapterRequiresPurchaseException(string message) : SourceErrorException(message);
