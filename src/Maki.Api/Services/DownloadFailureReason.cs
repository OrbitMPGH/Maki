using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Maki.Core.Http;
using Maki.Core.Http.Proxy;
using Maki.Core.Sources;

namespace Maki.Api.Services;

/// <summary>
/// Turns an exception out of a download into the catalogue key the queue row is worded from, plus
/// the detail shown after it. Everything used to land on <c>error.download.unexpected</c> with no
/// detail, so a source answering "Invalid user" read as "Something went wrong" in Activity.
/// </summary>
public static class DownloadFailureReason
{
    public const string SourceRejected = "error.download.sourceRejected";
    public const string SourceError = "error.download.sourceError";
    public const string Network = "error.download.network";
    public const string Disk = "error.download.disk";
    public const string Unexpected = "error.download.unexpected";
    public const string ChallengeNotSolved = "error.download.challengeNotSolved";

    /// <summary>The source's proxy could not be reached or refused the request; the proxy and what it said are the detail.</summary>
    public const string Proxy = "error.download.proxy";

    /// <summary>Every page tried answered with the same 4xx error page: a placeholder the source lists (<see cref="Maki.Core.Download.GhostChapter"/>).</summary>
    public const string GhostChapter = "error.download.ghostChapter";

    /// <summary>The source lists the chapter but wants a login or a purchase for its pages.</summary>
    public const string NeedsPurchase = "error.download.sourceNeedsPurchase";

    /// <summary>A volume taken in place of chapters that is not what the source showed.</summary>
    public const string VolumeContentsDiffer = "error.download.volumeContentsDiffer";

    private const int MaxDetailLength = 300;

    public static (string Key, string? Detail) Classify(Exception ex)
    {
        switch (ex)
        {
            // First: it is an HttpRequestException, and the network branch below would word it as the
            // site being unreachable when it is the proxy.
            case SourceProxyException proxy:
                return (Proxy, Trim(proxy.Message));
            case Maki.Core.Download.GhostChapterException ghost:
                return (GhostChapter, Trim(ghost.Message));
            case HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } http:
                return (SourceRejected, $"HTTP {(int)http.StatusCode!}");
            case HttpRequestException { StatusCode: { } status }:
                return (SourceError, $"HTTP {(int)status}");
            case ChallengeNotSolvedException challenge:
                return (ChallengeNotSolved, challenge.Host);
            case SourceErrorException:
                return (SourceError, Trim(ex.Message));
            // A block page where the site's API answers with data.
            case System.Text.Json.JsonException:
                return (SourceError, Trim(ex.Message));
            case ChapterUnavailableException unavailable:
                return (unavailable.Key, unavailable.Key == ChapterUnavailableException.NotListed ? Trim(ex.Message) : null);
            case HttpRequestException or HttpIOException or SocketException or AuthenticationException:
                return (Network, Trim(Innermost(ex).Message));
            case TimeoutException or TaskCanceledException:
                return (Network, Trim(ex.Message));
            // The headless browser's navigation wraps its own timeout and Chromium's net::ERR_ codes,
            // and its selector waits time out as a PuppeteerException, none of them a TimeoutException.
            case PuppeteerSharp.NavigationException nav
                when nav.InnerException is TimeoutException || nav.Message.StartsWith("net::", StringComparison.Ordinal):
            case PuppeteerSharp.WaitTaskTimeoutException:
                return (Network, Trim(ex.Message));
            case IOException or UnauthorizedAccessException:
                return (Disk, Trim(ex.Message));
            default:
                return (Unexpected, Trim(ex.Message));
        }
    }

    private static Exception Innermost(Exception ex)
    {
        while (ex.InnerException is { } inner)
        {
            ex = inner;
        }

        return ex;
    }

    private static string? Trim(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        message = message.Trim();
        return message.Length <= MaxDetailLength ? message : message[..MaxDetailLength] + "...";
    }
}
