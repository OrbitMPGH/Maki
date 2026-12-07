namespace Maki.Core.Import;

/// <summary>
/// Native 7-Zip found a password-protected archive. <see cref="InvalidDataException"/> is sealed and
/// callers catch exactly that type, so the exception carries a marker in <see cref="Exception.Data"/>
/// that <see cref="Is"/> reads instead of matching its English message.
/// </summary>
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
