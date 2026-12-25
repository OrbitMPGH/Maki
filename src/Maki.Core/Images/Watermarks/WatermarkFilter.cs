namespace Maki.Core.Images.Watermarks;

/// <summary>A find with the page it is on: the page's index in the archive and its size.</summary>
public readonly record struct WatermarkSeen(int Page, int PageWidth, int PageHeight, WatermarkFind Find);

/// <summary>Decides over a whole chapter file which finds are marks.</summary>
public static class WatermarkFilter
{
    private const float Sure = 0.7f;

    public static List<WatermarkSeen> Keep(List<WatermarkSeen> seen) => seen.FindAll(s => s.Find.Box.Score >= Sure);
}
