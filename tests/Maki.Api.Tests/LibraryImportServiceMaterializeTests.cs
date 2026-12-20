namespace Maki.Api.Tests;
public class LibraryImportServiceMaterializeTests : IDisposable {
    private readonly string _root =
        Combine(GetTempPath(), "maki-import-materialize-" + Guid.NewGuid().ToString("N")[..8]);
    public LibraryImportServiceMaterializeTests() => Directory.CreateDirectory(_root);
    public void Dispose() {
        if (Directory.Exists(_root)) { Directory.Delete(_root, recursive: true); }
    }
    private static List<string> Materialize(string targetDir) { var service = new LibraryImportService(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, NullLogger<LibraryImportService>.Instance); return service.MaterializeComics(targetDir).Files; }
    [Fact] public void ANestedPdfIsLeftInPlaceRatherThanCopiedToTheTopLevel() {
        var subDir = Combine(_root, "v01");
        Directory.CreateDirectory(subDir);
        var nested = Combine(subDir, "Look Back.pdf");
        PdfFixture.Write(nested, count: 1);
        var files = Materialize(_root);
        Equal(nested, Single(files));
        False(File.Exists(Combine(_root, "Look Back.pdf")));
    }
    [Fact] public void ARenameTargetIsFreeOnlyWhenNoOtherFolderHoldsTheName() {
        var source = Combine(_root, "berserk");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(Combine(_root, "Taken"));
        True(LibraryImportService.RenameTargetFree(_root, source, "Berserk [mb-1]"));
        True(LibraryImportService.RenameTargetFree(_root, source, "berserk"));
        False(LibraryImportService.RenameTargetFree(_root, source, "Taken"));
    }
}
