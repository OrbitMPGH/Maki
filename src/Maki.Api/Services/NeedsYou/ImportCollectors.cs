using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Security;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services.NeedsYou;

/// <summary>Comics in the drop folder Maki could not place, one finding per reason.</summary>
internal sealed class DropFolderPendingCollector(DropFolderState state, IAppSettings settings) : INeedsYouCollector
{
    public string Kind => "drop-folder-pending";
    public string Area => NeedsYouArea.Import;
    public MakiPermission Permission => MakiPermission.Admin;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        if (!await DropFolder.EnabledAsync(settings, state, ct))
        {
            return [];
        }

        // NothingNew is finished work: the library has it all, and only the copy is left over.
        return state.Waiting.Where(p => p.Reason != DropFolderPendingReason.NothingNew)
            .GroupBy(p => p.Reason)
            .Select(g =>
            {
                var entries = g.OrderBy(p => p.SeenAt).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
                var one = entries.Count == 1 ? entries[0] : null;
                // The manual import lists a folder. Whether a file's own path is one would take the disk.
                var path = one is null ? "/import?mode=manual" : $"/import?mode=manual&path={Uri.EscapeDataString(one.Folder ?? one.Path)}";
                return NeedsYouFinding.ToOpen($"{Kind}:{g.Key}", entries.Count, path) with
                {
                    Since = entries[0].SeenAt,
                    Facts = new()
                    {
                        ["reason"] = g.Key,
                        ["files"] = entries.Take(NeedsYouService.MaxExamples).Select(p => p.Name).ToList(),
                        ["problem"] = one?.Detail,
                    },
                };
            })
            .ToList();
    }
}

/// <summary>The drop folder itself could not be read on the last look.</summary>
internal sealed class DropFolderOfflineCollector(DropFolderState state, IAppSettings settings) : INeedsYouCollector
{
    public string Kind => "drop-folder-offline";
    public string Area => NeedsYouArea.Import;
    public MakiPermission Permission => MakiPermission.Admin;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct) =>
        state.LastError is { } error && await DropFolder.EnabledAsync(settings, state, ct)
            ?
            [
                new NeedsYouFinding(Kind, 1, new("dropFolder.run", []), NeedsYouStep.Open("/settings?tab=library&s=drop-folder"))
                {
                    Severity = NeedsYouSeverity.Blocked,
                    Facts = new() { ["path"] = state.LastPath },
                    Detail = error,
                },
            ]
            : [];
}

internal static class DropFolder
{
    /// <summary>On, and still the folder the last look was at: switched off or moved, that look says nothing.</summary>
    public static async Task<bool> EnabledAsync(IAppSettings settings, DropFolderState state, CancellationToken ct) =>
        await settings.GetAsync(SettingKeys.ImportDropFolderEnabled, ct) == "true" &&
        await settings.GetAsync(SettingKeys.ImportDropFolderPath, ct) == state.LastPath;
}

/// <summary>Requests from other people waiting for an answer.</summary>
internal sealed class SeriesRequestCollector : INeedsYouCollector
{
    public string Kind => "series-request";
    public string Area => NeedsYouArea.Requests;
    public MakiPermission Permission => MakiPermission.Admin;

    public async Task<IReadOnlyList<NeedsYouFinding>> CollectAsync(NeedsYouContext context, CancellationToken ct)
    {
        // Requests belong to whoever asked, so an admin reads past that filter, as the Requests page does. An
        // approval a restart cut short holds its claim for as long as SeriesRequestsController honours it.
        var staleBefore = context.Now - Controllers.SeriesRequestsController.ApprovalClaimLifetime;
        var waiting = context.Db.SeriesRequests.IgnoreQueryFilters().AsNoTracking().Where(r =>
            (r.Status == SeriesRequestStatus.Pending && (r.ReturnsAt == null || r.ReturnsAt <= context.Now)) ||
            (r.Status == SeriesRequestStatus.Processing && r.ApprovalClaimedAtUtc < staleBefore));
        var count = await waiting.CountAsync(ct);
        if (count == 0)
        {
            return [];
        }

        var oldest = await waiting.OrderBy(r => r.Created).ThenBy(r => r.Id).Take(NeedsYouService.MaxExamples)
            .Select(r => new { r.SeriesId, r.Title, r.CoverUrl, r.Created }).ToListAsync(ct);
        return
        [
            NeedsYouFinding.ToOpen(Kind, count, "/requests") with
            {
                Since = oldest[0].Created,
                Examples = oldest.Select(r => new NeedsYouExample(r.SeriesId, r.Title, r.CoverUrl)).ToList(),
            },
        ];
    }
}
