namespace Maki.Metadata.Tests;
public class EmbeddingModelStoreTests : IDisposable {
    private readonly string _root = Directory.CreateDirectory(Combine(GetTempPath(), "maki-models-" + Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose() {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) {
        }
    }
    private string Folder(string name) { var path = Directory.CreateDirectory(Combine(_root, name)).FullName; File.WriteAllText(Combine(path, "model.onnx"), "x"); return path; }
    private EmbeddingModelStore Store(EmbeddingModelProfile profile) => new(new FakeDumpHttpClientFactory([]), new EmbeddingOptions(_root, Combine(_root, "e.db"), _root, profile), NullLogger<EmbeddingModelStore>.Instance);
    [Fact] public void Retired_folders_go_and_everything_else_stays() {
        var retired = EmbeddingModelProfile.RetiredFolderNames.Where(n => !string.Equals(n, EmbeddingModelProfile.Base.FolderName, OrdinalIgnoreCase)).Select(Folder).ToList();
        var current = Folder(EmbeddingModelProfile.Base.FolderName);
        var upscale = Folder("upscale");
        var unknown = Folder("something-else");
        Store(EmbeddingModelProfile.Base).RemoveRetiredModels();
        NotEmpty(retired);
        All(retired, path => False(Directory.Exists(path)));
        True(Directory.Exists(current));
        True(Directory.Exists(upscale));
        True(Directory.Exists(unknown));
    }
    [Fact] public void A_candidate_profile_never_removes_anything() { var retired = Folder("bge-base-en-v1.5"); Store(EmbeddingModelProfile.Candidates["arctic-m2"]).RemoveRetiredModels(); True(Directory.Exists(retired)); }
}
