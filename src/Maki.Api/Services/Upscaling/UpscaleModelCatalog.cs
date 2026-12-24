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
    public static readonly UpscaleModelId Maki2xPro = new("maki-2x-pro");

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
/// <param name="ContextPad">Reflected context pad per side in source pixels.</param>
/// <param name="NativeColour">When true, the model outputs calibrated RGB/grey directly and skips <c>TakeColourFrom</c>.</param>
/// <param name="KeepsAllFlats">When true, every flat grey level 0..255 is exact and may skip inference.</param>
/// <param name="ColourFileName">Optional second ONNX file routed for colour pages while <paramref name="FileName"/> handles greyscale pages.</param>
/// <param name="ColourContextPad">Context pad per side for <paramref name="ColourFileName"/>.</param>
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
    int ContextPad = UpscaleTiling.ContextPad,
    bool NativeColour = false,
    bool KeepsAllFlats = false,
    string? ColourFileName = null,
    int ColourContextPad = UpscaleTiling.ContextPad,
    bool IsColourVariant = false)
{
    public const string ColourSuffix = ":colour";

    /// <summary>Key used for loaded sessions, GPU worker entries, and GPU probe/shape state.</summary>
    public string RuntimeKey => IsColourVariant ? $"{Id.Value}{ColourSuffix}" : Id.Value;

    /// <summary>Returns the runtime variant for a page: the primary (B&amp;W) file when grey, or the colour file when colour and present.</summary>
    public UpscaleModelInfo ForPage(bool grey) =>
        !grey && ColourFileName is not null
            ? this with { FileName = ColourFileName, ContextPad = ColourContextPad, IsColourVariant = true }
            : this;

    /// <summary>Every runtime variant this model uses (one for single-file models, two for B&amp;W + colour models).</summary>
    public IReadOnlyList<UpscaleModelInfo> Variants() =>
        ColourFileName is not null ? [this, ForPage(grey: false)] : [this];
}

/// <summary>What Maki can run. The downloaded manifest only supplies checksums and where the files are.</summary>
public sealed class UpscaleModelCatalog
{
    private static readonly UpscaleModelInfo[] Entries =
    [
        new(UpscaleModelId.Maki2x, UpscaleAdapter.Plain2x, 2, 2, "input", UpscaleTensorType.Float32,
            "maki-2x.onnx", "Maki 2x", "GPL-3.0",
            "Maki", "https://github.com/OrbitMPGH/Maki/tree/main/distribution/upscale-models/distill"),
        new(UpscaleModelId.Maki2xPro, UpscaleAdapter.Plain2x, 2, 2, "input", UpscaleTensorType.Float32,
            "maki-2x-pro-bw.onnx", "Maki 2x Pro", "GPL-3.0",
            "Maki", "https://github.com/OrbitMPGH/Maki/tree/main/distribution/upscale-models/distill",
            ContextPad: UpscaleTiling.ContextPad, NativeColour: true, KeepsAllFlats: true,
            ColourFileName: "maki-2x-pro-colour.onnx", ColourContextPad: UpscaleTiling.MaxContextPad),
        new(UpscaleModelId.SpanS, UpscaleAdapter.Plain2x, 2, 2, "input", UpscaleTensorType.Float16,
            "span-s-2x.onnx", "SPAN-S (IllustrationJaNai V3)", "CC BY-NC 4.0",
            "the-database (IllustrationJaNai V3)", "https://github.com/the-database/MangaJaNai/releases/tag/3.0.0",
            KeepsAllFlats: true),
        new(UpscaleModelId.RealEsrganAv3, UpscaleAdapter.Plain4xThenHalve, 4, 2, "input", UpscaleTensorType.Float32,
            "realesrgan-av3-4x.onnx", "Real-ESRGAN animevideov3", "BSD-3-Clause",
            "Xintao Wang et al.", "https://github.com/xinntao/Real-ESRGAN/releases/tag/v0.2.5.0")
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

    /// <summary>Resolves a runtime key (<c>maki-2x-pro</c> or <c>maki-2x-pro:colour</c>) to its exact variant.</summary>
    public bool TryResolveRuntimeKey(string? runtimeKey, [NotNullWhen(true)] out UpscaleModelInfo? info)
    {
        var trimmed = runtimeKey?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            info = null;
            return false;
        }

        if (trimmed.EndsWith(UpscaleModelInfo.ColourSuffix, StringComparison.OrdinalIgnoreCase))
        {
            var baseId = trimmed[..^UpscaleModelInfo.ColourSuffix.Length];
            if (TryGet(baseId, out var parent) && parent.ColourFileName is not null)
            {
                info = parent.ForPage(grey: false);
                return true;
            }

            info = null;
            return false;
        }

        return TryGet(trimmed, out info);
    }

    public UpscaleModelInfo ResolveRuntimeKey(string runtimeKey) =>
        TryResolveRuntimeKey(runtimeKey, out var info)
            ? info
            : throw new FormatException($"Unknown upscale model runtime key '{runtimeKey}'.");
}
