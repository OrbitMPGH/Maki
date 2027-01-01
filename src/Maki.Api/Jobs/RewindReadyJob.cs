using System.Globalization;
using System.Text.Json;
using Maki.Api.Auth;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Inbox;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace Maki.Api.Jobs;

/// <summary>
/// Tells each reader on the 1st, in their own time zone, that the month that just ended has a Rewind. Every
/// half hour it looks for readers whose last finished month was not looked at yet. Only that one month is ever
/// told, so a server that was off for a quarter sends one message, and none is sent for a time before the
/// reader was first seen here, which on an update is the time before it.
/// <para>
/// In January the finished year goes first, while Home offers it, and December's month waits a week.
/// </para>
/// </summary>
[DisallowConcurrentExecution]
public class RewindReadyJob(
    IServiceScopeFactory scopeFactory,
    InboxService inbox,
    TimeProvider clock,
    ILogger<RewindReadyJob> logger) : IJob
{
    public static readonly JobKey Key = new("rewind-ready");

    /// <summary>How long December's month waits after the year was told.</summary>
    internal const int DaysAfterYear = 7;

    private sealed record Reader(
        int UserId, string UserName, MakiPermission Permissions, bool AllRootFolders, string MaxContentRating,
        TimeZoneInfo Zone, RewindTold? Told);

    public async Task Execute(IJobExecutionContext context)
    {
        var ct = context.CancellationToken;
        try
        {
            await RunAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown. A reader is marked in the same save as their message.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Looking for finished Rewinds failed");
            context.ReportFailure(ex);
        }
    }

    internal async Task RunAsync(CancellationToken ct)
    {
        foreach (var reader in await ReadersAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(clock.GetUtcNow().UtcDateTime, reader.Zone));
            try
            {
                if (reader.Told is not { } told)
                {
                    await MarkAsync(reader.UserId, RewindTold.Seed(today), ct);
                }
                else if (told.YearDue(today) || told.MonthDue(today))
                {
                    await TellAsync(reader, told, today, ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Telling user {UserId} about a finished Rewind failed", reader.UserId);
            }
        }
    }

    private async Task<List<Reader>> ReadersAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var users = await db.Users.AsNoTracking()
            .Where(u => !u.Disabled && !u.PendingSetup)
            .Select(u => new { u.Id, u.UserName, u.Permissions, u.AllRootFolders, u.MaxContentRating })
            .ToListAsync(ct);
        var settings = (await db.UserSettings.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.Key == SettingKeys.UserTimeZone || s.Key == SettingKeys.UiRewindTold)
                .Select(s => new { s.UserId, s.Key, s.Value })
                .ToListAsync(ct))
            .ToDictionary(s => (s.UserId, s.Key), s => s.Value);
        return [.. users.Select(u => new Reader(
            u.Id, u.UserName ?? string.Empty, u.Permissions, u.AllRootFolders, u.MaxContentRating,
            UserTimeZone.FromId(settings.GetValueOrDefault((u.Id, SettingKeys.UserTimeZone))) ?? TimeZoneInfo.Utc,
            RewindTold.Parse(settings.GetValueOrDefault((u.Id, SettingKeys.UiRewindTold)))))];
    }

    private async Task TellAsync(Reader reader, RewindTold told, DateOnly today, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<MakiDbContext>();
        var folders = await db.UserRootFolders.AsNoTracking()
            .Where(f => f.UserId == reader.UserId).Select(f => f.RootFolderId).ToListAsync(ct);
        // Narrowed to the reader, so that only a series they can see is named.
        services.GetRequiredService<CurrentUserContext>().Set(
            reader.UserId, reader.UserName, reader.Permissions, reader.AllRootFolders, folders.ToHashSet(), reader.MaxContentRating);
        services.GetRequiredService<DataScope>().SetUser(reader.UserId, reader.AllRootFolders);
        var rewind = services.GetRequiredService<RewindService>();

        if (told.YearDue(today))
        {
            var year = today.Year - 1;
            told = told with { Year = year };
            // The same rule as the card on Home: enough read, not put away and not watched yet.
            if ((await rewind.CardAsync(reader.UserId, 0, ct)).Show &&
                await rewind.NewsAsync(reader.UserId, year, null, reader.Zone, ct) is { } news)
            {
                await RaiseAsync(reader.UserId, news, year, null, told with { YearOn = today }, ct);
                return;
            }
        }

        if (told.MonthDue(today))
        {
            var month = RewindTold.LastMonth(today);
            told = told with { Month = month };
            if (await rewind.NewsAsync(reader.UserId, month.Year, month.Month, reader.Zone, ct) is { } news)
            {
                await RaiseAsync(reader.UserId, news, month.Year, month.Month, told, ct);
                return;
            }
        }

        await MarkAsync(reader.UserId, told, ct);
    }

    private Task RaiseAsync(int userId, RewindNews news, int year, int? month, RewindTold told, CancellationToken ct)
    {
        var args = new Dictionary<string, object?>
        {
            ["count"] = news.Chapters + news.Volumes,
            ["unit"] = news.Volumes == 0 ? "chapters" : news.Chapters == 0 ? "volumes" : "both",
        };
        if (month is { } number)
        {
            args["month"] = number;
        }
        else
        {
            args["period"] = year.ToString(CultureInfo.InvariantCulture);
        }

        var period = month == null ? $"{year}" : $"{year}-{month:00}";
        return inbox.RaiseAlongsideAsync(
            InboxEventType.RewindReady,
            new InboxMessage(InboxEventTypes.RewindKey, args, SeriesId: news.SeriesId, Url: $"/stats?rewind={period}"),
            InboxAudience.User(userId),
            db => Write(db, userId, told),
            ct);
    }

    private async Task MarkAsync(int userId, RewindTold told, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        Write(db, userId, told);
        await db.SaveChangesAsync(ct);
    }

    private static void Write(MakiDbContext db, int userId, RewindTold told)
    {
        var row = db.UserSettings.IgnoreQueryFilters()
            .FirstOrDefault(s => s.UserId == userId && s.Key == SettingKeys.UiRewindTold);
        if (row is null)
        {
            row = new UserSetting { UserId = userId, Key = SettingKeys.UiRewindTold };
            db.UserSettings.Add(row);
        }

        row.Value = told.Serialize();
    }
}

/// <summary>What <see cref="SettingKeys.UiRewindTold"/> holds.</summary>
/// <param name="Month">The 1st of the newest month that was looked at, told or found too thin.</param>
/// <param name="Year">The newest finished year that was looked at.</param>
/// <param name="YearOn">The day the inbox got the year, null when it never did.</param>
internal sealed record RewindTold(DateOnly Month, int Year, DateOnly? YearOn = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Everything that ended before a reader is first looked at counts as told.</summary>
    public static RewindTold Seed(DateOnly today) => new(LastMonth(today), today.Year - 1);

    public static DateOnly LastMonth(DateOnly today) => new DateOnly(today.Year, today.Month, 1).AddMonths(-1);

    /// <summary>Only as long as Home offers the finished year.</summary>
    public bool YearDue(DateOnly today) => Year < today.Year - 1 && RewindService.SeasonYear(today) == today.Year - 1;

    public bool MonthDue(DateOnly today) =>
        Month < LastMonth(today) && !(YearOn is { } on && today < on.AddDays(RewindReadyJob.DaysAfterYear));

    public string Serialize() => JsonSerializer.Serialize(this, Json);

    public static RewindTold? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<RewindTold>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
