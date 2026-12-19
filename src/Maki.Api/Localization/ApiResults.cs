namespace Maki.Api.Localization;

// Localized API error helpers returning { code, error } (matching client errorMessage()).
public static class ApiResults
{
    public static IActionResult Fail(this ControllerBase controller, ILocalizer localizer, string key, object? args = null) =>
        controller.BadRequest(Body(localizer, key, args));

    public static IActionResult NotFoundMessage(this ControllerBase controller, ILocalizer localizer, string key, object? args = null) =>
        controller.NotFound(Body(localizer, key, args));

    public static IActionResult Forbidden(this ControllerBase controller, ILocalizer localizer, string key, object? args = null) =>
        controller.StatusCode(StatusCodes.Status403Forbidden, Body(localizer, key, args));

    public static IActionResult Conflict(this ControllerBase controller, ILocalizer localizer, string key, object? args = null) =>
        controller.Conflict(Body(localizer, key, args));

    public static IActionResult ArchivedExists(this ControllerBase controller, ILocalizer localizer, int seriesId)
    {
        const string key = "error.series.archivedExists";
        return controller.Conflict(new { code = key, error = localizer.Get(key, null), seriesId });
    }

    public static IActionResult Gone(this ControllerBase controller, ILocalizer localizer, string key, object? args = null) =>
        controller.StatusCode(StatusCodes.Status410Gone, Body(localizer, key, args));

    public static IActionResult Unavailable(this ControllerBase controller, ILocalizer localizer, string key, object? args = null) =>
        controller.StatusCode(StatusCodes.Status503ServiceUnavailable, Body(localizer, key, args));

    public static IActionResult ServerError(this ControllerBase controller, ILocalizer localizer, string key, object? args = null) =>
        controller.StatusCode(StatusCodes.Status500InternalServerError, Body(localizer, key, args));

    public static IActionResult BadGateway(this ControllerBase controller, ILocalizer localizer, string key, object? args = null) =>
        controller.StatusCode(StatusCodes.Status502BadGateway, Body(localizer, key, args));

    public static IActionResult BinRefused(this ControllerBase controller, ILocalizer localizer, string key) =>
        controller.BadRequest(new { code = key, error = localizer.Get(key, null), permanentDeleteAvailable = true });

    private static object Body(ILocalizer localizer, string key, object? args) =>
        new { code = key, error = localizer.Get(key, args) };
}
