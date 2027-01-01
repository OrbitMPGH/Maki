using Jeffijoe.MessageFormat;
using Maki.Api.Localization;
using Maki.Core.Inbox;
using Maki.Core.Localization;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Renders every notification message against the real English catalogue.
/// <para>
/// <see cref="LocalizationCatalogTests"/> proves the keys exist and that placeholder sets match. It
/// does not prove the ICU inside them is valid, and these are the most intricate messages in the
/// catalogue: several carry <c>=0 {}</c> branches so a zero count drops out of the sentence, and two
/// use a <c>select</c> to omit a clause. A malformed one of those does not throw at startup or fail
/// a build. It surfaces as a notification that reads as the raw key, or as a sentence with a literal
/// <c>{count}</c> in it, weeks later, in somebody's bell.
/// </para>
/// </summary>
public class InboxRendererTests
{
    private static readonly InboxRenderer Renderer = new(
        new Localizer(
            new MessageCatalog(
                new ServerCatalogs(NullLogger<ServerCatalogs>.Instance),
                new MessageFormatter(),
                NullLogger<MessageCatalog>.Instance),
            new FixedLocale(SupportedLanguages.Default)));

    /// <summary>
    /// One representative set of parameters per message. Kept together so adding a notification
    /// without adding a case here is a failing test rather than a silent gap.
    /// </summary>
    public static TheoryData<string, object> Messages() => new()
    {
        { "inbox.libraryImport.finished", new { imported = 3, failed = 0 } },
        { "inbox.libraryImport.finishedWithErrors", new { imported = 3, failed = 2 } },
        { "inbox.request.submitted", new { user = "alice", title = "Berserk" } },
        { "inbox.request.returned", new { user = "alice", title = "Berserk" } },
        { "inbox.request.edited", new { title = "Berserk", range = "1-20" } },
        { "inbox.request.approvedQueued", new { title = "Berserk", queued = 4 } },
        { "inbox.request.approvedInLibrary", new { title = "Berserk", queued = 0 } },
        { "inbox.request.declined", new { title = "Berserk" } },
        { "inbox.chapters.available", new { count = 2 } },
        { "inbox.chapters.queued", new { count = 1 } },
        { "inbox.chapters.delisted", new { count = 2 } },
        { "inbox.tapas.notRenumbered", new { } },
        { "inbox.tapas.kavitaPaused", new { } },
        { "inbox.tapas.renumbered", new { } },
        { "inbox.backup.preUpgrade", new { name = "maki-2026.db", count = 3 } },
        { "inbox.achievement.unlocked", new { achievement = "reader", tier = 3 } },
        { "inbox.levelUp", new { level = 4, previous = 3 } },
        { "inbox.levelUpJump", new { level = 6, previous = 3 } },
        { "inbox.chapter.downloaded", new { chapter = "12.5" } },
        { "inbox.download.failed", new { hasChapter = "yes", chapter = "12.5", error = "timed out" } },
        { "inbox.chapters.downloaded", new { count = 5 } },
        {
            "inbox.downloads.finishedWithErrors",
            new { completed = 3, failed = 1, cancelled = 0, unfinished = 0, queued = 4, hasError = "yes", error = "429" }
        },
        { "inbox.sourceMatch.matched", new { sources = "MangaDex, MangaPill" } },
        { "inbox.sourceMatch.none", new { } },
        { "inbox.upscaling.gpuFound", new { kind = "discrete", pci = "0000:03:00.0" } },
        { "inbox.upscaling.gpuFound", new { kind = "integrated", pci = "0000:00:02.0" } },
        { "inbox.update.available", new { latest = "1.2.0", current = "1.1.0" } },
        { "inbox.importList.finished", new { tracker = "AniList", added = 3, requested = 0, shortlisted = 4, skipped = 2, errors = 1 } },
        { "inbox.upgrade.torrentProposal", new { replaced = 10, missing = 47, sizeBytes = 480L * 1024 * 1024 } },
        { "inbox.upgrade.volume", new { fileName = "Berserk v03.cbz", replaced = 9 } },
        { "inbox.account.ssoLinked", new { account = "alice@idp" } },
        { "inbox.series.statusChanged", new { from = "ongoing", to = "completed" } },
        { "inbox.series.statusChanged", new { from = "ongoing", to = "completed" } },
        { "inbox.noteReply", new { userName = "Ana", hasName = "yes", chapter = "Ch.12" } },
        { "inbox.noteReply", new { userName = "", hasName = "no", chapter = "Ch.12" } },
        { "inbox.rewind", new { month = 11, count = 279, unit = "chapters" } },
        { "inbox.rewind", new { period = "2026", count = 1200, unit = "both" } },
    };

