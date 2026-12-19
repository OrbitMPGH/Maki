#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260726190323_AddChapterFileDateAddedIndex")]
    public partial class AddChapterFileDateAddedIndex : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_ChapterFiles_DateAdded",
                table: "ChapterFiles",
                column: "DateAdded");
        }

    }
}
