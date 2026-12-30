using System.Data;
using Microsoft.AspNetCore.Authorization;
using Maki.Api.Auth;
using Maki.Api.Dtos;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Controllers;

[ApiController]
[Route("api/v1/tags")]
public class TagsController(ILocalizer localizer, MakiDbContext db, TagService tagService) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        // Read the join table directly — the skip navigation would need SQL APPLY (unsupported).
        // The SeriesTag query filter keeps a restricted caller's counts to the grid they can see.
        var counts = await db.SeriesTags
            .GroupBy(x => x.TagId)
            .Select(g => new { TagId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TagId, x => x.Count, ct);

        var tags = await db.Tags.OrderBy(t => t.Label).ToListAsync(ct);
        if (!db.Scope.AllRootFolders)
        {
            // Tags are one namespace, but a label used only on series in folders the caller cannot open can
            // name one of them. Such a caller gets the tags in use on series they see, and unused ones.
            var used = (await db.SeriesTags.IgnoreQueryFilters().Select(x => x.TagId).Distinct().ToListAsync(ct))
                .ToHashSet();
            tags = tags.Where(t => counts.ContainsKey(t.Id) || !used.Contains(t.Id)).ToList();
        }

        return Ok(tags.Select(t => new TagDto(t.Id, t.Label, t.Color, counts.GetValueOrDefault(t.Id))));
    }

    /// <summary>
    /// Creates a tag, or returns the existing one when the label is already taken (compared
    /// case-insensitively). Idempotent on purpose: the series tag input creates as you type, and
    /// a 409 there would just mean the UI has to re-look-up the tag it already asked for.
    /// </summary>
    [Authorize(Policy = Policies.ManageTags)]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateTagRequest request, CancellationToken ct)
    {
        var label = request.Label?.Trim();
        if (string.IsNullOrEmpty(label))
        {
            return this.Fail(localizer, "error.tags.labelRequired");
        }

        var (tag, created) = await tagService.FindOrCreateAsync(label, request.Color, ct);
        return Ok(new TagDto(tag.Id, tag.Label, tag.Color, created ? 0 : await SeriesCount(tag.Id, ct)));
    }

    [Authorize(Policy = Policies.ManageTags)]
    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateTagRequest request, CancellationToken ct)
    {
        var tag = await db.Tags.FindAsync([id], ct);
        if (tag is null)
        {
            return NotFound();
        }

        if (request.Label?.Trim() is { Length: > 0 } label && !string.Equals(label, tag.Label, StringComparison.Ordinal))
        {
            label = TagService.Normalize(label);
            if (await tagService.OtherHasLabelAsync(id, label, ct))
            {
                return this.Fail(localizer, "error.tags.labelExists", new { label });
            }

            tag.Label = label;
        }

        if (request.Color is { Length: > 0 } color)
        {
            tag.Color = color;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (DbErrors.IsUniqueViolation(e))
        {
            // Another request took the label after the check.
            return this.Fail(localizer, "error.tags.labelExists", new { label = tag.Label });
        }

        SeriesPageSharedCache.InvalidateTags();
        return Ok(new TagDto(tag.Id, tag.Label, tag.Color, await SeriesCount(tag.Id, ct)));
    }

    /// <summary>
    /// Deletes the tag and unlinks it from every series (the join rows cascade). Refused while it is the only
    /// tag of a notification connection: one without tags covers every series, so the delete would widen it.
    /// </summary>
    [Authorize(Policy = Policies.ManageTags)]
    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        // Takes SQLite's write lock before the check, or two deletes at once could take both tags of a connection.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var tag = await db.Tags.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (tag is null)
        {
            return NotFound();
        }

        // Which connection is not said: only admins may see them, and managing tags takes less.
        if (await db.Notifications.AnyAsync(n => n.Tags.Count == 1 && n.Tags.Any(t => t.TagId == id), ct))
        {
            return this.Fail(localizer, "error.tags.onlyTagOfNotification", new { label = tag.Label });
        }

        db.Tags.Remove(tag);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        SeriesPageSharedCache.InvalidateTags();
        return NoContent();
    }

    /// <summary>Applies tag adds and removes across a set of series in one call.</summary>
    [Authorize(Policy = Policies.ManageTags)]
    [HttpPost("bulk")]
    public async Task<IActionResult> Bulk([FromBody] BulkTagRequest request, CancellationToken ct)
    {
        var add = request.Add ?? [];
        var remove = request.Remove ?? [];
        if (request.SeriesIds.Count == 0 || (add.Count == 0 && remove.Count == 0))
        {
            return Ok(new { updated = 0 });
        }

        var wanted = add.Concat(remove).Distinct().ToList();
        if (await db.Tags.CountAsync(t => wanted.Contains(t.Id), ct) != wanted.Count)
        {
            return this.Fail(localizer, "error.tags.unknownTagIds");
        }

        var updated = await TagService.SaveLinksAsync(db, async () =>
        {
            var known = await db.Tags.Where(t => add.Contains(t.Id)).ToListAsync(ct);
            var series = await db.Series
                .Include(s => s.UserTags)
                .Where(s => request.SeriesIds.Contains(s.Id))
                .ToListAsync(ct);

            foreach (var s in series)
            {
                s.UserTags.AddRange(known.Where(tag => s.UserTags.All(t => t.Id != tag.Id)).ToList());
                s.UserTags.RemoveAll(t => remove.Contains(t.Id));
            }

            await db.SaveChangesAsync(ct);
            return series.Count;
        });
        SeriesPageSharedCache.InvalidateTags();
        return Ok(new { updated });
    }

    private Task<int> SeriesCount(int tagId, CancellationToken ct) =>
        db.SeriesTags.CountAsync(x => x.TagId == tagId, ct);
}
