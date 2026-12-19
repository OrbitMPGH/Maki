namespace Maki.Api.Services.Upscaling;

public record EnhanceServerModelDto(string Id, bool Ready);

public record EnhanceServerDto(bool Enabled, IReadOnlyList<EnhanceServerModelDto> Models, string? Default = null);

public class EnhanceAvailability(
    IAppSettings settings, UpscaleModelStore store, UpscaleModelCatalog? catalog = null, UpscaleEngines? engines = null)
{
    public async Task<EnhanceServerDto> GetAsync(CancellationToken ct = default)
    {
        var options = await UpscaleOptions.LoadAsync(settings, ct);
        if (!options.Enabled)
            return new EnhanceServerDto(false, []);

        var fallback = await UpscaleSetup.DefaultModelAsync(settings, store, catalog, engines, ct);
        return new EnhanceServerDto(
            true,
            options.Models.Select(id => new EnhanceServerModelDto(id.Value, store.IsReady(id))).ToList(),
            fallback?.Value);
    }

    public static async Task<(string? RefusalKey, UpscaleModelId Model)> CheckAsync(
        IAppSettings settings, UpscaleModelStore store, string? model, CancellationToken ct)
    {
        var options = await UpscaleOptions.LoadAsync(settings, ct);
        if (!options.Enabled)
            return ("error.enhance.disabled", default);

        return UpscaleModelId.TryParse(model, out var id) && options.Models.Contains(id) && store.IsReady(id)
            ? (null, id)
            : ("error.enhance.modelUnavailable", default);
    }
}
