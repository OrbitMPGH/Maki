namespace Maki.Core.Sources;

// Site-level error returned in a successful HTTP response; Message is shown as failure detail.
public class SourceErrorException(string message) : InvalidOperationException(message);
