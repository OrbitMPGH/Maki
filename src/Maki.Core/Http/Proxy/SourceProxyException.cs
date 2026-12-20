namespace Maki.Core.Http.Proxy;

public enum SourceProxyFailure { Unreachable, Rejected, Misconfigured }
public sealed class SourceProxyException(string? sourceName, SourceProxyFailure failure, Exception? inner, string message)
    : HttpRequestException(message, inner) {
    public string? SourceName { get; } = sourceName;
    public SourceProxyFailure Failure { get; } = failure;
    public static SourceProxyFailure? FromChromiumError(string? message) => message switch {
        null => null,
        var m when m.Contains("ERR_PROXY_CONNECTION_FAILED", Ordinal) => SourceProxyFailure.Unreachable,
        var m when m.Contains("ERR_TUNNEL_CONNECTION_FAILED", Ordinal) ||
                   m.Contains("ERR_PROXY_AUTH", Ordinal) ||
                   m.Contains("ERR_NO_SUPPORTED_PROXIES", Ordinal) => SourceProxyFailure.Rejected,
        _ => null,
    };
}
