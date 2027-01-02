using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>User tag writes shared by <c>TagsController</c> and the Mihon import.</summary>
public class TagService(MakiDbContext db)
{
    private static readonly string[] Palette =
        ["blue", "grape", "teal", "orange", "violet", "cyan", "pink", "lime", "indigo", "red"];

    /// <summary>One spelling for a label typed or pasted with separate accents, as macOS writes them.</summary>
    public static string Normalize(string label)
    {
        try
        {
            return label.Normalize();
        }
        catch (ArgumentException)
        {
            // Half of a surrogate pair.
            return label;
        }
    }

    /// <summary>The tag with this label in any capitals. Compared here because SQLite's NOCASE folds only A to Z.</summary>
    public async Task<Tag?> FindAsync(string label, CancellationToken ct)
    {
        label = Normalize(label);
        var id = (await db.Tags.AsNoTracking().Select(t => new { t.Id, t.Label }).ToListAsync(ct))
            .Where(t => string.Equals(Normalize(t.Label), label, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(t => t.Label == label)
            .ThenBy(t => t.Id)
            .Select(t => (int?)t.Id)
            .FirstOrDefault();
        return id is null ? null : await db.Tags.FirstOrDefaultAsync(t => t.Id == id, ct);
    }

    /// <summary>
    /// Whether a tag other than <paramref name="id"/> has this label in any capitals. Not
    /// <see cref="FindAsync"/>, which names one tag and may name this one while a twin exists.
    /// </summary>
    public async Task<bool> OtherHasLabelAsync(int id, string label, CancellationToken ct)
    {
        label = Normalize(label);
        return (await db.Tags.AsNoTracking().Where(t => t.Id != id).Select(t => t.Label).ToListAsync(ct))
            .Any(other => string.Equals(Normalize(other), label, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Finds the tag case-insensitively or creates it; a lost race re-reads the winner's row.</summary>
    public async Task<(Tag Tag, bool Created)> FindOrCreateAsync(string label, string? color, CancellationToken ct)
    {
        label = Normalize(label);
        var existing = await FindAsync(label, ct);
        if (existing is not null)
        {
            return (existing, false);
        }

        var tag = new Tag { Label = label, Color = color ?? Palette[ColorSlot(label)] };
        db.Tags.Add(tag);
        try
        {
            await db.SaveChangesAsync(ct);
            SeriesPageSharedCache.InvalidateTags();
            return (tag, true);
        }
        catch (DbUpdateException e) when (DbErrors.IsUniqueViolation(e))
        {
            db.Entry(tag).State = EntityState.Detached;
            return (await db.Tags.FirstAsync(t => t.Label == label, ct), false);
        }
    }

    /// <summary>Links the tags without touching ones already on the series. Returns how many were added.</summary>
    public async Task<int> AddToSeriesAsync(int seriesId, IEnumerable<int> tagIds, CancellationToken ct)
    {
        var wanted = tagIds.Distinct().ToList();
        for (var attempt = 0; ; attempt++)
        {
            var present = await db.SeriesTags
                .Where(x => x.SeriesId == seriesId && wanted.Contains(x.TagId))
                .Select(x => x.TagId)
                .ToListAsync(ct);
            var added = wanted.Except(present).Select(id => new SeriesTag { SeriesId = seriesId, TagId = id }).ToList();
            if (added.Count == 0)
            {
                return 0;
            }

            db.SeriesTags.AddRange(added);
            try
            {
                await db.SaveChangesAsync(ct);
                SeriesPageSharedCache.InvalidateTags();
                return added.Count;
            }
            catch (DbUpdateException e) when (attempt == 0 && DbErrors.IsUniqueViolation(e))
            {
                foreach (var row in added)
                {
                    db.Entry(row).State = EntityState.Detached;
                }
            }
        }
    }

    /// <summary>
    /// Runs a change to series tag links, and once more from a fresh read when another save of the same
    /// links got in between, as a double click on Save does.
    /// </summary>
    public static async Task<T> SaveLinksAsync<T>(MakiDbContext db, Func<Task<T>> change)
    {
        try
        {
            return await change();
        }
        catch (DbUpdateException e) when (e is DbUpdateConcurrencyException || DbErrors.IsUniqueViolation(e))
        {
            db.ChangeTracker.Clear();
            return await change();
        }
    }

    /// <summary>The labels of the series' user tags, for ComicInfo's SeriesGroup.</summary>
    public static Task<List<string>> LabelsForSeriesAsync(MakiDbContext db, int seriesId, CancellationToken ct) =>
        db.SeriesTags
            .Where(st => st.SeriesId == seriesId)
            .Join(db.Tags, st => st.TagId, t => t.Id, (_, t) => t.Label)
            .ToListAsync(ct);

    // Not string.GetHashCode: it is salted per process, so the colour would change on restart.
    private static int ColorSlot(string label)
    {
        var sum = 0;
        foreach (var c in label.ToLowerInvariant())
        {
            sum = (sum * 31 + c) % Palette.Length;
        }

        return sum;
    }
}
