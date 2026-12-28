using Maki.Core.Paths;

namespace Maki.Api.Services;

/// <summary>Moves a whole series folder between root folders, which routinely sit on different volumes.</summary>
internal static class FolderMover
{
    /// <summary>
    /// <see cref="Directory.Move"/> only works within one volume, so this falls back to a recursive copy and a delete.
    /// <paramref name="destination"/> must not exist.
    /// </summary>
    public static void Move(string source, string destination, Action<string, string> move, Action<string> delete)
    {
        try
        {
            move(source, destination);
            return;
        }
        catch (IOException)
        {
            // A share can report a failure for a move that happened (an NFS retransmit). Nothing was at the
            // destination before, so a folder there now holds the series: copying onto it would fail, and
            // clearing up after that would delete the only copy.
            if (Landed(source, destination))
            {
                return;
            }

            if (Directory.Exists(destination) || !Directory.Exists(source))
            {
                throw;
            }

            // Likely cross-volume; fall through to copy+delete.
        }

        try
        {
            Copy(source, destination);
        }
        catch
        {
            // The source is untouched until the copy completes, so a half-written copy can go, but only
            // while the source is still there to be the whole one.
            if (Directory.Exists(source) && Directory.Exists(destination))
            {
                Directory.Delete(destination, recursive: true);
            }

            throw;
        }

        try
        {
            delete(source);
        }
        catch
        {
            // Gone for good, or its share is: either way the complete copy is the one to keep.
            if (Landed(source, destination))
            {
                return;
            }

            // Some of the source is already gone. The copy is complete, so the folder is made whole at its old path
            // for the caller's rollback rather than split across two roots.
            TakeBack(destination, source);
            throw;
        }
    }

    /// <summary>
    /// Undoes a copy that was cut off, before or after the original began to go: what the original misses comes back
    /// out of the copy, and the copy goes once the original has all of it. Throws <see cref="IOException"/> otherwise.
    /// </summary>
    public static void TakeBack(string copy, string original)
    {
        RestoreMissing(copy, original);
        foreach (var file in Directory.EnumerateFiles(copy, "*", SearchOption.AllDirectories))
        {
            // The file being copied when it was cut off is shorter than its original.
            var kept = new FileInfo(Path.Combine(original, Path.GetRelativePath(copy, file)));
            if (!kept.Exists || kept.Length < new FileInfo(file).Length)
            {
                throw new IOException($"{kept.FullName} is not whole; kept the copy at {copy}");
            }
        }

        Directory.Delete(copy, recursive: true);
    }

    private static bool Landed(string source, string destination) =>
        !Directory.Exists(source) && Directory.Exists(destination);

    private static void RestoreMissing(string copy, string original)
    {
        Directory.CreateDirectory(original);
        foreach (var file in Directory.GetFiles(copy))
        {
            var target = Path.Combine(original, Path.GetFileName(file));
            if (File.Exists(target))
            {
                continue;
            }

            // Under another name until it is whole, or a second cut-off would leave a short file that looks restored.
            var partial = Path.Combine(original, "." + Path.GetFileName(target) + ".maki-replace");
            File.Copy(file, partial, overwrite: true);
            File.Move(partial, target);
        }

        foreach (var dir in Directory.GetDirectories(copy))
        {
            RestoreMissing(dir, Path.Combine(original, Path.GetFileName(dir)));
        }
    }

    private static void RefuseLink(string path)
    {
        if (LibraryPaths.IsLink(path))
        {
            throw new IOException($"Refusing to copy the symbolic link or junction {path}");
        }
    }

    private static void Copy(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
        {
            RefuseLink(file);
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var dir in Directory.GetDirectories(source))
        {
            RefuseLink(dir);
            Copy(dir, Path.Combine(destination, Path.GetFileName(dir)));
        }
    }
}
