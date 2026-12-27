using System.IO.Compression;
using Maki.Core.Io;
using Maki.Core.Reading;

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

    /// <summary>Whether any page of the zip needs a password. False when the file cannot be read as a zip.</summary>
    public static bool IsEncryptedZip(string path)
    {
        try
        {
            using var zip = LegacyText.OpenZip(path);
            return HasEncryptedPage(zip);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool HasEncryptedPage(ZipArchive zip) =>
        zip.Entries.Any(e => e.IsEncrypted && CbzReader.IsImage(e.FullName));

    public static bool Is(Exception ex) => ex is InvalidDataException && ex.Data[MarkerKey] is true;
}
