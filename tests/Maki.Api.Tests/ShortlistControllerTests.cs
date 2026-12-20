using Maki.Api.Json;
using Maki.Metadata.Catalogue;
using Maki.Metadata.Tests;
namespace Maki.Api.Tests;
public sealed class ShortlistControllerTests : IDisposable {
    private const int Frieren = 100;
    private const int Spicy = 101;
    private const int Unrated = 102;
    private const int Removed = 103;
    private const int Novel = 104;
    private const int MergedIntoFrieren = 105;
    private const int Horror = 106;
    private const int MergedIntoSpicy = 107;
    private readonly TestDb _db = new();
    private readonly DumpDbBuilder _dump = new();
    private readonly TempDir _dir = new();
    private readonly List<IDisposable> _owned = [];
    private readonly int _reader;
    private readonly int _other;
    public ShortlistControllerTests() {
        _reader = _db.SeedUser("reader");
        _other = _db.SeedUser("other");
        _dump.AddSeries(Frieren, "Frieren", status: "releasing", totalChapters: "120", rating: 90, genresJson: """["Fantasy"]""").AddSeries(Spicy, "Spicy", contentRating: "erotica", status: "releasing").AddSeries(Unrated, "Unrated", contentRating: null).AddSeries(Removed, "Removed", state: "deleted").AddSeries(Novel, "Novel", type: "novel")
            .AddSeries(MergedIntoFrieren, "Old Frieren", state: "merged", mergedWith: "100", contentRating: null).AddSeries(Horror, "Horror", genresJson: """["Horror"]""").AddSeries(MergedIntoSpicy, "Old Spicy", state: "merged", mergedWith: "101", contentRating: null);
    }
    public void Dispose() {
        foreach (var owned in _owned) { owned.Dispose(); }
        SqliteConnection.ClearAllPools();
        _dump.Dispose();
        _db.Dispose();
        _dir.Dispose();}
    private MangaBakaDumpOptions DumpOptions => new(_dump.Path, _dir);
    private ShortlistController Controller(int userId, string ceiling = "erotica", string? hidden = null, bool allRootFolders = true) {
        var db = _db.NewContext(userId, allRootFolders);
        _owned.Add(db);
        var store = new MangaBakaLocalStore(DumpOptions, NullLogger<MangaBakaLocalStore>.Instance);
        var hiddenContent = new HiddenContentService(new Settings(userId, hidden), new VectorIndexCache(new EmbeddingOptions(_dir, Combine(_dir, "none.db"), _dir, EmbeddingModelProfile.Base), DumpOptions, NullLogger<VectorIndexCache>.Instance), new CatalogueIndexCache(DumpOptions, NullLogger<CatalogueIndexCache>.Instance), store);
        return new ShortlistController(new ShortlistService(db, store, new Reader(userId, ceiling, allRootFolders), hiddenContent), Loc);
    }
    private void Store(int userId, int mangaBakaId, Action<ShortlistEntry>? configure = null) {
        using var db = _db.NewContext();
        var entry = new ShortlistEntry {
            UserId = userId, MangaBakaId = mangaBakaId, Title = $"Stored {mangaBakaId}", SavedFrom = "other",
            CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow,
        };
        configure?.Invoke(entry);
        db.ShortlistEntries.Add(entry);
        db.SaveChanges();
    }
    private List<ShortlistEntry> Rows(int userId) { return _db.Query(db => db.ShortlistEntries.AsNoTracking().Where(x => x.UserId == userId).OrderBy(x => x.Id).ToList());}
    private void UpdateDump(string sql) { using var conn = _dump.Open(); using var cmd = conn.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    private static T Ok<T>(IActionResult result) => IsType<T>(IsType<OkObjectResult>(result).Value);
    private static string? Code(IActionResult result) => JsonSerializer.SerializeToElement(IsAssignableFrom<ObjectResult>(result).Value).GetProperty("code").GetString();
    private static async Task<IReadOnlyList<ShortlistListItem>> ListOf(ShortlistController c) => Ok<ShortlistList>(await c.List(default)).Entries;
    private static async Task<IReadOnlyList<int>> IdsOf(ShortlistController c) => Ok<ShortlistIds>(await c.Ids(default)).Ids;
    [Fact] public async Task A_repeat_save_keeps_the_first_provenance_and_snapshot_and_only_changes_a_sent_note() {
        var first = Ok<ShortlistSavedDto>(await Controller(_reader).Save(Frieren, new ShortlistSaveRequest("rail:trending", null, "  later  "), default));
        True(first.Created);
        Equal("Frieren", first.Title);
        Equal("later", first.Note);
        Equal(SeriesStatus.Ongoing, first.SavedStatus);
        Equal(120, first.SavedTotalChapters);
        UpdateDump($"UPDATE series SET status = 'completed', total_chapters = '140' WHERE id = {Frieren}");
        var again = Ok<ShortlistSavedDto>(await Controller(_reader).Save(Frieren, new ShortlistSaveRequest("search", "x"), default));
        False(again.Created);
        var noted = Ok<ShortlistSavedDto>(await Controller(_reader).Save(Frieren, new ShortlistSaveRequest("search", null, "new note"), default));
        Equal("later", again.Note);
        Equal("new note", noted.Note);
        var row = Single(Rows(_reader));
        Equal("rail:trending", row.SavedFrom);
        Null(row.SavedFromDetail);
        Equal(SeriesStatus.Ongoing, row.SavedStatus);
        Equal(120, row.SavedTotalChapters);
        Equal(first.CreatedAtUtc, row.CreatedAtUtc);
    }
    [Theory] [InlineData("rail:trending", "rail:trending")]
    [InlineData("rail:12", "rail:12")]
    [InlineData("rail:nope", "other")]
    [InlineData("creator", "creator")]
    [InlineData("<script>", "other")]
    [InlineData(null, "other")]
    public void Provenance_outside_the_fixed_set_is_stored_as_other(string? sent, string stored) => Equal(stored, ShortlistService.NormalizeSource(sent));
    [Fact] public async Task A_note_can_be_changed_and_cleared() {
        Store(_reader, Frieren, e => e.Note = "first");
        var changed = Ok<ShortlistEntryDto>(await Controller(_reader).UpdateNote(Frieren, new ShortlistNoteRequest(" second "), default));
        Equal("second", changed.Note);
        var cleared = Ok<ShortlistEntryDto>(await Controller(_reader).UpdateNote(Frieren, new ShortlistNoteRequest("   "), default));
        Null(cleared.Note);
        Null(Single(Rows(_reader)).Note);
        NotFoundRes(await Controller(_reader).UpdateNote(Spicy, new ShortlistNoteRequest("x"), default));
    }
    [Fact] public async Task Delete_returns_the_entry_and_restore_puts_it_back_unchanged() {
        var created = Utc(2025, 3, 4, 5, 6, 7);
        Store(_reader, Frieren, e => { e.Note = "for the holidays"; e.SavedFrom = "creator"; e.SavedFromDetail = "Kanehito Yamada"; e.SavedStatus = SeriesStatus.Hiatus; e.SavedTotalChapters = 90; e.CreatedAtUtc = created; });
        var removed = Ok<ShortlistEntryDto>(await Controller(_reader).Remove(Frieren, default));
        Empty(Rows(_reader));
        NoContentRes(await Controller(_reader).Remove(Frieren, default));
        Equal(removed, Ok<ShortlistEntryDto>(await Controller(_reader).Restore(Frieren, removed, default)));
        var row = Single(Rows(_reader));
        Equal(("for the holidays", "creator", "Kanehito Yamada"), (row.Note, row.SavedFrom, row.SavedFromDetail));
        Equal((SeriesStatus.Hiatus, 90), (row.SavedStatus!.Value, row.SavedTotalChapters!.Value));
        Equal(created, row.CreatedAtUtc);
        NotNull(Single(await ListOf(Controller(_reader))).StatusChange);
    }
    [Fact] public async Task Restore_validates_every_field_like_a_save() {
        var body = new ShortlistEntryDto(MangaBakaId: 999, Title: new string('t', 400), Note: " " + new string('n', 600), SavedFrom: "javascript:alert(1)", SavedFromDetail: new string('d', 250), SavedStatus: (SeriesStatus)77, SavedTotalChapters: -3, CreatedAtUtc: DateTime.UtcNow.AddYears(5));
        var restored = Ok<ShortlistEntryDto>(await Controller(_reader).Restore(Frieren, body, default));
        Equal(Frieren, restored.MangaBakaId);
        Equal(ShortlistEntry.TitleMaxLength, restored.Title.Length);
        Equal(ShortlistEntry.NoteMaxLength, restored.Note!.Length);
        Equal("other", restored.SavedFrom);
        Equal(ShortlistEntry.SavedFromDetailMaxLength, restored.SavedFromDetail!.Length);
        Null(restored.SavedStatus);
        Null(restored.SavedTotalChapters);
        True(restored.CreatedAtUtc <= DateTime.UtcNow);
        Equal(_reader, Single(Rows(_reader)).UserId);
    }
    [Fact] public async Task Restore_over_an_existing_entry_returns_it_and_writes_nothing() {
        Store(_reader, Frieren, e => e.Note = "kept");
        var before = Single(Rows(_reader));
        var answer = Ok<ShortlistEntryDto>(await Controller(_reader).Restore(Frieren, new ShortlistEntryDto(Frieren, "x", "replaced", "search", null, null, null, DateTime.UtcNow), default));
        Equal("kept", answer.Note);
        var after = Single(Rows(_reader));
        Equal((before.Note, before.SavedFrom, before.UpdatedAtUtc), (after.Note, after.SavedFrom, after.UpdatedAtUtc));
    }
    [Fact] public async Task Restore_answers_like_a_save_for_an_id_the_reader_may_not_have() {
        var body = new ShortlistEntryDto(Spicy, "Spicy", null, "other", null, null, null, DateTime.UtcNow);
        Equal("error.shortlist.notInCatalogue", Code(await Controller(_reader, ceiling: "suggestive").Restore(Spicy, body, default)));
        _db.SeedSeries("Spicy", configure: s => s.MangaBakaId = Spicy);
        Equal("error.shortlist.inLibrary", Code(await Controller(_reader).Restore(Spicy, body, default)));
    }
    [Fact] public async Task Another_users_entries_are_invisible_and_untouchable() {
        Store(_other, Frieren, e => e.Note = "theirs");
        var mine = Controller(_reader);
        Empty(await IdsOf(mine));
        Empty(await ListOf(mine));
        NoContentRes(await Controller(_reader).Remove(Frieren, default));
        NotFoundRes(await Controller(_reader).UpdateNote(Frieren, new ShortlistNoteRequest("mine"), default));
        NotFoundRes(await Controller(_reader).Acknowledge(Frieren, default));
        var saved = Ok<ShortlistSavedDto>(await Controller(_reader).Save(Frieren, new ShortlistSaveRequest("search"), default));
        Null(saved.Note);
        Equal("theirs", Single(Rows(_other)).Note);
    }
    [Fact] public async Task Saving_a_title_that_is_in_the_library_in_any_form_is_a_conflict() {
        var restricted = _db.SeedUser("restricted", MakiPermission.None, allRootFolders: false);
        _db.SeedSeries("Frieren", configure: s => s.MangaBakaId = Frieren);
        _db.SeedSeries("Horror", configure: s => { s.MangaBakaId = Horror; s.ArchivedAt = DateTime.UtcNow; });
        Equal("error.shortlist.inLibrary", Code(await Controller(_reader).Save(Frieren, new("search"), default)));
        Equal("error.shortlist.inLibrary", Code(await Controller(restricted, allRootFolders: false).Save(Frieren, new("search"), default)));
        Equal("error.shortlist.inLibrary", Code(await Controller(_reader).Save(Horror, new("search"), default)));
        IsType<ConflictObjectResult>(await Controller(_reader).Save(Horror, new("search"), default));
        Equal("error.shortlist.inLibrary", Code(await Controller(_reader).Save(MergedIntoFrieren, new("search"), default)));
        Empty(Rows(_reader));
    }
    [Fact] public async Task The_list_says_where_a_library_copy_is_and_whether_the_caller_can_see_it() {
        var restricted = _db.SeedUser("restricted", MakiPermission.None, allRootFolders: false);
        foreach (var user in new[] { _reader, restricted }) { Store(user, Frieren); Store(user, Horror); Store(user, Unrated); }
        var frieren = _db.SeedSeries("Frieren", configure: s => s.MangaBakaId = Frieren);
        _db.SeedSeries("Horror", configure: s => { s.MangaBakaId = Horror; s.ArchivedAt = DateTime.UtcNow; });
        var mine = (await ListOf(Controller(_reader, ceiling: "pornographic"))).ToDictionary(x => x.MangaBakaId);
        Equal(new ShortlistLibrary(frieren, false), mine[Frieren].Library);
        True(mine[Horror].Library!.Archived);
        NotNull(mine[Horror].Library!.SeriesId);
        Null(mine[Unrated].Library);
        var theirs = (await ListOf(Controller(restricted, ceiling: "pornographic", allRootFolders: false))).ToDictionary(x => x.MangaBakaId);
        Equal(new ShortlistLibrary(null, false), theirs[Frieren].Library);
        Equal(new ShortlistLibrary(null, true), theirs[Horror].Library);
    }
    [Fact] public async Task The_cap_refuses_one_more() {
        _db.Do(db =>
{
db.ShortlistEntries.AddRange(Enumerable.Range(0, ShortlistEntry.MaxPerUser).Select(i => new ShortlistEntry { UserId = _reader, MangaBakaId = 1_000_000 + i, Title = "x", SavedFrom = "other", CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow, }));
});
        var result = await Controller(_reader).Save(Frieren, new("search"), default);
        IsType<ConflictObjectResult>(result);
        Equal("error.shortlist.full", Code(result));
        Equal(ShortlistEntry.MaxPerUser, Rows(_reader).Count);
        IsType<OkObjectResult>(await Controller(_other).Save(Frieren, new("search"), default));
    }
    [Theory] [InlineData(Spicy, "suggestive")]
    [InlineData(Unrated, "erotica")]
    [InlineData(Removed, "erotica")]
    [InlineData(Novel, "erotica")]
    [InlineData(999_999, "erotica")]
    public async Task An_id_the_reader_cannot_have_is_one_not_found(int id, string ceiling) { var result = await Controller(_reader, ceiling).Save(id, new("search"), default); IsType<NotFoundObjectResult>(result); Equal("error.shortlist.notInCatalogue", Code(result)); Empty(Rows(_reader)); }
    [Fact] public async Task A_non_positive_route_id_is_not_found() {
        NotFoundRes(await Controller(_reader).Save(0, new("search"), default));
        NotFoundRes(await Controller(_reader).Save(-4, new("search"), default));
        NotFoundRes(await Controller(_reader).Restore(0, new ShortlistEntryDto(0, "x", null, "other", null, null, null, DateTime.UtcNow), default));
    }
    [Fact] public async Task The_ceiling_and_the_never_show_list_filter_both_reads_alike_and_delete_nothing() {
        foreach (var id in new[] { Frieren, Spicy, Horror, Unrated }) { Store(_reader, id); }
        const string hidden = """{"terms":[{"kind":"genre","name":"Horror"}]}""";
        var narrow = Controller(_reader, ceiling: "suggestive", hidden: hidden);
        Equal([Frieren], (await ListOf(narrow)).Select(x => x.MangaBakaId));
        Equal([Frieren], await IdsOf(narrow));
        Equal(4, Rows(_reader).Count);
        Equal([Frieren, Spicy, Unrated, Horror], (await IdsOf(Controller(_reader, ceiling: "pornographic"))).Order());
    }
    [Fact] public async Task A_merged_entry_hydrates_from_its_canonical_row_without_writing() {
        Store(_reader, MergedIntoFrieren, e => e.SavedStatus = SeriesStatus.Ongoing);
        var before = Single(Rows(_reader));
        var controller = Controller(_reader);
        var item = Single(await ListOf(controller));
        Equal(MergedIntoFrieren, item.MangaBakaId);
        Equal(Frieren.ToString(), item.Item!.ProviderId);
        Equal("Frieren", item.Item.Title);
        Equal($"Stored {MergedIntoFrieren}", item.Title);
        var ids = Ok<ShortlistIds>(await controller.Ids(default));
        Equal([Frieren, MergedIntoFrieren], ids.Ids.Order());
        Equal(1, ids.Count);
        var after = Single(Rows(_reader));
        Equal((before.MangaBakaId, before.UpdatedAtUtc), (after.MangaBakaId, after.UpdatedAtUtc));
    }
    [Fact] public async Task A_removed_row_and_a_novel_hydrate_to_no_item_and_keep_their_stored_title() {
        Store(_reader, Removed);
        Store(_reader, Novel);
        Store(_reader, 999_999);
        var list = await ListOf(Controller(_reader));
        Equal(3, list.Count);
        All(list, x => Null(x.Item));
        All(list, x => Equal((null, false), (x.Type, x.HasAnime)));
        Equal([$"Stored {Removed}", $"Stored {Novel}", "Stored 999999"], list.OrderBy(x => x.MangaBakaId).Select(x => x.Title));
        Equal([Removed, Novel, 999_999], (await IdsOf(Controller(_reader))).Order());
    }
    [Fact] public async Task Without_a_dump_the_list_says_so_and_sends_no_entries() {
        Store(_reader, Frieren);
        Store(_reader, Spicy);
        SqliteConnection.ClearAllPools();
        File.Delete(_dump.Path);
        var list = Ok<ShortlistList>(await Controller(_reader, ceiling: "safe").List(default));
        var ids = Ok<ShortlistIds>(await Controller(_reader, ceiling: "safe").Ids(default));
        False(list.CatalogueAvailable);
        Empty(list.Entries);
        Equal((0, 0), (ids.Ids.Count, ids.Count));
        Equal(2, Rows(_reader).Count);
    }
    [Fact] public async Task With_a_dump_the_list_says_the_catalogue_is_available_even_when_empty() { var list = Ok<ShortlistList>(await Controller(_reader).List(default)); True(list.CatalogueAvailable); Empty(list.Entries); }
    [Fact] public async Task Type_and_the_anime_flag_come_from_the_canonical_row() {
        UpdateDump($"UPDATE series SET type = 'manhwa', anime_start = '1' WHERE id = {Frieren}");
        UpdateDump($"UPDATE series SET type = 'oel' WHERE id = {MergedIntoFrieren}");
        UpdateDump($"UPDATE series SET anime_start = '1' WHERE id = {MergedIntoSpicy}");
        Store(_reader, MergedIntoFrieren);
        Store(_reader, MergedIntoSpicy);
        Store(_reader, Horror);
        Store(_reader, Removed);
        var list = (await ListOf(Controller(_reader))).ToDictionary(x => x.MangaBakaId);
        Equal(("manhwa", true), (list[MergedIntoFrieren].Type, list[MergedIntoFrieren].HasAnime));
        Equal(("manga", false), (list[MergedIntoSpicy].Type, list[MergedIntoSpicy].HasAnime));
        Equal(("manga", false), (list[Horror].Type, list[Horror].HasAnime));
        Equal((null, false), (list[Removed].Type, list[Removed].HasAnime));
    }
    [Fact]
    public async Task The_count_is_one_per_visible_entry() { Store(_reader, MergedIntoFrieren); Store(_reader, Horror); Store(_reader, Spicy); Store(_reader, Removed); var ids = Ok<ShortlistIds>(await Controller(_reader, ceiling: "safe").Ids(default)); Equal([Frieren, Removed, MergedIntoFrieren, Horror], ids.Ids.Order()); Equal(3, ids.Count); }
    [Fact] public async Task Writes_by_the_canonical_id_reach_an_entry_stored_under_a_merged_id() {
        Store(_reader, MergedIntoFrieren, e => { e.Note = "old"; e.SavedStatus = SeriesStatus.Hiatus; e.SavedTotalChapters = 10; });
        var saved = Ok<ShortlistSavedDto>(await Controller(_reader).Save(Frieren, new("search", null, "put"), default));
        Equal(MergedIntoFrieren, saved.MangaBakaId);
        Equal("put", Single(Rows(_reader)).Note);
        Ok<ShortlistEntryDto>(await Controller(_reader).UpdateNote(Frieren, new ShortlistNoteRequest("patched"), default));
        Equal("patched", Single(Rows(_reader)).Note);
        var restored = Ok<ShortlistEntryDto>(await Controller(_reader).Restore(Frieren, new ShortlistEntryDto(Frieren, "x", "restored", "search", null, null, null, DateTime.UtcNow), default));
        Equal((MergedIntoFrieren, "patched"), (restored.MangaBakaId, restored.Note));
        Ok<ShortlistEntryDto>(await Controller(_reader).Acknowledge(Frieren, default));
        var acknowledged = Single(Rows(_reader));
        Equal((SeriesStatus.Ongoing, 120), (acknowledged.SavedStatus!.Value, acknowledged.SavedTotalChapters!.Value));
        var removed = Ok<ShortlistEntryDto>(await Controller(_reader).Remove(Frieren, default));
        Equal(MergedIntoFrieren, removed.MangaBakaId);
        Empty(Rows(_reader));
    }
    [Fact] public async Task A_merged_entry_follows_its_canonical_rows_rating_not_the_pointers() {
        Store(_reader, MergedIntoFrieren);
        Store(_reader, MergedIntoSpicy);
        var narrow = await ListOf(Controller(_reader, ceiling: "suggestive"));
        Equal([MergedIntoFrieren], narrow.Select(x => x.MangaBakaId));
        Equal(2, Rows(_reader).Count);
        Equal(2, (await ListOf(Controller(_reader, ceiling: "erotica"))).Count);
    }
    [Fact] public async Task A_status_change_is_reported_chapter_growth_is_a_count_and_got_it_resets_both() {
        Ok<ShortlistSavedDto>(await Controller(_reader).Save(Frieren, new("search"), default));
        UpdateDump($"UPDATE series SET total_chapters = '134' WHERE id = {Frieren}");
        var grown = Single(await ListOf(Controller(_reader)));
        Null(grown.StatusChange);
        Equal(14, grown.NewChapters);
        UpdateDump($"UPDATE series SET status = 'completed' WHERE id = {Frieren}");
        var finished = Single(await ListOf(Controller(_reader)));
        Equal(new ShortlistStatusChange(SeriesStatus.Ongoing, SeriesStatus.Completed), finished.StatusChange);
        Equal(14, finished.NewChapters);
        Ok<ShortlistEntryDto>(await Controller(_reader).Acknowledge(Frieren, default));
        var settled = Single(await ListOf(Controller(_reader)));
        Null(settled.StatusChange);
        Null(settled.NewChapters);
    }
    [Fact] public async Task The_list_serializes_to_the_contract_the_client_reads() {
        Ok<ShortlistSavedDto>(await Controller(_reader).Save(Frieren, new("rail:trending", null, "n"), default));
        UpdateDump($"UPDATE series SET status = 'completed', total_chapters = '130' WHERE id = {Frieren}");
        _db.SeedSeries("Frieren", configure: s => s.MangaBakaId = Frieren);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        MakiJson.ApplyConverters(options);
        var body = JsonSerializer.SerializeToElement(IsType<OkObjectResult>(await Controller(_reader).List(default)).Value, options);
        True(body.GetProperty("catalogueAvailable").GetBoolean());
        var json = body.GetProperty("entries")[0];
        Equal(Frieren, json.GetProperty("mangaBakaId").GetInt32());
        Equal("Frieren", json.GetProperty("title").GetString());
        Equal("manga", json.GetProperty("type").GetString());
        False(json.GetProperty("hasAnime").GetBoolean());
        Equal("100", json.GetProperty("item").GetProperty("providerId").GetString());
        Equal("Completed", json.GetProperty("item").GetProperty("status").GetString());
        Equal("n", json.GetProperty("note").GetString());
        Equal("rail:trending", json.GetProperty("savedFrom").GetString());
        Equal(JsonValueKind.Null, json.GetProperty("savedFromDetail").ValueKind);
        EndsWith("Z", json.GetProperty("createdAtUtc").GetString());
        Equal("Ongoing", json.GetProperty("statusChange").GetProperty("from").GetString());
        Equal("Completed", json.GetProperty("statusChange").GetProperty("to").GetString());
        Equal(10, json.GetProperty("newChapters").GetInt32());
        True(json.GetProperty("library").GetProperty("seriesId").GetInt32() > 0);
        False(json.GetProperty("library").GetProperty("archived").GetBoolean());
        var ids = JsonSerializer.SerializeToElement(IsType<OkObjectResult>(await Controller(_reader).Ids(default)).Value, options);
        Equal([Frieren], ids.GetProperty("ids").EnumerateArray().Select(x => x.GetInt32()));
        Equal(1, ids.GetProperty("count").GetInt32());
        var removed = JsonSerializer.SerializeToElement(IsType<OkObjectResult>(await Controller(_reader).Remove(Frieren, default)).Value, options);
        Equal(["createdAtUtc", "mangaBakaId", "note", "savedFrom", "savedFromDetail", "savedStatus", "savedTotalChapters", "title"], removed.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Equal("Ongoing", removed.GetProperty("savedStatus").GetString());
    }
    [Fact] public async Task A_shortlist_write_moves_neither_the_seed_snapshot_nor_the_feedback_revision() {
        _db.SeedSeries("Horror", configure: s => s.MangaBakaId = Horror);
        var seeds = new SeedWeightService(new BehavioralTasteService(TasteTuning.Default), TasteTuning.Default, new FakeAppSettings());
        async Task<(string, long, long, int)> StateAsync() {
            using var db = _db.NewContext(_reader);
            var snapshot = await seeds.SnapshotAsync(db, new TestCurrentUser(_reader));
            var versions = await RecommendationFeedbackService.VersionsAsync(db, _reader);
            var suppressed = await RecommendationFeedbackService.SuppressedAsync(db, _reader);
            return (snapshot.Fingerprint(), versions.FeedbackRevision, versions.SignalRevision, suppressed.Count);
        }
        var before = await StateAsync();
        Ok<ShortlistSavedDto>(await Controller(_reader).Save(Frieren, new("search", null, "n"), default));
        Ok<ShortlistEntryDto>(await Controller(_reader).Acknowledge(Frieren, default));
        Equal(before, await StateAsync());
    }
    [Fact] public async Task The_explicit_user_insert_applies_that_users_ceiling_whatever_the_scope() {
        using var unrestricted = _db.NewContext();
        var store = new MangaBakaLocalStore(DumpOptions, NullLogger<MangaBakaLocalStore>.Instance);
        var service = new ShortlistService(unrestricted, store, new Reader(0, "pornographic", true), null!);
        var refused = await service.InsertAsync(_reader, ContentRating.Allowed("safe"), Spicy, "importlist", "AniList");
        var taken = await service.InsertAsync(_reader, ContentRating.Allowed("safe"), Frieren, "importlist", "AniList");
        var again = await service.InsertAsync(_reader, ContentRating.Allowed("safe"), Frieren, "importlist", "MAL");
        Equal(ShortlistInsertOutcome.NotInCatalogue, refused.Outcome);
        Equal(ShortlistInsertOutcome.Inserted, taken.Outcome);
        Equal(ShortlistInsertOutcome.Existing, again.Outcome);
        var row = Single(Rows(_reader));
        Equal(("importlist", "AniList"), (row.SavedFrom, row.SavedFromDetail));
        Empty(Rows(_other));
    }
    [Fact] public async Task The_explicit_user_insert_finds_an_entry_stored_under_a_merged_id() {
        Store(_reader, MergedIntoFrieren);
        using var unrestricted = _db.NewContext();
        var store = new MangaBakaLocalStore(DumpOptions, NullLogger<MangaBakaLocalStore>.Instance);
        var service = new ShortlistService(unrestricted, store, new Reader(0, "pornographic", true), null!);
        var resolved = await service.InsertAsync(_reader, ContentRating.All, Frieren, "importlist", "AniList");
        var given = await service.InsertAsync(_reader, ContentRating.All, Frieren, "importlist", "AniList", mergedKeys: new Dictionary<int, int> { [MergedIntoFrieren] = Frieren });
        Equal((ShortlistInsertOutcome.Existing, MergedIntoFrieren), (resolved.Outcome, resolved.Entry!.MangaBakaId));
        Equal((ShortlistInsertOutcome.Existing, MergedIntoFrieren), (given.Outcome, given.Entry!.MangaBakaId));
        Equal(MergedIntoFrieren, Single(Rows(_reader)).MangaBakaId);
        Equal(new Dictionary<int, int> { [MergedIntoFrieren] = Frieren }, await service.MergedKeysAsync(_reader));
    }
    [Fact] public async Task One_run_map_sees_a_merged_id_inserted_earlier_in_the_run() {
        using var unrestricted = _db.NewContext();
        var store = new MangaBakaLocalStore(DumpOptions, NullLogger<MangaBakaLocalStore>.Instance);
        var service = new ShortlistService(unrestricted, store, new Reader(0, "pornographic", true), null!);
        var runMap = await service.MergedKeysAsync(_reader);
        var first = await service.InsertAsync(_reader, ContentRating.All, MergedIntoFrieren, "importlist", "AniList", mergedKeys: runMap);
        var second = await service.InsertAsync(_reader, ContentRating.All, Frieren, "importlist", "AniList", mergedKeys: runMap);
        Equal(ShortlistInsertOutcome.Inserted, first.Outcome);
        Equal((ShortlistInsertOutcome.Existing, MergedIntoFrieren), (second.Outcome, second.Entry!.MangaBakaId));
        Equal(MergedIntoFrieren, Single(Rows(_reader)).MangaBakaId);
    }
    [Fact] public async Task Inserting_a_merged_id_finds_the_canonical_entry() {
        Store(_reader, Frieren);
        using var unrestricted = _db.NewContext();
        var store = new MangaBakaLocalStore(DumpOptions, NullLogger<MangaBakaLocalStore>.Instance);
        var service = new ShortlistService(unrestricted, store, new Reader(0, "pornographic", true), null!);
        var result = await service.InsertAsync(_reader, ContentRating.All, MergedIntoFrieren, "importlist", "AniList");
        Equal((ShortlistInsertOutcome.Existing, Frieren), (result.Outcome, result.Entry!.MangaBakaId));
        Equal(Frieren, Single(Rows(_reader)).MangaBakaId);
    }
    private sealed class Reader(int userId, string ceiling, bool allRootFolders) : ICurrentUser {
        public bool IsAuthenticated => true;
        public int UserId => userId;
        public string UserName => "reader";
        public MakiPermission Permissions => MakiPermission.None;
        public bool AllRootFolders => allRootFolders;
        public IReadOnlySet<int> RootFolderIds => new HashSet<int>();
        public string MaxContentRating => ceiling;
    }
    private sealed class Settings(int userId, string? hidden) : IUserSettings {
        public int UserId => userId;
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => FromResult(key == SettingKeys.DiscoverHidden ? hidden : null);
        public Task<Dictionary<string, string>> GetManyAsync(IReadOnlyCollection<string> keys, CancellationToken ct = default) => FromResult(new Dictionary<string, string>());
        public Task SetAsync(string key, string? value, CancellationToken ct = default) => CompletedTask;
    }
}
