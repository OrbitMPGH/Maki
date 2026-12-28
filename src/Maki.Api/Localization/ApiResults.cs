using Maki.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Maki.Api.Localization;

/// <summary>
/// The shape every failure this API reports comes back in.
/// <para>
/// <c>error</c> keeps the name and the meaning it has always had, so
/// <c>errorMessage()</c> in the client's single error path needs no change and neither do the
/// roughly 150 mutation call sites whose failures run through it. It is simply localized now.
/// </para>
/// <para>
/// <c>code</c> is new and purely additive: the stable dotted key behind the message. Nothing
/// consumes it yet. It exists so a caller that wants to branch on a specific failure, or attach an
/// error to a specific form field, can do so later without a second round of touching 150 call
/// sites, and so logs and bug reports stay greppable in English whatever language the user saw.
/// </para>
/// <para>
/// Deliberately not <c>ProblemDetails</c>. That would change the wire shape at every call site and
/// in the client's error path, to buy content negotiation and <c>type</c> URIs nothing here
/// consumes. It is also orthogonal to localization: adopting it would be neither easier nor harder
/// after this. If it is ever wanted it is its own change, and an easier one once every error has a
/// code.
/// </para>
/// </summary>
public static class ApiResults
{
    /// <summary>
    /// 400 with a localized message. <paramref name="args"/> is an anonymous object filling the
    /// message's ICU placeholders: <c>this.Fail(L, "error.settings.urlInvalid", new { service })</c>.
    /// </summary>
    public static IActionResult Fail(
        this ControllerBase controller, ILocalizer localizer, string key, object? args = null) =>
        controller.BadRequest(Body(localizer, key, args));

    /// <summary>
    /// 404 with a localized message. Named so it cannot collide with <c>ControllerBase.NotFound</c>,
    /// which callers still use for the many cases that carry no message at all.
    /// </summary>
    public static IActionResult NotFoundMessage(
        this ControllerBase controller, ILocalizer localizer, string key, object? args = null) =>
        controller.NotFound(Body(localizer, key, args));

    /// <summary>403 with a localized message, for a signed-in caller who may not do this.</summary>
    public static IActionResult Forbidden(
        this ControllerBase controller, ILocalizer localizer, string key, object? args = null) =>
        controller.StatusCode(StatusCodes.Status403Forbidden, Body(localizer, key, args));

    /// <summary>409, for a request that conflicts with the current state rather than being malformed.</summary>
    public static IActionResult Conflict(
        this ControllerBase controller, ILocalizer localizer, string key, object? args = null) =>
        controller.Conflict(Body(localizer, key, args));

    /// <summary>
    /// 409 for adding a series that exists archived. <c>seriesId</c> lets the client offer Restore on
    /// that series instead of a dead-end message.
    /// </summary>
    public static IActionResult ArchivedExists(this ControllerBase controller, ILocalizer localizer, int seriesId)
    {
        const string key = "error.series.archivedExists";
        return controller.Conflict(new { code = key, error = localizer.Get(key, null), seriesId });
    }

    /// <summary>
    /// 410, for an operation that really did happen and whose result has since been removed. Not
    /// 409: there is nothing to conflict with any more.
    /// </summary>
    public static IActionResult Gone(
        this ControllerBase controller, ILocalizer localizer, string key, object? args = null) =>
        controller.StatusCode(StatusCodes.Status410Gone, Body(localizer, key, args));

    /// <summary>
    /// 503, for a dependency that is briefly missing rather than anything wrong with the request.
    /// </summary>
    public static IActionResult Unavailable(
        this ControllerBase controller, ILocalizer localizer, string key, object? args = null) =>
        controller.StatusCode(StatusCodes.Status503ServiceUnavailable, Body(localizer, key, args));

    /// <summary>500, for a failure on Maki's side rather than anything wrong with the request.</summary>
    public static IActionResult ServerError(
        this ControllerBase controller, ILocalizer localizer, string key, object? args = null) =>
        controller.StatusCode(StatusCodes.Status500InternalServerError, Body(localizer, key, args));

    /// <summary>
    /// 502, for something the server fetched on the caller's behalf that did not answer with what
    /// was asked. Not 500: Maki did its part, the upstream did not.
    /// </summary>
    public static IActionResult BadGateway(
        this ControllerBase controller, ILocalizer localizer, string key, object? args = null) =>
        controller.StatusCode(StatusCodes.Status502BadGateway, Body(localizer, key, args));

    /// <summary>
    /// 400 for a delete that could not use the recycle bin. <c>permanentDeleteAvailable</c> tells the
    /// client it may offer the same delete again with <c>permanent=true</c>, which a root folder that is not there would fail too.
    /// </summary>
    public static IActionResult BinRefused(this ControllerBase controller, ILocalizer localizer, string key) =>
        controller.BadRequest(new
        {
            code = key,
            error = localizer.Get(key, null),
            permanentDeleteAvailable = key != RecycleBinService.RootUnavailableKey
        });

    /// <summary>A search or grab that was refused: 409 for what the series or the queue is in the way of, else 400.</summary>
    public static IActionResult ReleaseRefused(this ControllerBase controller, ILocalizer localizer, ReleaseRefusedException ex) =>
        ex.Key is ReleaseRefusedException.SeriesArchived or ReleaseRefusedException.AlreadyQueued
            ? controller.Conflict(localizer, ex.Key)
            : controller.Fail(localizer, ex.Key);

    private static object Body(ILocalizer localizer, string key, object? args) =>
        new { code = key, error = localizer.Get(key, args) };
}
