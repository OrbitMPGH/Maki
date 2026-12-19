#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20261216210352_SeriesScrobbleStateRemoteId")]
    public partial class SeriesScrobbleStateRemoteId : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RemoteId",
                table: "SeriesScrobbleStates",
                type: "TEXT",
                nullable: true);

            // Progress synced before this column existed was pushed to the entry each series is matched
            // to now, unless it was rematched since. Left null, a rematch after the upgrade would keep
            // that old progress counting against the new entry.
            migrationBuilder.Sql("""
                UPDATE "SeriesScrobbleStates"
                SET "RemoteId" = (
                    SELECT CASE "SeriesScrobbleStates"."Service"
                        WHEN 'mal' THEN CAST(s."MalId" AS TEXT)
                        WHEN 'anilist' THEN CAST(s."AniListId" AS TEXT)
                        WHEN 'mangabaka' THEN CAST(s."MangaBakaId" AS TEXT)
                        WHEN 'kitsu' THEN CAST(s."KitsuId" AS TEXT)
                        WHEN 'mangaupdates' THEN s."MangaUpdatesId"
                    END
                    FROM "Series" s WHERE s."Id" = "SeriesScrobbleStates"."SeriesId")
                WHERE "RemoteId" IS NULL;
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RemoteId",
                table: "SeriesScrobbleStates");
        }
    }
}