using Maki.Api.Auth;
using Maki.Api.Localization;
using Maki.Api.Services;
using Maki.Core.Parsing;
using Maki.Core.Reading;
using Maki.Core.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Maki.Api.Controllers;

/// <summary>Where the chapters of a volume file start, marked by hand. Applies to every reader.</summary>
[ApiController]
[Authorize(Policy = Policies.EditMetadata)]
[Route("api/v1/chapterfile/{id:int}/marks")]
public class ChapterMarksController(ChapterMarksService marks, ILocalizer localizer) : ControllerBase
{
    public sealed record ChapterDto(int Id, decimal Number, int? Volume, string? Title, int? Page);

    /// <param name="Pages">The page number printed on each page as its name gives it, or null when the names do not count.</param>
    /// <param name="From">none, pageNames or marked.</param>
    /// <param name="Marks">Changes with every save, and goes back with the next one.</param>
    public sealed record MarksDto(
        string FileName, int PageCount, string Version, IReadOnlyList<string>? Pages, string From, IReadOnlyList<ChapterDto> Chapters,
        string Marks);

    public sealed record StartDto(decimal Chapter, int Page, bool Confirmed = true);

    /// <param name="From">none, folders or contentsPage.</param>
    public sealed record SuggestionDto(string From, int? ContentsPage, IReadOnlyList<StartDto> Starts);

    public sealed record SaveMarksRequest(int PageCount, IReadOnlyList<StartDto>? Starts, string? Marks = null);

    [HttpGet]
    public async Task<IActionResult> Get(int id, CancellationToken ct)
    {
        if (await marks.GetAsync(id, ct) is not { } file)
        {
            return this.Fail(localizer, "error.chapterMarks.unreadable");
        }

        var printed = PageLabels.Of(file.Pages)?
            .Select(p => p.First == p.Last ? $"{p.First}" : $"{p.First}-{p.Last}").ToList();
        return Ok(new MarksDto(
            Path.GetFileName(file.Path), file.Pages.Count, ReaderService.ArchiveVersionOf(file.Size, file.Stamp), printed,
            Camel(file.From), [.. file.Chapters.Select(c => new ChapterDto(c.Id, c.Number, c.Volume, c.Title, c.Page))],
            ChapterMarks.TagOf(file.File.ChapterMarks)));
    }

    [HttpPut]
    public async Task<IActionResult> Save(int id, [FromBody] SaveMarksRequest request, CancellationToken ct) =>
        await marks.SaveAsync(id, request.PageCount, [.. (request.Starts ?? []).Select(s => (s.Chapter, s.Page))], request.Marks, ct) switch
        {
            ChapterMarksService.SaveResult.Saved => NoContent(),
            ChapterMarksService.SaveResult.FileChanged => this.Conflict(localizer, "error.chapterMarks.fileChanged"),
            ChapterMarksService.SaveResult.MarksChanged => this.Conflict(localizer, "error.chapterMarks.marksChanged"),
            ChapterMarksService.SaveResult.Invalid => this.Fail(localizer, "error.chapterMarks.invalid"),
            _ => this.Fail(localizer, "error.chapterMarks.unreadable")
        };

    /// <summary>Reads up to a few dozen pages when there is a contents page, so it can take a while. Changes nothing.</summary>
    [HttpPost("suggest")]
    public async Task<IActionResult> Suggest(int id, CancellationToken ct)
    {
        if (await marks.SuggestAsync(id, ct) is not { } found)
        {
            return this.Fail(localizer, "error.chapterMarks.unreadable");
        }

        return found.From == ChapterStartSuggester.Evidence.None && !marks.CanReadPages
            ? this.Fail(localizer, "error.chapterMarks.noReader")
            : Ok(new SuggestionDto(Camel(found.From), found.ContentsPage,
                [.. found.Starts.Select(s => new StartDto(s.Chapter, s.Page, s.Confirmed))]));
    }

    /// <summary>A page's thumbnail by its position in the file, from the cache the reader's strip uses.</summary>
    [HttpGet("thumb/{page:int}")]
    public async Task<IActionResult> Thumbnail(int id, int page, [FromServices] ReaderThumbnailCache thumbnails, CancellationToken ct)
    {
        if (await marks.WholeFileAsync(id, ct) is not { } file || page < 0 || page >= file.PageCount)
        {
            return NotFound();
        }

        var webp = MediaCoverController.AcceptsWebp(Request);
        Response.Headers.Append(HeaderNames.Vary, HeaderNames.Accept);
        var etag = new EntityTagHeaderValue(
            $"\"t-{file.ChapterFileId}-{file.ArchiveVersion}{ReaderPageOrder.Tag(file.Pages)}-{page}{(webp ? "-w" : "")}\"");
        if (await thumbnails.GetOrRenderAsync(file, page, ct, webp) is not { } cached)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = Request.Query["v"] == file.ArchiveVersion
            ? "private, max-age=31536000, immutable"
            : "private, no-cache";
        return PhysicalFile(cached, webp ? "image/webp" : "image/jpeg", lastModified: null, entityTag: etag);
    }

    private static string Camel<T>(T value) where T : struct, Enum =>
        System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(value.ToString());
}
