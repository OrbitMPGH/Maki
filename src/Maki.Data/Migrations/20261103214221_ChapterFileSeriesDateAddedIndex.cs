#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20261103214221_ChapterFileSeriesDateAddedIndex")]
    public partial class ChapterFileSeriesDateAddedIndex : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_ChapterFiles_SeriesId_DateAdded",
                table: "ChapterFiles",
                columns: new[] { "SeriesId", "DateAdded" });
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ChapterFiles_SeriesId_DateAdded",
                table: "ChapterFiles");
        }
    }
}