namespace Maki.Api.Controllers;

[ApiController]
[Route("api/v1/libraryimport")]

[Authorize(ImportLibrary)]
public class LibraryImportController(
    ILocalizer localizer, LibraryImportService importService, EventBroadcaster events, NotificationService notifications,
    IUserLocaleResolver locales, IRequestLocale locale, ICurrentUser currentUser, DataScope dataScope,
    IServiceScopeFactory scopeFactory, InboxService inbox, ISchedulerFactory schedulerFactory,
    ILogger<LibraryImportController> logger) : MakiControllerBase(localizer) {
    public record ImportRequest(int RootFolderId, List<ImportRequestItem> Items, bool UpdateComicInfo = true, string? OperationId = null);
    public const int MaxItemsPerRequest = 50;
    public const int MaxConcurrentImports = 8;
    [HttpGet("scan")]
    public async Task<IActionResult> Scan(int rootFolderId, CancellationToken ct) {
        try {
            var candidates = await importService.ScanAsync(rootFolderId, ct);
            return Ok(candidates);
        } catch (InvalidOperationException) {

            return Fail("error.series.rootFolderNotFound");
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {

            logger.LogWarning(ex, "Could not scan root folder {RootFolderId}", rootFolderId);
            return Fail("error.libraryImport.rootUnavailable");
        }
    }

    public record IgnoreRequest(int RootFolderId, string FolderName);
    public record IgnoredFolderDto(int Id, string FolderName, DateTime CreatedAt);
    [HttpGet("ignored")]
    public async Task<IActionResult> Ignored(int rootFolderId, CancellationToken ct) =>
        Ok((await importService.IgnoredFoldersAsync(rootFolderId, ct))
            .Select(x => new IgnoredFolderDto(x.Id, x.FolderName, x.CreatedAt)));
    [HttpPost("ignored")]
    public async Task<IActionResult> Ignore(IgnoreRequest request, CancellationToken ct) =>
        await importService.IgnoreFolderAsync(request.RootFolderId, request.FolderName, ct) is { } error
            ? Fail(error)
            : NoContent();
    [HttpDelete("ignored/{id:int}")]
    public async Task<IActionResult> Unignore(int id, CancellationToken ct) =>
        await importService.UnignoreFolderAsync(id, ct) ? NoContent() : NotFound();
    [HttpGet("resolve")]
    public async Task<IActionResult> Resolve(string? value, [FromServices] LibraryImportResolver resolver, CancellationToken ct) {
        ImportIdResolution resolution;
        try { resolution = await resolver.ResolveAsync(value, ct); } catch (HttpRequestException ex) {
            logger.LogWarning(ex, "Could not resolve {Value} for the import review", value);
            return Fail("error.libraryImport.metadataLookupFailed");
        }
        return resolution.Match is { } match ? Ok(match) : Fail(resolution.ErrorKey!);
    }

    [HttpGet("batches")]
    public async Task<IActionResult> Batches(int? rootFolderId, [FromServices] LibraryImportUndoService undo, CancellationToken ct) =>
        Ok(await undo.RecentAsync(rootFolderId, ct));
    [HttpPost("batches/{batchId}/undo")]
    public async Task<IActionResult> UndoBatch(string batchId, [FromServices] LibraryImportUndoService undo) =>
        await undo.UndoBatchAsync(batchId, CancellationToken.None) is { } outcomes ? Ok(outcomes) : NotFound();
    [HttpPost("batches/folders/{id:int}/undo")]
    public async Task<IActionResult> UndoFolder(int id, [FromServices] LibraryImportUndoService undo) =>
        await undo.UndoFolderAsync(id, CancellationToken.None) is { } outcome ? Ok(outcome) : NotFound();
    public record PlanRequest(int RootFolderId, List<ImportRequestItem> Items);
    [HttpPost("plan")]
    public async Task<IActionResult> Plan(PlanRequest request, CancellationToken ct) {
        if (request.Items.Count == 0) return Fail("error.libraryImport.noItemsToImport");
        if (request.Items.Count > MaxItemsPerRequest)
            return Fail("error.libraryImport.tooManyItems", new { count = request.Items.Count, max = MaxItemsPerRequest });
        var plans = new List<LibraryImportPlan>(request.Items.Count);
        foreach (var item in request.Items)
            try { plans.Add(await importService.PlanAsync(request.RootFolderId, item, ct)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpRequestException) {
                logger.LogWarning(ex, "Could not preview the import of '{Folder}'", item.FolderName);
                plans.Add(new LibraryImportPlan(item.FolderName, Localizer.Get("error.libraryImport.previewFailed")));
            }
        return Ok(plans);
    }

    [HttpPost("import")]
    public async Task<IActionResult> Import(ImportRequest request, CancellationToken ct) {
        if (request.Items.Count == 0) return Fail("error.libraryImport.noItemsToImport");
        if (request.Items.Count > MaxItemsPerRequest)
            return Fail("error.libraryImport.tooManyItems", new { count = request.Items.Count, max = MaxItemsPerRequest });

        var notifyLocale = await locales.DefaultAsync(ct);
        var requestLocale = locale.Locale;
        var results = new ImportResult?[request.Items.Count];

        await Parallel.ForEachAsync(
            LibraryImportService.ImportLanes(request.Items),
            new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentImports },
            async (lane, _) => {
                foreach (var index in lane) {

                    if (ct.IsCancellationRequested) break;
                    var item = request.Items[index];
                    var result = await ImportInOwnScopeAsync(request, item, requestLocale);
                    results[index] = result;
                    await events.ImportProgress(item.FolderName,
                        result.Success ? ImportStage.Imported : ImportStage.Failed,
                        done: true, success: result.Success, error: result.Error, operationId: request.OperationId);
                    if (result.Success)
                        notifications.Dispatch(
                            NotificationEventType.ImportCompleted,
                            new NotificationMessage(
                            NotificationEventType.ImportCompleted,
                            Title: Localizer.GetFor(notifyLocale, "notify.import.completed.title"),
                            Body: Localizer.GetFor(notifyLocale, "notify.import.completed.body", new { folder = item.FolderName })));
                }
            });

        var ran = results.OfType<ImportResult>().ToList();
        if (ran.Count == 0) return Ok(ran);
        var imported = ran.Count(r => r.Success);
        var failed = ran.Count - imported;
        inbox.Raise(InboxEventType.ImportFinished, new InboxMessage(
                Key: failed == 0 ? "inbox.libraryImport.finished" : "inbox.libraryImport.finishedWithErrors",
                Params: InboxMessage.Args(new { imported, failed }),

                Level: failed == 0 ? ran.Any(r => r.Warnings is { Count: > 0 }) ? NotificationLevel.Warning : NotificationLevel.Info :
                    imported > 0 ? NotificationLevel.Warning : NotificationLevel.Error,
                Url: "/import"),
            InboxAudience.Admins);

        if (ran.Any(r => r.Success && !r.LinkPending)) await ChapterFileMeasureJob.TriggerAsync(schedulerFactory, logger);
        return Ok(ran);
    }

    async Task<ImportResult> ImportInOwnScopeAsync(ImportRequest request, ImportRequestItem item, string requestLocale) {
        try {
            await using var scope = scopeFactory.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var ct = services.GetService<IHostApplicationLifetime>()?.ApplicationStopping ?? CancellationToken.None;
            services.GetRequiredService<CurrentUserContext>().Set(
                currentUser.UserId, currentUser.UserName, currentUser.Permissions,
                currentUser.AllRootFolders, currentUser.RootFolderIds, currentUser.MaxContentRating);
            if (!dataScope.Unrestricted)
                services.GetRequiredService<DataScope>().SetUser(dataScope.UserId, dataScope.AllRootFolders);
            services.GetRequiredService<RequestLocaleContext>().SetRequested(requestLocale, null);
            return await services.GetRequiredService<LibraryImportService>().ImportAsync(request.RootFolderId, item, request.UpdateComicInfo, request.OperationId, ct);
        } catch (Exception ex) {
            logger.LogError(ex, "Import of '{Folder}' failed", item.FolderName);
            return new ImportResult(item.FolderName, false, Localizer.Get("error.libraryImport.failed"));
        }
    }
}
