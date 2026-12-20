namespace Maki.Core.Entities;

public class RootFolderRule {
    public int Id { get; set; }
    public int RootFolderId { get; set; }
    public RootFolder? RootFolder { get; set; }
    public int Position { get; set; }
    public bool Enabled { get; set; } = true;
    public string ConditionsJson { get; set; } = "[]";
    public DateTime CreatedAt { get; set; }
}
