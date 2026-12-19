using Maki.Core.Scrobbling;

namespace Maki.Core.Kavita;

public static class KavitaProgress
{
    private const double Sentinel = 10000;

    public record SeriesProgress(double MaxChapter, double MaxVolume, int ReadPages)
    {
        public IReadOnlyList<(decimal From, decimal To)> Chapters { get; init; } = [];
        public IReadOnlyList<(int From, int To)> Volumes { get; init; } = [];
        public bool IsEmpty => Chapters.Count == 0 && Volumes.Count == 0;
        public bool CoversChapter(decimal number) => Chapters.Any(r => r.From <= number && number <= r.To);
        public bool CoversVolume(int from, int to) => Volumes.Contains((from, to));
    }

    // Id is last and defaulted to keep existing positional test construction working.
    public record KavitaChapterDto(
        [property: JsonPropertyName("number"), JsonConverter(typeof(LenientDoubleConverter))] double? Number,
        [property: JsonPropertyName("maxNumber"), JsonConverter(typeof(LenientDoubleConverter))] double? MaxNumber,
        [property: JsonPropertyName("pages")] int Pages,
        [property: JsonPropertyName("pagesRead")] int PagesRead,
        [property: JsonPropertyName("isSpecial")] bool IsSpecial,
        [property: JsonPropertyName("id")] int Id = 0);

    public record KavitaVolumeDto(
        [property: JsonPropertyName("number"), JsonConverter(typeof(LenientDoubleConverter))] double? Number,
        [property: JsonPropertyName("maxNumber"), JsonConverter(typeof(LenientDoubleConverter))] double? MaxNumber,
        [property: JsonPropertyName("pages")] int Pages,
        [property: JsonPropertyName("pagesRead")] int PagesRead,
        [property: JsonPropertyName("chapters")] List<KavitaChapterDto>? Chapters,
        [property: JsonPropertyName("id")] int Id = 0);

    public class LenientDoubleConverter : JsonConverter<double?>
    {
        public override double? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType switch
            {
                JsonTokenType.Number => reader.GetDouble(),
                JsonTokenType.String when double.TryParse(reader.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) => value,
                _ => null,
            };

        public override void Write(Utf8JsonWriter writer, double? value, JsonSerializerOptions options)
        {
            if (value is { } v) writer.WriteNumberValue(v);
            else writer.WriteNullValue();
        }
    }

    private static bool Countable(double? n) => n is > 0 and < Sentinel;

    public static SeriesProgress Compute(
        IEnumerable<KavitaVolumeDto> volumes,
        IReadOnlyDictionary<int, VolumeChapterProgress.ChapterFileBoundaries>? boundariesByVolume = null)
    {
        var (maxCh, maxVol, readPages) = (0.0, 0.0, 0);
        List<(decimal, decimal)> chapterRanges = [];
        List<(int, int)> volumeRanges = [];

        foreach (var vol in volumes)
        {
            var chapters = vol.Chapters ?? [];
            var volPagesRead = 0;
            foreach (var ch in chapters)
            {
                volPagesRead += ch.PagesRead;
                if (ch.IsSpecial || ch.Pages <= 0 || ch.PagesRead < ch.Pages)
                    continue;
                var hi = ch.MaxNumber ?? ch.Number;
                if (!Countable(hi))
                    continue;
                var lo = Countable(ch.Number) && ch.Number <= hi ? ch.Number!.Value : hi!.Value;
                chapterRanges.Add(((decimal)lo, (decimal)hi!.Value));
                maxCh = Math.Max(maxCh, hi.Value);
            }

            if (chapters.Count == 0)
                volPagesRead = vol.PagesRead;
            readPages += volPagesRead;

            var vnum = vol.MaxNumber ?? vol.Number;
            if (!Countable(vnum))
                continue;

            if (vol.Pages > 0 && Math.Max(volPagesRead, vol.PagesRead) >= vol.Pages)
            {
                maxVol = Math.Max(maxVol, vnum!.Value);
                var vlo = Countable(vol.Number) && vol.Number <= vnum ? vol.Number!.Value : vnum!.Value;
                if (vlo == Math.Floor(vlo) && vnum == Math.Floor(vnum!.Value))
                    volumeRanges.Add(((int)vlo, (int)vnum.Value));
            }

            if (boundariesByVolume is null || vnum != Math.Floor(vnum!.Value)
                || !boundariesByVolume.TryGetValue((int)vnum.Value, out var b) || b.Boundaries.Count == 0)
                continue;

            var totalPages = b.TotalPages > 0 ? b.TotalPages : vol.Pages;
            if (totalPages <= 0)
                continue;

            decimal? reached = null;
            for (var i = 0; i < b.Boundaries.Count; i++)
            {
                var endExclusive = i + 1 < b.Boundaries.Count ? b.Boundaries[i + 1].PageIndex : totalPages;
                if (volPagesRead >= endExclusive)
                    reached = b.Boundaries[i].Chapter;
            }

            if (reached is { } r)
            {
                chapterRanges.Add((b.Boundaries[0].Chapter, r));
                maxCh = Math.Max(maxCh, (double)r);
            }
        }

        return new(maxCh, maxVol, readPages) { Chapters = chapterRanges, Volumes = volumeRanges };
    }
}
