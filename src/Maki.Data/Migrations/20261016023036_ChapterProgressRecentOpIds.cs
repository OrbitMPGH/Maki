#nullable disable

namespace Maki.Data.Migrations
{
    [DbContext(typeof(MakiDbContext)), Migration("20261016023036_ChapterProgressRecentOpIds")]
    public partial class ChapterProgressRecentOpIds : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RecentOpIds",
                table: "ChapterProgress",
                type: "TEXT",
                nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RecentOpIds",
                table: "ChapterProgress");
        }
    }
}