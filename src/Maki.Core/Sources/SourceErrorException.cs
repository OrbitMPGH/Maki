namespace Maki.Core.Sources;

public class SourceErrorException(string message) : InvalidOperationException(message);
