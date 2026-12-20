namespace Maki.Core.Import;

internal static class EncryptedArchive {
    const string MarkerKey = "Maki.EncryptedArchive";
    public static InvalidDataException Exception(string archivePath) {
        var ex = new InvalidDataException($"Archive {Path.GetFileName(archivePath)} is encrypted");
        ex.Data[MarkerKey] = true;
        return ex;
    }

    public static bool Is(Exception ex) => ex is InvalidDataException && ex.Data[MarkerKey] is true;
}
