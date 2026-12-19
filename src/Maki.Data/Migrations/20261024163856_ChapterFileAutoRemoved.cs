#nullable disable

namespace Maki.Data.Migrations
{
    public partial class ChapterFileAutoRemoved : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "FileAutoRemoved",
                table: "Chapters",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FileAutoRemoved",
                table: "Chapters");
        }
    }
}