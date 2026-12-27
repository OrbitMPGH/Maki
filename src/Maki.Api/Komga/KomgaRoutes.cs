namespace Maki.Api.Komga;

public static class KomgaRoutes
{
    /// <summary>
    /// The rest of <c>/komga</c>. "Open in browser" in Mihon and Aidoku leads to Komga's own pages, so those
    /// go to Maki's. Everything else is a 404: with the app's index page, KMReader for iOS took the event stream
    /// Maki does not have for a working one.
    /// </summary>
    public static void MapKomgaPages(this IEndpointRouteBuilder app)
    {
        app.MapGet("/komga", (HttpContext http) => Results.Redirect($"{http.Request.PathBase}/")).AllowAnonymous();
        app.MapGet("/komga/series/{id:int}", (HttpContext http, int id) =>
            Results.Redirect($"{http.Request.PathBase}/series/{id}")).AllowAnonymous();
        app.MapGet("/komga/book/{id:int}", (HttpContext http, int id) =>
            Results.Redirect($"{http.Request.PathBase}/read/{id}")).AllowAnonymous();
        // Last, or it would come before the API's own catch-all.
        app.Map("/komga/{**rest}", () => Results.NotFound()).AllowAnonymous().WithOrder(int.MaxValue);
    }
}
