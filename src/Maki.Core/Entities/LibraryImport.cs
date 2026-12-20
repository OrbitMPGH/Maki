namespace Maki.Core.Entities;

public class ImportIgnoredFolder {
    public int Id { get; set; }
    public int RootFolderId { get; set; }
    public string FolderName { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

public class ImportBatchFolder {
    public int Id { get; set; }
    public string BatchId { get; set; } = string.Empty;
    public int RootFolderId { get; set; }
    public int? SeriesId { get; set; }
    public string SeriesTitle { get; set; } = string.Empty;
    public bool CreatedSeries { get; set; }
    public string OriginalFolderName { get; set; } = string.Empty;
    public string FolderName { get; set; } = string.Empty;
    public string OperationsJson { get; set; } = "{}";
    public int? UserId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UndoneAt { get; set; }
}
