using Maki.Core.Configuration;

namespace Maki.Api.Services.Upscaling;

public record EnhanceServerModelDto(string Id, bool Ready);

/// <param name="Default">
/// The model a reader gets while they have not picked a method themselves (setup's recommendation, else Maki 2x, else the
/// first ready model); null when no model is ready.
/// </param>
public record EnhanceServerDto(bool Enabled, IReadOnlyList<EnhanceServerModelDto> Models, string? Default = null);

/// <summary>What the reader manifest tells the client about server-side page enhancement.</summary>
public class EnhanceAvailability(
    IAppSettings settings, UpscaleModelStore store, UpscaleModelCatalog? catalog = null, UpscaleEngines? engines = null)
{
    public async Task<EnhanceServerDto> GetAsync(CancellationToken ct = default)
    {
        var options = await UpscaleOptions.LoadAsync(settings, ct);
        if (!options.Enabled)
        {
            return new EnhanceServerDto(false, []);
        }

        var fallback = await UpscaleSetup.DefaultModelAsync(settings, store, catalog, engines, ct);
        return new EnhanceServerDto(true, options.Models.Select(id => new EnhanceServerModelDto(id.Value, store.IsReady(id))).ToList(),
            fallback?.Value);
    }

    /// <summary>
    /// Null when <paramref name="model"/> can be served right now, else the catalogue key of the 409:
    /// the tier is off, or the model is unknown, not enabled or not downloaded.
    /// </summary>
    public static async Task<(string? RefusalKey, UpscaleModelId Model)> CheckAsync(
        IAppSettings settings, UpscaleModelStore store, string? model, CancellationToken ct)
    {
        var options = await UpscaleOptions.LoadAsync(settings, ct);
        if (!options.Enabled)
        {
            return ("error.enhance.disabled", default);
        }

        if (!UpscaleModelId.TryParse(model, out var id) || !options.Models.Contains(id) || !store.IsReady(id))
        {
            return ("error.enhance.modelUnavailable", default);
        }

        return (null, id);
    }
}
