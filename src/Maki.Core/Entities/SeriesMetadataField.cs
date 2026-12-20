namespace Maki.Core.Entities;

[Flags]
public enum SeriesMetadataField {
    None = 0, Title = 1, Overview = 2, Status = 4, TotalChapters = 8, TotalVolumes = 16, Genres = 32, Cover = 64, Year = 128,
    AuthorStory = 256, AuthorArt = 512, Publisher = 1024, AltTitles = 2048, SortTitle = 4096, Type = 8192, ContentRating = 16384}