    [Fact]
    public void A_finished_month_is_named_in_the_readers_language_and_a_year_as_it_is_written()
    {
        var month = new { month = 11, count = 1, unit = "chapters" };

        Assert.Equal(("Your November is ready", "1 chapter, and a lot of Berserk."), Render("inbox.rewind", month, "Berserk"));
        // No series to name, or one that has left the library since.
        Assert.Equal("1 chapter.", Render("inbox.rewind", month, seriesTitle: null).Body);
        Assert.Equal(("Your 2026 is ready", "3 volumes."),
            Render("inbox.rewind", new { period = "2026", count = 3, unit = "volumes" }, seriesTitle: null));
        Assert.Contains("november", Renderer.Render(
            "sv", "inbox.rewind", InboxRenderer.Serialize(InboxMessage.Args(month)), "", "", null).Title, StringComparison.Ordinal);
    }

    [Fact]
    public void A_reply_from_someone_unnamed_reads_as_another_reader()
    {
        var (_, named) = Render("inbox.noteReply", new { userName = "Ana", hasName = "yes", chapter = "Ch.12" });
        var (_, unnamed) = Render("inbox.noteReply", new { userName = "", hasName = "no", chapter = "Ch.12" });

        Assert.StartsWith("Ana replied", named, StringComparison.Ordinal);
        Assert.StartsWith("Another reader replied", unnamed, StringComparison.Ordinal);
        Assert.EndsWith("Ch.12", unnamed, StringComparison.Ordinal);
    }

