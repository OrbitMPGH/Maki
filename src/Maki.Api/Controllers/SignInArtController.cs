using Microsoft.Net.Http.Headers;

namespace Maki.Api.Controllers;

[ApiController, Route("api/v1/signin")]
public class SignInArtController(SignInMosaicService mosaic) : ControllerBase {
    [AllowAnonymous, HttpGet("mosaic.webp")]
    public async Task<IActionResult> Mosaic(CancellationToken ct) {
        var image = await mosaic.GetAsync(ct);
        if (image is null) return NotFound();

        Response.Headers.CacheControl = "private, max-age=300";
        return File(image.Webp, "image/webp", lastModified: null, entityTag: new EntityTagHeaderValue($"\"{image.ETag}\""));
    }
}
