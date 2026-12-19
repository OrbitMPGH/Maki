#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20260902182132_AddChapterFileReleaseName")]
    public partial class AddChapterFileReleaseName : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ReleaseName",
                table: "ChapterFiles",
                type: "TEXT",
                nullable: true);
        }

    }
}
