namespace Maki.Api.Tests;
public class LibraryImportServiceMaterializeTests : IDisposable {
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "maki-import-materialize-" + Guid.NewGuid().ToString("N")[..8]);
    public LibraryImportServiceMaterializeTests() => Directory.CreateDirectory(_root);
    public void Dispose() {
        if (Directory.Exists(_root)) { Directory.Delete(_root, recursive: true); }
    }
    private static List<string> Materialize(string targetDir) { var service = new LibraryImportService(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, NullLogger<LibraryImportService>.Instance); return service.MaterializeComics(targetDir).Files; }
    [Fact] public void ANestedPdfIsLeftInPlaceRatherThanCopiedToTheTopLevel() {
        var subDir = Path.Combine(_root, "v01"); Directory.CreateDirectory(subDir); var nested = Path.Combine(subDir, "Look Back.pdf"); PdfFixture.Write(nested, count: 1); var files = Materialize(_root); var file = Assert.Single(files);
        Assert.Equal(nested, file); Assert.False(File.Exists(Path.Combine(_root, "Look Back.pdf")));
    }
    [Fact] public void ARenameTargetIsFreeOnlyWhenNoOtherFolderHoldsTheName() {
        var source = Path.Combine(_root, "berserk"); Directory.CreateDirectory(source); Directory.CreateDirectory(Path.Combine(_root, "Taken")); Assert.True(LibraryImportService.RenameTargetFree(_root, source, "Berserk [mb-1]"));
        Assert.True(LibraryImportService.RenameTargetFree(_root, source, "berserk")); Assert.False(LibraryImportService.RenameTargetFree(_root, source, "Taken"));
    }
}
