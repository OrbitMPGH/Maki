namespace Maki.Api.Controllers;

public abstract class MakiControllerBase(ILocalizer localizer) : ControllerBase {
    protected ILocalizer Localizer => localizer;
    protected IActionResult Fail(string key, object? args = null) => this.Fail(localizer, key, args);
    protected IActionResult NotFoundMsg(string key, object? args = null) => this.NotFoundMessage(localizer, key, args);
    protected IActionResult ForbiddenMsg(string key, object? args = null) => this.Forbidden(localizer, key, args);
    protected IActionResult ConflictMsg(string key, object? args = null) => this.Conflict(localizer, key, args);
    protected IActionResult BadGatewayMsg(string key, object? args = null) => this.BadGateway(localizer, key, args);
    protected IActionResult GoneMsg(string key, object? args = null) => this.Gone(localizer, key, args);
    protected IActionResult UnavailableMsg(string key, object? args = null) => this.Unavailable(localizer, key, args);
    protected IActionResult ServerErrorMsg(string key, object? args = null) => this.ServerError(localizer, key, args);
    protected IActionResult BinRefusedMsg(string key) => this.BinRefused(localizer, key);
}
