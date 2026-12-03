namespace Maki.Api.Controllers;

/// <summary>
/// The short codes the tracker OAuth callback carries back to <c>/scrobble</c>. The browser arrives
/// by a top-level redirect, so only a code travels, never a sentence: a crafted link must not be
/// able to put text of its own in a Maki toast. The client words each code and shows a generic
/// failure for anything it does not know.
/// </summary>
public static class ScrobbleOAuthCodes
{
    public const string Cancelled = "cancelled";
    public const string StateMismatch = "stateMismatch";
    public const string UserMismatch = "userMismatch";
    public const string UnknownService = "unknownService";
    public const string ExchangeFailed = "exchangeFailed";

    public static string ErrorUrl(string code) => "/scrobble?error=" + code;

    public static string ConnectedUrl(string service) => "/scrobble?connected=" + service;
}
