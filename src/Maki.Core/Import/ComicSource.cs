namespace Maki.Core.Import;

public enum ComicSourceKind { Cbz, Zip, Repack, LooseImages, Pdf }
public sealed record ComicSource(
    string Name, ComicSourceKind Kind, string Path, long Size, IReadOnlyList<string> Pages, string? Entry = null,
    string? Slice = null) {

    public bool IsReadyToPlace => Slice is null && Kind is ComicSourceKind.Cbz or ComicSourceKind.Zip or ComicSourceKind.Pdf;
}
