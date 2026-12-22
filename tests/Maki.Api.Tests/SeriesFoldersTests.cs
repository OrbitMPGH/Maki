using Maki.Api.Services;
using Maki.Core.Entities;

namespace Maki.Api.Tests;

/// <summary>Which folders a rescan, delete or move of one series may reach into.</summary>
public class SeriesFoldersTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Files_in_the_series_own_folder_give_that_folder_only()
    {
        Assert.Equal(["Mine"], await FoldersOf("Mine/ch1.cbz", "Mine/ch2.cbz"));
    }

    [Fact]
    public async Task A_folder_the_files_were_adopted_from_counts_and_another_series_folder_does_not()
    {
        Assert.Equal(["Mine", "Old name", "Older name"],
            await FoldersOf("Old name/ch1.cbz", "Theirs/ch2.cbz", "Mine/ch3.cbz", "Old name/ch4.cbz", "Older name/ch5.cbz"));
    }

    private async Task<List<string>> FoldersOf(params string[] files)
    {
        await using var db = _db.NewContext();
        var root = new RootFolder { Path = "/library" };
        var mine = new Series { Title = "Mine", FolderName = "Mine", RootFolder = root };
        db.Series.AddRange(mine, new Series { Title = "Theirs", FolderName = "Theirs", RootFolder = root });
        await db.SaveChangesAsync();
        foreach (var file in files)
        {
            db.ChapterFiles.Add(new ChapterFile
            {
                SeriesId = mine.Id, RelativePath = file.Replace('/', Path.DirectorySeparatorChar),
            });
        }

        await db.SaveChangesAsync();
        return await SeriesFolders.ForAsync(db, mine, default);
    }
}
