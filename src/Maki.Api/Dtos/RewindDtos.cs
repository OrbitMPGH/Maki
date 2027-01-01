namespace Maki.Api.Dtos;

/// <summary>
/// One year or one month of one reader's reading, down to the single chapter. Rewind draws a piece per chapter and
/// works every number it shows out of <see cref="Reads"/>, so the pictures and the words cannot disagree.
/// </summary>
/// <param name="FirstDay">
/// Where the year starts for this reader: 1 January, or the first day with a read event for somebody
/// whose history begins during the year. A month does the same from its 1st.
/// </param>
/// <param name="LastDay">31 December or the last of the month, or today while it is still running.</param>
/// <param name="Reads">
/// In the order they were read: series index, day counted from <see cref="FirstDay"/>, minute of the day
/// and how many chapters that event stands for. Volumes of a series without chapter numbers count one each.
/// </param>
/// <param name="Month">1 to 12 for a month's Rewind, null for a year's.</param>
public record RewindDto(
    int Year,
    DateOnly FirstDay,
    DateOnly LastDay,
    int Chapters,
    int Volumes,
    int ReadingSeconds,
    IReadOnlyList<RewindSeriesDto> Series,
    IReadOnlyList<int[]> Reads,
    int? Month = null);

/// <param name="SeriesId">Null once the series has left the library, or when the caller cannot see it.</param>
/// <param name="CoverUrl">On MangaBaka's servers once the series has left the library. Null when the caller cannot see it.</param>
/// <param name="Left">Chapters Maki knows of that the reader has not read. Null for a series that is gone.</param>
/// <param name="Mature">
/// Erotica or pornographic. Null while no rating is known: before the first metadata refresh, and once the
/// series is gone. Only a series that is known not to be goes on the picture people share.
/// </param>
/// <param name="Started">The first read of this series fell in the year, or in the month.</param>
/// <param name="CommunityRating">MangaBaka's average out of ten, null without the local catalogue.</param>
public record RewindSeriesDto(
    int? SeriesId,
    string Title,
    string? CoverUrl,
    int? Left,
    IReadOnlyList<string> Genres,
    bool? Mature,
    bool Finished,
    bool Started,
    double? Rating,
    double? CommunityRating);

/// <summary>Whether Home offers a Rewind right now, and how far the reader got with it.</summary>
/// <param name="Page">The page they closed Rewind on, null before the first play and once it was watched.</param>
public record RewindCardDto(bool Show, int Year, bool Watched, string? Page);

/// <summary>One card of the shelf at the end of Stats: a year, or a finished month, with enough read to play.</summary>
/// <param name="Month">Null for a year.</param>
/// <param name="Chapters">Volumes counted in, as in the Rewind itself.</param>
/// <param name="Covers">At most four, most read first. Series that are gone or out of the caller's reach have none.</param>
/// <param name="Running">The year is not over yet.</param>
/// <param name="New">It is over and the caller never played it. Never set on another reader's shelf.</param>
public record RewindShelfItemDto(int Year, int? Month, int Chapters, IReadOnlyList<string> Covers, bool Running, bool New);
