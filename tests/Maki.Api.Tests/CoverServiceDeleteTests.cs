using Maki.Core.Tests;
namespace Maki.Api.Tests;
public class CoverServiceDeleteTests : IDisposable {
    private readonly TempDir _configDir = new();
    private readonly AppPaths _paths;
    public CoverServiceDeleteTests() { _paths = new AppPaths(_configDir); }
    public void Dispose() => _configDir.Dispose();
    private CoverService Covers() => new(null!, _paths, new FakeAppSettings(), NullLogger<CoverService>.Instance);
    [Fact] public void DeleteCover_removes_the_poster_folder() { var covers = Covers(); var path = covers.CoverPathFor(7); Directory.CreateDirectory(GetDirectoryName(path)!); File.WriteAllBytes(path, [1, 2, 3]); covers.DeleteCover(7); False(Directory.Exists(GetDirectoryName(path))); }
    [WindowsFact]
    public void DeleteCover_swallows_a_folder_that_cannot_be_removed() { var covers = Covers(); var path = covers.CoverPathFor(8); Directory.CreateDirectory(GetDirectoryName(path)!); using var held = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None); covers.DeleteCover(8); True(File.Exists(path)); }
}
