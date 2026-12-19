#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260921070341_AnimeSignalRetryMalLookups")]
    public partial class AnimeSignalRetryMalLookups : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // MalTracker.RelatedMangaAsync used to call MAL's own related_manga field, which always
            // comes back empty - every "mal" row a sync ever looked up got stamped with no manga id.
            // Clearing the stamp lets the next sync retry them, now through AniList's public GraphQL.
            migrationBuilder.Sql(
                "UPDATE AnimeSignals SET MatchAttemptedAtUtc = NULL " +
                "WHERE Service = 'mal' AND MalMangaId IS NULL AND AniListMangaId IS NULL");
        }

    }
}
