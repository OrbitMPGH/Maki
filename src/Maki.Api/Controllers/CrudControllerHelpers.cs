namespace Maki.Api.Controllers;

internal static class CrudControllerHelpers
{
    public static async Task<IActionResult> DeleteAsync<T>(
        this ControllerBase c, MakiDbContext db, T? entity, CancellationToken ct) where T : class
    {
        if (entity is null) return c.NotFound();
        db.Remove(entity);
        await db.SaveChangesAsync(ct);
        return c.NoContent();
    }

    public static DefaultHttpContext ScopedHttpContext(IServiceProvider sp, HttpContext parent, CancellationToken ct) =>
        new() { RequestServices = sp, User = parent.User, RequestAborted = ct };
}
