namespace Maki.Core.Import;

// Marks sealed InvalidDataException via Exception.Data so callers check Is() instead of English messages.
internal static class EncryptedArchive
{
    private const string MarkerKey = "Maki.EncryptedArchive";

    public static InvalidDataException Exception(string archivePath)
    {
        var ex = new InvalidDataException($"Archive {Path.GetFileName(archivePath)} is encrypted");
        ex.Data[MarkerKey] = true;
        return ex;
    }

    public static bool Is(Exception ex) => ex is InvalidDataException && ex.Data[MarkerKey] is true;
}
