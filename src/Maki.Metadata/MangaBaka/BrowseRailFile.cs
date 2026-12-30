using System.Globalization;
using Maki.Core.Entities;

namespace Maki.Metadata.MangaBaka;

/// <summary>What a set of rails was built from.</summary>
/// <param name="Source">The dump file, <see cref="SnapshotFormats.Rails"/>, and the rail spec identity.</param>
/// <param name="Day">The UTC day, which only the New rail depends on: it leaves out dates after today.</param>
public sealed record BrowseRailStamp(string Source, string Day);

/// <summary>One finished Discover browse rail as <see cref="BrowseRailFile"/> keeps it.</summary>
public sealed record SavedBrowseRail(
    string Key, string Title, string Feed, string? Genre, IReadOnlyList<MangaBakaRecommendation> Items);

/// <summary>
/// The shared Discover rails written beside the catalogue snapshot, so a restart does not scan a cold
/// dump for rails it had already built.
/// <para>
/// A file is read only under the same dump file, <see cref="SnapshotFormats.Rails"/>, and caller rail
/// spec identity so saved rails survive unrelated updates. With the day it was built on, which comes
/// back with it, those are all the rails depend on.
/// </para>
/// </summary>
public sealed class BrowseRailFile(MangaBakaDumpOptions options)
{
    private const ulong Magic = 0x0053_4C49_4152_4B4D; // "MKRAILS"

    internal TimeProvider Time { get; init; } = TimeProvider.System;

    internal string PathFor(string name) =>
        Path.Combine(options.SnapshotDirectory ?? Path.GetDirectoryName(options.DatabasePath) ?? ".",
            $"{Path.GetFileNameWithoutExtension(options.DatabasePath)}.{name}.rails");

    /// <summary>What rails built right now depend on, or null without a dump.</summary>
    /// <param name="build">Stable identity of the caller's rail specification (such as rail list and depth).</param>
    public BrowseRailStamp? CurrentStamp(string build)
    {
        if (string.IsNullOrEmpty(options.DatabasePath))
        {
            return null;
        }

        var dump = new FileInfo(options.DatabasePath);
        return dump.Exists
            ? new BrowseRailStamp(
                string.Create(CultureInfo.InvariantCulture,
                    $"{SnapshotFormats.Rails}|{build}|{dump.LastWriteTimeUtc.Ticks}:{dump.Length}"),
                Time.GetUtcNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
            : null;
    }

    /// <summary>The saved rails and the day they were built on.</summary>
    public (string Day, IReadOnlyList<SavedBrowseRail> Rails)? TryRead(string name, string source)
    {
        try
        {
            var day = string.Empty;
            var rails = SnapshotFile.Load(PathFor(name), Magic, $"{name}|{source}", reader =>
            {
                day = reader.ReadString();
                return ReadRails(reader);
            });
            return rails is null ? null : (day, rails);
        }
        catch (Exception)
        {
            // Damage can surface as nearly anything, a FormatException from a string's length included.
            return null;
        }
    }

    /// <summary>False when a card carries something this file does not keep; nothing is written then.</summary>
    public bool Save(string name, BrowseRailStamp stamp, IReadOnlyList<SavedBrowseRail> rails)
    {
        if (rails.SelectMany(r => r.Items).Any(card => card != Kept(card)))
        {
            return false;
        }

        SnapshotFile.Save(PathFor(name), Magic, $"{name}|{stamp.Source}", writer =>
        {
            writer.Write(stamp.Day);
            writer.Write(rails.Count);
            foreach (var rail in rails)
            {
                writer.Write(rail.Key);
                writer.Write(rail.Title);
                writer.Write(rail.Feed);
                Write(writer, rail.Genre);
                writer.Write(rail.Items.Count);
                foreach (var card in rail.Items)
                {
                    WriteCard(writer, card);
                }
            }
        });
        return true;
    }

    /// <summary>The card with only the fields <see cref="WriteCard"/> writes.</summary>
    private static MangaBakaRecommendation Kept(MangaBakaRecommendation card) => new(
        card.ProviderId, card.Title, card.CoverUrl, card.Year, card.Description, card.Status, card.Rating,
        card.TotalChapters, [], [], false, null, null,
        ThumbUrl: card.ThumbUrl, ThumbUrlHiDpi: card.ThumbUrlHiDpi, ThumbHash: card.ThumbHash)
    {
        Climb = card.Climb,
    };

    private static void WriteCard(BinaryWriter writer, MangaBakaRecommendation card)
    {
        writer.Write(card.ProviderId);
        writer.Write(card.Title);
        Write(writer, card.CoverUrl);
        Write(writer, card.Year);
        Write(writer, card.Description);
        writer.Write((int)card.Status);
        writer.Write(card.Rating is not null);
        writer.Write(card.Rating ?? 0);
        Write(writer, card.TotalChapters);
        Write(writer, card.ThumbUrl);
        Write(writer, card.ThumbUrlHiDpi);
        Write(writer, card.ThumbHash);
        Write(writer, card.Climb);
    }

    private static MangaBakaRecommendation ReadCard(BinaryReader reader)
    {
        var id = reader.ReadString();
        var title = reader.ReadString();
        var cover = ReadText(reader);
        var year = ReadNumber(reader);
        var description = ReadText(reader);
        var status = (SeriesStatus)reader.ReadInt32();
        var rated = reader.ReadBoolean();
        var rating = reader.ReadDouble();
        var chapters = ReadNumber(reader);
        return new MangaBakaRecommendation(
            id, title, cover, year, description, status, rated ? rating : null, chapters, [], [], false, null, null,
            ThumbUrl: ReadText(reader), ThumbUrlHiDpi: ReadText(reader), ThumbHash: ReadText(reader))
        {
            Climb = ReadNumber(reader),
        };
    }

    private static List<SavedBrowseRail> ReadRails(BinaryReader reader)
    {
        var rails = new List<SavedBrowseRail>();
        for (var left = SnapshotFile.ReadCount(reader); left > 0; left--)
        {
            var (key, title, feed, genre) = (reader.ReadString(), reader.ReadString(), reader.ReadString(), ReadText(reader));
            var items = new List<MangaBakaRecommendation>();
            for (var cards = SnapshotFile.ReadCount(reader); cards > 0; cards--)
            {
                items.Add(ReadCard(reader));
            }

            rails.Add(new SavedBrowseRail(key, title, feed, genre, items));
        }

        return rails;
    }

    private static void Write(BinaryWriter writer, string? text)
    {
        writer.Write(text is not null);
        if (text is not null)
        {
            writer.Write(text);
        }
    }

    private static string? ReadText(BinaryReader reader) => reader.ReadBoolean() ? reader.ReadString() : null;

    private static void Write(BinaryWriter writer, int? number)
    {
        writer.Write(number is not null);
        writer.Write(number ?? 0);
    }

    private static int? ReadNumber(BinaryReader reader)
    {
        var known = reader.ReadBoolean();
        var number = reader.ReadInt32();
        return known ? number : null;
    }
}
