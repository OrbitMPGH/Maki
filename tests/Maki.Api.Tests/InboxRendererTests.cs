using Jeffijoe.MessageFormat;
using Maki.Api.Localization;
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
        { "inbox.request.edited", new { title = "Berserk", range = "1-20" } },
        { "inbox.request.approvedQueued", new { title = "Berserk", queued = 4 } },
        { "inbox.request.approvedInLibrary", new { title = "Berserk", queued = 0 } },
        { "inbox.request.declined", new { title = "Berserk" } },
        { "inbox.chapters.available", new { count = 2 } },
        { "inbox.chapters.queued", new { count = 1 } },
        { "inbox.chapters.delisted", new { count = 2 } },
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
    };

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
