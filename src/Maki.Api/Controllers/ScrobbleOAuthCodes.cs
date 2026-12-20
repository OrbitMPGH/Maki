namespace Maki.Api.Controllers;

public static class ScrobbleOAuthCodes {
    public const string Cancelled = "cancelled";
    public const string StateMismatch = "stateMismatch";
    public const string UserMismatch = "userMismatch";
    public const string UnknownService = "unknownService";
    public const string ExchangeFailed = "exchangeFailed";
    public static string ErrorUrl(string code) => "/scrobble?error=" + code;
    public static string ConnectedUrl(string service) => "/scrobble?connected=" + service;
}
