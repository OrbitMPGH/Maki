namespace Maki.Core.Reading;

public static class ComicFile {
    public static readonly IReadOnlySet<string> Extensions = new HashSet<string>(OrdIgnoreCase) { ".cbz", ".pdf" };
    public static bool IsComic(string path) => Extensions.Contains(Path.GetExtension(path));
    public static bool IsPdf(string path) => Path.GetExtension(path).Equals(".pdf", OrdinalIgnoreCase);
    public static bool IsCbz(string path) => Path.GetExtension(path).Equals(".cbz", OrdinalIgnoreCase);
}
