using System.Text.Json;
using Maki.Api.Dtos;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Inbox;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Controllers;

/// <param name="ChapterId">The chapter to open: the one that arrived, or the first unread one where several did.</param>
/// <param name="Label">What <paramref name="ChapterId"/> is called, "Ch.12".</param>
/// <param name="Count">How many of the chapters that arrived are still to read.</param>
/// <param name="MessageIds">The unread notifications that opening the chapter answers.</param>
public record InboxToReadDto(
    int SeriesId, string Title, string? CoverUrl, int ChapterId, string Label, int Count, IReadOnlyList<int> MessageIds);

/// <param name="Total">Series with something new to read, of which <paramref name="Items"/> are the newest.</param>
public record InboxToReadPageDto(IReadOnlyList<InboxToReadDto> Items, int Total);

/// <summary>
/// What arrived and waits to be read, one entry a series, from the caller's unread notifications. Open to anyone
/// signed in, like the inbox: the query filters keep it to their own rows and to the folders they may see.
/// </summary>
[ApiController]
[Route("api/v1/inbox/to-read")]
public class InboxToReadController(MakiDbContext db, IUserSettings userSettings) : ControllerBase
{
    private const int DefaultTake = 5;
    private const int MaxTake = 20;

    private sealed record News(int Id, int SeriesId, int? ChapterId, int Known, int Unknown);

    private sealed record Arrived(int Id, decimal? Number, int? Volume, string? Title, bool IsOneShot);

    [HttpGet]
    public async Task<ActionResult<InboxToReadPageDto>> Get([FromQuery] int take = DefaultTake, CancellationToken ct = default)
    {
        take = Math.Clamp(take, 1, MaxTake);

        var rows = await db.UserNotifications.OwnedByScopeUser(db)
            .AsNoTracking()
            .Where(n => n.ReadAt == null && n.SeriesId != null &&
                        ((n.MessageKey == InboxEventTypes.ChapterDownloadedKey && n.ChapterId != null) ||
                         n.MessageKey == InboxEventTypes.ChaptersDownloadedKey))
            .OrderByDescending(n => n.Id)
            .Select(n => new { n.Id, SeriesId = n.SeriesId!.Value, n.ChapterId, n.MessageKey, n.ParamsJson, n.RepeatCount })
            .ToListAsync(ct);

        // A row for one chapter names it. A repeat folded into such a row, or a row for a batch, only counts.
        var news = rows.Select(n => n.MessageKey == InboxEventTypes.ChapterDownloadedKey
                ? new News(n.Id, n.SeriesId, n.ChapterId, 1, Math.Max(0, n.RepeatCount - 1))
                : new News(n.Id, n.SeriesId, null, 0, CountIn(n.ParamsJson)))
            .GroupBy(n => n.SeriesId)
            .ToList();
        if (news.Count == 0)
        {
            return new InboxToReadPageDto([], 0);
        }

        var named = rows.Where(n => n.MessageKey == InboxEventTypes.ChapterDownloadedKey)
            .Select(n => n.ChapterId!.Value).Distinct().ToList();
        var read = db.ChapterProgress.OwnedByScopeUser(db).Where(p => p.Completed);
        var arrived = (await db.Chapters
                .AsNoTracking()
                .Where(c => named.Contains(c.Id) && c.ChapterFileId != null && !read.Any(p => p.ChapterId == c.Id))
                .Select(c => new Arrived(c.Id, c.Number, c.Volume, c.Title, c.IsOneShot))
                .ToListAsync(ct))
            .ToDictionary(c => c.Id);

        // Only where one named chapter is not the whole story.
        var several = news.Where(g => g.Sum(n => n.Known + n.Unknown) > 1 || g.Any(n => n.Unknown > 0))
            .Select(g => g.Key).ToList();
        var next = await new ContinueReadingService(db).NextForAsync(several, ct);

        var entries = new List<InboxToReadDto>();
        foreach (var series in news)
        {
            var there = series.Where(n => n.ChapterId is { } id && arrived.ContainsKey(id))
                .Select(n => arrived[n.ChapterId!.Value]).DistinctBy(c => c.Id)
                .OrderBy(c => c.Number ?? decimal.MaxValue).ToList();
            var unread = next.GetValueOrDefault(series.Key);
            var count = Math.Min(
                there.Count + series.Sum(n => n.Unknown), Math.Max(there.Count, unread?.UnreadChapters ?? 0));
            if (count == 0)
            {
                continue;
            }

            var (chapterId, label) = unread is null || (count == 1 && there.Count == 1)
                ? (there[0].Id, ChapterLabel.For(there[0].Number, there[0].Volume, there[0].Title, there[0].IsOneShot))
                : (unread.ChapterId, unread.Label);
            entries.Add(new InboxToReadDto(
                series.Key, string.Empty, null, chapterId, label, count,
                series.Where(n => n.ChapterId == chapterId || n.Unknown > 0).Select(n => n.Id).ToList()));
        }

        var shown = entries.Take(take).ToList();
        var ids = shown.Select(e => e.SeriesId).ToList();
        var titleLanguage = await userSettings.GetAsync(SettingKeys.UiTitleLanguage, ct);
        var lines = await db.Series.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.Title, s.OriginalTitle, s.AltTitles, s.CoverPath, s.LastMetadataRefresh })
            .ToDictionaryAsync(s => s.Id, ct);

        return new InboxToReadPageDto(
            shown.Where(e => lines.ContainsKey(e.SeriesId)).Select(e =>
            {
                var s = lines[e.SeriesId];
                return e with
                {
                    Title = SeriesDto.DisplayTitleFor(s.Title, s.OriginalTitle, s.AltTitles, titleLanguage),
                    CoverUrl = SeriesDto.CoverUrlFor(s.Id, s.CoverPath, s.LastMetadataRefresh),
                };
            }).ToList(),
            entries.Count);
    }

    private static int CountIn(string? paramsJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(paramsJson ?? "{}");
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("count", out var count) && count.TryGetInt32(out var n)
                    ? Math.Max(1, n)
                    : 1;
        }
        catch (JsonException)
        {
            return 1;
        }
    }
}
