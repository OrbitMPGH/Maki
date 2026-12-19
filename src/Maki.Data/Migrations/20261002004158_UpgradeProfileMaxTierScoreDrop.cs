#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20261002004158_UpgradeProfileMaxTierScoreDrop")]
    public partial class UpgradeProfileMaxTierScoreDrop : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MaxTierScoreDrop",
                table: "UpgradeProfiles",
                type: "INTEGER",
                nullable: true);

            // MangaDex moved from Aggregator (1) to Scanlator (2); files already on disk keep the old stamp otherwise.
            migrationBuilder.Sql("UPDATE ChapterFiles SET Tier = 2 WHERE Tier = 1 AND lower(SourceName) = 'mangadex';");
        }

    }
}
