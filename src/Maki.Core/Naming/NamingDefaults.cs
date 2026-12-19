using Maki.Core.Quality;

namespace Maki.Core.Naming;

public static class NamingDefaults
{
    public const string SeriesFolderFormat = "{Series TitleYear}";
    public const string ChapterFormat = "{Series Title} {Chapter VolChap}{Chapter OneShotSuffix}";
    public const string ChapterExtension = ".cbz";

    public static NamingContext SampleContext() => new(
        new Series
        {
            Title = "The Series Title's!",
            SortTitle = "Series Title's!, The",
            OriginalTitle = "シリーズタイトル",
            Year = 2010,
            Type = SeriesTypes.Manga,
            Status = SeriesStatus.Ongoing,
            AuthorStory = "Author Name",
            Publisher = "Publisher Name, Second Publisher",
            MangaBakaId = 12345,
            MalId = 11223,
            AniListId = 54321,
            MangaDexUuid = "a1b2c3d4-e5f6-7890-abcd-ef1234567890",
            MangaUpdatesId = "abcdef12345",
            KitsuId = 998
        },
        new Chapter
        {
            Number = 24m, Volume = 3, Title = "The Chapter Title", Language = "en",
            ReleaseDate = new DateTime(2024, 5, 17, 0, 0, 0, DateTimeKind.Utc)
        },
        Group: "Group Name", Source: "Source Name", Tier: QualityTier.Official);

    public static NamingContext SampleUntitledContext()
    {
        var sample = SampleContext();
        return sample with
        {
            Chapter = new Chapter { Number = 24m, Language = "en", ReleaseDate = sample.Chapter!.ReleaseDate },
            ForDisplay = true
        };
    }

    public static NamingContext SampleOneShotContext()
    {
        var sample = SampleContext();
        return sample with
        {
            Chapter = new Chapter { Title = "The One-Shot", IsOneShot = true, Language = "en", ReleaseDate = sample.Chapter!.ReleaseDate },
            ForDisplay = true
        };
    }
}
