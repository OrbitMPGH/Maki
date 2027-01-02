using System.Security.Cryptography;
using System.Text;
using Maki.Core.Io;
using Maki.Core.Naming;
using Maki.Core.Paths;

namespace Maki.Api.Services;

/// <summary>
/// Moves a whole series folder between root folders, which routinely sit on different volumes. A copy is made under a
/// name of its own, the original then steps aside, the copy takes its place, and only then is the original deleted.
/// So <see cref="Undo"/> can tell from the names alone how far it got, and never takes a folder somebody else made at
/// the destination for its own copy.
/// </summary>
internal static class FolderMover
{
    /// <summary>
    /// <see cref="Directory.Move"/> only works within one volume, so this falls back to a copy and a delete.
    /// <paramref name="destination"/> must not exist.
    /// </summary>
    public static void Move(string source, string destination, Action<string, string> move, Action<string> delete)
    {
        if (Directory.Exists(destination))
        {
            throw new IOException($"{destination} already exists");
        }

        var held = HasEntries(source);
        try
        {
            move(source, destination);
            return;
        }
        catch (IOException)
        {
            // A share can report a failure for a move that happened (an NFS retransmit), and its cached listing can
            // still show the old name, with nothing in it.
            if (Landed(source, destination) || (held && Directory.Exists(destination) && !HasEntries(source)))
            {
                return;
            }

            if (Directory.Exists(destination) || !Directory.Exists(source))
            {
                throw;
            }

            // Likely cross-volume; fall through to copy+delete.
        }

        var staged = StagedName(destination);
        var aside = AsideName(source);
        if (Directory.Exists(aside))
        {
            throw new IOException($"{aside} is still there from a move that did not finish");
        }

        try
        {
            if (Directory.Exists(staged))
            {
                ForceDelete.Folder(staged);
            }

            Copy(source, staged);
            Rename(source, aside);
            Rename(staged, destination);
        }
        catch
        {
            if (Directory.Exists(aside) && !Directory.Exists(source))
            {
                Directory.Move(aside, source);
            }

            if (Directory.Exists(source) && Directory.Exists(staged))
            {
                ForceDelete.Folder(staged);
            }

            throw;
        }

        // Asked once more at the last moment: nothing brings the original back after this. It is still whole here, so
        // it goes back as it is, and what is left of the copy stays for somebody to look at.
        if (FirstMissing(aside, destination) is { } missing)
        {
            Directory.Move(aside, source);
            throw new IOException($"{missing} is not whole in {destination}; kept the original");
        }

        try
        {
            delete(aside);
        }
        catch
        {
            // Gone for good, or its share is: either way the complete copy is the one to keep.
            if (Landed(aside, destination))
            {
                return;
            }

            // Some of the original may already be gone. The copy is complete, so the folder is made whole at its old
            // path for the caller's rollback rather than split across two roots.
            TakeBack(destination, aside);
            Directory.Move(aside, source);
            throw;
        }
    }

    /// <summary>
    /// Puts a folder back that <see cref="Move"/> moved, or was moving when the process ended.
    /// </summary>
    /// <param name="landed">
    /// Whether the move is known to have finished. Without that, a folder at each place means it never began, and the
    /// one at <paramref name="to"/> is somebody else's.
    /// </param>
    /// <returns>False when there is nothing at either place.</returns>
    public static bool Undo(string from, string to, bool landed)
    {
        var staged = StagedName(to);
        var aside = AsideName(from);
        if (Directory.Exists(staged))
        {
            if (Directory.Exists(aside))
            {
                PutBack(aside, from);
            }

            if (!Directory.Exists(from))
            {
                throw new IOException($"{from} is gone; kept the copy at {staged}");
            }

            ForceDelete.Folder(staged);
            return true;
        }

        if (Directory.Exists(aside))
        {
            if (Directory.Exists(to))
            {
                TakeBack(to, aside);
            }

            PutBack(aside, from);
            return true;
        }

        if (!Directory.Exists(to))
        {
            return Directory.Exists(from);
        }

        if (Directory.Exists(from))
        {
            if (landed)
            {
                Merge(to, from);
            }

            return true;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(from)!);
        try
        {
            Directory.Move(to, from);
        }
        catch (IOException) when (Directory.Exists(to) && !Directory.Exists(from))
        {
            TakeBack(to, aside);
            Directory.Move(aside, from);
        }

        return true;
    }

