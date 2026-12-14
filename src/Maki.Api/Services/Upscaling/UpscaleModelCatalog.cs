using System.Diagnostics.CodeAnalysis;
using Maki.Core.Images.Upscaling;

namespace Maki.Api.Services.Upscaling;

public enum UpscaleAdapter
{
    Plain2x,
    Plain4xThenHalve
}

public enum UpscaleTensorType
{
    Float16,
    Float32
}

/// <summary>The id of a model Maki knows how to run. Only ids in <see cref="UpscaleModelCatalog"/> parse.</summary>
public readonly record struct UpscaleModelId
{
    public static readonly UpscaleModelId SpanS = new("span-s");
    public static readonly UpscaleModelId RealEsrganAv3 = new("realesrgan-av3");
    public static readonly UpscaleModelId Maki2x = new("maki-2x");
    public static readonly UpscaleModelId ArtScanN2 = new("waifu2x-artscan-n2");

    // Maki 2x HQ was folded into Maki 2x: a saved model list, an older client or a stored preference
    // naming it gets Maki 2x.
    private const string RetiredMaki2xHq = "maki-2x-hq";

    private UpscaleModelId(string value) => Value = value;

    public string Value { get; }

    public static bool TryParse(string? text, out UpscaleModelId id)
    {
        if (string.Equals(RetiredMaki2xHq, text?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            id = Maki2x;
            return true;
        }

        foreach (var known in UpscaleModelCatalog.Ids)
        {
            if (string.Equals(known.Value, text?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                id = known;
                return true;
            }
        }

        id = default;
        return false;
    }

    public static UpscaleModelId Parse(string text) =>
        TryParse(text, out var id) ? id : throw new FormatException($"Unknown upscale model id '{text}'.");

    public override string ToString() => Value ?? string.Empty;
}

/// <param name="ModelScale">What the network itself produces (4 for Real-ESRGAN).</param>
/// <param name="OutputScale">What the reader gets after any resize (2 for both).</param>
/// <param name="GpuOnly">
/// Runs only on the GPU engine. A page the GPU step declines, or one the GPU failed, is skipped and the reader keeps its
/// browser fallback: on a CPU such a model takes 25 s a page on a 9950X3D and minutes on a NAS.
/// </param>
/// <param name="Lattice">
/// The model's window lattice in source px, 0 for none. Its pages are planned with <see cref="UpscaleTiling.PlanLattice"/>
/// whatever the engine (see <see cref="UpscaleModelPlans.Plan"/>).
/// </param>
public sealed record UpscaleModelInfo(
    UpscaleModelId Id,
    UpscaleAdapter Adapter,
    int ModelScale,
    int OutputScale,
    string InputName,
    UpscaleTensorType InputType,
    string FileName,
    string DisplayName,
    string License,
    string Author,
    string SourceUrl,
    bool GpuOnly = false,
    int Lattice = 0);

/// <summary>What Maki can run. The downloaded manifest only supplies checksums and where the files are.</summary>
public sealed class UpscaleModelCatalog
{
    private static readonly UpscaleModelInfo[] Entries =
    [
        new(UpscaleModelId.Maki2x, UpscaleAdapter.Plain2x, 2, 2, "input", UpscaleTensorType.Float32,
            "maki-2x.onnx", "Maki 2x", "GPL-3.0",
            "Maki", "https://github.com/OrbitMPGH/Maki/tree/main/distribution/upscale-models/distill"),
        new(UpscaleModelId.SpanS, UpscaleAdapter.Plain2x, 2, 2, "input", UpscaleTensorType.Float16,
            "span-s-2x.onnx", "SPAN-S (IllustrationJaNai V3)", "CC BY-NC 4.0",
            "the-database (IllustrationJaNai V3)", "https://github.com/the-database/MangaJaNai/releases/tag/3.0.0"),
        new(UpscaleModelId.RealEsrganAv3, UpscaleAdapter.Plain4xThenHalve, 4, 2, "input", UpscaleTensorType.Float32,
            "realesrgan-av3-4x.onnx", "Real-ESRGAN animevideov3", "BSD-3-Clause",
            "Xintao Wang et al.", "https://github.com/xinntao/Real-ESRGAN/releases/tag/v0.2.5.0"),
        new(UpscaleModelId.ArtScanN2, UpscaleAdapter.Plain2x, 2, 2, "x", UpscaleTensorType.Float32,
            "waifu2x-artscan-n2-2x.onnx", "waifu2x ArtScan N2", "MIT",
            "nagadomi (waifu2x, nunif)", "https://github.com/nagadomi/nunif", GpuOnly: true,
            Lattice: UpscaleModelPlans.SwinLattice)
    ];

    internal static IEnumerable<UpscaleModelId> Ids => Entries.Select(e => e.Id);

    public IReadOnlyList<UpscaleModelInfo> All => Entries;

    public UpscaleModelInfo Get(UpscaleModelId id) =>
        TryGet(id, out var info) ? info : throw new KeyNotFoundException($"Unknown upscale model '{id}'.");

    public bool TryGet(UpscaleModelId id, [NotNullWhen(true)] out UpscaleModelInfo? info)
    {
        info = Entries.FirstOrDefault(e => e.Id == id);
        return info is not null;
    }

    public bool TryGet(string? id, [NotNullWhen(true)] out UpscaleModelInfo? info)
    {
        if (UpscaleModelId.TryParse(id, out var parsed))
        {
            return TryGet(parsed, out info);
        }

        info = null;
        return false;
    }
}

/// <summary>How a model's pages are cut into tiles.</summary>
public static class UpscaleModelPlans
{
    /// <summary>waifu2x's Swin-UNet: 6 px windows at a quarter of the input, so 24 source px.</summary>
    public const int SwinLattice = 24;

    /// <summary>
    /// The one context side of a lattice model: 16 + 24 x 11, the largest that fits <see cref="GpuTileMap.MaxContext"/>.
    /// The Swin-UNet pads any other size inside the graph, which put up to 59 levels on a black tile's last rows.
    /// </summary>
    public const int LatticeContext = 280;

    /// <summary>The model's own crop (8 px a side for the Swin-UNet) plus one lattice step of context.</summary>
    public const int LatticePad = 32;

    /// <summary>The interior a <see cref="LatticeContext"/> tile holds at <see cref="LatticePad"/>.</summary>
    public const int LatticeInterior = LatticeContext - 2 * LatticePad;

    /// <summary>
    /// The tiles of a <paramref name="width"/> x <paramref name="height"/> page: a lattice model's own plan, else
    /// <see cref="UpscaleTiling.Plan"/> at <paramref name="tile"/> with the model's multiple (1 for a 4x model, else 4).
    /// </summary>
    public static IReadOnlyList<UpscaleTile> Plan(
        this UpscaleModelInfo info, int width, int height, int tile = UpscaleTiling.TileSize, bool square = false) =>
        info.Lattice > 0
            ? UpscaleTiling.PlanLattice(width, height, info.Lattice, LatticeInterior, LatticePad, LatticeContext)
            : UpscaleTiling.Plan(width, height, multiple: info.Adapter == UpscaleAdapter.Plain4xThenHalve ? 1 : 4, tile: tile,
                square: square);
}
