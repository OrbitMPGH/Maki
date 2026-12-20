namespace Maki.Core.Entities;

public class RootFolder {
    public const long DefaultMinFreeBytes = 5L * 1024 * 1024 * 1024;
    public int Id { get; set; }
    public string Path { get; set; } = string.Empty;
    public long? MinFreeBytes { get; set; }
    public long EffectiveMinFreeBytes => MinFreeBytes ?? DefaultMinFreeBytes;
}
