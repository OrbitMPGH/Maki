namespace Maki.Core.Entities;

public class ImportIgnoredFolder {
    public int Id { get; set; }
    public int RootFolderId { get; set; }
    public string FolderName { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public class ImportBatchFolder {
    public int Id { get; set; }
    public string BatchId { get; set; } = "";
    public int RootFolderId { get; set; }
    public int? SeriesId { get; set; }
    public string SeriesTitle { get; set; } = "";
    public bool CreatedSeries { get; set; }
    public string OriginalFolderName { get; set; } = "";
    public string FolderName { get; set; } = "";
    public string OperationsJson { get; set; } = "{}";
    public int? UserId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UndoneAt { get; set; }
}
