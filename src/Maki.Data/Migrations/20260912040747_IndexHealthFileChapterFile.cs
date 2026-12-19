#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260912040747_IndexHealthFileChapterFile")]
    public partial class IndexHealthFileChapterFile : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_HealthFiles_ChapterFileId",
                table: "HealthFiles",
                column: "ChapterFileId");
        }

    }
}
