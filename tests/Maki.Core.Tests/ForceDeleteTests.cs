using Maki.Core.Io;

namespace Maki.Core.Tests;

public sealed class ForceDeleteTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("maki-force-delete-").FullName;

    public void Dispose()
    {
        if (Directory.Exists(_temp))
        {
            ForceDelete.Folder(_temp);
        }
    }

    private string ReadOnly(params string[] path)
    {
        var file = Path.Combine([_temp, .. path]);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "cbz");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        return file;
    }

    [Fact]
    public void A_read_only_file_goes()
    {
        var file = ReadOnly("1.cbz");

        ForceDelete.File(file);
        ForceDelete.File(file);

        Assert.False(File.Exists(file));
    }

    [Fact]
    public void A_folder_goes_with_the_read_only_files_in_it()
    {
        ReadOnly("Berserk", "1.cbz");
        ReadOnly("Berserk", "deep", "2.cbz");

        ForceDelete.Folder(Path.Combine(_temp, "Berserk"));

        Assert.False(Directory.Exists(Path.Combine(_temp, "Berserk")));
    }

    [Fact]
    public void What_is_not_read_only_and_cannot_go_still_throws()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var file = Path.Combine(_temp, "held.cbz");
        using var held = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None);

        Assert.Throws<IOException>(() => ForceDelete.File(file));
        Assert.Throws<IOException>(() => ForceDelete.Folder(_temp));
    }
}
