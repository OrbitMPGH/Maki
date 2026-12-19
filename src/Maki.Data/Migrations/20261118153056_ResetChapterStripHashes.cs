#nullable disable

namespace Maki.Data.Migrations
{
    public partial class ResetChapterStripHashes : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Strips made before two-page spreads were split in two; the page check fetches them again.
            migrationBuilder.Sql("UPDATE \"ChapterSourceLinks\" SET \"StripHashes\" = NULL WHERE \"StripHashes\" IS NOT NULL;");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}