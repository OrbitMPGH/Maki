namespace Maki.Core.Entities;

public class WatermarkStamp {
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public int PageWidth { get; set; }
    public byte[] Template { get; set; } = [];
    public int Pages { get; set; }
    public DateTime LearnedAtUtc { get; set; }
    public int Version { get; set; }
}

public class WatermarkScan {
    public int ChapterFileId { get; set; }
    public int SeriesId { get; set; }
    public long FileSize { get; set; }
    public int Version { get; set; }
    public string Hits { get; set; } = string.Empty;
    public DateTime ScannedAtUtc { get; set; }
}

public class WatermarkLearning {
    public int SeriesId { get; set; }
    public DateTime TriedAtUtc { get; set; }
    public int Files { get; set; }
    public int Version { get; set; }
}
