using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace Maki.Api.Jobs;

/// <summary>
/// The Discover Weekly due check. Every half hour it looks for readers whose local Monday has begun
/// without an issue and generates one, one reader at a time, through the same idempotent path a
/// reader's first visit uses; only the current week is ever generated, so a server that was down
/// for a fortnight catches up with one issue, not three. Readers who switched Discover Weekly off on
/// both Home and Discover are skipped, and so is everyone while no catalogue is installed. Every
/// published issue sends the optional inbox notification once, whichever path published it; the
/// notification is off unless the reader turned it on.
/// </summary>
[DisallowConcurrentExecution]
public class DiscoverWeeklyJob(
    IServiceScopeFactory scopeFactory,
    DiscoverWeeklyService weekly,
    MangaBakaLocalStore store,
    ILogger<DiscoverWeeklyJob> logger) : IJob
{
    public static readonly JobKey Key = new("discover-weekly");

    private sealed record Reader(
        int UserId, string UserName, MakiPermission Permissions, bool AllRootFolders,
        IReadOnlySet<int> RootFolderIds, string MaxContentRating) : ICurrentUser
    {
        public bool IsAuthenticated => true;
    }

    public async Task Execute(IJobExecutionContext context)
    {
        var ct = context.CancellationToken;
        try
        {
            if (!await store.IsAvailableAsync(ct))
            {
                return;
            }

            foreach (var reader in await DueReadersAsync(ct))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // Whichever path published it, the notification goes out once (NotifyAsync claims it).
                    var (issue, _) = await weekly.EnsureCurrentAsync(reader, ct, background: true);
                    await weekly.NotifyAsync(issue, ct);
                }
                catch (LocalCatalogueUnavailableException)
                {
                    // Nothing was stored; the next due check tries again.
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Discover Weekly failed for user {UserId}", reader.UserId);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown. Nothing half-written: an issue is published in one write.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Discover Weekly due check failed");
            context.ReportFailure(ex);
        }
    }

    /// <summary>Active readers who show Discover Weekly somewhere and have no issue for their current week yet.</summary>
    private async Task<IReadOnlyList<Reader>> DueReadersAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var users = await db.Users.AsNoTracking()
            .Where(u => !u.Disabled && !u.PendingSetup)
            .Select(u => new { u.Id, u.UserName, u.Permissions, u.AllRootFolders, u.MaxContentRating })
            .ToListAsync(ct);
        var layouts = await db.UserSettings.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.Key == SettingKeys.UiHomeSections || s.Key == SettingKeys.UiDiscoverSections)
            .Select(s => new { s.UserId, s.Key, s.Value })
            .ToListAsync(ct);
        var folders = await db.UserRootFolders.AsNoTracking()
            .Select(g => new { g.UserId, g.RootFolderId })
            .ToListAsync(ct);

        var due = new List<Reader>();
        foreach (var user in users)
        {
            var mine = layouts.Where(l => l.UserId == user.Id).ToDictionary(l => l.Key, l => l.Value);
            if (!ShowsWeekly(mine.GetValueOrDefault(SettingKeys.UiHomeSections), mine.GetValueOrDefault(SettingKeys.UiDiscoverSections)))
            {
                continue;
            }

            // Settled once published and notified, or found empty for the week. An issue a reader's
            // first visit published still needs its notification; one short of signals may get them.
            var week = await weekly.WeekOfAsync(user.Id, ct);
            if (await db.WeeklyIssues.IgnoreQueryFilters().AnyAsync(i => i.UserId == user.Id && i.WeekStart == week.Monday
                    && (i.Outcome == WeeklyIssueOutcome.NoMatches
                        || (i.Outcome == WeeklyIssueOutcome.Published && i.NotifiedAtUtc != null)), ct))
            {
                continue;
            }

            due.Add(new Reader(
                user.Id, user.UserName ?? string.Empty, user.Permissions, user.AllRootFolders,
                folders.Where(f => f.UserId == user.Id).Select(f => f.RootFolderId).ToHashSet(),
                user.MaxContentRating));
        }

        return due;
    }

    /// <summary>Whether either page still has the section switched on. Unset layouts are the defaults, which do.</summary>
    internal static bool ShowsWeekly(string? homeLayout, string? discoverLayout)
    {
        var home = HomeLayoutSpec.Parse(homeLayout).Sections ?? [];
        var discover = DiscoverLayoutSpec.Parse(discoverLayout, []).Sections ?? [];
        return home.Any(s => s.Key == HomeSections.Weekly && s.Enabled)
            || discover.Any(s => s.Key == DiscoverSections.Weekly && s.Enabled);
    }
}