    [Fact]
    public void A_torrent_proposal_words_its_size()
    {
        var (_, small) = Render("inbox.upgrade.torrentProposal", new { replaced = 1, missing = 0, sizeBytes = 480L * 1024 * 1024 });
        var (_, large) = Render("inbox.upgrade.torrentProposal", new { replaced = 10, missing = 2, sizeBytes = 3L * 1024 * 1024 * 1024 });

        Assert.EndsWith("480 MB", small, StringComparison.Ordinal);
        Assert.Contains("replaces 1 file,", small, StringComparison.Ordinal);
        Assert.EndsWith("3.0 GB", large, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Messages))]
    public void Every_message_renders(string key, object args)
    {
        var (title, body) = Render(key, args);

        foreach (var (what, text) in new[] { ("title", title), ("body", body) })
        {
            Assert.False(string.IsNullOrWhiteSpace(text), $"{key}.{what} rendered empty");
            Assert.DoesNotContain($"{key}.{what}", text, StringComparison.Ordinal);
            Assert.DoesNotContain("{", text, StringComparison.Ordinal);
            Assert.DoesNotContain("}", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_zero_count_drops_out_of_the_batch_summary()
    {
        var (_, body) = Render(
            "inbox.downloads.finishedWithErrors",
            new { completed = 3, failed = 1, cancelled = 0, unfinished = 0, queued = 4, hasError = "no", error = (string?)null });

        Assert.Contains("1 failed", body, StringComparison.Ordinal);
        Assert.DoesNotContain("0 cancelled", body, StringComparison.Ordinal);
        Assert.DoesNotContain("0 unfinished", body, StringComparison.Ordinal);
        Assert.DoesNotContain("First error", body, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failure_with_no_chapter_names_none()
    {
        var (_, body) = Render(
            "inbox.download.failed",
            new { hasChapter = "no", chapter = (string?)null, error = "timed out" });

        Assert.DoesNotContain("chapter", body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("timed out", body, StringComparison.Ordinal);
    }

    [Fact]
    public void An_ungraded_achievement_names_no_tier()
    {
        var (_, graded) = Render("inbox.achievement.unlocked", new { achievement = "reader", tier = 2 });
        var (_, plain) = Render("inbox.achievement.unlocked", new { achievement = "first-page", tier = 0 });

        Assert.Contains("Reader", graded, StringComparison.Ordinal);
        Assert.Contains("Silver", graded, StringComparison.Ordinal);
        Assert.Equal("First Page", plain);
    }

    /// <summary>
    /// The series title comes from the reader, never from the stored row, so a notification follows
    /// whatever title language that reader prefers.
    /// </summary>
    [Fact]
    public void The_series_title_is_the_one_the_caller_supplies()
    {
        var (_, body) = Render("inbox.chapter.downloaded", new { chapter = "3" }, seriesTitle: "ベルセルク");

        Assert.Contains("ベルセルク", body, StringComparison.Ordinal);
    }

    /// <summary>Every message about a series, with every value any of them takes.</summary>
    [Theory]
    [InlineData("inbox.chapters.available", "2 new chapters available")]
    [InlineData("inbox.chapters.queued", "2 new chapters queued for download")]
    [InlineData("inbox.chapters.held", "2 new chapters found at once and not downloaded automatically. Download them from the series page if they are real.")]
    [InlineData("inbox.chapters.delisted", "2 downloaded chapters are no longer listed by any source. Check the files on the series page.")]
    [InlineData("inbox.series.statusChanged", "Went from ongoing to on hiatus")]
    [InlineData("inbox.noteReply", "Ana replied on 13")]
    [InlineData("inbox.chapter.downloaded", "Chapter 13 is ready to read")]
    [InlineData("inbox.import.awaiting", "Berserk v03 needs a Replace or Skip decision in Activity before it is imported")]
    [InlineData("inbox.download.failed", "Chapter 13: timed out")]
    [InlineData("inbox.chapters.downloaded", "2 chapters ready to read")]
    [InlineData("inbox.upgrade.chapter", "Chapter 13 replaced with a better copy, one 800px to two 1600px")]
    [InlineData("inbox.upgrade.restoreFailed", "Chapter 13 could not be replaced or put back. The original file is at trash/a.cbz")]
    [InlineData("inbox.upgrade.restoreFailedGone", "Chapter 13 could not be replaced or put back, and the original is no longer in the trash")]
    [InlineData("inbox.conversion.restoreFailed", "a.cbz could not be replaced with its converted copy or put back. The original file is at trash/a.cbz")]
    [InlineData("inbox.conversion.restoreFailedGone", "a.cbz could not be replaced with its converted copy or put back, and the original is no longer in the trash")]
    [InlineData("inbox.conversion.interrupted", "a.cbz was left as it was because Maki stopped twice while converting it")]
    [InlineData("inbox.upgrade.batch", "2 chapters replaced with a better copy")]
    [InlineData("inbox.upgrade.torrentProposal", "Volume release available: replaces 9 files, adds 1 chapter, 480 MB")]
    [InlineData("inbox.upgrade.volume", "b.cbz replaced 9 files")]
    [InlineData("inbox.downloads.finishedWithErrors", "3 downloaded, 1 failed of 4 queued. First error: timed out")]
    [InlineData("inbox.sourceMatch.matched", "Matched one, two")]
    [InlineData("inbox.sourceMatch.none", "No source had a match, link one by hand to download")]
    [InlineData("inbox.sourceMatch.discovered", "Now also on one, two")]
    public void News_is_the_body_without_the_series(string key, string expected)
    {
        var paramsJson = InboxRenderer.Serialize(Maki.Core.Inbox.InboxMessage.Args(new
        {
            count = 2, from = "ongoing", to = "hiatus", userName = "Ana", hasName = "yes", chapter = "13", hasChapter = "yes",
            release = "Berserk v03", error = "timed out", fromSource = "one", toSource = "two", hasFromWidth = "yes",
            fromWidth = 800, toWidth = 1600, trashPath = "trash/a.cbz", file = "a.cbz", fileName = "b.cbz", replaced = 9,
            missing = 1, sizeBytes = 480L * 1024 * 1024, completed = 3, failed = 1, cancelled = 0, unfinished = 0, queued = 4,
            hasError = "yes", sources = "one, two",
        }));

        Assert.Equal(expected, Renderer.RenderNews(SupportedLanguages.Default, key, paramsJson, "Berserk"));
    }

    [Fact]
    public void A_message_without_a_series_has_no_news()
    {
        Assert.Null(Renderer.RenderNews(SupportedLanguages.Default, null, null, "Berserk"));
        Assert.Null(Renderer.RenderNews(SupportedLanguages.Default, "inbox.levelUp", "{\"level\":4}", "Berserk"));
        Assert.Null(Renderer.RenderNews(SupportedLanguages.Default, "inbox.chapter.downloaded", "{\"chapter\":\"13\"}", null));
    }

    /// <summary>
    /// A health notification names the problem, not the check's id ("legacy:mapping:10 needs
    /// attention" was what admins used to get), and the check's own series survives the renderer
    /// filling the inbox's <c>{series}</c>.
    /// </summary>
    [Fact]
    public void A_health_issue_reads_as_the_checks_own_message()
    {
        var (title, body) = RenderRaw("inbox.health.issue", new Dictionary<string, object?>
        {
            ["detail"] = "health.issue.mappingFailing",
            ["detail.series"] = "Secret Love",
            ["detail.source"] = "mangakatana",
            ["detail.detail"] = "Timed out.",
        });

        Assert.False(string.IsNullOrWhiteSpace(title));
        Assert.Contains("Secret Love", body, StringComparison.Ordinal);
        Assert.Contains("mangakatana", body, StringComparison.Ordinal);
        Assert.Contains("Timed out.", body, StringComparison.Ordinal);
        Assert.DoesNotContain("health.issue", body, StringComparison.Ordinal);
        Assert.DoesNotContain("{", body, StringComparison.Ordinal);
    }

    [Fact]
    public void A_health_row_from_before_the_checks_were_keyed_passes_its_english_through()
    {
        var (_, body) = RenderRaw("inbox.health.recovered", new Dictionary<string, object?>
        {
            ["detail"] = "Kavita: not configured",
        });

        Assert.Contains("Kavita: not configured", body, StringComparison.Ordinal);
    }

    [Fact]
    public void An_edited_request_words_its_range_and_passes_an_old_row_through()
    {
        var (_, keyed) = Render("inbox.request.edited", new
        {
            title = "Berserk", range = "inbox.request.range.between", start = "1", end = "12.5",
        });
        var (_, old) = Render("inbox.request.edited", new { title = "Berserk", range = "everything" });

        Assert.Contains("Berserk", keyed, StringComparison.Ordinal);
        Assert.Contains("1", keyed, StringComparison.Ordinal);
        Assert.Contains("12.5", keyed, StringComparison.Ordinal);
        Assert.DoesNotContain("inbox.request.range", keyed, StringComparison.Ordinal);
        Assert.Contains("Berserk", old, StringComparison.Ordinal);
        Assert.Contains("everything", old, StringComparison.Ordinal);
    }

    [Fact]
    public void A_row_with_no_key_serves_its_stored_text()
    {
        var (title, body) = Renderer.Render(
            SupportedLanguages.Default, null, null, "Health issue", "A source is failing", null);

        Assert.Equal("Health issue", title);
        Assert.Equal("A source is failing", body);
    }

    private static (string Title, string Body) Render(
        string key, object args, string? seriesTitle = "Berserk") =>
        Renderer.Render(
            SupportedLanguages.Default,
            key,
            InboxRenderer.Serialize(Maki.Core.Inbox.InboxMessage.Args(args)),
            string.Empty,
            string.Empty,
            seriesTitle);

    private static (string Title, string Body) RenderRaw(string key, Dictionary<string, object?> args) =>
        Renderer.Render(SupportedLanguages.Default, key, InboxRenderer.Serialize(args), string.Empty, string.Empty, "Berserk");

    private sealed class FixedLocale(string locale) : IRequestLocale
    {
        public string Locale { get; } = locale;
    }
}