    /// <summary>
    /// Moves the files of <paramref name="source"/> into a folder made at their old place since. A file whose name is
    /// taken there goes beside it under a free one, unless it is the same.
    /// </summary>
    public static void Merge(string source, string target)
    {
        if (LibraryPaths.IsSameDirectory(source, target))
        {
            return;
        }

        Directory.CreateDirectory(target);
        foreach (var file in Directory.GetFiles(source))
        {
            PlaceBeside(file, Path.Combine(target, Path.GetFileName(file)));
        }

        foreach (var dir in Directory.GetDirectories(source))
        {
            Merge(dir, Path.Combine(target, Path.GetFileName(dir)));
        }

        if (!HasEntries(source))
        {
            Directory.Delete(source);
        }
    }

    /// <summary>
    /// Moves a file to <paramref name="to"/>, or to a free name beside it when a different file is there. Goes when the
    /// same file is there already.
    /// </summary>
    public static void PlaceBeside(string file, string to)
    {
        if (File.Exists(to) && FileIdentity.Compare(file, to) == FileSameness.Different && SameBytes(file, to))
        {
            ForceDelete.File(file);
            return;
        }

        var free = to;
        for (var i = 2; File.Exists(free); i++)
        {
            free = Path.Combine(Path.GetDirectoryName(to)!, FileNameSanitizer.WithMark(Path.GetFileName(to), $" ({i})"));
        }

        UpgradeTrash.PlaceFile(file, free);
    }

    public static bool SameBytes(string a, string b)
    {
        using var first = File.OpenRead(a);
        using var second = File.OpenRead(b);
        return first.Length == second.Length && SHA256.HashData(first).AsSpan().SequenceEqual(SHA256.HashData(second));
    }

    /// <summary>Where the copy grows. Hidden, so no scan takes it for a series, and short, so any folder name fits.</summary>
    internal static string StagedName(string destination) => Beside(destination, ".maki-copy-");

    /// <summary>Where the original waits for its deletion.</summary>
    internal static string AsideName(string source) => Beside(source, ".maki-moved-");

    private static string Beside(string folder, string prefix)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return Path.Combine(Path.GetDirectoryName(full)!,
            prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(full))))[..16]);
    }

    private static void PutBack(string aside, string from)
    {
        if (Directory.Exists(from))
        {
            Merge(aside, from);
        }
        else
        {
            Directory.Move(aside, from);
        }
    }

    private static void Rename(string from, string to)
    {
        try
        {
            Directory.Move(from, to);
        }
        catch (IOException) when (Landed(from, to))
        {
        }
    }

    /// <summary>
    /// What the original misses comes back out of the copy, and the copy goes once the original has all of it. The copy
    /// was whole when it took its place, so a file that differs now was changed there since and is kept beside.
    /// </summary>
    private static void TakeBack(string copy, string original)
    {
        RestoreMissing(copy, original);
        foreach (var file in Directory.GetFiles(copy, "*", SearchOption.AllDirectories))
        {
            var kept = Path.Combine(original, Path.GetRelativePath(copy, file));
            if (UpgradeTrash.StampOf(kept) is not { } there || UpgradeTrash.StampOf(file) is not { } here)
            {
                throw new IOException($"{kept} is not there; kept the copy at {copy}");
            }

            // A copy keeps the write time, to the two seconds some file systems round it to.
            if (there.Length != here.Length || (there.Written - here.Written).Duration() > TimeSpan.FromSeconds(2))
            {
                PlaceBeside(file, kept);
            }
        }

        try
        {
            ForceDelete.Folder(copy);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The original is whole. Stopping here would leave it under its waiting name, where nothing finds it.
        }
    }

    /// <summary>The first file of <paramref name="original"/> that <paramref name="copy"/> lacks or holds at another length.</summary>
    internal static string? FirstMissing(string original, string copy) =>
        Directory.EnumerateFiles(original, "*", SearchOption.AllDirectories)
            .Select(file => (Path: Path.GetRelativePath(original, file), Stamp: UpgradeTrash.StampOf(file)))
            .FirstOrDefault(f => UpgradeTrash.StampOf(Path.Combine(copy, f.Path))?.Length is not { } length || length != f.Stamp?.Length)
            .Path;

    private static bool Landed(string source, string destination) =>
        !Directory.Exists(source) && Directory.Exists(destination);

    private static bool HasEntries(string folder) =>
        Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any();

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
            var partial = UpgradeTrash.StagedName(target);
            ForceDelete.File(partial);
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
