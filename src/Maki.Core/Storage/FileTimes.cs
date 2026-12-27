namespace Maki.Core.Storage;

public static class FileTimes
{
    /// <summary>
    /// Sets a file's write time where the file system lets it. A share that maps every file to one user refuses it
    /// to anybody else, on files that can be written and renamed all the same.
    /// </summary>
    public static bool TryStamp(string path, DateTime utc)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, utc);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
